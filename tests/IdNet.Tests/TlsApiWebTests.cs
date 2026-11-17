using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Core.Settings;
using IdNet.Server;
using IdNet.Server.Tls;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The <c>/api/tls</c> area (spec #233 task 02) over real HTTP: a real <see cref="TlsService"/> against the mock
/// ACME (ephemeral public ports, a minutes-long retry ladder so nothing re-orders behind the test's back) inside a real
/// <see cref="WebServer"/>, with a real <see cref="SettingsStore"/> in a temp data dir. Covers the card's read shape and its
/// downloads block, the save (persist → start / stop, files kept on a disable), the validation 400s that must leave both
/// settings.json and the running service untouched, the read-only deploy pin, the 409 renew-while-off, a renew that retries
/// a rejected order (and one that leaves a fresh certificate alone), the SSE <c>tls</c> bridge, the reboot that auto-enables
/// from settings.json without a new ACME order, and the spec's privileged-port case: a refused <c>:443</c>/<c>:80</c> bind
/// surfaces as an error state naming <c>install-service</c> while the loopback admin api keeps answering. Auth here is the
/// bearer check; the route-enumeration guard in AuthWebApiTests covers the session gate.</summary>
public class TlsApiWebTests
{
    private const string Token = "tls-web-test-token";
    private const string Domain = "vpn.example.test";
    private const string Email = "ops@example.test";

    // ---- GET -------------------------------------------------------------------------------------

    [Fact]
    public async Task Get_Renders_The_Card_With_TLS_Off()
    {
        await using var h = Harness.Open();
        var (status, body) = await h.Get();
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(body.GetProperty("enabled").GetBoolean());
        Assert.Equal("disabled", body.GetProperty("state").GetString());
        Assert.Equal("", body.GetProperty("domain").GetString()); // the card's input, empty rather than missing
        Assert.False(body.GetProperty("pinnedByFlag").GetBoolean());
        Assert.False(body.TryGetProperty("issuer", out _)); // no certificate fields while nothing was issued
        Assert.False(body.TryGetProperty("error", out _));
        Assert.False(body.GetProperty("downloads").GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task Get_Renders_The_Update_Source_The_Tls_Card_Warns_About()
    {
        // spec #233 AC: enabling/disabling TLS changes what the clients' update source points at, so the card reads it here.
        await using var h = Harness.Open(downloads: true, downloadsPin: "https://dl.example.test/files/");
        var (_, body) = await h.Get();
        var dl = body.GetProperty("downloads");
        Assert.True(dl.GetProperty("enabled").GetBoolean());
        Assert.True(dl.GetProperty("pinned").GetBoolean());
        Assert.Equal("https://dl.example.test/files/", dl.GetProperty("effectiveBaseUrl").GetString());
    }

    [Fact]
    public async Task Without_A_Credential_Every_Method_Is_Unauthorized()
    {
        await using var h = Harness.Open();
        using var anon = new HttpClient { BaseAddress = new Uri(h.Web.BaseUrl) }; // no bearer, no session: what the gate answers 401 for
        foreach (var (method, path) in new[]
                 {
                     (HttpMethod.Get, "/api/tls"), (HttpMethod.Put, "/api/tls"), (HttpMethod.Post, "/api/tls/renew"),
                 })
        {
            using var res = await anon.SendAsync(new HttpRequestMessage(method, path));
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            var body = await res.Content.ReadAsStringAsync();
            Assert.Contains("unauthorized", body); // the exact body the session-gate guard test enumerates for every /api route
        }
    }

    // ---- PUT: persist + drive the service ----------------------------------------------------------

    [Fact]
    public async Task Put_Enable_Persists_The_Settings_And_Serves_Https()
    {
        await using var h = Harness.Open();
        var (status, body) = await h.Put("""{"enabled":true,"domain":"VPN.Example.TEST.","email":"ops@Example.test"}""");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("enabled").GetBoolean());
        Assert.Equal(Domain, body.GetProperty("domain").GetString()); // normalized on the way in — what the order will carry
        Assert.Equal("ops@Example.test", body.GetProperty("email").GetString()); // the mailbox keeps its owner's spelling; only the host is case-folded
        Assert.Equal("issuing", body.GetProperty("state").GetString()); // an order is in flight, straight from the save

        Assert.True(h.Settings.Get(SettingsStore.TlsEnabledKey, false)); // a save survives the boot: settings.json, not memory
        Assert.Equal(Domain, h.Settings.Get(SettingsStore.TlsDomainKey, ""));
        Assert.Equal("ops@Example.test", h.Settings.Get(SettingsStore.TlsEmailKey, ""));

        var issued = await TlsCoreTestKit.WaitForStateAsync<TlsState.Issued>(h.Tls, s => s is TlsState.Issued);
        Assert.Equal(Domain, issued.Domain);
        Assert.NotNull(h.Tls.PublicHttpsPort); // the public :443 the certificate serves
        Assert.Equal(1, h.Mock.OrdersAttempted);

        var (_, after) = await h.Get();
        Assert.Equal("issued", after.GetProperty("state").GetString());
        Assert.Equal(issued.Issuer, after.GetProperty("issuer").GetString());
        Assert.Equal(issued.NotAfter.ToUnixTimeSeconds(), after.GetProperty("notAfter").GetDateTimeOffset().ToUnixTimeSeconds());
    }

    [Fact]
    public async Task The_Public_Https_Host_Serves_The_Admin_Route_Table()
    {
        // The spec's core (AC-1): opening https://<domain>/ serves the admin control plane — not a 404 shell. Program
        // wires web.MapAdminRoutes onto the public host at boot; this drives it over real TLS at the HTTP level.
        await using var h = Harness.Open();
        _ = await h.Put($$"""{"enabled":true,"domain":"{{Domain}}","email":"{{Email}}"}""");
        await TlsCoreTestKit.WaitForStateAsync<TlsState.Issued>(h.Tls, s => s is TlsState.Issued);
        var port = h.Tls.PublicHttpsPort!.Value;
        using var pub = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true, // a test-CA leaf: this test judges routes, the handshake tests pin chains
        })
        {
            BaseAddress = new Uri($"https://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromSeconds(30),
        };

        using (var spa = await pub.GetAsync("/")) // the SPA, unauthenticated, exactly as on the loopback host
        {
            Assert.Equal(HttpStatusCode.OK, spa.StatusCode);
            Assert.Contains("text/html", spa.Content.Headers.ContentType?.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        using (var gate = await pub.GetAsync("/api/tls")) // the same bearer gate as the primary host
        {
            Assert.Equal(HttpStatusCode.Unauthorized, gate.StatusCode);
        }

        pub.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using (var view = await pub.GetAsync("/api/tls"))
        {
            Assert.Equal(HttpStatusCode.OK, view.StatusCode);
            Assert.Equal("issued", JsonDocument.Parse(await view.Content.ReadAsStringAsync()).RootElement.GetProperty("state").GetString());
        }
    }

    [Fact]
    public async Task An_Email_Saved_From_The_Card_Reaches_The_ACME_Account_Without_A_Restart()
    {
        // A server booted before the operator typed a mailbox into the card (no --tls-email / env): the first issuance
        // must still register the ACME account WITH contact — expiration notices are the whole point of the field.
        await using var h = Harness.Open(noBootContact: true);
        _ = await h.Put($$"""{"enabled":true,"domain":"{{Domain}}","email":"{{Email}}"}""");
        await TlsCoreTestKit.WaitForStateAsync<TlsState.Issued>(h.Tls, s => s is TlsState.Issued);
        Assert.Equal(1, h.Mock.AccountsCreated);
        Assert.Contains(Email, h.Mock.LastAccountContact); // the payload carried ["mailto:ops@example.test"]
    }

    [Fact]
    public async Task Put_Disable_Stops_The_Host_And_Keeps_The_Issued_Certificate()
    {
        await using var h = Harness.Open();
        _ = await h.Put($$"""{"enabled":true,"domain":"{{Domain}}","email":"{{Email}}"}""");
        await TlsCoreTestKit.WaitForStateAsync<TlsState.Issued>(h.Tls, s => s is TlsState.Issued);
        var cert = Path.Combine(h.Dir, "tls", "cert.pem");
        Assert.True(File.Exists(cert));

        var (status, body) = await h.Put("""{"enabled":false}""");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(body.GetProperty("enabled").GetBoolean());
        Assert.Equal("disabled", body.GetProperty("state").GetString());
        Assert.Null(h.Tls.PublicHttpsPort); // :443 is released — connections to it are refused again
        Assert.True(File.Exists(cert)); // the disable is reversible: account key + certificate stay for the next enable
        Assert.False(h.Settings.Get(SettingsStore.TlsEnabledKey, false));
        Assert.Equal(Domain, body.GetProperty("domain").GetString()); // the card keeps its values after a disable
        Assert.Equal(Email, body.GetProperty("email").GetString());
        Assert.Equal(1, h.Mock.OrdersAttempted); // stopping did not order anything either
    }

    [Fact]
    public async Task A_Rejected_Save_Leaves_Settings_And_Service_Untouched()
    {
        await using var h = Harness.Open();

        var (bad, urlBody) = await h.Put("""{"enabled":true,"domain":"https://vpn.example.test/login"}""");
        Assert.Equal(HttpStatusCode.BadRequest, bad);
        Assert.Contains("domain must be", Harness.ErrorOf(urlBody));
        Assert.Contains("https://vpn.example.test/login", Harness.ErrorOf(urlBody)); // the rejected value is quoted back

        // A half-saved enable (no email anywhere), a malformed contact, a body that is not JSON at all.
        Assert.Contains("email is required",
            Harness.ErrorOf((await h.Put("""{"enabled":true,"domain":"vpn.example.test"}""")).Body));
        Assert.Contains("email must be",
            Harness.ErrorOf((await h.Put($$"""{"enabled":true,"domain":"{{Domain}}","email":"ops@exa mple"}""")).Body));
        Assert.Contains("JSON body", Harness.ErrorOf((await h.Put("not json at all")).Body));

        // Nothing half-landed: no key written, no host bound, no order placed, and the card reads as it did before.
        Assert.False(h.Settings.Get(SettingsStore.TlsEnabledKey, false));
        Assert.Equal("", h.Settings.Get(SettingsStore.TlsDomainKey, ""));
        Assert.Null(h.Tls.PublicHttpsPort);
        Assert.Equal(0, h.Mock.OrdersAttempted);
        Assert.Equal("disabled", (await h.Get()).Body.GetProperty("state").GetString());
    }

    [Fact]
    public async Task A_Partial_Save_Keeps_The_Stored_Half_And_Re_Orders_For_A_New_Domain()
    {
        await using var h = Harness.Open();
        _ = await h.Put($$"""{"enabled":true,"domain":"{{Domain}}","email":"{{Email}}"}""");
        await TlsCoreTestKit.WaitForStateAsync<TlsState.Issued>(h.Tls, s => s is TlsState.Issued);

        var (status, body) = await h.Put("""{"enabled":true,"domain":"other.example.test"}""");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("other.example.test", body.GetProperty("domain").GetString());
        Assert.Equal(Email, h.Settings.Get(SettingsStore.TlsEmailKey, "")); // the email survived a domain-only save
        Assert.Equal("other.example.test", (await TlsCoreTestKit.WaitForStateAsync<TlsState.Issued>(
            h.Tls, s => s is TlsState.Issued i && i.Domain == "other.example.test")).Domain); // a new domain, a new certificate
        Assert.Equal(2, h.Mock.OrdersAttempted);
    }

    // ---- the pinned deploy value ---------------------------------------------------------------------

    [Fact]
    public async Task A_Pinned_Domain_Renders_Read_Only_And_Refuses_A_Save()
    {
        await using var h = Harness.Open(pin: new TlsPinConfig(Domain, Email));
        var (_, body) = await h.Get();
        Assert.True(body.GetProperty("pinnedByFlag").GetBoolean());
        Assert.True(body.GetProperty("enabled").GetBoolean());
        Assert.Equal(Domain, body.GetProperty("domain").GetString());
        Assert.Equal(Email, body.GetProperty("email").GetString());

        var (status, refused) = await h.Put("""{"enabled":false,"domain":"other.example.test"}""");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("--tls-domain", Harness.ErrorOf(refused)); // the message names the option that outranks the card
        Assert.False(h.Settings.Get(SettingsStore.TlsEnabledKey, false)); // settings.json never sees a refused save
        Assert.Equal(0, h.Mock.OrdersAttempted); // and the service was not touched either
        Assert.Equal("disabled", (await h.Get()).Body.GetProperty("state").GetString());
    }

    // ---- renew ------------------------------------------------------------------------------------

    [Fact]
    public async Task Renew_While_The_Service_Is_Off_Conflicts()
    {
        await using var h = Harness.Open();
        var (status, body) = await h.Renew();
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("enable it first", Harness.ErrorOf(body));
        Assert.Equal(0, h.Mock.OrdersAttempted);
    }

    [Fact]
    public async Task Renew_Retries_An_Issuance_The_CA_Rejected_Right_Away()
    {
        await using var h = Harness.Open();
        h.Mock.RejectNewOrder = "mock CA: rate limited";
        _ = await h.Put($$"""{"enabled":true,"domain":"{{Domain}}","email":"{{Email}}"}""");
        var error = await TlsCoreTestKit.WaitForStateAsync<TlsState.Error>(h.Tls, s => s is TlsState.Error);
        Assert.Contains("rate limited", error.Message);
        Assert.Equal(1, h.Mock.OrdersAttempted); // the minutes-long ladder keeps the next attempt away on its own

        var (_, failing) = await h.Get();
        Assert.Equal("error", failing.GetProperty("state").GetString());
        Assert.Contains("rate limited", failing.GetProperty("error").GetString());
        Assert.False(string.IsNullOrEmpty(failing.GetProperty("remediation").GetString())); // spec AC: an error names a repair

        h.Mock.RejectNewOrder = null; // the operator fixed the cause and presses "renew now"
        var (status, retrying) = await h.Renew();
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("issuing", retrying.GetProperty("state").GetString());
        var issued = await TlsCoreTestKit.WaitForStateAsync<TlsState.Issued>(h.Tls, s => s is TlsState.Issued);
        Assert.Equal(Domain, issued.Domain);
        Assert.Equal(2, h.Mock.OrdersAttempted); // one order for the save, one for the renew — no backoff wait
    }

    [Fact]
    public async Task Renew_Leaves_A_Certificate_That_Is_Still_Fresh_Alone()
    {
        // "Renew" on a working certificate must not burn a Let's Encrypt order (the production limit is per domain per week):
        // restarting the loop re-reads the stored certificate and goes back to Issued.
        await using var h = Harness.Open();
        _ = await h.Put($$"""{"enabled":true,"domain":"{{Domain}}","email":"{{Email}}"}""");
        var first = await TlsCoreTestKit.WaitForStateAsync<TlsState.Issued>(h.Tls, s => s is TlsState.Issued);

        var (status, _) = await h.Renew();
        Assert.Equal(HttpStatusCode.OK, status);
        var again = await TlsCoreTestKit.WaitForStateAsync<TlsState.Issued>(h.Tls, s => s is TlsState.Issued);
        Assert.Equal(first.NotAfter, again.NotAfter);
        Assert.Equal(1, h.Mock.OrdersAttempted);
        Assert.NotNull(h.Tls.PublicHttpsPort); // and https came back up on the same run
    }

    // ---- the SSE bridge + the reboot ---------------------------------------------------------------

    [Fact]
    public async Task The_Sse_Stream_Carries_The_Tls_Transitions()
    {
        // The card paints issuing → issued without polling, so every TlsService.StateChanged has to reach the stream the way
        // the downloads bridge does: subscribed when a stream opens, unsubscribed when the client goes away.
        await using var h = Harness.Open();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var stream = await h.Sse(cts.Token);
        using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(cts.Token));

        _ = await h.Put($$"""{"enabled":true,"domain":"{{Domain}}","email":"{{Email}}"}""");
        var seen = new List<string>();
        var payloads = new List<JsonElement>();
        var raw = new StringBuilder();
        var waitingForData = false;
        try
        {
            while (seen.Count < 2)
            {
                var line = await reader.ReadLineAsync(cts.Token) ?? "";
                raw.AppendLine(line);
                if (line == "event: tls")
                {
                    waitingForData = true;
                    continue;
                }

                if (waitingForData && line.StartsWith("data: ", StringComparison.Ordinal))
                {
                    waitingForData = false;
                    var payload = JsonDocument.Parse(line["data: ".Length..]).RootElement.Clone();
                    seen.Add(payload.GetProperty("state").GetString()!);
                    payloads.Add(payload);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // falls through: the assertions below report what the stream did carry
        }

        Assert.True(seen.Contains("issuing"), "the stream should have carried a tls issuing event:\n" + raw);
        Assert.Equal("issued", seen[^1]); // …and the transition to a served certificate, not only the first one
        var issued = payloads[^1];
        Assert.Equal(Domain, issued.GetProperty("domain").GetString());
        Assert.False(string.IsNullOrEmpty(issued.GetProperty("issuer").GetString()));
        Assert.True(issued.GetProperty("notAfter").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddDays(30));
    }

    [Fact]
    public async Task A_Reboot_With_Only_Persisted_Settings_Serves_Again_Without_A_New_Order()
    {
        // Spec AC: once the card enabled TLS, a plain restart auto-enables it from settings.json — and with a fresh
        // certificate on disk that boot must not contact the CA again (a restart is not a reason to burn a weekly order).
        string dir;
        DateTimeOffset firstNotAfter;
        await using (var first = Harness.Open(keepDir: true))
        {
            dir = first.Dir;
            _ = await first.Put($$"""{"enabled":true,"domain":"{{Domain}}","email":"{{Email}}"}""");
            firstNotAfter = (await TlsCoreTestKit.WaitForStateAsync<TlsState.Issued>(first.Tls, s => s is TlsState.Issued)).NotAfter;
            Assert.Equal(1, first.Mock.OrdersAttempted);
        }

        // The next process boot: no flags, no env — exactly what TlsArg reads out of that same settings.json.
        var settings = SettingsStore.Open(Path.Combine(dir, "settings.json"));
        var (cfg, error) = TlsArg.Resolve([], null, null, false, webEnabled: true,
            settings.Get<bool?>(SettingsStore.TlsEnabledKey, null),
            settings.Get<string?>(SettingsStore.TlsDomainKey, null),
            settings.Get<string?>(SettingsStore.TlsEmailKey, null));
        Assert.Null(error);
        Assert.True(cfg.Requested);
        Assert.Equal(Domain, cfg.Domain);
        Assert.False(cfg.Pinned); // and the card stays editable: nothing pinned this boot

        // …which Program.cs starts after the web host comes up. A fresh harness means a fresh mock: fresh counters.
        await using (var second = Harness.Open(dir: dir, keepDir: true))
        {
            second.Tls.Start(cfg.Domain!);
            var issued = await TlsCoreTestKit.WaitForStateAsync<TlsState.Issued>(second.Tls, s => s is TlsState.Issued);
            Assert.Equal(firstNotAfter, issued.NotAfter); // the stored certificate, not a re-issued one
            Assert.Equal(0, second.Mock.OrdersAttempted); // the CA was never called
            Assert.NotNull(second.Tls.PublicHttpsPort); // and https came up on its own
            var (status, body) = await second.Get();
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.True(body.GetProperty("enabled").GetBoolean());
            Assert.Equal("issued", body.GetProperty("state").GetString());
        }

        Directory.Delete(dir, recursive: true);
    }

    // ---- the privileged-port case ----------------------------------------------------------------------

    [Fact]
    public async Task A_Refused_Bind_Errors_With_The_Install_Repair_While_The_Admin_Api_Keeps_Serving()
    {
        // The shipped unit runs as the unprivileged `idnet` user: without CAP_NET_BIND_SERVICE the :443 bind throws
        // UnauthorizedAccessException. Holding the ports is the same failure shape we can produce unprivileged, and it is
        // what the card must translate into the re-install sentence (the exception→message half is in TlsApiConfigTests).
        using var https = new System.Net.Sockets.TcpListener(IPAddress.Any, 0);
        using var http = new System.Net.Sockets.TcpListener(IPAddress.Any, 0);
        https.Start();
        http.Start();
        await using var h = Harness.Open(
            httpsPort: ((IPEndPoint)https.LocalEndpoint).Port, httpPort: ((IPEndPoint)http.LocalEndpoint).Port);

        var (status, _) = await h.Put($$"""{"enabled":true,"domain":"{{Domain}}","email":"{{Email}}"}""");
        Assert.Equal(HttpStatusCode.OK, status); // the save itself succeeded — it is the bind it triggers that failed

        var errored = await TlsCoreTestKit.WaitForStateAsync<TlsState.Error>(h.Tls, s => s is TlsState.Error);
        Assert.Contains("cannot bind the public TLS host", errored.Message);
        var (_, card) = await h.Get();
        Assert.Equal("error", card.GetProperty("state").GetString());
        Assert.Contains("install-service", card.GetProperty("remediation").GetString());
        Assert.Contains("CAP_NET_BIND_SERVICE", card.GetProperty("remediation").GetString());
        Assert.True(card.GetProperty("enabled").GetBoolean()); // ON with an error: the card shows the repair, not a dead switch
        Assert.Equal(Domain, card.GetProperty("domain").GetString());
        Assert.Null(h.Tls.PublicHttpsPort); // nothing listens on the public https port
        Assert.Equal(HttpStatusCode.OK, (await h.Get()).Status); // and the admin ui on loopback still answers
    }

    // ---- the harness -----------------------------------------------------------------------------------

    private sealed class Harness : IAsyncDisposable
    {
        public string Dir { get; private init; } = "";
        public bool KeepDir { get; private init; }
        public SettingsStore Settings { get; private init; } = null!;
        public TestCa Ca { get; private init; } = null!;
        public MockAcme Mock { get; private init; } = null!;
        public TlsService Tls { get; private init; } = null!;
        public WebServer Web { get; private init; } = null!;
        public HttpClient Http { get; private init; } = null!;

        /// <param name="dir">An existing data dir to open AGAIN (the reboot case); a fresh temp dir by default.</param>
        /// <param name="keepDir">Leave the dir on disk when this harness goes away — the boot test reopens it afterwards.</param>
        /// <param name="noBootContact">Build the service with NO construction-time contact — the proof a mailbox saved
        /// from the card reaches the ACME account registration without a restart (spec #233).</param>
        public static Harness Open(
            TlsPinConfig? pin = null, bool downloads = false, string? downloadsPin = null, int? httpsPort = null, int? httpPort = null,
            string? dir = null, bool keepDir = false, bool noBootContact = false)
        {
            dir ??= TlsCoreTestKit.TempDir();
            var settings = SettingsStore.Open(Path.Combine(dir, "settings.json"));
            var ca = new TestCa();
            var mock = new MockAcme(ca);
            var tls = new TlsService(new TlsServiceOptions
            {
                DataDir = dir,
                AcmeDirectoryUrl = new Uri(MockAcme.DirectoryUrl),
                Email = noBootContact ? null : Email,
                HttpsPort = httpsPort ?? 0, // ephemeral public ports: the api does not care which ones it got
                HttpPort = httpPort ?? 0,
                HttpMessageHandlerFactory = _ => mock.Handler(),
                InitialRetryBackoff = TimeSpan.FromMinutes(5), // a quiet ladder: inside a test only the api drives a retry
            });
            mock.ChallengeFetchPort = () => tls.PublicHttpPort; // the mock validates the HTTP-01 token against the running :80

            var web = new WebServer(new WebOptions(
                0, Token, new InMemoryNetworkRegistry(), new ClientStore(null, new byte[32]),
                Settings: settings, DownloadsEnabled: downloads,
                DownloadsSource: new PublicDownloadsSource(downloadsPin, settings, () => null), Tls: tls, TlsPinned: pin));
            web.Start();
            tls.ConfigureRoutes = web.MapAdminRoutes; // production parity (Program.cs): the public https host serves the admin route table
            var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
            return new Harness
            {
                Dir = dir,
                KeepDir = keepDir,
                Settings = settings,
                Ca = ca,
                Mock = mock,
                Tls = tls,
                Web = web,
                Http = http,
            };
        }

        public async Task<(HttpStatusCode Status, JsonElement Body)> Get()
        {
            using var res = await Http.GetAsync("/api/tls");
            return (res.StatusCode, JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.Clone());
        }

        public Task<(HttpStatusCode Status, JsonElement Body)> Put(string json) =>
            SendAsync(HttpMethod.Put, "/api/tls", new StringContent(json, Encoding.UTF8, "application/json"));

        public Task<(HttpStatusCode Status, JsonElement Body)> Renew() =>
            SendAsync(HttpMethod.Post, "/api/tls/renew", new StringContent("", Encoding.UTF8, "application/json"));

        /// <summary>Opens the SSE stream the way EventSource does (headers before the body), still bearer-authenticated.</summary>
        public async Task<HttpResponseMessage> Sse(CancellationToken token)
        {
            var res = await Http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/events"),
                HttpCompletionOption.ResponseHeadersRead, token);
            res.EnsureSuccessStatusCode();
            return res;
        }

        /// <summary>The <c>error</c> sentence of an <c>ApiResults</c> failure body.</summary>
        public static string ErrorOf(JsonElement body) => body.GetProperty("error").GetString()!;

        private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpMethod method, string path, HttpContent content)
        {
            using var res = await Http.SendAsync(new HttpRequestMessage(method, path) { Content = content });
            var text = await res.Content.ReadAsStringAsync();
            return (res.StatusCode, string.IsNullOrEmpty(text) ? default : JsonDocument.Parse(text).RootElement.Clone());
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await Web.DisposeAsync();
            Tls.Dispose();
            if (KeepDir)
            {
                return; // the next harness reopens this dir
            }

            try { Directory.Delete(Dir, recursive: true); } catch (IOException) { } // a leaked temp dir must not fail a test
        }
    }
}
