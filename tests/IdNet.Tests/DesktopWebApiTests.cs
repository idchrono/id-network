using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IdNet.Core;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Client.Web;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>The desktop client's embedded web control plane over real HTTP (the same pattern the server's admin UI
/// is tested with): auth, camelCase, the profile CRUD + one-time config import, and the /api/state shape.
/// No TUN is created in these tests — connect validation is exercised up to (and including) the PSK check.</summary>
public class DesktopWebApiTests : IAsyncLifetime
{
    private const string Token = "test-client-token";

    private readonly string _profilesPath;
    private readonly string _accessRulesPath;
    private readonly string _portForwardsPath;
    private readonly string _routingPath;
    private readonly DesktopApp _app;
    private ClientWebServer _web = null!;
    private HttpClient _http = null!;

    private static readonly string PskHex = Convert.ToHexString(new byte[32]).ToLowerInvariant();
    private static readonly string NodeKeyHex = Convert.ToHexString(new byte[32]).ToLowerInvariant();

    public DesktopWebApiTests()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "idnet-test-" + Guid.NewGuid().ToString("N"));
        _profilesPath = tmp + "-profiles.json";
        _accessRulesPath = tmp + "-rules.json"; // temp rule file — keep the test off ~/.config/idnet
        _portForwardsPath = tmp + "-forwards.json"; // same for port forwards: API writes must never touch the real user's file
        _routingPath = tmp + "-routing.json";   // same for routing: /api/routing writes must never touch the real user's file
        _app = new DesktopApp(_profilesPath, accessRulesPath: _accessRulesPath, routingPath: _routingPath, portForwardsPath: _portForwardsPath);
    }

    public Task InitializeAsync()
    {
        _web = new ClientWebServer(new WebOptions("127.0.0.1", 0, Token, _app));
        _web.Start();
        _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _web.DisposeAsync();
        _app.Dispose(); // stops the settings-file watchers (access rules, port forwards, routing)
        try { File.Delete(_profilesPath); } catch { /* temp cleanup */ }
        try { File.Delete(_accessRulesPath); } catch { /* temp cleanup */ }
        try { File.Delete(_portForwardsPath); } catch { /* temp cleanup */ }
        try { File.Delete(_routingPath); } catch { /* temp cleanup */ }
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod m, string path, object? body = null, string? rawBody = null)
    {
        var req = new HttpRequestMessage(m, path)
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
        };
        if (body is not null)
        {
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }
        else if (rawBody is not null)
        {
            req.Content = new StringContent(rawBody, Encoding.UTF8, "application/json");
        }

        return _http.SendAsync(req);
    }

    private Task<HttpResponseMessage> UnauthAsync(HttpMethod m, string path)
    {
        var req = new HttpRequestMessage(m, path);
        return _http.SendAsync(req);
    }

    // ---- auth ---------------------------------------------------------------------------

    [Fact]
    public async Task Missing_Token_Gets_401_Json()
    {
        var res = await UnauthAsync(HttpMethod.Get, "/api/state");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task Captured_Domains_Endpoint_Is_Live_Without_A_Session()
    {
        // No session → an empty list (item shape incl. domainGroup/groupSuggestedPattern is pinned by CapturedDomainsProjectionTests).
        var res = await SendAsync(HttpMethod.Get, "/api/domains");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal(0, doc.RootElement.GetProperty("domains").GetArrayLength());
        Assert.Equal(HttpStatusCode.Unauthorized, (await UnauthAsync(HttpMethod.Get, "/api/domains")).StatusCode);
    }

    [Fact]
    public async Task Wrong_Token_Gets_401()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/profiles")
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "nope") },
        };
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task Query_Token_Works_For_Sse_Which_Cannot_Set_Headers()
    {
        var res = await _http.GetAsync("/api/state?token=" + Token);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    // ---- state ---------------------------------------------------------------------------

    [Fact]
    public async Task State_Idle_Has_The_Documented_Shape()
    {
        var res = await SendAsync(HttpMethod.Get, "/api/state");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.Equal("idle", root.GetProperty("state").GetString());
        Assert.False(string.IsNullOrEmpty(root.GetProperty("appVersion").GetString()));
        Assert.Equal(0, root.GetProperty("peers").GetArrayLength());
        Assert.False(root.GetProperty("meshOnly").GetBoolean()); // plan mesh-only-mode: idle → no live session, so the default (full tunnel) is reported
        Assert.False(root.TryGetProperty("routeMode", out _)); // plan route-mode-selector: the LIVE session's effective mode — no session, no key (the stored mode is GET /api/routing's)
        Assert.False(root.TryGetProperty("overlayIp", out _)); // null properties are omitted
        Assert.False(root.TryGetProperty("profile", out _));
        Assert.False(root.GetProperty("platform").TryGetProperty("appsReason", out _)); // no specific apps-unsupported reason on this host
    }

    [Fact]
    public async Task State_Frames_Carry_A_Monotonic_StateSeq()
    {
        // Plan android-notification-tap-shows-disconnected task 03: every producer of the /api/state shape (GET handler AND the
        // SSE/bridge "state" frames via EventStreams.StateJson) stamps an Interlocked capture-order counter; the SPA reducer drops
        // a lower-seq frame so a slow GET can never clobber a fresher live push. Pin the ordering here at the source.
        static long SeqOf(string body) => JsonDocument.Parse(body).RootElement.GetProperty("stateSeq").GetInt64();
        var first = SeqOf(await (await SendAsync(HttpMethod.Get, "/api/state")).Content.ReadAsStringAsync());
        var second = SeqOf(await (await SendAsync(HttpMethod.Get, "/api/state")).Content.ReadAsStringAsync());
        Assert.True(second > first, $"second /api/state must carry a higher stateSeq ({first} → {second})");
    }

    [Fact]
    public async Task Logs_Endpoint_Returns_The_Ring()
    {
        AppLog.Info("desktop test line " + Guid.NewGuid().ToString("N")[..8]);
        var res = await SendAsync(HttpMethod.Get, "/api/logs");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains("desktop test line", await res.Content.ReadAsStringAsync());
    }

    // ---- stats -------------------------------------------------------------------------------

    [Fact]
    public async Task Stats_Idle_Has_The_Documented_Shape()
    {
        var res = await SendAsync(HttpMethod.Get, "/api/stats");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using (var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.Equal(0, root.GetProperty("txBps").GetInt64());
            Assert.Equal(0, root.GetProperty("rxBps").GetInt64());
            Assert.False(root.TryGetProperty("session", out _)); // null session is omitted
            var cum = root.GetProperty("cumulative");
            Assert.Equal(0, cum.GetProperty("txBytes").GetInt64());
            Assert.Equal(0, cum.GetProperty("controlDrops").GetInt64());
            Assert.Equal(0, cum.GetProperty("sessions").GetInt64());
            Assert.Equal(0, cum.GetProperty("drops").GetProperty("noPeer").GetInt64());
            Assert.Equal(0, root.GetProperty("drops").GetArrayLength());
            Assert.Equal(0, root.GetProperty("sessions").GetArrayLength());
            Assert.False(root.TryGetProperty("ping", out _)); // idle → no round trip to show (plan client-web-ui-server-ping)
        }

        // a live source value surfaces as `ping` in the JSON (plan client-web-ui-server-ping) — the whole-snapshot
        // ride the dns/gwDns indicators use, so GET /api/stats and the SSE stats event need no endpoint change
        _app.Stats.SetPingSource(() => new Engine.ControlRttStatus(42, 45, 3, new DateTime(2026, 10, 16, 12, 0, 0, DateTimeKind.Utc)));
        res = await SendAsync(HttpMethod.Get, "/api/stats");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using (var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
        {
            var ping = doc.RootElement.GetProperty("ping");
            Assert.Equal(42, ping.GetProperty("lastMs").GetDouble());
            Assert.Equal(45, ping.GetProperty("avgMs").GetDouble());
            Assert.Equal(3, ping.GetProperty("jitterMs").GetDouble());
            Assert.Equal("2026-10-16T12:00:00Z", ping.GetProperty("atUtc").GetString());
        }
    }

    [Fact]
    public async Task Stats_Without_A_Token_Gets_401()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await UnauthAsync(HttpMethod.Get, "/api/stats")).StatusCode);
    }

    [Fact]
    public async Task Stats_Events_Arrive_Over_Sse_With_A_Stats_Frame()
    {
        // the SSE stream must open with an initial stats snapshot (the UI renders it before any 1 Hz push)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var stream = await _http.GetStreamAsync("/api/events?token=" + Token, cts.Token);
        using var reader = new StreamReader(stream);
        var text = "";
        while (!cts.IsCancellationRequested && text.Contains("event: stats") == false)
        {
            var line = await reader.ReadLineAsync(cts.Token);
            if (line is null)
            {
                break;
            }

            text += line + "\n";
        }
        Assert.Contains("event: stats", text);
    }

    [Fact]
    public async Task Update_State_Changes_Push_An_Update_Frame_Carrying_The_Api_Update_Snapshot()
    {
        // plan update-push-on-publish task 03: the Updates card must learn about an offer without waiting for its poll — every
        // observable transition of _app.Updates rides the SSE stream as a named "update" frame with exactly the GET /api/update JSON body.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stream = await _http.GetStreamAsync("/api/events?token=" + Token, cts.Token); // opening flushes headers — by then the handler has subscribed to Updates.StateChanged
        using var reader = new StreamReader(stream);

        const string newer = "2099.12.31.235959"; // strictly newer than any real stamp (cf. UpdateServiceTests)
        _app.Updates.RidProvider = () => "linux-x64"; // internal test seam: pin this machine's RID so the offer deterministically lands…
        var ann = new IdNet.Core.Protocol.UpdateAnnouncement { Version = newer, BaseUrl = "http://203.0.113.7:8789/downloads/", Artifacts = new Dictionary<string, string> { ["linux-x64"] = "aabbccdd" } };

        _app.Updates.OnAnnouncement(ann); // offer lands → the stream must carry it…
        var frame = await NextSseDataAsync(reader, "update", cts.Token);
        using (var doc = JsonDocument.Parse(frame))
        {
            Assert.Equal("update-available", doc.RootElement.GetProperty("state").GetString());
            Assert.Equal(newer, doc.RootElement.GetProperty("version").GetString()); // the offer itself is in the frame…
        }

        var snap = await SendAsync(HttpMethod.Get, "/api/update"); // …and it IS what GET /api/update answers right now (same snapshot source + serializer)
        Assert.Equal(HttpStatusCode.OK, snap.StatusCode);
        var a = JsonNode.Parse(frame);
        var b = JsonNode.Parse(await snap.Content.ReadAsStringAsync());
        Assert.True(JsonNode.DeepEquals(a, b), $"frame {frame} differs from GET /api/update");

        _app.Updates.OnAnnouncement(null); // downloads switched off — the reset must ride too…
        frame = await NextSseDataAsync(reader, "update", cts.Token);
        using (var doc = JsonDocument.Parse(frame))
        {
            Assert.Equal("up-to-date", doc.RootElement.GetProperty("state").GetString());
        }

        _app.Updates.RidProvider = null; // restore the production RID detection on this app instance — no cross-test bleed via shared state
    }

    /// <summary>Reads SSE blocks (blank-line separated) until one carries `name` and returns its data; ": ping" comments form
    /// empty-name blocks and are skipped. A stream that closes first fails loudly instead of hanging.</summary>
    private static async Task<string> NextSseDataAsync(StreamReader reader, string name, CancellationToken ct)
    {
        while (true)
        {
            var ev = "";
            var data = new StringBuilder(); // single-line JSON frames only — the contract here
            while (true)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line is null)
                {
                    throw new InvalidDataException($"SSE stream closed before an '{name}' frame");
                }

                if (line.Length == 0)
                {
                    break; // blank line ends a block
                }

                if (line.StartsWith("event:"))
                {
                    ev = line["event:".Length..].Trim();
                }
                else if (line.StartsWith("data:"))
                {
                    data.Append(line["data:".Length..].Trim());
                }
            }

            if (ev == name)
            {
                return data.ToString();
            }
        }
    }

    // ---- legacy DNS fields (plan server-controlled-dns) -------------------------------------

    [Fact]
    public async Task Profile_Legacy_Dns_And_Doh_Fields_Are_Ignored()
    {
        // Old UIs / old profiles.json entries still carry dns + doh.* — the deserializer must ignore them
        // (the server is the DNS authority now) and the saved profile must not echo them back. A pre-move UI of the
        // 24f9267 era still sends dnsMode/dohProvider too — the choice moved to /api/routing, so they are ignored alike.
        var created = await SendAsync(HttpMethod.Post, "/api/profiles",
            new { name = "office", host = "192.0.2.10", pskHex = PskHex, dns = new[] { "9.9.9.9" }, dohEnabled = true, dohUrl = "https://dns.adguard-dns.com/dns-query", dohRoute = "tunnel", dnsMode = "gateway", dohProvider = "google" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var p = doc.RootElement.GetProperty("profile");
        Assert.Equal("office", p.GetProperty("name").GetString());
        Assert.False(p.TryGetProperty("dns", out _));
        Assert.False(p.TryGetProperty("dohEnabled", out _));
        Assert.False(p.TryGetProperty("dohUrl", out _));
        Assert.False(p.TryGetProperty("dohRoute", out _));
        Assert.False(p.TryGetProperty("dnsMode", out _));     // DNS egress is a machine-wide routing setting now…
        Assert.False(p.TryGetProperty("dohProvider", out _)); // …so a profile never echoes a per-profile choice
    }

    // ---- profiles CRUD --------------------------------------------------------------------

    [Fact]
    public async Task Fresh_Store_Has_One_Empty_Default_Profile()
    {
        var res = await SendAsync(HttpMethod.Get, "/api/profiles");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal(1, doc.RootElement.GetProperty("profiles").GetArrayLength());
        Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("activeId").GetString()));
        Assert.False(doc.RootElement.TryGetProperty("mode", out _)); // the selectable mode no longer exists — every connection is full tunnel
    }

    // ---- selection (the last-chosen target, persisted for the next window open) -----------------

    [Fact]
    public async Task Selection_Persists_The_Target()
    {
        var created = await SendAsync(HttpMethod.Post, "/api/profiles", new { name = "office", host = "192.0.2.10", pskHex = PskHex });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        string id;
        using (var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync()))
        {
            id = doc.RootElement.GetProperty("profile").GetProperty("id").GetString()!;
        }

        var res = await SendAsync(HttpMethod.Post, "/api/selection", new { profileId = id });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var list = await SendAsync(HttpMethod.Get, "/api/profiles");
        using var ldoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        Assert.Equal(id, ldoc.RootElement.GetProperty("activeId").GetString());
    }

    [Fact]
    public async Task Selection_Without_A_Target_Keeps_The_Current_One()
    {
        var created = await SendAsync(HttpMethod.Post, "/api/profiles", new { name = "office", host = "192.0.2.10", pskHex = PskHex });
        string id;
        using (var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync()))
        {
            id = doc.RootElement.GetProperty("profile").GetProperty("id").GetString()!;
        }

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, "/api/selection", new { profileId = id })).StatusCode);

        var res = await SendAsync(HttpMethod.Post, "/api/selection", new { mode = "full" }); // a legacy field — ignored
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var list = await SendAsync(HttpMethod.Get, "/api/profiles");
        using var ldoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        Assert.Equal(id, ldoc.RootElement.GetProperty("activeId").GetString());
    }

    [Fact]
    public async Task Selection_With_Unknown_Target_Is_400()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, "/api/selection", new { profileId = "does-not-exist" })).StatusCode);
    }

    [Fact]
    public async Task Create_Update_Delete_Profile_Roundtrip()
    {
        var created = await SendAsync(HttpMethod.Post, "/api/profiles",
            new { name = "office", host = "192.0.2.10", tcpPort = 7443, udpPort = 7444, pskHex = PskHex, fullTunnel = false, stealth = true, dns = new[] { "9.9.9.9" } });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        string id;
        using (var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync()))
        {
            var p = doc.RootElement.GetProperty("profile");
            Assert.Equal("office", p.GetProperty("name").GetString());
            // The body above carried a legacy "stealth" field: accepted-and-ignored (plan control-channel-stealth-always-on),
            // and the profile shape no longer reports one — sealing is unconditional and not a profile property.
            Assert.False(p.TryGetProperty("stealth", out _));
            Assert.False(p.TryGetProperty("fullTunnel", out _)); // the connect-mode choice is machine-wide (/api/routing fullTunnel) — never a profile field
            id = p.GetProperty("id").GetString()!;
        }

        // a second profile with the same display name gets a unique suffix
        var dup = await SendAsync(HttpMethod.Post, "/api/profiles", new { name = "office", host = "192.0.2.11", pskHex = PskHex });
        Assert.Equal(HttpStatusCode.Created, dup.StatusCode);
        using (var doc = JsonDocument.Parse(await dup.Content.ReadAsStringAsync()))
        {
            Assert.Equal("office-2", doc.RootElement.GetProperty("profile").GetProperty("name").GetString());
        }

        var list = await SendAsync(HttpMethod.Get, "/api/profiles");
        using (var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync()))
        {
            Assert.Equal(3, doc.RootElement.GetProperty("profiles").GetArrayLength()); // default + office + office-2
        }

        var updated = await SendAsync(HttpMethod.Put, "/api/profiles/" + id, new { name = "office", host = "192.0.2.99", pskHex = PskHex });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        using (var doc = JsonDocument.Parse(await updated.Content.ReadAsStringAsync()))
        {
            Assert.Equal("192.0.2.99", doc.RootElement.GetProperty("profile").GetProperty("host").GetString());
        }

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, "/api/profiles/" + id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Delete, "/api/profiles/" + id)).StatusCode);
    }

    // ---- one-time config import (the web UI's Add-device JSON is the credential) ---------

    private static string ConfigJson(string name, string clientId) =>
        JsonSerializer.Serialize(new
        {
            server = "192.0.2.50",
            tcpPort = 7443,
            udpPort = 7443,
            pskHex = PskHex,
            stealth = true,
            name,
            dns = new[] { "9.9.9.9" },
            network = "work",
            clientId,
            nodeKeyHex = NodeKeyHex,
        });

    [Fact]
    public async Task Import_Creates_A_Profile_With_Identity_And_Makes_It_Active()
    {
        var res = await SendAsync(HttpMethod.Post, "/api/import", rawBody: ConfigJson("office-pc", "client-1"));
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        string id;
        using (var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
        {
            var p = doc.RootElement.GetProperty("profile");
            Assert.Equal("office-pc", p.GetProperty("name").GetString());
            Assert.Equal("192.0.2.50", p.GetProperty("host").GetString());
            Assert.Equal(NodeKeyHex, p.GetProperty("nodeKeyHex").GetString());
            Assert.Equal("work", p.GetProperty("network").GetString());
            id = p.GetProperty("id").GetString()!;
        }

        var list = await SendAsync(HttpMethod.Get, "/api/profiles");
        using var ldoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        Assert.Equal(id, ldoc.RootElement.GetProperty("activeId").GetString());
    }

    [Fact]
    public async Task Reimport_The_Same_Device_Updates_Instead_Of_Duplicating()
    {
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post, "/api/import", rawBody: ConfigJson("office-pc", "client-1"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post, "/api/import", rawBody: ConfigJson("office-pc-rename", "client-1"))).StatusCode);

        var list = await SendAsync(HttpMethod.Get, "/api/profiles");
        using var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var profiles = doc.RootElement.GetProperty("profiles").EnumerateArray().ToList();
        Assert.Equal(2, profiles.Count); // default + the one re-imported device
        Assert.Equal("office-pc-rename", profiles.Single(x => x.GetProperty("clientId").GetString() == "client-1").GetProperty("name").GetString());
    }

    [Fact]
    public async Task Import_Rejects_Garbage_With_400()
    {
        var res = await SendAsync(HttpMethod.Post, "/api/import", rawBody: "{ not json");
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    // ---- one-time join link import (plan join-links) ------------------------------------------

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>Loopback HttpListener with a path-driven handler — stands in for the server's /join/… endpoints.</summary>
    private sealed class LoopbackServer : IDisposable
    {
        private readonly System.Net.HttpListener _listener = new();
        private readonly Func<string, (int Status, string Body)> _handler;

        public string Prefix { get; }

        public LoopbackServer(Func<string, (int Status, string Body)> handler)
        {
            _handler = handler;
            Prefix = $"http://127.0.0.1:{FreePort()}/";
            _listener.Prefixes.Add(Prefix);
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    System.Net.HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch { break; } // Stop() mid-wait
                    var (status, body) = _handler(ctx.Request.Url!.AbsolutePath);
                    var bytes = Encoding.UTF8.GetBytes(body);
                    ctx.Response.StatusCode = status;
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.Close();
                }
            });
        }

        public void Dispose()
        {
            try { _listener.Stop(); } catch { /* already stopped */ }
            try { _listener.Close(); } catch { /* already closed */ }
        }
    }

    [Fact]
    public async Task Import_Link_Fetches_The_Config_And_Creates_A_Profile()
    {
        // the stub serves the config at the /config endpoint (what the server's redemption endpoint would do)
        using var s = new LoopbackServer(p => p == $"/join/{JoinToken}/config" ? (200, ConfigJson("link-pc", "client-9")) : (404, "{}"));
        var res = await SendAsync(HttpMethod.Post, "/api/import-link", new { url = s.Prefix + "join/" + JoinToken }); // bare page link: /config is appended client-side
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        string id;
        using (var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
        {
            var p = doc.RootElement.GetProperty("profile");
            Assert.Equal("link-pc", p.GetProperty("name").GetString());
            Assert.Equal("192.0.2.50", p.GetProperty("host").GetString());
            Assert.Equal(NodeKeyHex, p.GetProperty("nodeKeyHex").GetString()); // the key arrived through the link
            Assert.Equal("client-9", p.GetProperty("clientId").GetString());
            id = p.GetProperty("id").GetString()!;
        }

        var list = await SendAsync(HttpMethod.Get, "/api/profiles");
        using var ldoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        Assert.Equal(id, ldoc.RootElement.GetProperty("activeId").GetString()); // the imported profile is the active one
    }

    private const string JoinToken = "AbCdef1234567890123456";

    [Fact]
    public async Task Import_Link_404_Maps_To_The_Expired_Or_Used_Error()
    {
        using var s = new LoopbackServer(_ => (404, """{"error":"the join link has expired"}"""));
        var res = await SendAsync(HttpMethod.Post, "/api/import-link", new { url = s.Prefix + "join/" + JoinToken });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        Assert.Contains("expired", body);
        Assert.Contains("generate a new one", body);
    }

    [Fact]
    public async Task Import_Link_Requires_A_Url()
    {
        var res = await SendAsync(HttpMethod.Post, "/api/import-link", new { url = "" });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    // ---- connect validation (no TUN needed for these paths) --------------------------------

    [Fact]
    public async Task Connect_With_Bad_Psk_Is_409_Before_Touching_The_Kernel()
    {
        var created = await SendAsync(HttpMethod.Post, "/api/profiles", new { name = "nopsk", host = "192.0.2.10", pskHex = "" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = doc.RootElement.GetProperty("profile").GetProperty("id").GetString();

        var res = await SendAsync(HttpMethod.Post, "/api/connect", new { profileId = id });
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Contains("PSK", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Connect_With_Unknown_Profile_Is_409()
    {
        var res = await SendAsync(HttpMethod.Post, "/api/connect", new { profileId = "does-not-exist" });
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
    }

    [Fact]
    public async Task Connect_With_Proxy_Mode_Is_Accepted_And_Validates_Before_The_Kernel()
    {
        var created = await SendAsync(HttpMethod.Post, "/api/profiles", new { name = "proxynopsk", host = "192.0.2.10", pskHex = "" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = doc.RootElement.GetProperty("profile").GetProperty("id").GetString();

        var res = await SendAsync(HttpMethod.Post, "/api/connect", new { profileId = id });
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode); // rejected on the PSK check, never touching a TUN
        Assert.Contains("PSK", await res.Content.ReadAsStringAsync());
    }

    // ---- mesh peers + access rules (plan mesh-inter-device-access) ----------------------------

    [Fact]
    public async Task Peers_Endpoint_Is_Empty_While_Idle()
    {
        var res = await SendAsync(HttpMethod.Get, "/api/peers");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal(0, doc.RootElement.GetProperty("peers").GetArrayLength());

        Assert.Equal(HttpStatusCode.Unauthorized, (await UnauthAsync(HttpMethod.Get, "/api/peers")).StatusCode);
    }

    [Fact]
    public async Task Access_Rules_Crud_Roundtrip()
    {
        const string Node = "aabbccddeeff00112233445566778899";

        // create (all-ports block) — 201 with the stored rule, camelCase + ports omitted for a wildcard
        var created = await SendAsync(HttpMethod.Post, "/api/access-rules", new { nodeId = Node, action = "block" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        string id;
        using (var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync()))
        {
            var r = doc.RootElement.GetProperty("rule");
            id = r.GetProperty("id").GetString()!;
            Assert.Equal(Node, r.GetProperty("nodeId").GetString());
            Assert.Equal("block", r.GetProperty("action").GetString());
            Assert.False(r.TryGetProperty("ports", out _)); // null ports are omitted
        }

        // an identical rule is a 409 no-op error; a different action for the same node is fine
        var dup = await SendAsync(HttpMethod.Post, "/api/access-rules", new { nodeId = Node.ToUpperInvariant(), action = "BLOCK" });
        Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);

        // list shows it
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/access-rules")).Content.ReadAsStringAsync()))
        {
            Assert.Single(doc.RootElement.GetProperty("rules").EnumerateArray().ToList());
        }

        // flip the action in place — 200 with the updated rule; unknown id is a 404
        var flipped = await SendAsync(HttpMethod.Put, $"/api/access-rules/{id}", new { action = "allow" });
        Assert.Equal(HttpStatusCode.OK, flipped.StatusCode);
        using (var doc = JsonDocument.Parse(await flipped.Content.ReadAsStringAsync()))
        {
            Assert.Equal("allow", doc.RootElement.GetProperty("rule").GetProperty("action").GetString());
        }

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Put, "/api/access-rules/nope", new { action = "block" })).StatusCode);

        // delete by rule id — 204 then 404; deleting again by NODE id is also a 404 now
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/access-rules/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Delete, "/api/access-rules/nope")).StatusCode);

        // auth: no token anywhere on this surface
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/access-rules") { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task Access_Rule_Creates_A_Port_Specific_Rule_And_The_Policy_Follows()
    {
        const string Node = "1234567890abcdef";

        var res = await SendAsync(HttpMethod.Post, "/api/access-rules", new { nodeId = Node, action = "block", ports = new[] { new { start = 80, end = 90 } } });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);

        // the shared policy (what every MeshNode consults on its TUN path) reflects the edit immediately:
        // port 85 is blocked for that peer, everything else still allowed.
        var p = _app.AccessRules.Policy;
        Assert.False(p.IsAllowed(Node, 85));
        Assert.True(p.IsAllowed(Node, 22));
        Assert.True(p.IsAllowed("some-other-node", 85));

        // and the rule round-trips with its ports intact
        using var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/access-rules")).Content.ReadAsStringAsync());
        var r = doc.RootElement.GetProperty("rules").EnumerateArray().Single();
        Assert.Equal(80, r.GetProperty("ports")[0].GetProperty("start").GetInt32());
        Assert.Equal(90, r.GetProperty("ports")[0].GetProperty("end").GetInt32());

        // a bad action is a 400 with the documented message
        var bad = await SendAsync(HttpMethod.Post, "/api/access-rules", new { nodeId = Node, action = "maybe" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task Access_Rule_Requires_A_Node_Id()
    {
        var res = await SendAsync(HttpMethod.Post, "/api/access-rules", new { nodeId = "", action = "block" });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Access_Rule_All_Nodes_Wildcard_Roundtrip_And_The_Policy_Follows()
    {
        // the all-nodes sentinel: one rule covering every mesh peer (plan access-rules-all-nodes)
        var res = await SendAsync(HttpMethod.Post, "/api/access-rules", new { nodeId = "*", action = "block" });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        string id;
        using (var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
        {
            var r = doc.RootElement.GetProperty("rule");
            id = r.GetProperty("id").GetString()!;
            Assert.Equal("*", r.GetProperty("nodeId").GetString());
        }

        // list shows it back verbatim
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/access-rules")).Content.ReadAsStringAsync()))
        {
            var listed = doc.RootElement.GetProperty("rules").EnumerateArray().Single();
            Assert.Equal("*", listed.GetProperty("nodeId").GetString());
        }

        // while it exists the shared policy denies arbitrary peers on any port
        var p = _app.AccessRules.Policy;
        Assert.False(p.IsAllowed("aabbccddeeff00112233445566778899", 80));
        Assert.False(p.IsAllowed("deadbeefcafe", 22));

        // an exact-node allow outranks the wildcard: that one node is re-permitted, everyone else stays blocked
        var allow = await SendAsync(HttpMethod.Post, "/api/access-rules", new { nodeId = "1234567890abcdef", action = "allow" });
        Assert.Equal(HttpStatusCode.Created, allow.StatusCode);
        Assert.True(p.IsAllowed("1234567890abcdef", 80));
        Assert.False(p.IsAllowed("aabbccddeeff00112233445566778899", 80));

        // DELETE by rule id removes only the wildcard — arbitrary peers are allowed again (the exact allow is now moot)
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/access-rules/{id}")).StatusCode);
        Assert.True(p.IsAllowed("aabbccddeeff00112233445566778899", 80));
    }

    // ---- /api/port-forwards: relay rule CRUD (plan port-forwarding) ----------------------------

    [Fact]
    public async Task Port_Forwards_Crud_Roundtrip_Over_Http()
    {
        // create — 201 with the stored rule, camelCase keys (the store's full validation applies)
        var res = await SendAsync(HttpMethod.Post, "/api/port-forwards", new { listenPort = 18080, targetIp = "192.168.1.42", targetPort = 8080 });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        string id;
        using (var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
        {
            var r = doc.RootElement.GetProperty("rule");
            id = r.GetProperty("id").GetString()!;
            Assert.Equal(18080, r.GetProperty("listenPort").GetInt32());
            Assert.Equal("192.168.1.42", r.GetProperty("targetIp").GetString());
            Assert.Equal(8080, r.GetProperty("targetPort").GetInt32());
        }

        // a second rule for the 409 stories below
        var second = await SendAsync(HttpMethod.Post, "/api/port-forwards", new { listenPort = 18081, targetIp = "192.168.1.43", targetPort = 81 });
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        string secondId;
        using (var doc = JsonDocument.Parse(await second.Content.ReadAsStringAsync()))
        {
            secondId = doc.RootElement.GetProperty("rule").GetProperty("id").GetString()!;
        }

        // duplicate listen port is a 409 and changes nothing — even with a different target
        var dup = await SendAsync(HttpMethod.Post, "/api/port-forwards", new { listenPort = 18080, targetIp = "10.0.0.9", targetPort = 99 });
        Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);
        using (var doc = JsonDocument.Parse(await dup.Content.ReadAsStringAsync()))
        {
            Assert.Equal("a forward on listen port 18080 already exists", doc.RootElement.GetProperty("error").GetString());
        }

        // list shows both
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/port-forwards")).Content.ReadAsStringAsync()))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("forwards").EnumerateArray().ToList().Count);
        }

        // partial PUT replaces only the given fields — 200 with the merged rule
        var put = await SendAsync(HttpMethod.Put, $"/api/port-forwards/{id}", new { targetPort = 9090 });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        using (var doc = JsonDocument.Parse(await put.Content.ReadAsStringAsync()))
        {
            var r = doc.RootElement.GetProperty("rule");
            Assert.Equal(18080, r.GetProperty("listenPort").GetInt32()); // untouched…
            Assert.Equal(9090, r.GetProperty("targetPort").GetInt32());  // …targetPort replaced
        }

        // moving another rule onto 18080 collides → 409; an unknown id → 404
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Put, $"/api/port-forwards/{secondId}", new { listenPort = 18080 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Put, "/api/port-forwards/nope", new { listenPort = 8081 })).StatusCode);

        // the store's bare validation messages ride 400: a bad port range and a non-IPv4 target
        var badPort = await SendAsync(HttpMethod.Post, "/api/port-forwards", new { listenPort = 70000, targetIp = "192.168.1.42", targetPort = 80 });
        Assert.Equal(HttpStatusCode.BadRequest, badPort.StatusCode);
        Assert.Contains("listen port must be in 1-65535", await badPort.Content.ReadAsStringAsync());
        var badIp = await SendAsync(HttpMethod.Post, "/api/port-forwards", new { listenPort = 18082, targetIp = "::1", targetPort = 80 });
        Assert.Equal(HttpStatusCode.BadRequest, badIp.StatusCode);
        Assert.Contains("target IP must be IPv4", await badIp.Content.ReadAsStringAsync());

        // missing required fields are the API's own 400s (POST and an all-keep PUT)
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, "/api/port-forwards", new { targetIp = "192.168.1.42", targetPort = 80 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Put, $"/api/port-forwards/{id}", new { })).StatusCode);

        // delete — 204 then 404 for an id that never existed
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/port-forwards/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Delete, "/api/port-forwards/nope")).StatusCode);
    }

    [Fact]
    public async Task Port_Forwards_Authenticated_Only()
    {
        // no token anywhere on this surface
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/port-forwards")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(req)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await UnauthAsync(HttpMethod.Get, "/api/port-forwards")).StatusCode);
    }

    // ---- /api/routing: exit-node rules + groups (plan exit-node-rule-groups) -------------------

    [Fact]
    public async Task Routing_Rules_And_Groups_Roundtrip_Over_Http()
    {
        // the full UI-shaped save: default pick + two groups with a member rule each (wire format — `default` is a C# keyword)
        var put = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"default":"gw-def","groups":[{"name":"Youtube Video","gateway":"gw-ru"},{"name":"Mail","gateway":"gw-x"}],"rules":[{"pattern":"(?:^|.)youtube\\.com$","gateway":"gw-ru","group":"Youtube Video"},{"pattern":"mail\\.","gateway":"gw-x","group":"Mail"}]}}""");
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        using var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync());
        var en = doc.RootElement.GetProperty("exitNodes");
        Assert.Equal("gw-def", en.GetProperty("default").GetString()); // camelCase over the wire…
        var groups = en.GetProperty("groups").EnumerateArray().ToList();
        Assert.Equal(2, groups.Count);
        Assert.Equal("Youtube Video", groups[0].GetProperty("name").GetString());
        Assert.Equal("gw-ru", groups[0].GetProperty("gateway").GetString());
        var rules = en.GetProperty("rules").EnumerateArray().ToList();
        Assert.Equal(2, rules.Count);
        Assert.Equal("Youtube Video", rules[0].GetProperty("group").GetString()); // …the membership refs survive…
        Assert.Equal("Mail", rules[1].GetProperty("group").GetString());          // …on every rule — ungrouped rows are no longer writable through this path

        // a rule without a group is REJECTED on save (400, nothing persisted) — legacy-only state now:
        var noGroup = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"rules":[{"pattern":"news[.]","gateway":"gw-n"}]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, noGroup.StatusCode);
        Assert.Contains("the group is required", await noGroup.Content.ReadAsStringAsync());

        // a rules-only PUT — no default, no groups keys — must keep BOTH stored values: absent = keep, per slot (its ref resolves against the kept groups)
        var put2 = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"rules":[{"pattern":"news[.]","gateway":"gw-n","group":"Mail"}]}}""");
        Assert.Equal(HttpStatusCode.OK, put2.StatusCode);
        using var doc2 = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync());
        var en2 = doc2.RootElement.GetProperty("exitNodes");
        Assert.Equal("gw-def", en2.GetProperty("default").GetString()); // the absent default key did not clear the pick…
        Assert.Equal(2, en2.GetProperty("groups").EnumerateArray().Count()); // …nor wipe the groups (absent = no change)

        // explicit values DO change things: null clears the pick, [] clears both lists — the tri-state is deliberate
        var cleared = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"default":null,"groups":[],"rules":[]}}""");
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        using var doc3 = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync());
        var en3 = doc3.RootElement.GetProperty("exitNodes");
        Assert.False(en3.TryGetProperty("default", out _)); // a null pick omits the key…
        Assert.Equal(0, en3.GetProperty("groups").GetArrayLength()); // …and explicit empties clear both lists
    }

    [Fact]
    public async Task Routing_Bad_Groups_Are_400_And_Nothing_Is_Half_Saved()
    {
        // a dangling membership ref is rejected with the store's message…
        var bad = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"groups":[{"name":"Youtube Video","gateway":"gw-ru"}],"rules":[{"pattern":"x\\.","gateway":"gw-x","group":"Nope"}]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("unknown group 'Nope'", await bad.Content.ReadAsStringAsync());

        // duplicate group names are a 400 too — case-insensitively; this body carries NO rules key at all (a groups-only save)
        var dup = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"groups":[{"name":"YT","gateway":"gw-1"},{"name":"yt","gateway":"gw-2"}]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, dup.StatusCode);

        // a group with an empty gateway is a 400 as well (same rule as every other exit-node id) — also groups-only
        var nogw = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"groups":[{"name":"YT","gateway":""}]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, nogw.StatusCode);

        // and none of the rejected PUTs persisted anything (validation runs on the merged result before any write)
        using var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync());
        Assert.Equal(0, doc.RootElement.GetProperty("exitNodes").GetProperty("groups").GetArrayLength());

        // a valid groups-only save DOES apply — the partial path is not just for rejections: it lands and keeps what was stored (nothing here)
        var ok = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"groups":[{"name":"YT","gateway":"gw-1"}]}}""");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        using var doc2 = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync());
        Assert.Single(doc2.RootElement.GetProperty("exitNodes").GetProperty("groups").EnumerateArray().ToList());

        // …and clearing the groups while a stored rule still references one is a 400 — callers must demote members first (the UI does)
        var seed = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"groups":[{"name":"YT","gateway":"gw-1"}],"rules":[{"pattern":"x\\.","gateway":"gw-x","group":"YT"}]}}""");
        Assert.Equal(HttpStatusCode.OK, seed.StatusCode);
        var orphan = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"groups":[]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, orphan.StatusCode);
        Assert.Contains("unknown group 'YT'", await orphan.Content.ReadAsStringAsync());
    }

    // ---- /api/routing: app groups (plan traffic-rules-app-groups) -------------------------------

    private async Task<JsonElement> GetJsonAsync(string path)
    {
        using var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, path)).Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    /// <summary>GET /api/routing's <c>exitNodes.appGroups</c> as "name@gateway:app,app | …".</summary>
    private static string AppGroupsText(JsonElement routing) => string.Join(" | ", routing.GetProperty("exitNodes").GetProperty("appGroups").EnumerateArray()
        .Select(g => $"{g.GetProperty("name").GetString()}@{g.GetProperty("gateway").GetString()}:{string.Join(",", g.GetProperty("apps").EnumerateArray().Select(a => a.GetString()))}"));

    private static async Task<string?> ErrorAsync(HttpResponseMessage res)
    {
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("error").GetString();
    }

    private const string KeptAppGroup = """{"exitNodes":{"appGroups":[{"name":"Kept","gateway":"local","apps":["com.kept"]}]}}""";

    [Fact]
    public async Task Routing_App_Groups_Replace_On_Present_Keep_On_Absent_And_Clear_On_Empty()
    {
        var fresh = await GetJsonAsync("/api/routing");
        Assert.Equal(0, fresh.GetProperty("exitNodes").GetProperty("appGroups").GetArrayLength()); // [] when none…
        Assert.False(fresh.TryGetProperty("allowedApps", out _));                                 // …and no mirror

        // A present array replaces — stored trimmed, empty ids dropped, a repeat inside one group kept once.
        var put = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"appGroups":[{"name":" Work ","gateway":"node-a","apps":[" firefox ","firefox",""]},{"name":"Direct","gateway":"local","apps":["steam"]},{"name":"Later","gateway":"","apps":["chromium"]}]}}""");
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var routing = await GetJsonAsync("/api/routing");
        Assert.Equal("Work@node-a:firefox | Direct@local:steam | Later@:chromium", AppGroupsText(routing));
        // allowedApps stays as the read-only mirror: the tunnel apps (node + not chosen groups), never "this device" ones.
        Assert.Equal(["firefox", "chromium"], routing.GetProperty("allowedApps").EnumerateArray().Select(a => a.GetString()!).ToArray());

        // Absent or null keeps: a domain-rules save, an explicit null and an unrelated slot leave the app groups alone.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"groups":[{"name":"G","gateway":"gw"}],"rules":[{"pattern":"x[.]","gateway":"gw","group":"G"}]}}""")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"appGroups":null}}""")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"transport":"tcp"}""")).StatusCode);
        routing = await GetJsonAsync("/api/routing");
        Assert.Equal("Work@node-a:firefox | Direct@local:steam | Later@:chromium", AppGroupsText(routing));
        Assert.Single(routing.GetProperty("exitNodes").GetProperty("rules").EnumerateArray());

        // Another present array replaces the whole list; only "this device" apps left → no mirror.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: KeptAppGroup)).StatusCode);
        routing = await GetJsonAsync("/api/routing");
        Assert.Equal("Kept@local:com.kept", AppGroupsText(routing));
        Assert.False(routing.TryGetProperty("allowedApps", out _));

        // [] clears.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"appGroups":[]}}""")).StatusCode);
        Assert.Equal("", AppGroupsText(await GetJsonAsync("/api/routing")));
    }

    [Theory]
    [InlineData("""{"exitNodes":{"appGroups":[{"name":"Work","gateway":"local","apps":[]},{"name":" WORK ","gateway":"node-a","apps":[]}]}}""", "an app group named “WORK” already exists")]
    [InlineData("""{"exitNodes":{"appGroups":[{"name":"A","gateway":"node-a","apps":["firefox"]},{"name":"B","gateway":"local","apps":[" firefox "]}]}}""", "app “firefox” is in two groups: “A” and “B”")]
    [InlineData("""{"exitNodes":{"appGroups":[{"name":"G1","gateway":"n1","apps":[]},{"name":"G2","gateway":"n2","apps":[]},{"name":"G3","gateway":"n3","apps":[]},{"name":"G4","gateway":"n4","apps":[]},{"name":"G5","gateway":"n5","apps":[]},{"name":"G6","gateway":"n6","apps":[]},{"name":"G7","gateway":"n7","apps":[]},{"name":"G8","gateway":"n8","apps":[]},{"name":"G9","gateway":"n9","apps":[]}]}}""", "app groups can use at most 8 different exit nodes (found 9)")]
    [InlineData("""{"exitNodes":{"appGroups":[{"gateway":"local","apps":["firefox"]}]}}""", "app group #1: the name must not be empty")]
    // The old flat list is refused outright — any allowedApps key, even null or [], next to otherwise valid slots.
    [InlineData("""{"allowedApps":["firefox"]}""", "allowedApps was replaced by exitNodes.appGroups")]
    [InlineData("""{"transport":"tcp","allowedApps":null}""", "allowedApps was replaced by exitNodes.appGroups")]
    [InlineData("""{"localSubnets":["10.9.0.0/16"],"exitNodes":{"appGroups":[{"name":"A","gateway":"local","apps":["firefox"]}]},"allowedApps":[]}""", "allowedApps was replaced by exitNodes.appGroups")]
    public async Task Routing_Invalid_App_Groups_And_The_Old_App_List_Are_400_And_Save_Nothing(string body, string message)
    {
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: KeptAppGroup)).StatusCode);
        var before = (await GetJsonAsync("/api/routing")).GetRawText();
        var fileBefore = File.ReadAllText(_routingPath);

        var bad = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: body);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal(message, await ErrorAsync(bad));

        Assert.Equal(before, (await GetJsonAsync("/api/routing")).GetRawText()); // not one slot of the body landed…
        Assert.Equal(fileBefore, File.ReadAllText(_routingPath));               // …in memory or on disk
    }

    [Fact]
    public async Task Routing_A_Bad_Rule_Pattern_Leaves_The_Stored_App_Groups_Unchanged()
    {
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: KeptAppGroup)).StatusCode);

        // Valid app groups next to a rule whose pattern does not compile: ONE merge validates both, so the 400 writes neither.
        var bad = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"groups":[{"name":"G","gateway":"gw"}],"rules":[{"pattern":"(","gateway":"gw","group":"G"}],"appGroups":[{"name":"New","gateway":"node-a","apps":["firefox"]}]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.StartsWith("rule #1: bad regex '('", await ErrorAsync(bad));

        var routing = await GetJsonAsync("/api/routing");
        Assert.Equal("Kept@local:com.kept", AppGroupsText(routing));
        Assert.Equal(0, routing.GetProperty("exitNodes").GetProperty("groups").GetArrayLength());
        Assert.Equal(0, routing.GetProperty("exitNodes").GetProperty("rules").GetArrayLength());
        using var reloaded = new RoutingSettings(_routingPath); // and on disk
        Assert.Equal("Kept", Assert.Single(reloaded.AppGroups).Name);
    }

    // ---- /api/routing: section + group switches (plan traffic-rules-switches) ---------------------

    /// <summary>GET /api/routing's groups of one kind as "name=on|off, …" — every entry must carry a boolean <c>enabled</c>.</summary>
    private static string SwitchesText(JsonElement routing, string kind) => string.Join(", ", routing.GetProperty("exitNodes").GetProperty(kind).EnumerateArray()
        .Select(g => $"{g.GetProperty("name").GetString()}={(g.GetProperty("enabled").GetBoolean() ? "on" : "off")}"));

    private const string SwitchedBody = """{"domainRulesEnabled":false,"appRulesEnabled":true,"exitNodes":{"groups":[{"name":"On","gateway":"gw-1"},{"name":"Off","gateway":"gw-2","enabled":false},{"name":"Yes","gateway":"gw-3","enabled":true}],"rules":[{"pattern":"a[.]","gateway":"gw-2","group":"Off"}],"appGroups":[{"name":"Work","gateway":"node-a","apps":["firefox"],"enabled":false},{"name":"Play","gateway":"node-b","apps":["steam"]}]}}""";

    [Fact]
    public async Task Routing_Switches_Read_On_By_Default_Roundtrip_And_Keep_On_Absent_Keys()
    {
        var fresh = await GetJsonAsync("/api/routing");
        Assert.True(fresh.GetProperty("appRulesEnabled").GetBoolean()); // a file without the keys reads as on…
        Assert.True(fresh.GetProperty("domainRulesEnabled").GetBoolean());

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: SwitchedBody)).StatusCode);
        var routing = await GetJsonAsync("/api/routing");
        Assert.False(routing.GetProperty("domainRulesEnabled").GetBoolean());
        Assert.True(routing.GetProperty("appRulesEnabled").GetBoolean());
        Assert.Equal("On=on, Off=off, Yes=on", SwitchesText(routing, "groups"));     // absent enabled = on; false round-trips
        Assert.Equal("Work=off, Play=on", SwitchesText(routing, "appGroups"));
        Assert.True(routing.GetProperty("exitRulesEnabled").GetBoolean());           // the retired key is independent of the new ones
        using (var stored = new RoutingSettings(_routingPath))                         // and on disk, through the store
        {
            Assert.False(stored.DomainRulesEnabled);
            Assert.False(stored.ExitGroups.Single(g => g.Name == "Off").IsEnabled);
            Assert.False(stored.AppGroups.Single(g => g.Name == "Work").IsEnabled);
            Assert.Equal(["Play"], stored.ActiveAppGroups.Select(g => g.Name).ToArray());
        }

        // Absent section keys keep the stored values — an unrelated slot and an exit-block save without them change nothing.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"transport":"tcp","domainRulesEnabled":null}""")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"rules":[{"pattern":"b[.]","gateway":"gw-2","group":"Off"}]}}""")).StatusCode);
        routing = await GetJsonAsync("/api/routing");
        Assert.False(routing.GetProperty("domainRulesEnabled").GetBoolean());
        Assert.Equal("On=on, Off=off, Yes=on", SwitchesText(routing, "groups")); // a rules-only save keeps the stored group switches too

        // A switches-only save (no exitNodes at all) lands on its own and keeps the other switch.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"appRulesEnabled":false}""")).StatusCode);
        routing = await GetJsonAsync("/api/routing");
        Assert.False(routing.GetProperty("appRulesEnabled").GetBoolean());
        Assert.False(routing.GetProperty("domainRulesEnabled").GetBoolean());

        // A present groups array is the whole truth: a group sent without `enabled` is on again; both sections back on.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"appRulesEnabled":true,"domainRulesEnabled":true,"exitNodes":{"groups":[{"name":"Off","gateway":"gw-2"}],"appGroups":[{"name":"Work","gateway":"node-a","apps":["firefox"],"enabled":null}]}}""")).StatusCode);
        routing = await GetJsonAsync("/api/routing");
        Assert.True(routing.GetProperty("appRulesEnabled").GetBoolean());
        Assert.True(routing.GetProperty("domainRulesEnabled").GetBoolean());
        Assert.Equal("Off=on", SwitchesText(routing, "groups"));
        Assert.Equal("Work=on", SwitchesText(routing, "appGroups"));
        var file = File.ReadAllText(_routingPath);
        Assert.DoesNotContain("AppRulesEnabled", file);    // all on → neither section key is written…
        Assert.DoesNotContain("DomainRulesEnabled", file);
        Assert.DoesNotContain("\"Enabled\"", file);                                       // …nor any group field
    }

    [Theory]
    [InlineData("""{"appRulesEnabled":"false"}""", "appRulesEnabled must be true or false")]
    [InlineData("""{"localSubnets":["10.9.0.0/16"],"domainRulesEnabled":0}""", "domainRulesEnabled must be true or false")]
    [InlineData("""{"transport":"tcp","exitNodes":{"groups":[{"name":"G","gateway":"gw","enabled":"no"}]}}""", "exitNodes.groups[0].enabled must be true or false")]
    [InlineData("""{"exitNodes":{"appGroups":[{"name":"A","gateway":"node-a","apps":[]},{"name":"B","gateway":"node-b","apps":["x"],"enabled":1}]}}""", "exitNodes.appGroups[1].enabled must be true or false")]
    public async Task Routing_A_Non_Boolean_Switch_Is_400_And_Saves_Nothing(string body, string message)
    {
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: SwitchedBody)).StatusCode);
        var before = (await GetJsonAsync("/api/routing")).GetRawText();
        var fileBefore = File.ReadAllText(_routingPath);

        var bad = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: body);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal(message, await ErrorAsync(bad));

        Assert.Equal(before, (await GetJsonAsync("/api/routing")).GetRawText()); // not one slot of the body landed…
        Assert.Equal(fileBefore, File.ReadAllText(_routingPath));               // …in memory or on disk
    }

    [Fact]
    public async Task State_Platform_App_Exit_Nodes_Follow_The_App_List_And_The_Platform()
    {
        // This fixture's app has no platform layer and no app inventory: no app list, so neither per-app nodes nor a reason.
        var platform = (await GetJsonAsync("/api/state")).GetProperty("platform");
        Assert.False(platform.GetProperty("apps").GetBoolean());
        Assert.False(platform.GetProperty("appExitNodes").GetBoolean());
        Assert.False(platform.TryGetProperty("appExitNodesReason", out _)); // null = omitted

        // An app list on a platform without the capability (the interface default — Windows, macOS, NoClientPlatform): the reason shows.
        _app.Apps = new FakeInventory();
        platform = (await GetJsonAsync("/api/state")).GetProperty("platform");
        Assert.True(platform.GetProperty("apps").GetBoolean());
        Assert.False(platform.GetProperty("appExitNodes").GetBoolean());
        Assert.Equal("choosing an exit node per app is not available on this platform", platform.GetProperty("appExitNodesReason").GetString());

        // Android 8–9 shape: apps work, nodes per app do not — and a group without a gateway is still accepted there.
        await using (var older = new PlatformWeb(new AppNodesPlatform("choosing an exit node per app needs Android 10 or newer")))
        {
            platform = (await older.GetJsonAsync("/api/state")).GetProperty("platform");
            Assert.True(platform.GetProperty("apps").GetBoolean());
            Assert.False(platform.GetProperty("appExitNodes").GetBoolean());
            Assert.Equal("choosing an exit node per app needs Android 10 or newer", platform.GetProperty("appExitNodesReason").GetString());
            Assert.Equal(HttpStatusCode.OK, (await older.PutRoutingAsync("""{"exitNodes":{"appGroups":[{"name":"Later","gateway":"","apps":["firefox"]}]}}""")).StatusCode);
        }

        // A capable host (Linux cgroup v2, Android 10+): per-app nodes on, no reason — and every app group must name a gateway.
        await using var capable = new PlatformWeb(new AppNodesPlatform(null));
        platform = (await capable.GetJsonAsync("/api/state")).GetProperty("platform");
        Assert.True(platform.GetProperty("appExitNodes").GetBoolean());
        Assert.False(platform.TryGetProperty("appExitNodesReason", out _));

        var noGateway = await capable.PutRoutingAsync("""{"exitNodes":{"appGroups":[{"name":"Work","gateway":"node-a","apps":["firefox"]},{"name":"Later","gateway":" ","apps":["chromium"]}]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, noGateway.StatusCode);
        Assert.Equal("app group “Later” needs an exit node or this device", await ErrorAsync(noGateway));
        Assert.Empty(capable.App.Routing.AppGroups); // nothing saved

        Assert.Equal(HttpStatusCode.OK, (await capable.PutRoutingAsync("""{"exitNodes":{"appGroups":[{"name":"Work","gateway":"node-a","apps":["firefox"]},{"name":"Direct","gateway":"local","apps":["steam"]}]}}""")).StatusCode);
        Assert.Equal("Work@node-a:firefox | Direct@local:steam", AppGroupsText(await capable.GetJsonAsync("/api/routing")));

        // A stored group without a gateway (migrated from the old list) never blocks a domain-rules save that does not carry app groups.
        Assert.Null(capable.App.Routing.SetAllowedApps(["firefox"]));
        Assert.Equal(HttpStatusCode.OK, (await capable.PutRoutingAsync("""{"exitNodes":{"groups":[{"name":"G","gateway":"gw"}],"rules":[{"pattern":"x[.]","gateway":"gw","group":"G"}]}}""")).StatusCode);
        Assert.Equal("Apps@:firefox", AppGroupsText(await capable.GetJsonAsync("/api/routing")));
    }

    private const string MacLocalReason = "this device for app groups on macOS needs the reflection path";

    [Fact]
    public async Task State_Platform_App_Local_And_App_Paths_Follow_The_App_List_And_The_Platform()
    {
        // Plan macos-app-groups. No app list (this fixture's platformless app): neither capability, and no reason.
        var platform = (await GetJsonAsync("/api/state")).GetProperty("platform");
        Assert.False(platform.GetProperty("appLocal").GetBoolean());
        Assert.False(platform.TryGetProperty("appLocalReason", out _)); // null = omitted
        Assert.False(platform.GetProperty("appPaths").GetBoolean());

        // An app list on a host with the interface defaults (Linux / Android shape): "this device" works, no path ids.
        _app.Apps = new FakeInventory();
        platform = (await GetJsonAsync("/api/state")).GetProperty("platform");
        Assert.True(platform.GetProperty("appLocal").GetBoolean());
        Assert.False(platform.TryGetProperty("appLocalReason", out _));
        Assert.False(platform.GetProperty("appPaths").GetBoolean());

        // macOS phase 1 shape: no "this device" for app groups (with the reason), path ids allowed.
        await using var mac = new PlatformWeb(new AppNodesPlatform(null, MacLocalReason, appPaths: true));
        platform = (await mac.GetJsonAsync("/api/state")).GetProperty("platform");
        Assert.True(platform.GetProperty("appExitNodes").GetBoolean());
        Assert.False(platform.GetProperty("appLocal").GetBoolean());
        Assert.Equal(MacLocalReason, platform.GetProperty("appLocalReason").GetString());
        Assert.True(platform.GetProperty("appPaths").GetBoolean());
    }

    [Fact]
    public async Task Routing_App_Group_On_This_Device_Is_Refused_When_The_Host_Cannot_And_Nothing_Is_Written()
    {
        // Plan macos-app-groups: the refusal runs before the first slot is written — the advertised subnets and domain rules of the
        // same body are not saved either.
        await using var mac = new PlatformWeb(new AppNodesPlatform(null, MacLocalReason, appPaths: true));
        var res = await mac.PutRoutingAsync("""
            {"advertisedSubnets":["192.168.50.0/24"],"exitNodes":{"groups":[{"name":"G","gateway":"gw"}],"rules":[{"pattern":"x[.]","gateway":"gw","group":"G"}],
             "appGroups":[{"name":"Work","gateway":"node-a","apps":["com.example.work"]},{"name":" Direct ","gateway":" local ","apps":["com.example.steam"]}]}}
            """);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal($"app group “Direct”: this device is not available on app-nodes — {MacLocalReason}", await ErrorAsync(res));
        Assert.Empty(mac.App.Routing.AppGroups);
        Assert.Empty(mac.App.Routing.AdvertisedSubnets);
        Assert.Empty(mac.App.Routing.ExitRules);

        // A node or "not chosen" is fine there.
        Assert.Equal(HttpStatusCode.OK, (await mac.PutRoutingAsync("""{"exitNodes":{"appGroups":[{"name":"Work","gateway":"node-a","apps":["com.example.work"]}]}}""")).StatusCode);
        Assert.Equal("Work@node-a:com.example.work", AppGroupsText(await mac.GetJsonAsync("/api/routing")));

        // The interface default (Linux / Android) keeps "this device".
        await using var linux = new PlatformWeb(new AppNodesPlatform(null));
        Assert.Equal(HttpStatusCode.OK, (await linux.PutRoutingAsync("""{"exitNodes":{"appGroups":[{"name":"Direct","gateway":"local","apps":["steam"]}]}}""")).StatusCode);
        Assert.Equal("Direct@local:steam", AppGroupsText(await linux.GetJsonAsync("/api/routing")));
    }

    [Fact]
    public async Task Routing_Path_App_Id_Is_Refused_Without_App_Paths_And_Nothing_Is_Written()
    {
        // Plan macos-app-groups: the interface default (Linux / Android) has no path ids.
        await using var linux = new PlatformWeb(new AppNodesPlatform(null));
        Assert.Equal(HttpStatusCode.OK, (await linux.PutRoutingAsync(KeptAppGroup)).StatusCode);

        var res = await linux.PutRoutingAsync("""{"advertisedSubnets":["192.168.50.0/24"],"exitNodes":{"appGroups":[{"name":"Tools","gateway":"node-a","apps":["firefox"," /usr/bin/curl "]}]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal("app “/usr/bin/curl”: paths are not supported on this platform", await ErrorAsync(res));
        Assert.Equal("Kept@local:com.kept", AppGroupsText(await linux.GetJsonAsync("/api/routing"))); // the stored groups stay
        Assert.Empty(linux.App.Routing.AdvertisedSubnets);

        // A host with path ids takes it.
        await using var mac = new PlatformWeb(new AppNodesPlatform(null, MacLocalReason, appPaths: true));
        Assert.Equal(HttpStatusCode.OK, (await mac.PutRoutingAsync("""{"exitNodes":{"appGroups":[{"name":"Tools","gateway":"node-a","apps":["/usr/bin/curl"]}]}}""")).StatusCode);
        Assert.Equal("Tools@node-a:/usr/bin/curl", AppGroupsText(await mac.GetJsonAsync("/api/routing")));
    }

    [Fact]
    public async Task Routing_App_Ids_Are_Stored_Normalized_And_A_Normalize_Error_Is_A_400_That_Writes_Nothing()
    {
        // Plan macos-app-groups: the host's canonical form (macOS realpath) is what is stored, and duplicates are found on it.
        static (string? Id, string? Error) Realpath(string id) => id switch
        {
            "/usr/local/bin/tool" => ("/opt/tool/bin/tool", null), // a symlink to its target
            "/missing" => (null, "app “/missing” does not exist"),
            _ => (id, null),
        };

        await using var mac = new PlatformWeb(new AppNodesPlatform(null, MacLocalReason, appPaths: true, Realpath));
        Assert.Equal(HttpStatusCode.OK, (await mac.PutRoutingAsync(
            """{"exitNodes":{"appGroups":[{"name":"Tools","gateway":"node-a","apps":[" /usr/local/bin/tool ","com.example.work"]}]}}""")).StatusCode);
        Assert.Equal("Tools@node-a:/opt/tool/bin/tool,com.example.work", AppGroupsText(await mac.GetJsonAsync("/api/routing")));
        using (var reloaded = new RoutingSettings(mac.RoutingPath))
        {
            Assert.Equal(new[] { "/opt/tool/bin/tool", "com.example.work" }, Assert.Single(reloaded.AppGroups).Apps); // and on disk
        }

        var missing = await mac.PutRoutingAsync("""{"advertisedSubnets":["192.168.50.0/24"],"exitNodes":{"appGroups":[{"name":"Other","gateway":"node-b","apps":["/missing"]}]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal("app “/missing” does not exist", await ErrorAsync(missing));
        Assert.Equal("Tools@node-a:/opt/tool/bin/tool,com.example.work", AppGroupsText(await mac.GetJsonAsync("/api/routing"))); // nothing written
        Assert.Empty(mac.App.Routing.AdvertisedSubnets);

        // The link and its target are one app: listing both in two groups is a duplicate.
        var twice = await mac.PutRoutingAsync(
            """{"exitNodes":{"appGroups":[{"name":"A","gateway":"node-a","apps":["/usr/local/bin/tool"]},{"name":"B","gateway":"node-b","apps":["/opt/tool/bin/tool"]}]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, twice.StatusCode);
        Assert.Equal("app “/opt/tool/bin/tool” is in two groups: “A” and “B”", await ErrorAsync(twice));
    }

    /// <summary>One launchable app — enough for <c>platform.apps</c> to turn true.</summary>
    private sealed class FakeInventory : IAppInventory
    {
        public IReadOnlyList<LaunchableApp> ListApps() => [new LaunchableApp("Firefox", "firefox")];
    }

    /// <summary>A second web server over its own <see cref="DesktopApp"/> (temp files, an app inventory) and a given platform — for
    /// the per-app exit-node capability this fixture's platformless app cannot show (plan traffic-rules-app-groups).</summary>
    private sealed class PlatformWeb : IAsyncDisposable
    {
        private readonly string _dir = Directory.CreateTempSubdirectory("idnet-web-platform-").FullName;
        private readonly ClientWebServer _web;
        private readonly HttpClient _http;

        public DesktopApp App { get; }

        /// <summary>The routing store's file — for "and on disk" checks.</summary>
        public string RoutingPath => Path.Combine(_dir, "routing.json");

        public PlatformWeb(IClientPlatform platform)
        {
            App = new DesktopApp(Path.Combine(_dir, "profiles.json"), Path.Combine(_dir, "stats.json"), Path.Combine(_dir, "rules.json"),
                Path.Combine(_dir, "port-forwards.json"), Path.Combine(_dir, "routing.json"), platform,
                Path.Combine(_dir, "update-settings.json"), Path.Combine(_dir, "connection-state.json"))
            {
                Apps = new FakeInventory(),
            };
            _web = new ClientWebServer(new WebOptions("127.0.0.1", 0, Token, App));
            _web.Start();
            _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
        }

        private Task<HttpResponseMessage> SendAsync(HttpMethod m, string path, string? rawBody = null)
        {
            var req = new HttpRequestMessage(m, path)
            {
                Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
            };
            if (rawBody is not null)
            {
                req.Content = new StringContent(rawBody, Encoding.UTF8, "application/json");
            }

            return _http.SendAsync(req);
        }

        public Task<HttpResponseMessage> PutRoutingAsync(string rawBody) => SendAsync(HttpMethod.Put, "/api/routing", rawBody);

        public async Task<JsonElement> GetJsonAsync(string path)
        {
            using var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, path)).Content.ReadAsStringAsync());
            return doc.RootElement.Clone();
        }

        public async ValueTask DisposeAsync()
        {
            _http.Dispose();
            await _web.DisposeAsync();
            App.Engine.Shutdown(); // idle — nothing connected; same teardown as the other DesktopApp fixtures
            App.Dispose();
            try { Directory.Delete(_dir, true); } catch { /* temp cleanup */ }
        }
    }

    /// <summary>A platform that only answers the per-app capabilities — exit node per app (plan traffic-rules-app-groups); "this
    /// device", path ids and the app-id normalizer (plan macos-app-groups, default = the interface defaults); nothing here connects, so
    /// every kernel-touching member refuses.</summary>
    private sealed class AppNodesPlatform(string? appExitNodesUnsupported, string? appLocalUnsupported = null, bool appPaths = false,
        Func<string, (string? Id, string? Error)>? normalizeAppId = null) : IClientPlatform
    {
        public string Name => "app-nodes";
        public string? AppExitNodesUnsupported => appExitNodesUnsupported;
        public string? AppLocalUnsupported => appLocalUnsupported;
        public bool AppPaths => appPaths;
        public (string? Id, string? Error) NormalizeAppId(string id) => normalizeAppId?.Invoke(id) ?? (id, null);
        public ITun CreateTun() => throw new NotSupportedException();
        public void ConfigureInterface(string iface, IPAddress ip, string subnet) => throw new NotSupportedException();
        public void SetupFullTunnel(TunnelRouting routing) => throw new NotSupportedException();
        public void TeardownFullTunnel(TunnelRouting routing) { }
        public string? ExitNodeUnsupported => "not needed in this test";
        public void SetupExitNodeNat() => throw new NotSupportedException();
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => throw new NotSupportedException();
        public void TeardownDnsRedirect() { }
        public string? LocalExitUnsupported => "not needed in this test";
        public void SetupLocalExitBase(TunnelRouting routing) => throw new NotSupportedException();
        public void InstallGlobalTunnelDefault() => throw new NotSupportedException();
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(IPAddress destination) => throw new NotSupportedException();
        public void AddTunnelRoute(IPAddress destination) => throw new NotSupportedException();
        public void AddTunnelSubnet(string cidr) => throw new NotSupportedException();
        public void RemoveDirectRoute(IPAddress destination) { }
        public void RemoveTunnelRoute(IPAddress destination) { }
        public void RemoveTunnelSubnet(string cidr) { }
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => throw new NotSupportedException();
    }

    // ---- /api/routing/check: dry-run pattern validation + test domain (plan client-web-ui-improvements) ----------

    private async Task<JsonElement> CheckAsync(string rawBody)
    {
        var res = await SendAsync(HttpMethod.Post, "/api/routing/check", rawBody: rawBody);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task Routing_Check_Valid_Set_Has_No_Errors_And_No_Match_Without_A_Domain()
    {
        var root = await CheckAsync("""{"rules":[{"pattern":"(?:^|[.])youtube[.]com$","gateway":"gw-ru"},{"pattern":"mail[.]","gateway":"gw-x"}]}""");
        Assert.Equal(0, root.GetProperty("errors").GetArrayLength());
        Assert.False(root.TryGetProperty("match", out _)); // match only when a domain is given
    }

    [Fact]
    public async Task Routing_Check_Reports_A_Bad_Pattern_At_Its_Index_With_The_Store_Message()
    {
        var root = await CheckAsync("""{"rules":[{"pattern":"ok[.]","gateway":"gw-1"},{"pattern":"(","gateway":"gw-2"},{"pattern":"   ","gateway":"gw-3"}]}""");
        var errors = root.GetProperty("errors").EnumerateArray().ToList();
        Assert.Equal(2, errors.Count);
        Assert.Equal(1, errors[0].GetProperty("index").GetInt32());
        Assert.Equal(RoutingSettings.ValidatePattern("("), errors[0].GetProperty("message").GetString()); // the shared validator, verbatim
        Assert.StartsWith("bad regex '('", errors[0].GetProperty("message").GetString());
        Assert.Equal(2, errors[1].GetProperty("index").GetInt32()); // whitespace-only is rejected like the save path does
        Assert.Equal("the pattern must not be empty", errors[1].GetProperty("message").GetString());

        // …and the save path reports the same text, prefixed with the 1-based rule number (every rule carries a group ref — that check runs per-rule after its pattern's)
        var put = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"groups":[{"name":"G","gateway":"gw-0"}],"rules":[{"pattern":"ok[.]","gateway":"gw-1","group":"G"},{"pattern":"(","gateway":"gw-2","group":"G"}]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        Assert.Contains("rule #2: " + RoutingSettings.ValidatePattern("("), await put.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Routing_Check_Accepts_Dotnet_Only_Constructs()
    {
        var root = await CheckAsync("""{"rules":[{"pattern":"(?>abc)","gateway":"gw-1"}]}""");
        Assert.Equal(0, root.GetProperty("errors").GetArrayLength());
    }

    [Fact]
    public async Task Routing_Check_Domain_Reports_The_Winning_Rule_Index_And_Candidates()
    {
        // rule #0 is invalid (skipped), rule #1 matches first, rule #2 matches too; the default goes last
        var root = await CheckAsync("""{"rules":[{"pattern":"(","gateway":"gw-bad"},{"pattern":"youtube[.]com$","gateway":"gw-ru"},{"pattern":"YOUTUBE","gateway":"gw-2"},{"pattern":"mail[.]","gateway":"gw-x"}],"default":"gw-def","domain":"www.youtube.com"}""");
        Assert.Equal(1, root.GetProperty("errors").GetArrayLength());
        var match = root.GetProperty("match");
        Assert.Equal(1, match.GetProperty("ruleIndex").GetInt32());
        Assert.Equal("gw-ru", match.GetProperty("gateway").GetString());
        Assert.Equal(new string?[] { "gw-ru", "gw-2", "gw-def" }, match.GetProperty("candidates").EnumerateArray().Select(c => c.GetString()).ToArray());

        // nothing was persisted
        using var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync());
        Assert.Equal(0, doc.RootElement.GetProperty("exitNodes").GetProperty("rules").GetArrayLength());
    }

    [Fact]
    public async Task Routing_Check_Domain_Without_A_Match_Yields_Null_Index_And_The_Default()
    {
        var root = await CheckAsync("""{"rules":[{"pattern":"youtube[.]com$","gateway":"gw-ru"}],"default":"gw-def","domain":"example.org"}""");
        var match = root.GetProperty("match");
        Assert.Equal(JsonValueKind.Null, match.GetProperty("ruleIndex").ValueKind);
        Assert.Equal(JsonValueKind.Null, match.GetProperty("gateway").ValueKind);
        Assert.Equal(new string?[] { "gw-def" }, match.GetProperty("candidates").EnumerateArray().Select(c => c.GetString()).ToArray());
    }

    [Fact]
    public async Task Routing_Check_Skips_Rules_Of_Switched_Off_Groups() // plan traffic-rules-switches
    {
        // Rule #0 (group Off, matched case-insensitively) would win, but its group is switched off: rule #1 wins, and Off's gateway
        // is not a candidate either. A group listed without `enabled`, or not listed at all, is on.
        var root = await CheckAsync("""{"rules":[{"pattern":"youtube","gateway":"gw-off","group":"Off"},{"pattern":"youtube","gateway":"gw-on","group":"On"},{"pattern":"tube","gateway":"gw-free","group":"Unlisted"}],"groups":[{"name":"off","enabled":false},{"name":"On"}],"default":"gw-def","domain":"www.youtube.com"}""");
        var match = root.GetProperty("match");
        Assert.Equal(1, match.GetProperty("ruleIndex").GetInt32());
        Assert.Equal("gw-on", match.GetProperty("gateway").GetString());
        Assert.Equal(new string?[] { "gw-on", "gw-free", "gw-def" }, match.GetProperty("candidates").EnumerateArray().Select(c => c.GetString()).ToArray());
        Assert.False(root.TryGetProperty("rulesOff", out _)); // no section key → omitted

        // A switched-off group's rules are still validated: errors report on every index.
        var errs = await CheckAsync("""{"rules":[{"pattern":"(","group":"Off"}],"groups":[{"name":"Off","enabled":false}]}""");
        Assert.Equal(0, Assert.Single(errs.GetProperty("errors").EnumerateArray()).GetProperty("index").GetInt32());
    }

    [Fact]
    public async Task Routing_Check_Reports_Rules_Off_Only_When_The_Draft_Section_Is_Off() // plan traffic-rules-switches
    {
        var off = await CheckAsync("""{"rules":[{"pattern":"youtube","gateway":"gw-1","group":"G"}],"domainRulesEnabled":false,"domain":"youtube.com"}""");
        Assert.True(off.GetProperty("rulesOff").GetBoolean());
        Assert.Equal(0, off.GetProperty("match").GetProperty("ruleIndex").GetInt32()); // the match is still shown — the UI adds the "off" suffix
        Assert.True((await CheckAsync("""{"rules":[],"domainRulesEnabled":false}""")).GetProperty("rulesOff").GetBoolean()); // without a domain too

        var on = await CheckAsync("""{"rules":[],"domainRulesEnabled":true,"domain":"youtube.com"}""");
        Assert.False(on.TryGetProperty("rulesOff", out _));

        // A non-boolean switch in the dry run is a 400 like any other wrong type.
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, "/api/routing/check", rawBody: """{"rules":[],"domainRulesEnabled":"no"}""")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, "/api/routing/check", rawBody: """{"rules":[],"groups":[{"name":"G","enabled":"no"}]}""")).StatusCode);
    }

    [Fact]
    public async Task Routing_Check_Requires_The_Token_And_Valid_Json()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await UnauthAsync(HttpMethod.Post, "/api/routing/check")).StatusCode);
        var wrong = new HttpRequestMessage(HttpMethod.Post, "/api/routing/check")
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "nope") },
            Content = new StringContent("""{"rules":[]}""", Encoding.UTF8, "application/json"),
        };
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(wrong)).StatusCode);

        var bad = await SendAsync(HttpMethod.Post, "/api/routing/check", rawBody: "{not json");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        using var doc = JsonDocument.Parse(await bad.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("error").GetString()));
    }

    // ---- /api/routing: machine-wide DNS egress (plan client-dns-modes) ---------------------------

    [Fact]
    public async Task Routing_Dns_Slots_Roundtrip_Validate_And_Keep_On_Absent_Keys()
    {
        // a fresh machine reads the defaults (a pre-move file has no DNS keys at all) — the default is system
        // (plan dns-two-mode-unification)
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("system", doc.RootElement.GetProperty("dnsMode").GetString());
            Assert.Equal("cloudflare", doc.RootElement.GetProperty("dohProvider").GetString());
        }

        // present sets both slots (the Routing page's DNS save shape)… "tunnel-doh" is a removed name now (plan
        // dns-two-mode-unification), so a valid one carries the round trip instead.
        var put = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dnsMode":"direct-doh","dohProvider":"google"}""");
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("direct-doh", doc.RootElement.GetProperty("dnsMode").GetString());
            Assert.Equal("google", doc.RootElement.GetProperty("dohProvider").GetString());
        }

        // …an absent slot keeps the stored choice — another section's save cannot wipe it…
        var keep = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"localSubnets":["10.0.0.0/8"]}""");
        Assert.Equal(HttpStatusCode.OK, keep.StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("direct-doh", doc.RootElement.GetProperty("dnsMode").GetString());
        }

        // …a custom https URL is accepted…
        var custom = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dohProvider":"https://dns.example/dns-query"}""");
        Assert.Equal(HttpStatusCode.OK, custom.StatusCode);

        // …and an unknown mode or unresolvable provider is a 400 that leaves nothing half-saved
        var badMode = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dnsMode":"split"}""");
        Assert.Equal(HttpStatusCode.BadRequest, badMode.StatusCode);
        Assert.Contains("unknown DNS mode", await badMode.Content.ReadAsStringAsync());
        var badProvider = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dohProvider":"ftp://nope/"}""");
        Assert.Equal(HttpStatusCode.BadRequest, badProvider.StatusCode);
        Assert.Contains("unknown DoH provider", await badProvider.Content.ReadAsStringAsync());
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("direct-doh", doc.RootElement.GetProperty("dnsMode").GetString()); // the rejected PUTs changed nothing…
            Assert.Equal("https://dns.example/dns-query", doc.RootElement.GetProperty("dohProvider").GetString());
        }
    }

    [Fact]
    public async Task Routing_Dns_System_Mode_Roundtrips() // plan client-dns-system-mode
    {
        var put = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dnsMode":"system"}""");
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("system", doc.RootElement.GetProperty("dnsMode").GetString());
            Assert.Equal("cloudflare", doc.RootElement.GetProperty("dohProvider").GetString()); // the provider slot is untouched
        }
    }

    [Fact]
    public async Task Routing_Dns_Removed_Mode_Names_Get_A_400_With_The_Two_Name_Hint() // plan dns-two-mode-unification
    {
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("system", doc.RootElement.GetProperty("dnsMode").GetString()); // a fresh store: the default applies
        }

        var gateway = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dnsMode":"gateway"}""");
        Assert.Equal(HttpStatusCode.BadRequest, gateway.StatusCode);
        Assert.Contains("unknown DNS mode 'gateway' — use direct-doh or system", await gateway.Content.ReadAsStringAsync());

        var tunnelDoh = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dnsMode":"tunnel-doh"}""");
        Assert.Equal(HttpStatusCode.BadRequest, tunnelDoh.StatusCode);
        Assert.Contains("use direct-doh or system", await tunnelDoh.Content.ReadAsStringAsync());

        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("system", doc.RootElement.GetProperty("dnsMode").GetString()); // the rejected PUTs changed nothing
        }
    }

    // ---- /api/routing: full-tunnel/mesh-only connect choice (plan mesh-only-mode) ----------------

    [Fact]
    public async Task Routing_Full_Tunnel_Slot_Sets_On_Present_And_Keeps_On_Absent()
    {
        // a fresh store reads the default: full tunnel ON (a pre-feature file has no key at all)
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.GetProperty("fullTunnel").GetBoolean());
        }

        // present sets — unticking the box persists mesh-only…
        var off = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"fullTunnel":false}""");
        Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.False(doc.RootElement.GetProperty("fullTunnel").GetBoolean());
        }

        // …absent keeps — a body without the key (another section's save) cannot flip the choice back…
        var keep = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{}""");
        Assert.Equal(HttpStatusCode.OK, keep.StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.False(doc.RootElement.GetProperty("fullTunnel").GetBoolean());
        }

        // …and ticking it back on lands as true
        var on = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"fullTunnel":true}""");
        Assert.Equal(HttpStatusCode.OK, on.StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.GetProperty("fullTunnel").GetBoolean());
        }

        // a wrong-typed value is a 400 (same contract as every other slot) and leaves the stored choice untouched
        var bad = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"fullTunnel":"yes"}""");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.GetProperty("fullTunnel").GetBoolean());
        }
    }

    // ---- /api/routing: route mode (plan route-mode-selector) -------------------------------------

    private async Task<(string RouteMode, bool FullTunnel)> RoutingModeAsync()
    {
        using var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync());
        return (doc.RootElement.GetProperty("routeMode").GetString()!, doc.RootElement.GetProperty("fullTunnel").GetBoolean());
    }

    [Fact]
    public async Task Routing_Route_Mode_Reads_Full_By_Default_With_A_Derived_Full_Tunnel()
    {
        Assert.Equal(("full", true), await RoutingModeAsync()); // a fresh (pre-feature) store infers full — exactly today's behaviour
    }

    [Theory]
    [InlineData("full", "full", true)]
    [InlineData("mesh", "mesh", false)] // fullTunnel is derived: everything but mesh
    [InlineData(" Mesh ", "mesh", false)] // trimmed, case-insensitive — answered canonically
    public async Task Routing_Route_Mode_Put_Sets_Each_Mode_And_Get_Answers_It(string sent, string expected, bool fullTunnel)
    {
        if (expected == "full")
        {
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", new { routeMode = "mesh" })).StatusCode); // start elsewhere so full is a real switch
        }

        var res = await SendAsync(HttpMethod.Put, "/api/routing", new { routeMode = sent });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal((expected, fullTunnel), await RoutingModeAsync());

        // absent keeps — another section's save cannot flip the mode
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"transport":"tcp","routeMode":null}""")).StatusCode);
        Assert.Equal((expected, fullTunnel), await RoutingModeAsync());
    }

    [Theory]
    // Plan traffic-rules-app-groups: the selected apps ride exitNodes.appGroups — they must not land either.
    [InlineData("""{"routeMode":"split","transport":"tcp","localSubnets":["10.9.0.0/16"],"exitNodes":{"appGroups":[{"name":"A","gateway":"local","apps":["firefox"]}]}}""", "unknown route mode 'split' — use full or mesh")]
    [InlineData("""{"routeMode":1,"transport":"tcp","localSubnets":["10.9.0.0/16"],"exitNodes":{"appGroups":[{"name":"A","gateway":"local","apps":["firefox"]}]}}""", "routeMode must be a string — use full or mesh")]
    [InlineData("""{"routeMode":true,"transport":"tcp","localSubnets":["10.9.0.0/16"],"exitNodes":{"appGroups":[{"name":"A","gateway":"local","apps":["firefox"]}]}}""", "routeMode must be a string — use full or mesh")]
    [InlineData("""{"routeMode":["apps"],"transport":"tcp","localSubnets":["10.9.0.0/16"],"exitNodes":{"appGroups":[{"name":"A","gateway":"local","apps":["firefox"]}]}}""", "routeMode must be a string — use full or mesh")]
    [InlineData("""{"routeMode":"","exitNodes":{"default":"node-a"},"advertisedSubnets":["10.8.0.0/24"]}""", "unknown route mode '' — use full or mesh")]
    // Plan full-tunnel-app-domain-rules: the removed modes get their own text — and save nothing either.
    [InlineData("""{"routeMode":"domains","transport":"tcp","localSubnets":["10.9.0.0/16"],"exitNodes":{"default":"local"}}""", "route mode 'domains' was removed — use full or mesh")]
    [InlineData("""{"routeMode":" Apps ","transport":"tcp","exitNodes":{"appGroups":[{"name":"A","gateway":"local","apps":["firefox"]}]}}""", "route mode 'Apps' was removed — use full or mesh")]
    public async Task Routing_Route_Mode_Removed_Unknown_Or_Non_String_Is_400_And_Saves_Nothing(string body, string message)
    {
        string before;
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            before = doc.RootElement.GetRawText();
        }

        var bad = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: body);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains(message, await bad.Content.ReadAsStringAsync()); // the error names the accepted values

        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal(before, doc.RootElement.GetRawText()); // not one slot of the body landed
        }

        Assert.False(File.Exists(_routingPath) && File.ReadAllText(_routingPath).Contains("RouteMode", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"routeMode":"full","fullTunnel":false}""", "full", true)]   // the alias alone would have chosen mesh
    [InlineData("""{"fullTunnel":false,"routeMode":"full"}""", "full", true)]   // key order is irrelevant
    [InlineData("""{"routeMode":"mesh","fullTunnel":true}""", "mesh", false)]   // the alias alone would have left mesh
    [InlineData("""{"routeMode":"mesh","fullTunnel":"yes"}""", "mesh", false)]  // the ignored alias is not even type-checked
    public async Task Routing_Route_Mode_Wins_Over_The_Full_Tunnel_Alias(string body, string expected, bool fullTunnel)
    {
        var res = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: body);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal((expected, fullTunnel), await RoutingModeAsync());
    }

    [Fact]
    public async Task Routing_Full_Tunnel_Alias_Drives_The_Route_Mode_Through_The_Shim()
    {
        // false → mesh, true → back to full…
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"fullTunnel":false}""")).StatusCode);
        Assert.Equal(("mesh", false), await RoutingModeAsync());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"fullTunnel":true}""")).StatusCode);
        Assert.Equal(("full", true), await RoutingModeAsync());

        // …true in full changes nothing, false from full is mesh again.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"fullTunnel":true}""")).StatusCode);
        Assert.Equal(("full", true), await RoutingModeAsync());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"fullTunnel":false}""")).StatusCode);
        Assert.Equal(("mesh", false), await RoutingModeAsync());
    }

    [Fact]
    public async Task Routing_Exit_Default_Null_Is_Auto_Local_Is_This_Device_And_A_Node_Id_Is_That_Node()
    {
        async Task<string?> DefaultAsync()
        {
            using var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync());
            // the web serializer omits nulls: no key = auto
            return doc.RootElement.GetProperty("exitNodes").TryGetProperty("default", out var d) ? d.GetString() : null;
        }

        Assert.Null(await DefaultAsync()); // missing = auto
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"default":"local"}}""")).StatusCode);
        Assert.Equal("local", await DefaultAsync()); // this device (direct)
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"default":"node-a"}}""")).StatusCode);
        Assert.Equal("node-a", await DefaultAsync());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"default":null}}""")).StatusCode);
        Assert.Null(await DefaultAsync()); // null clears back to auto
        Assert.Equal(("full", true), await RoutingModeAsync()); // the target never touches the mode
    }

    // ---- /api/routing: data-plane transport (plan tcp-data-transport) ---------------------------

    [Fact]
    public async Task Routing_Transport_Slot_Reads_Udp_By_Default_Sets_On_Present_And_Rejects_Unknown()
    {
        // a fresh store reads the default: udp (a pre-feature file has no key at all)
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("udp", doc.RootElement.GetProperty("transport").GetString());
        }

        // present sets — next connect only…
        var tcp = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"transport":"tcp"}""");
        Assert.Equal(HttpStatusCode.OK, tcp.StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("tcp", doc.RootElement.GetProperty("transport").GetString());
        }

        // …absent keeps…
        var keep = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"fullTunnel":true}""");
        Assert.Equal(HttpStatusCode.OK, keep.StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("tcp", doc.RootElement.GetProperty("transport").GetString());
        }

        // …an unknown value or a wrong type is a 400 that saves NOTHING — not even the body's other valid slots
        var bad = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"fullTunnel":false,"transport":"quic"}""");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("unknown transport", await bad.Content.ReadAsStringAsync());
        var wrongType = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"transport":1}""");
        Assert.Equal(HttpStatusCode.BadRequest, wrongType.StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("tcp", doc.RootElement.GetProperty("transport").GetString());
            Assert.True(doc.RootElement.GetProperty("fullTunnel").GetBoolean());
        }

        // …and switching back to udp lands as udp
        var udp = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"transport":"udp"}""");
        Assert.Equal(HttpStatusCode.OK, udp.StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("udp", doc.RootElement.GetProperty("transport").GetString());
        }
    }

    // ---- static UI ---------------------------------------------------------------------------

    [Fact]
    public async Task Index_And_Assets_Are_Served_From_The_Binary()
    {
        // Single-file bundle (client React migration): the page inlines its JS — there are no sibling assets to serve.
        using var res = await _http.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains("<script", await res.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("nope.js")).StatusCode);
    }

    // ---- SSE: the stream opens and delivers the initial state frame ---------------------------

    [Fact]
    public async Task Events_Stream_Opens_With_A_State_Frame()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var resp = await _http.GetAsync("/api/events?token=" + Token, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("text/event-stream", resp.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(cts.Token));
        var buffer = "";
        for (var i = 0; i < 30 && !buffer.Contains("\"idle\""); i++)
        {
            var line = await reader.ReadLineAsync(cts.Token);
            if (line is null)
            {
                break;
            }

            buffer += line + "\n";
        }
        Assert.Contains("event: state", buffer);
        Assert.Contains("\"idle\"", buffer);
    }
}
