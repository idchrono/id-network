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
/// No TUN is created in these tests — connect validation is exercised up to (and including) the server-key check.</summary>
public class DesktopWebApiTests : IAsyncLifetime
{
    private const string Token = "test-client-token";

    private readonly string _profilesPath;
    private readonly string _accessRulesPath;
    private readonly string _portForwardsPath;
    private readonly string _routingPath;
    private readonly string _statsPath;
    private readonly DesktopApp _app;
    private ClientWebServer _web = null!;
    private HttpClient _http = null!;

    private static readonly string NodeKeyHex = Convert.ToHexString(new byte[32]).ToLowerInvariant();

    public DesktopWebApiTests()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "idnet-test-" + Guid.NewGuid().ToString("N"));
        _profilesPath = tmp + "-profiles.json";
        _accessRulesPath = tmp + "-rules.json"; // temp rule file — keep the test off ~/.config/idnet
        _portForwardsPath = tmp + "-forwards.json"; // same for port forwards: API writes must never touch the real user's file
        _routingPath = tmp + "-routing.json";   // same for routing: /api/routing writes must never touch the real user's file
        _statsPath = tmp + "-stats.json";       // same for stats: the idle-shape test must not read (nor flush into) an installed client's counters
        _app = new DesktopApp(_profilesPath, statsPath: _statsPath, accessRulesPath: _accessRulesPath, routingPath: _routingPath, portForwardsPath: _portForwardsPath, updateSettingsPath: tmp + "-update-settings.json");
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
        try { File.Delete(_statsPath); } catch { /* temp cleanup */ }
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
        Assert.False(root.TryGetProperty("meshOnly", out _)); // routing mode is gone — every connection is full tunnel, neither key ships
        Assert.False(root.TryGetProperty("routeMode", out _));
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
            Assert.False(root.TryGetProperty("exitPing", out _)); // …and none to the exit node either (plan exit-node-ping #190)
        }

        // a live source value surfaces as `ping` in the JSON (plan client-web-ui-server-ping) — the whole-snapshot
        // ride the dns/gwDns indicators use, so GET /api/stats and the SSE stats event need no endpoint change
        _app.Stats.SetPingSource(() => new Engine.ControlRttStatus(42, 45, 3, new DateTime(2026, 10, 16, 12, 0, 0, DateTimeKind.Utc)));
        _app.Stats.SetExitPingSource(() => new Engine.ExitRttStatus(18, 16, 2, new DateTime(2026, 10, 16, 12, 0, 1, DateTimeKind.Utc), "aabbccddeeff00112233445566778899"));
        res = await SendAsync(HttpMethod.Get, "/api/stats");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using (var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
        {
            var ping = doc.RootElement.GetProperty("ping");
            Assert.Equal(42, ping.GetProperty("lastMs").GetDouble());
            Assert.Equal(45, ping.GetProperty("avgMs").GetDouble());
            Assert.Equal(3, ping.GetProperty("jitterMs").GetDouble());
            Assert.Equal("2026-10-16T12:00:00Z", ping.GetProperty("atUtc").GetString());

            var exit = doc.RootElement.GetProperty("exitPing"); // the exit twin (plan #190) — same ride, plus the measured node
            Assert.Equal(18, exit.GetProperty("lastMs").GetDouble());
            Assert.Equal(16, exit.GetProperty("avgMs").GetDouble());
            Assert.Equal(2, exit.GetProperty("jitterMs").GetDouble());
            Assert.Equal("2026-10-16T12:00:01Z", exit.GetProperty("atUtc").GetString());
            Assert.Equal("aabbccddeeff00112233445566778899", exit.GetProperty("nodeId").GetString());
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
        _app.Updates.SourceProvider = () => "http://203.0.113.7:8789/downloads/"; // …from this source (seams only — this app's update-settings.json is never written)
        _app.Updates.PinnedKeyProvider = () => TestManifests.PinnedHex;           // #210: the gate — the shared test key vouches for the manifest
        _app.Updates.ManifestFetcher = _ => Task.FromResult<string?>(TestManifests.SignedJson(newer, ("linux-x64", "idnet-client-linux-x64", "aabbccdd")));

        await _app.Updates.CheckAsync(); // offer lands → the stream must carry it…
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

        _app.Updates.Reset(); // the selected source changed — the reset must ride too…
        frame = await NextSseDataAsync(reader, "update", cts.Token);
        using (var doc = JsonDocument.Parse(frame))
        {
            Assert.Equal("up-to-date", doc.RootElement.GetProperty("state").GetString());
        }

        _app.Updates.RidProvider = null; // restore the production seams on this app instance — no cross-test bleed via shared state
        _app.Updates.ManifestFetcher = null;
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

    // ---- old DNS fields (plan server-controlled-dns) -------------------------------------

    /// <summary>A profile straight into the store — the API has no create route (plan #20: profiles are import-only).</summary>
    private string AddProfile(string name, string? serverPubHex = null) =>
        _app.AddProfile(new Profile { Name = name, Host = "192.0.2.10", ServerPubHex = serverPubHex ?? new string('e', 64), NodeKeyHex = NodeKeyHex }).Id;

    [Fact]
    public async Task Profile_Old_Dns_And_Doh_Fields_Are_Refused_And_Never_Echoed()
    {
        // Old UIs still send dns + doh.* (and, from the 24f9267 era, dnsMode/dohProvider) — the server is the DNS authority and
        // the egress choice lives in /api/routing. Since plan #20 a profile edit is a rename only, so such a body is a 400, and
        // the profile shape never reports a per-profile DNS choice.
        var id = AddProfile("office");
        var refused = await SendAsync(HttpMethod.Put, "/api/profiles/" + id,
            new { name = "office", dns = new[] { "9.9.9.9" }, dohEnabled = true, dohUrl = "https://dns.adguard-dns.com/dns-query", dohRoute = "tunnel", dnsMode = "gateway", dohProvider = "google" });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);

        var renamed = await SendAsync(HttpMethod.Put, "/api/profiles/" + id, new { name = "office" });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        using var doc = JsonDocument.Parse(await renamed.Content.ReadAsStringAsync());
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
    public async Task Fresh_Store_Has_No_Profiles_And_No_Selection()
    {
        // Plan #20 (import-only profiles): no blank seed — the store stays empty until a config is imported.
        var res = await SendAsync(HttpMethod.Get, "/api/profiles");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal(0, doc.RootElement.GetProperty("profiles").GetArrayLength());
        Assert.False(doc.RootElement.TryGetProperty("activeId", out var active) && active.ValueKind != JsonValueKind.Null); // no selection: the null id is omitted on the wire
        Assert.False(doc.RootElement.TryGetProperty("mode", out _)); // the selectable mode no longer exists — every connection is full tunnel
    }

    [Fact]
    public async Task Connect_With_No_Profiles_Is_400_Asking_For_An_Import()
    {
        var res = await SendAsync(HttpMethod.Post, "/api/connect", new { }); // no profile id → the (empty) selection
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal("no profile — import a config first", doc.RootElement.GetProperty("error").GetString());
    }

    // ---- selection (the last-chosen target, persisted for the next window open) -----------------

    [Fact]
    public async Task Selection_Persists_The_Target()
    {
        AddProfile("home"); // the first stored profile becomes the selection — the target below is a different one
        var id = AddProfile("office");

        var res = await SendAsync(HttpMethod.Post, "/api/selection", new { profileId = id });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var list = await SendAsync(HttpMethod.Get, "/api/profiles");
        using var ldoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        Assert.Equal(id, ldoc.RootElement.GetProperty("activeId").GetString());
    }

    [Fact]
    public async Task Selection_Without_A_Target_Keeps_The_Current_One()
    {
        var id = AddProfile("office");

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, "/api/selection", new { profileId = id })).StatusCode);

        var res = await SendAsync(HttpMethod.Post, "/api/selection", new { mode = "full" }); // an unknown field — ignored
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
    public async Task Rename_Delete_Profile_Roundtrip()
    {
        var id = AddProfile("office");
        var otherId = AddProfile("home");

        // a rename onto another profile's display name gets a unique suffix; the server fields stay as stored
        var renamed = await SendAsync(HttpMethod.Put, "/api/profiles/" + otherId, new { name = "office" });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        using (var doc = JsonDocument.Parse(await renamed.Content.ReadAsStringAsync()))
        {
            var p = doc.RootElement.GetProperty("profile");
            Assert.Equal("office-2", p.GetProperty("name").GetString());
            Assert.Equal("192.0.2.10", p.GetProperty("host").GetString());
            Assert.Equal(new string('e', 64), p.GetProperty("serverPubHex").GetString());
            Assert.False(p.TryGetProperty("nodeKeyHex", out _)); // the rename echo carries no secret either (plan per-client-keys)
            Assert.False(p.TryGetProperty("pskHex", out _));
            // sealing is unconditional and the connect shape is machine-wide (/api/routing) — neither is a profile field
            Assert.False(p.TryGetProperty("stealth", out _));
            Assert.False(p.TryGetProperty("fullTunnel", out _));
        }

        var list = await SendAsync(HttpMethod.Get, "/api/profiles");
        using (var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync()))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("profiles").GetArrayLength()); // office + office-2 (no seeded default)
        }

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, "/api/profiles/" + id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Delete, "/api/profiles/" + id)).StatusCode);
    }

    [Theory]
    [InlineData("")]               // empty body
    [InlineData("not json")]       // malformed
    [InlineData("null")]           // JSON, but not an object
    [InlineData("[\"office\"]")]
    [InlineData("\"office\"")]
    public async Task Rename_Without_A_Json_Object_Body_Is_400(string rawBody)
    {
        var id = AddProfile("office");
        var res = await SendAsync(HttpMethod.Put, "/api/profiles/" + id, rawBody: rawBody);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal("a JSON object body is required", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Rename_Validates_The_Body_Before_Resolving_The_Id()
    {
        // A malformed rename is a 400 even for an unknown id; only a valid rename of an unknown id is a 404.
        var forbidden = await SendAsync(HttpMethod.Put, "/api/profiles/no-such-id", new { name = "x", host = "192.0.2.99" });
        Assert.Equal(HttpStatusCode.BadRequest, forbidden.StatusCode);
        var nameless = await SendAsync(HttpMethod.Put, "/api/profiles/no-such-id", new { name = 5 });
        Assert.Equal(HttpStatusCode.BadRequest, nameless.StatusCode);
        using var doc = JsonDocument.Parse(await nameless.Content.ReadAsStringAsync());
        Assert.Equal("'name' is required", doc.RootElement.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Put, "/api/profiles/no-such-id", new { name = "x" })).StatusCode);
    }

    // ---- one-time config import (the web UI's Add-device JSON is the credential) ---------

    private static string ConfigJson(string name, string clientId) =>
        JsonSerializer.Serialize(new
        {
            server = "192.0.2.50",
            tcpPort = 7443,
            udpPort = 7443,
            serverPubHex = new string('e', 64),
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
            Assert.Equal("work", p.GetProperty("network").GetString());
            AssertNoStoredSecrets(p); // #321 item 11: the answer is a ProfileView — the API never hands the stored node key back
            id = p.GetProperty("id").GetString()!;
        }

        Assert.Equal(NodeKeyHex, StoredProfile(id).NodeKeyHex); // the key is still imported — it just stays on disk

        var list = await SendAsync(HttpMethod.Get, "/api/profiles");
        using var ldoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        Assert.Equal(id, ldoc.RootElement.GetProperty("activeId").GetString());
    }

    /// <summary>#321 item 11: an import answer carries <see cref="ProfileView"/> — neither the device's private node key nor the
    /// stored update-signing key is a property of it.</summary>
    private static void AssertNoStoredSecrets(JsonElement profile)
    {
        Assert.False(profile.TryGetProperty("nodeKeyHex", out _), "the import answer leaked nodeKeyHex");
        Assert.False(profile.TryGetProperty("updateSignPublicHex", out _), "the import answer carries updateSignPublicHex");
        Assert.DoesNotContain(NodeKeyHex, profile.GetRawText(), StringComparison.OrdinalIgnoreCase); // not under any other name either
    }

    private Profile StoredProfile(string id) => ProfileStore.Load(_profilesPath).Profiles.Single(p => p.Id == id);

    [Fact]
    public async Task Get_Profiles_Returns_No_Secrets()
    {
        // Plan per-client-keys: an imported profile holds the device's private node key, but GET /api/profiles never hands it
        // (or any PSK) back — only the public server key and the non-secret fields.
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post, "/api/import", rawBody: ConfigJson("office-pc", "client-1"))).StatusCode);

        var list = await SendAsync(HttpMethod.Get, "/api/profiles");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var json = await list.Content.ReadAsStringAsync();
        Assert.DoesNotContain("nodeKeyHex", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("psk", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(NodeKeyHex, json, StringComparison.OrdinalIgnoreCase); // not under any other name either
        using var doc = JsonDocument.Parse(json);
        var p = Assert.Single(doc.RootElement.GetProperty("profiles").EnumerateArray().ToList());
        Assert.Equal(new string('e', 64), p.GetProperty("serverPubHex").GetString()); // public — the UI may show it
        Assert.Equal("client-1", p.GetProperty("clientId").GetString());
    }

    [Fact]
    public async Task Reimport_The_Same_Device_Updates_Instead_Of_Duplicating()
    {
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post, "/api/import", rawBody: ConfigJson("office-pc", "client-1"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post, "/api/import", rawBody: ConfigJson("office-pc-rename", "client-1"))).StatusCode);

        var list = await SendAsync(HttpMethod.Get, "/api/profiles");
        using var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var profiles = doc.RootElement.GetProperty("profiles").EnumerateArray().ToList();
        Assert.Single(profiles); // only the one re-imported device (no seeded default)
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
            Assert.Equal("client-9", p.GetProperty("clientId").GetString());
            AssertNoStoredSecrets(p); // #321 item 11: ProfileView, same as POST /api/import
            id = p.GetProperty("id").GetString()!;
        }

        Assert.Equal(NodeKeyHex, StoredProfile(id).NodeKeyHex); // the key arrived through the link — stored, never echoed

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

    [Fact]
    public async Task Import_Link_Public_Plain_Http_Url_Is_400_With_The_Transport_Rejection()
    {
        // #220 transport guard on the web UI door: no override exists here, and the public literal proves the refusal
        // happens before any request or DNS lookup — the loopback stub stays untouched, nothing is fetched.
        var res = await SendAsync(HttpMethod.Post, "/api/import-link", new { url = "http://203.0.113.10:8787/join/" + JoinToken });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        Assert.Contains("insecure config url:", body); // the same sentence FetchAsync writes — the SPA shows this error verbatim
        Assert.Contains("https://", body);             // names the fix…
        Assert.Contains("--allow-insecure-config-url", body); // …and the (CLI-only) escape hatch
        Assert.DoesNotContain(JoinToken, body); // #211 rule: the rejection names the host, never the token
    }

    // ---- connect validation (no TUN needed for these paths) --------------------------------

    [Fact]
    public async Task Connect_With_Bad_Server_Key_Is_409_Before_Touching_The_Kernel()
    {
        var id = AddProfile("nokey", "not-hex");

        var res = await SendAsync(HttpMethod.Post, "/api/connect", new { profileId = id });
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Contains("missing or malformed server key", await res.Content.ReadAsStringAsync());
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
        var id = AddProfile("proxynokey", "");

        var res = await SendAsync(HttpMethod.Post, "/api/connect", new { profileId = id });
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode); // rejected on the server-key check, never touching a TUN
        Assert.Contains("missing or malformed server key", await res.Content.ReadAsStringAsync());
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

    // ---- /api/routing: the one ordered table (plan one-routing-table #283) -------------------------------

    [Fact]
    public async Task Routing_Rules_Roundtrip_Over_Http()
    {
        // the full UI-shaped save: rows in the order they apply + a default for everything they miss ("default" rides
        // the wire as a string — it is a C# keyword). Kinds, actions and the node id round-trip verbatim, in file order.
        var put = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"rules":[{"kind":"ip","match":"10.0.0.0/8","action":"local"},{"id":"d1","kind":"domain","match":"^mail\\.","action":"gateway","nodeId":"gw-x"},{"id":"b1","kind":"domain","match":"^bad[.]","action":"block"}],"default":"gw-def"}""");
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        var routing = await GetJsonAsync("/api/routing");
        var rules = routing.GetProperty("rules").EnumerateArray().ToList();
        Assert.Equal(3, rules.Count); // file order IS the policy — GET answers in it
        Assert.Equal("ip", rules[0].GetProperty("kind").GetString());
        Assert.False(string.IsNullOrEmpty(rules[0].GetProperty("id").GetString())); // an id is minted for a row that sent none
        Assert.Equal(JsonValueKind.Null, rules[0].GetProperty("nodeId").ValueKind); // local carries no gateway
        Assert.True(rules[0].GetProperty("enabled").GetBoolean()); // absent → enabled, spelled on the wire
        Assert.Equal("d1", rules[1].GetProperty("id").GetString());
        Assert.Equal("gw-x", rules[1].GetProperty("nodeId").GetString());
        Assert.Equal("b1", rules[2].GetProperty("id").GetString());
        Assert.Equal("block", rules[2].GetProperty("action").GetString());
        Assert.Equal("gw-def", routing.GetProperty("default").GetString());

        var cleared = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"rules":[],"default":null}""");
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        routing = await GetJsonAsync("/api/routing");
        Assert.Equal(0, routing.GetProperty("rules").GetArrayLength());
        Assert.False(routing.TryGetProperty("default", out _)); // auto is the ABSENCE of the key (the web serializer drops nulls)
    }

    [Theory]
    [InlineData("""{"localSubnets":["10.0.0.0/8"]}""", "localSubnets is retired", "ip → local")]
    [InlineData("""{"exitNodes":{"default":"gw-1"}}""", "exitNodes is retired", "rules table")]
    [InlineData("""{"internetFilter":{"mode":"off"}}""", "internetFilter is retired", "block")]
    [InlineData("""{"appRulesEnabled":false}""", "section switches are retired", "enabled flag")]
    [InlineData("""{"domainRulesEnabled":true}""", "section switches are retired", "enabled flag")]
    [InlineData("""{"groups":[{"name":"G","gateway":"gw"}]}""", "groups are retired", "ordered")]
    [InlineData("""{"appGroups":[{"name":"G","gateway":"gw","apps":["a"]}]}""", "appGroups is retired", "app")]
    public async Task Routing_Retired_Write_Keys_Answer_400_Naming_The_Replacement(string body, string fragment, string alt)
    {
        // AC4/#283: the retired keys are not unknown-and-ignored on the WRITE path — the SPA must hear WHY, per key.
        var res = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: body);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var err = await ErrorAsync(res);
        Assert.NotNull(err);
        Assert.Contains(fragment, err);
        Assert.Contains(alt, err);
        var routing = await GetJsonAsync("/api/routing");
        var row = Assert.Single(routing.GetProperty("rules").EnumerateArray()); // the seed table stands untouched
        Assert.Equal("192.168.1.0/24", row.GetProperty("match").GetString());
    }

    [Fact]
    public async Task Routing_Local_Row_After_A_Flow_Row_Is_400_Naming_Its_Index()
    {
        // AC2/#283: the OS carves local routes BEFORE the table ever runs — a local row behind a flow row is a lie,
        // and the save says so, naming the row, byte-identical file, nothing half-saved.
        var put = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"rules":[{"id":"f1","kind":"domain","match":"^mail\\.","action":"gateway","nodeId":"gw-1"},{"id":"l1","kind":"ip","match":"10.0.0.0/8","action":"local"}]}""");
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        var err = await ErrorAsync(put);
        Assert.Contains("rule #2", err);
        Assert.Contains("must come before every flow row", err);
        var routing = await GetJsonAsync("/api/routing");
        Assert.Single(routing.GetProperty("rules").EnumerateArray()); // the seed stands — the rejection saved nothing
    }

    [Fact]
    public async Task Routing_Block_Row_Under_A_Local_Default_Is_400_The_Refusal_Rides_The_Tunnel()
    {
        // AC2/#283: "block" is a refusal the tunnel delivers — with "local" as the default there is no tunnel to ride.
        var put = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"rules":[{"id":"b1","kind":"domain","match":"^bad\\.","action":"block"}],"default":"local"}""");
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        Assert.Contains("needs the tunnel as default", await ErrorAsync(put));
        var routing = await GetJsonAsync("/api/routing");
        Assert.False(routing.TryGetProperty("default", out _)); // the default slot was not half-written either
    }

    [Fact]
    public async Task Routing_Put_Is_200_And_Live_When_The_File_Cannot_Be_Written()
    {
        // #317: routing.json is a mirror — a disk failure never turns an applied change into a 400. A DIRECTORY squatting
        // on the atomic writer's temp name makes every save fail on every OS.
        var squat = _routingPath + ".tmp";
        Directory.CreateDirectory(squat);
        try
        {
            var put = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"transport":"tcp"}""");
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            Assert.Equal("tcp", (await GetJsonAsync("/api/routing")).GetProperty("transport").GetString()); // memory is authoritative
        }
        finally { Directory.Delete(squat, recursive: true); }
    }

    [Theory]
    [InlineData("Local", "local")]
    [InlineData("BLOCK", "block")]
    [InlineData("AUTO", null)] // auto is the absence of the key
    [InlineData("ABCDEF0123456789ABCDEF0123456789", "abcdef0123456789abcdef0123456789")] // node ids are lowercase hex
    public async Task Routing_Put_Stores_The_Default_In_Canonical_Case(string sent, string? stored)
    {
        // #317: the policy and the router compare the gateway words ordinally and the peer directory looks node ids up as
        // given — a "Local" or an uppercase id stored verbatim would never match.
        var put = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: $$"""{"default":"{{sent}}"}""");
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        var routing = await GetJsonAsync("/api/routing");
        Assert.Equal(stored, routing.TryGetProperty("default", out var def) ? def.GetString() : null);
    }

    [Fact]
    public async Task Routing_Put_Folds_A_Row_Node_Id_And_Refuses_LOCAL_Over_A_Block_Row_Like_local()
    {
        // #317: an uppercase hex node id pasted into a row is stored lowercase…
        var put = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"rules":[{"id":"g1","kind":"domain","match":"^mail\\.","action":"gateway","nodeId":"ABCDEF0123456789ABCDEF0123456789"},{"id":"b1","kind":"domain","match":"^bad\\.","action":"block"}]}""");
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var rows = (await GetJsonAsync("/api/routing")).GetProperty("rules").EnumerateArray().ToList();
        Assert.Equal("abcdef0123456789abcdef0123456789", rows[0].GetProperty("nodeId").GetString());

        // …and "LOCAL" IS the local default: over the block row it answers the very 400 "local" does, and stores nothing.
        var lower = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"default":"local"}""");
        var upper = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"default":"LOCAL"}""");
        Assert.Equal(HttpStatusCode.BadRequest, lower.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, upper.StatusCode);
        Assert.Equal(RoutingSettings.BlockNeedsTunnel, await ErrorAsync(lower));
        Assert.Equal(RoutingSettings.BlockNeedsTunnel, await ErrorAsync(upper));
        Assert.False((await GetJsonAsync("/api/routing")).TryGetProperty("default", out _));
    }

    [Theory]
    [InlineData("""{"rules":[{"kind":"ip","match":"1.2.3.0/24","action":"gateway","nodeId":"gw-1"}]}""", "cannot send traffic to a gateway")] // an ip row never steers to a gateway
    [InlineData("""{"rules":[{"kind":"domain","match":"^a\\.","action":"gateway"}]}""", "must name a node id")] // gateway without a node
    [InlineData("""{"rules":[{"kind":"protocol","match":"x","action":"block"}]}""", "kind must be app, domain or ip")] // unknown kind
    [InlineData("""{"rules":[{"kind":"domain","match":"^a\\.","action":"local","nodeId":"gw-1"}]}""", "only a gateway row carries a node id")] // local carrying a node
    public async Task Routing_Row_Matrix_Violations_Are_400_Naming_The_Row(string body, string fragment)
    {
        var put = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: body);
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        Assert.Contains(fragment, await ErrorAsync(put));
    }

    [Fact]
    public async Task Routing_Domain_Rows_Stay_Portable_Where_DNS_Names_Are_Blind()
    {
        // The one table is uniform: no per-kind platform gate beyond the app ones the spec names. Where a host cannot
        // see DNS names at all the domain rows simply never fire — the platform reason still rides /api/state.platform
        // (the lock hint the SPA shows), and the rows save clean.
        await using var blind = new PlatformWeb(new FilterBlindPlatform());

        Assert.Equal(HttpStatusCode.OK, (await blind.PutRoutingAsync("""{"rules":[{"id":"d1","kind":"domain","match":"^mail\\.","action":"block"}]}""")).StatusCode);
        var row = Assert.Single((await blind.GetJsonAsync("/api/routing")).GetProperty("rules").EnumerateArray());
        Assert.Equal("d1", row.GetProperty("id").GetString());

        var platform = (await blind.GetJsonAsync("/api/state")).GetProperty("platform");
        Assert.False(platform.GetProperty("filterDomains").GetBoolean());
        Assert.Equal("the VPN profile resolves nothing observable", platform.GetProperty("filterDomainsReason").GetString());
    }

    /// <summary>An Android-shaped stub (kept from plan internet-filter #161): everything the per-app stub can do, plus the one
    /// voice the old filter needed — DNS-name matching unsupported with a concrete reason (now a state report, not a save gate).</summary>
    private sealed class FilterBlindPlatform : IClientPlatform
    {
        public string Name => "filter-blind";
        public string? FilterDomainsUnsupported => "the VPN profile resolves nothing observable";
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
        public void RemoveDirectRoute(IPAddress destination) { }
        public void RemoveTunnelRoute(IPAddress destination) { }
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => throw new NotSupportedException();
    }

    private async Task<JsonElement> GetJsonAsync(string path)
    {
        using var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, path)).Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    private static async Task<string?> ErrorAsync(HttpResponseMessage res)
    {
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("error").GetString();
    }

    // ---- /api/routing: app rows follow the platform (plan one-routing-table #283 + macos-app-groups) -------------------

    [Fact]
    public async Task Routing_App_Rows_Follow_Platform_Capabilities()
    {
        // A host without per-flow app identity 400s app→block with ITS wording — nothing could enforce the row there.
        await using var android = new PlatformWeb(new AppNodesPlatform("Android has no per-app flow identity yet", MacLocalReason));
        var blocked = await android.PutRoutingAsync("""{"rules":[{"id":"a1","kind":"app","match":"firefox","action":"block"}]}""");
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        Assert.Contains("Android has no per-app flow identity yet", await ErrorAsync(blocked));
        Assert.Contains("flow identity", await ErrorAsync(blocked)); // the refusal explains itself against the row

        // "this device" for an app where the OS cannot reflect it — the exact HostApps wording, rule-numbered.
        var noLocal = await android.PutRoutingAsync("""{"rules":[{"id":"a2","kind":"app","match":"firefox","action":"local"}]}""");
        Assert.Equal(HttpStatusCode.BadRequest, noLocal.StatusCode);
        Assert.Equal("rule #1: “this device” is not available on app-nodes for app rules — kernel routing cannot select apps", await ErrorAsync(noLocal));

        // paths are a per-platform id shape — refused where the platform says no…
        var pathRow = await android.PutRoutingAsync("""{"rules":[{"id":"a3","kind":"app","match":"/usr/bin/tool","action":"gateway","nodeId":"node-a"}]}""");
        Assert.Equal(HttpStatusCode.BadRequest, pathRow.StatusCode);
        Assert.Contains("paths are not supported on this platform", await ErrorAsync(pathRow));

        // …while an assignment (app → gateway) is the ordinary case everywhere per-app works.
        Assert.Equal(HttpStatusCode.OK, (await android.PutRoutingAsync("""{"rules":[{"id":"a4","kind":"app","match":"firefox","action":"gateway","nodeId":"node-a"}]}""")).StatusCode);
        var row = Assert.Single((await android.GetJsonAsync("/api/routing")).GetProperty("rules").EnumerateArray());
        Assert.Equal("node-a", row.GetProperty("nodeId").GetString());
    }

    // ---- /api/routing: the app→block gate (plan refuse-app-block-on-linux #285) --------------------------------------

    private const string KernelSplitBlockReason = IdNet.Client.Linux.LinuxPlatform.KernelSplitBlockReason; // the AC5 wording pin: the test asserts THE platform's sentence, not a copy

    [Fact]
    public async Task Routing_App_Block_On_A_Kernel_Split_Host_Is_400_Naming_The_Reason()
    {
        // AC1/#285: the Linux cgroup-v2 shape — per-app exit nodes work, the data path names no flow — refuses the row nothing
        // could enforce at save, naming the dedicated AppBlockUnsupported reason (AC5 wording pin); the destination-only block
        // rows need no app identity and keep saving.
        await using var gated = new PlatformWeb(new AppNodesPlatform(null, appBlockUnsupported: () => KernelSplitBlockReason));

        var put = await gated.PutRoutingAsync("""{"rules":[{"id":"a1","kind":"app","match":"firefox","action":"block"}]}""");
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        Assert.Equal($"rule #1: {KernelSplitBlockReason}", await ErrorAsync(put));

        var ok = await gated.PutRoutingAsync("""{"rules":[{"id":"i1","kind":"ip","match":"9.9.9.9/32","action":"block"},{"id":"d1","kind":"domain","match":"^bad[.]","action":"block"}]}""");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode); // AC1: ip/domain refusals are unaffected

        var routing = await gated.GetJsonAsync("/api/routing");
        Assert.Equal(KernelSplitBlockReason, routing.GetProperty("appBlockReason").GetString()); // AC3: the reason rides the table's own surface
    }

    [Fact]
    public async Task Routing_App_Block_Keeps_Accepted_Where_Flows_Are_Named_Per_Flow()
    {
        // AC2/#285 split pin: the block gate is DEDICATED — a host with per-app exit nodes off (Android 8–9's exit-node answer)
        // but a per-flow owner lookup that a refusal can aim at (Android's AppBlockUnsupported null) keeps ACCEPTING app→block;
        // the same draft row that the kernel-split host above was 400ed for saves here.
        await using var split = new PlatformWeb(new AppNodesPlatform("choosing an exit node per app needs Android 10 or newer", appBlockUnsupported: () => null));

        var put = await split.PutRoutingAsync("""{"rules":[{"id":"a1","kind":"app","match":"firefox","action":"block"}]}""");
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await split.GetJsonAsync("/api/routing")).GetProperty("appBlockReason").ValueKind);
    }

    [Fact]
    public async Task Routing_Check_Answers_The_Block_Refusal_For_The_Draft()
    {
        // AC4/#285: the dry run never shows the editor an app→block draft the save would 400 — the reason rides that row's error,
        // and the domain block row in the same draft stays clean.
        await using var gated = new PlatformWeb(new AppNodesPlatform(null, appBlockUnsupported: () => KernelSplitBlockReason));

        var check = await gated.CheckRoutingAsync("""{"rules":[{"id":"a1","kind":"app","match":"firefox","action":"block"},{"id":"d1","kind":"domain","match":"^bad[.]","action":"block"}]}""");
        var err = Assert.Single(check.GetProperty("errors").EnumerateArray());
        Assert.Equal(0, err.GetProperty("index").GetInt32());
        Assert.Equal(KernelSplitBlockReason, err.GetProperty("message").GetString());

        var clean = await gated.CheckRoutingAsync("""{"rules":[{"id":"d1","kind":"domain","match":"^bad[.]","action":"block"}]}""");
        Assert.Equal(0, clean.GetProperty("errors").GetArrayLength());
    }

    [Fact]
    public async Task Routing_App_Path_Ids_Are_Normalized_Like_Links_And_Targets()
    {
        // The mac-shaped platform (paths on, an id normalizer): the normalizer runs BEFORE validation, so a link and its
        // target are one app — the second row is the store's duplicate-app rejection — and a missing path 400s with the
        // normalizer's own words, on disk the canonical id.
        static (string? Id, string? Error) Realpath(string id) => id switch
        {
            "/usr/local/bin/tool" => ("/opt/tool/bin/tool", null),
            "/missing" => (null, "app “/missing” does not exist"),
            _ => (id, null),
        };

        await using var mac = new PlatformWeb(new AppNodesPlatform(null, MacLocalReason, appPaths: true, Realpath));
        Assert.Equal(HttpStatusCode.OK, (await mac.PutRoutingAsync(
            """{"rules":[{"id":"a1","kind":"app","match":" /usr/local/bin/tool ","action":"gateway","nodeId":"node-a"},{"id":"a2","kind":"app","match":"com.example.work","action":"gateway","nodeId":"node-a"}]}""")).StatusCode);
        var rows = (await mac.GetJsonAsync("/api/routing")).GetProperty("rules").EnumerateArray().ToList();
        Assert.Equal(["/opt/tool/bin/tool", "com.example.work"], rows.Select(r => r.GetProperty("match").GetString()));
        using (var reloaded = new RoutingSettings(mac.RoutingPath))
        {
            Assert.Equal(["/opt/tool/bin/tool", "com.example.work"], reloaded.Rules.Select(r => r.Match)); // and on disk
        }

        var missing = await mac.PutRoutingAsync("""{"rules":[{"id":"a3","kind":"app","match":"/missing","action":"gateway","nodeId":"node-b"}]}""");
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal("rule #1: app “/missing” does not exist", await ErrorAsync(missing));

        // The link and its target are one app: a second row for the canonical id is the store's duplicate.
        var twice = await mac.PutRoutingAsync(
            """{"rules":[{"id":"a1","kind":"app","match":"/usr/local/bin/tool","action":"gateway","nodeId":"node-a"},{"id":"a2","kind":"app","match":"/opt/tool/bin/tool","action":"gateway","nodeId":"node-b"}]}""");
        Assert.Equal(HttpStatusCode.BadRequest, twice.StatusCode);
        Assert.Contains("already assigned", await ErrorAsync(twice));
    }

    private const string MacLocalReason = "kernel routing cannot select apps";

    // ---- system DNS in GET /api/routing (plan system-dns #167) --------------------------------------------------------

    [Fact]
    public async Task Routing_Get_Reports_Detected_System_Dns()
    {
        // The DNS page shows the machine's current servers and offers the `system` alias — what the platform
        // detects now is what connect-time expansion will dial, through this one field.
        await using var web = new PlatformWeb(new AppNodesPlatform(null,
            systemDns: [new SystemDnsServer("192.168.1.1", "Wi-Fi"), new SystemDnsServer("8.8.8.8", "Wi-Fi")]));

        var sys = (await web.GetJsonAsync("/api/routing")).GetProperty("systemDns");

        Assert.Equal(2, sys.GetArrayLength());
        Assert.Equal("192.168.1.1", sys[0].GetProperty("address").GetString());
        Assert.Equal("Wi-Fi", sys[0].GetProperty("source").GetString());
        Assert.Equal("8.8.8.8", sys[1].GetProperty("address").GetString());
    }

    [Fact]
    public async Task Routing_Get_System_Dns_Is_Honest_Empty_Without_Detection()
    {
        // "Could not detect" is an empty array, never a missing key and never a stale value — the SPA renders the notice without an add button.
        await using var web = new PlatformWeb(new AppNodesPlatform(null));

        var sys = (await web.GetJsonAsync("/api/routing")).GetProperty("systemDns");

        Assert.Equal(JsonValueKind.Array, sys.ValueKind);
        Assert.Equal(0, sys.GetArrayLength());
    }

    [Fact]
    public async Task Routing_Put_Ignores_A_Stored_System_Dns_Key()
    {
        // The key is display-only: PUT never reads it (the ordinary unknown-key contract) — settings stay exactly as they were
        // and the next GET still reports what the PLATFORM sees, not what someone tried to store.
        await using var web = new PlatformWeb(new AppNodesPlatform(null, systemDns: [new SystemDnsServer("192.168.1.1", "Wi-Fi")]));

        var ok = await web.PutRoutingAsync("""{"systemDns":[{"address":"9.9.9.9","source":"injected"}]}""");

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var routing = await web.GetJsonAsync("/api/routing");
        Assert.Equal("system", routing.GetProperty("dnsMode").GetString()); // untouched default
        Assert.Equal(["cloudflare", "google", "adguard"], routing.GetProperty("dnsProviders").EnumerateArray().Select(e => e.GetString()));
        var sys = routing.GetProperty("systemDns");
        Assert.Equal("192.168.1.1", sys[0].GetProperty("address").GetString()); // the platform's answer — the injected one never landed
        Assert.Equal(1, sys.GetArrayLength());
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

        public async Task<JsonElement> CheckRoutingAsync(string rawBody)
        {
            var res = await SendAsync(HttpMethod.Post, "/api/routing/check", rawBody);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            return doc.RootElement.Clone();
        }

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
    /// device", path ids and the app-id normalizer (plan macos-app-groups, default = the interface defaults); the dedicated block
    /// gate (plan refuse-app-block-on-linux #285 — when the callback is not given the interface default mirrors the exit-node gate,
    /// the callback says what the block gate answers on its own); the system-DNS detection answer (plan system-dns #167, default =
    /// the interface default "cannot know"); nothing here connects, so every kernel-touching member refuses.</summary>
    private sealed class AppNodesPlatform(string? appExitNodesUnsupported, string? appLocalUnsupported = null, bool appPaths = false,
        Func<string, (string? Id, string? Error)>? normalizeAppId = null, IReadOnlyList<SystemDnsServer>? systemDns = null,
        Func<string?>? appBlockUnsupported = null) : IClientPlatform
    {
        public string Name => "app-nodes";
        public string? AppExitNodesUnsupported => appExitNodesUnsupported;
        public string? AppBlockUnsupported => appBlockUnsupported is not null ? appBlockUnsupported()
            : AppExitNodesUnsupported is { } noFlow ? $"{noFlow} — and a “block” row for an app needs exactly that flow identity" : null; // mirrors the interface default verbatim (plan refuse-app-block-on-linux #285) — the callback answers the gate on its own
        public string? AppLocalUnsupported => appLocalUnsupported;
        public bool AppPaths => appPaths;
        public (string? Id, string? Error) NormalizeAppId(string id) => normalizeAppId?.Invoke(id) ?? (id, null);
        public IReadOnlyList<SystemDnsServer> DetectSystemDns() => systemDns ?? [];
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
        public void RemoveDirectRoute(IPAddress destination) { }
        public void RemoveTunnelRoute(IPAddress destination) { }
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
    public async Task Routing_Check_Valid_Rows_Have_No_Errors_And_No_Match_Without_A_Probe()
    {
        var root = await CheckAsync("""{"rules":[{"id":"l1","kind":"ip","match":"10.0.0.0/8","action":"local"},{"id":"d1","kind":"domain","match":"(?:^|[.])youtube[.]com$","action":"gateway","nodeId":"gw-ru"}]}""");
        Assert.Equal(0, root.GetProperty("errors").GetArrayLength());
        Assert.False(root.TryGetProperty("match", out _)); // match only when a probe is given (nulls ride off the wire)
    }

    [Fact]
    public async Task Routing_Check_Reports_A_Bad_Matcher_At_Its_Index_With_The_Store_Message()
    {
        var root = await CheckAsync("""{"rules":[{"kind":"domain","match":"ok[.]","action":"gateway","nodeId":"gw-1"},{"kind":"domain","match":"(","action":"gateway","nodeId":"gw-2"},{"kind":"domain","match":"   ","action":"gateway","nodeId":"gw-3"}]}""");
        var errors = root.GetProperty("errors").EnumerateArray().ToList();
        Assert.Equal(2, errors.Count); // the scan reports EVERY row, not just the first — the editor paints them all
        Assert.Equal(1, errors[0].GetProperty("index").GetInt32());
        Assert.Equal(RoutingSettings.ValidatePattern("("), errors[0].GetProperty("message").GetString()); // the shared validator, verbatim
        Assert.StartsWith("bad regex '('", errors[0].GetProperty("message").GetString());
        Assert.Equal(2, errors[1].GetProperty("index").GetInt32()); // whitespace-only is rejected like the save path does
        Assert.Equal("the match must not be empty", errors[1].GetProperty("message").GetString());

        // …and the save path reports the same text, prefixed with the 1-based rule number.
        var put = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"rules":[{"kind":"domain","match":"ok[.]","action":"gateway","nodeId":"gw-1"},{"kind":"domain","match":"(","action":"gateway","nodeId":"gw-2"}]}""");
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        Assert.Contains("rule #2: " + RoutingSettings.ValidatePattern("("), await put.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Routing_Check_Accepts_Dotnet_Only_Constructs()
    {
        var root = await CheckAsync("""{"rules":[{"kind":"domain","match":"(?>abc)","action":"gateway","nodeId":"gw-1"}]}""");
        Assert.Equal(0, root.GetProperty("errors").GetArrayLength());
    }

    [Fact]
    public async Task Routing_Check_First_Winning_Row_Answers_The_Probe_With_Its_Index()
    {
        // row #0 is invalid (never matches), row #1 matches first, row #2 would too; the default answers what no row hits.
        var root = await CheckAsync("""{"rules":[{"kind":"domain","match":"(","action":"gateway","nodeId":"gw-bad"},{"kind":"domain","match":"youtube[.]com$","action":"gateway","nodeId":"gw-ru"},{"kind":"domain","match":"youtube","action":"gateway","nodeId":"gw-2"},{"kind":"domain","match":"^mail[.]","action":"gateway","nodeId":"gw-x"}],"default":"gw-def","domain":"www.youtube.com"}""");
        Assert.Equal(1, root.GetProperty("errors").GetArrayLength());
        var match = root.GetProperty("match");
        Assert.Equal(1, match.GetProperty("rowIndex").GetInt32());
        Assert.Equal("gateway", match.GetProperty("action").GetString());
        Assert.Equal("gw-ru", match.GetProperty("nodeId").GetString());

        // the Default answers as a row-less decision: same action shape, rowIndex null.
        var fell = await CheckAsync("""{"rules":[{"kind":"domain","match":"youtube[.]com$","action":"gateway","nodeId":"gw-ru"}],"default":"gw-def","domain":"example.org"}""");
        var fall = fell.GetProperty("match");
        Assert.Equal("gateway", fall.GetProperty("action").GetString());
        Assert.Equal("gw-def", fall.GetProperty("nodeId").GetString());
        Assert.Equal(JsonValueKind.Null, fall.GetProperty("rowIndex").ValueKind);

        // no row, no default → "auto": the ordinary exit pick.
        var auto = await CheckAsync("""{"rules":[],"domain":"example.org"}""");
        Assert.Equal("auto", auto.GetProperty("match").GetProperty("action").GetString());

        // an app probe answers app rows only, an ip probe answers ip rows only — kinds never cross.
        var app = await CheckAsync("""{"rules":[{"kind":"app","match":"firefox","action":"block"},{"kind":"domain","match":"^f[.]","action":"gateway","nodeId":"gw"}],"app":"firefox"}""");
        Assert.Equal(0, app.GetProperty("match").GetProperty("rowIndex").GetInt32());
        Assert.Equal("block", app.GetProperty("match").GetProperty("action").GetString());
        var ipOnly = await CheckAsync("""{"rules":[{"kind":"ip","match":"198.51.100.0/24","action":"local"},{"kind":"ip","match":"9.9.9.9/32","action":"block"}],"ip":"198.51.100.5"}""");
        Assert.Equal("local", ipOnly.GetProperty("match").GetProperty("action").GetString());
        var ip2 = await CheckAsync("""{"rules":[{"kind":"ip","match":"198.51.100.0/24","action":"local"},{"kind":"ip","match":"9.9.9.9/32","action":"block"}],"ip":"9.9.9.9"}""");
        Assert.Equal(1, ip2.GetProperty("match").GetProperty("rowIndex").GetInt32());
        var blindDomainProbe = await CheckAsync("""{"rules":[{"kind":"ip","match":"10.0.0.0/8","action":"local"}],"domain":"example.org"}""");
        Assert.Equal("auto", blindDomainProbe.GetProperty("match").GetProperty("action").GetString()); // an ip row never answers a name probe

        // nothing was persisted — the draft never touched the store.
        Assert.Single((await GetJsonAsync("/api/routing")).GetProperty("rules").EnumerateArray());
    }

    [Fact]
    public async Task Routing_Check_Disabled_Rows_Never_Answer_And_The_Stateful_Laws_Report()
    {
        // A disabled row is skipped — the next match wins, index and all.
        var root = await CheckAsync("""{"rules":[{"id":"b1","kind":"domain","match":"^youtube","action":"block","enabled":false},{"id":"g1","kind":"domain","match":"^youtube","action":"gateway","nodeId":"gw-on"}],"domain":"youtube.com"}""");
        Assert.Equal(0, root.GetProperty("errors").GetArrayLength());
        Assert.Equal(1, root.GetProperty("match").GetProperty("rowIndex").GetInt32());

        // The ordering law and the block-default law are answered against the DRAFT, per row — same as the save would.
        var off = await CheckAsync("""{"rules":[{"id":"f1","kind":"domain","match":"^a\\.","action":"gateway","nodeId":"gw-1"},{"id":"l1","kind":"ip","match":"10.0.0.0/8","action":"local"}]}""");
        Assert.Equal(1, Assert.Single(off.GetProperty("errors").EnumerateArray()).GetProperty("index").GetInt32());
        var block = await CheckAsync("""{"rules":[{"id":"b1","kind":"domain","match":"^bad\\.","action":"block"}],"default":"local"}""");
        Assert.Contains("needs the tunnel as default", Assert.Single(block.GetProperty("errors").EnumerateArray()).GetProperty("message").GetString());
        var dups = await CheckAsync("""{"rules":[{"id":"x","kind":"domain","match":"^a\\.","action":"block"},{"id":"x","kind":"domain","match":"^b\\.","action":"block"}]}""");
        Assert.Contains("unique", Assert.Single(dups.GetProperty("errors").EnumerateArray()).GetProperty("message").GetString());

        // A bad probe IP is reported with index -1 — it names no row.
        var badIp = await CheckAsync("""{"rules":[],"ip":"not-an-ip"}""");
        var bad = Assert.Single(badIp.GetProperty("errors").EnumerateArray());
        Assert.Equal(-1, bad.GetProperty("index").GetInt32());
        Assert.Contains("'not-an-ip' is not an IP address", bad.GetProperty("message").GetString());
        Assert.False(badIp.TryGetProperty("match", out _));
    }

    [Fact]
    public async Task Routing_Check_Reads_The_Draft_Default_As_The_Save_Stores_It()
    {
        // #317: "LOCAL" is the local default in the dry run too — the block-row error the save would answer, and an
        // unmatched probe falls to "this device", never to a gateway named "LOCAL".
        var root = await CheckAsync("""{"rules":[{"id":"b1","kind":"domain","match":"^bad\\.","action":"block"}],"default":"LOCAL","domain":"x"}""");
        var err = Assert.Single(root.GetProperty("errors").EnumerateArray());
        Assert.Equal(0, err.GetProperty("index").GetInt32());
        Assert.Equal(RoutingSettings.BlockNeedsTunnel, err.GetProperty("message").GetString());

        var match = root.GetProperty("match");
        Assert.Equal("local", match.GetProperty("action").GetString());
        Assert.Equal(JsonValueKind.Null, match.GetProperty("nodeId").ValueKind);
        Assert.Equal(JsonValueKind.Null, match.GetProperty("rowIndex").ValueKind);

        // …and a draft gateway row's uppercase-hex node id answers in the lowercase the save stores it as.
        var hex = await CheckAsync("""{"rules":[{"id":"g1","kind":"domain","match":"^x$","action":"gateway","nodeId":"ABCDEF0123"}],"domain":"x"}""");
        Assert.Empty(hex.GetProperty("errors").EnumerateArray());
        var hexMatch = hex.GetProperty("match");
        Assert.Equal("gateway", hexMatch.GetProperty("action").GetString());
        Assert.Equal(0, hexMatch.GetProperty("rowIndex").GetInt32());
        Assert.Equal("abcdef0123", hexMatch.GetProperty("nodeId").GetString());
    }

    [Fact]
    public async Task Routing_Check_Reports_A_Double_Assigned_App_At_Its_Second_Row()
    {
        // One row per app is a SAVE law; the dry run answers it too, so the editor never learns it only on Save (plan one-routing-table #283).
        // (Rows steer to a node, not refuse: this host's dedicated block gate (plan refuse-app-block-on-linux #285) would add its own
        // error per row and hide the law under proof — the block refusal has a proof of its own below.)
        var draft = """{"rules":[{"id":"a1","kind":"app","match":"firefox","action":"gateway","nodeId":"gw-1"},{"id":"a2","kind":"app","match":"firefox","action":"gateway","nodeId":"gw-1"}]}""";
        var root = await CheckAsync(draft);
        var err = Assert.Single(root.GetProperty("errors").EnumerateArray());
        Assert.Equal(1, err.GetProperty("index").GetInt32());
        Assert.Equal("app “firefox” is already assigned — one row per app", err.GetProperty("message").GetString());

        // …word-for-word the message the save itself answers this table with (the store's law, shared verbatim).
        var save = RoutingSettings.Validate(
        [
            new RoutingSettings.RuleRecord("a1", "app", "firefox", "block"),
            new RoutingSettings.RuleRecord("a2", "app", "firefox", "block"),
        ], null);
        Assert.Equal("rule #2: app “firefox” is already assigned — one row per app", save);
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
            Assert.Equal(["cloudflare", "google", "adguard"], doc.RootElement.GetProperty("dnsProviders").EnumerateArray().Select(e => e.GetString())); // the ordered chain, always an array (plan dns-doh-failover-cache)
        }

        // present sets both slots (the Routing page's DNS save shape)… "tunnel-doh" is a removed name now (plan
        // dns-two-mode-unification), so a valid one carries the round trip instead. The list REPLACES in order.
        var put = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dnsMode":"dns-forwarding","dnsProviders":["google","https://dns.example/dns-query"]}""");
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("dns-forwarding", doc.RootElement.GetProperty("dnsMode").GetString());
            Assert.Equal(["google", "https://dns.example/dns-query"], doc.RootElement.GetProperty("dnsProviders").EnumerateArray().Select(e => e.GetString()));
        }

        // …an absent slot keeps the stored choice — another section's save cannot wipe it…
        var keep = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"rules":[{"id":"l1","kind":"ip","match":"10.0.0.0/8","action":"local"}]}""");
        Assert.Equal(HttpStatusCode.OK, keep.StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("dns-forwarding", doc.RootElement.GetProperty("dnsMode").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("dnsProviders").GetArrayLength());
        }

        // …an EMPTY chain is a legal configured choice…
        var cleared = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dnsProviders":[]}""");
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("dnsProviders").GetArrayLength());
        }

        // …and an unknown mode or unresolvable provider is a 400 that leaves nothing half-saved
        var badMode = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dnsMode":"split"}""");
        Assert.Equal(HttpStatusCode.BadRequest, badMode.StatusCode);
        Assert.Contains("unknown DNS mode", await badMode.Content.ReadAsStringAsync());
        var badProvider = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dnsProviders":["google","ftp://nope/"]}""");
        Assert.Equal(HttpStatusCode.BadRequest, badProvider.StatusCode);
        Assert.Contains("unknown DNS forwarder 'ftp://nope/'", await badProvider.Content.ReadAsStringAsync());
        var badShape = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dnsProviders":"google"}""");
        Assert.Equal(HttpStatusCode.BadRequest, badShape.StatusCode);
        Assert.Contains("dnsProviders must be an array", await badShape.Content.ReadAsStringAsync());
        var badItem = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dnsProviders":["google",7]}""");
        Assert.Equal(HttpStatusCode.BadRequest, badItem.StatusCode);
        Assert.Contains("must be a string", await badItem.Content.ReadAsStringAsync());
        // the RETIRED scalar key is refused BY NAME (deliberate deviation from ignore-unknown-keys, plan dns-doh-failover-cache)
        var retired = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dohProvider":"google"}""");
        Assert.Equal(HttpStatusCode.BadRequest, retired.StatusCode);
        Assert.Contains("dohProvider is retired", await retired.Content.ReadAsStringAsync());
        var retiredList = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dohProviders":["google"]}""");
        Assert.Equal(HttpStatusCode.BadRequest, retiredList.StatusCode);
        Assert.Contains("dohProviders is retired — send dnsProviders", await retiredList.Content.ReadAsStringAsync());
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("dns-forwarding", doc.RootElement.GetProperty("dnsMode").GetString()); // the rejected PUTs changed nothing…
            Assert.Equal(0, doc.RootElement.GetProperty("dnsProviders").GetArrayLength()); // …the empty chain from the last good PUT stands
        }

        // dns-forwarding #135: a plain IPv4 entry is a legal member of the chain…
        var plainOk = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dnsProviders":["192.168.1.1","cloudflare"]}""");
        Assert.Equal(HttpStatusCode.OK, plainOk.StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal(["192.168.1.1", "cloudflare"], doc.RootElement.GetProperty("dnsProviders").EnumerateArray().Select(e => e.GetString()));
        }

        // …a hostname is not, and the 400 quotes the entry (nothing half-saved — the good chain stands)
        var hostEntry = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dnsProviders":["dns.example.com"]}""");
        Assert.Equal(HttpStatusCode.BadRequest, hostEntry.StatusCode);
        Assert.Contains("unknown DNS forwarder 'dns.example.com'", await hostEntry.Content.ReadAsStringAsync());

        // …and the `system` alias (#167) is a legal storable entry over the API, while a near-miss name is refused
        // with the shared grammar wording (the alias listed among the accepted forms)
        var aliasOk = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dnsProviders":["system","cloudflare"]}""");
        Assert.Equal(HttpStatusCode.OK, aliasOk.StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal(["system", "cloudflare"], doc.RootElement.GetProperty("dnsProviders").EnumerateArray().Select(e => e.GetString()));
        }

        var aliasTypo = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dnsProviders":["systemx"]}""");
        Assert.Equal(HttpStatusCode.BadRequest, aliasTypo.StatusCode);
        Assert.Contains("unknown DNS forwarder 'systemx' — use cloudflare, google, adguard, system, an https URL (http only for a LAN/private address) or an IPv4 address (optionally with :port)", await aliasTypo.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Routing_Dns_PlainHttp_Entries_Only_For_Private_Destinations() // plan #221
    {
        // a baseline chain to protect — so the 400s below prove nothing was saved
        var baseline = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dnsProviders":["cloudflare"]}""");
        Assert.Equal(HttpStatusCode.OK, baseline.StatusCode);

        // cleartext DoH to a public destination is refused with the shared wording, public IP literal and hostname alike
        var publicIp = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dnsProviders":["http://203.0.113.53/dns-query"]}""");
        Assert.Equal(HttpStatusCode.BadRequest, publicIp.StatusCode);
        Assert.Contains("unknown DNS forwarder 'http://203.0.113.53/dns-query' — use cloudflare, google, adguard, system, an https URL (http only for a LAN/private address) or an IPv4 address (optionally with :port)", await publicIp.Content.ReadAsStringAsync());
        var publicName = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dnsProviders":["cloudflare","http://doh.example/dns-query"]}""");
        Assert.Equal(HttpStatusCode.BadRequest, publicName.StatusCode);
        Assert.Contains("unknown DNS forwarder 'http://doh.example/dns-query'", await publicName.Content.ReadAsStringAsync());
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal(["cloudflare"], doc.RootElement.GetProperty("dnsProviders").EnumerateArray().Select(e => e.GetString())); // the rejected PUTs left the store untouched
        }

        // the LAN/overlay/loopback cleartext cases are accepted end-to-end (grammar → settings → API) and stored verbatim,
        // in order — the engine dials them through the unchanged #135 DoH path
        var lan = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dnsProviders":["http://192.168.1.10:8053/dns-query","http://100.64.0.1/dns-query","http://localhost:8053/dns-query"]}""");
        Assert.Equal(HttpStatusCode.OK, lan.StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal(["http://192.168.1.10:8053/dns-query", "http://100.64.0.1/dns-query", "http://localhost:8053/dns-query"], doc.RootElement.GetProperty("dnsProviders").EnumerateArray().Select(e => e.GetString()));
        }

        // every already-accepted form passes untouched: an https URL to that very public address, presets, the alias, plain IPv4[:port]
        var unchanged = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dnsProviders":["https://203.0.113.53/dns-query","adguard","system","192.168.1.1:5300"]}""");
        Assert.Equal(HttpStatusCode.OK, unchanged.StatusCode);
    }

    [Fact]
    public async Task Routing_Dns_System_Mode_Roundtrips() // plan client-dns-system-mode
    {
        var put = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dnsMode":"system"}""");
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("system", doc.RootElement.GetProperty("dnsMode").GetString());
            Assert.Equal(["cloudflare", "google", "adguard"], doc.RootElement.GetProperty("dnsProviders").EnumerateArray().Select(e => e.GetString())); // the provider slot is untouched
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
        Assert.Contains("unknown DNS mode 'gateway' — use dns-forwarding or system", await gateway.Content.ReadAsStringAsync());

        var tunnelDoh = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"dnsMode":"tunnel-doh"}""");
        Assert.Equal(HttpStatusCode.BadRequest, tunnelDoh.StatusCode);
        Assert.Contains("use dns-forwarding or system", await tunnelDoh.Content.ReadAsStringAsync());

        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("system", doc.RootElement.GetProperty("dnsMode").GetString()); // the rejected PUTs changed nothing
        }
    }

    // ---- /api/routing: the retired route-mode keys (plan route-mode-selector, since removed) ----

    [Fact]
    public async Task Routing_Answers_No_Mode_Field_And_A_Mode_Key_On_Put_Changes_Nothing()
    {
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.False(doc.RootElement.TryGetProperty("routeMode", out _)); // routing mode is gone: no key at all…
            Assert.False(doc.RootElement.TryGetProperty("fullTunnel", out _)); // …and never a second spelling of it
        }

        // A body still carrying the key is answered 200 and the key lands NOWHERE — it is ignored like any unknown field.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"routeMode":"mesh","dnsMode":"system"}""")).StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.False(doc.RootElement.TryGetProperty("routeMode", out _));
            Assert.Equal("system", doc.RootElement.GetProperty("dnsMode").GetString()); // the body's other slots DID land
        }
        Assert.False(File.ReadAllText(_routingPath).Contains("RouteMode", StringComparison.Ordinal)); // and the store never learns the key
    }

    [Fact]
    public async Task Routing_A_FullTunnel_Key_Is_Not_Part_Of_The_Contract_And_Changes_Nothing()
    {
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"fullTunnel":false,"routeMode":"mesh"}""")).StatusCode);
        Assert.False(File.Exists(_routingPath) && File.ReadAllText(_routingPath).Contains("FullTunnel", StringComparison.Ordinal)); // a body of only retired keys never even writes them
        Assert.False(File.Exists(_routingPath) && File.ReadAllText(_routingPath).Contains("RouteMode", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Routing_Default_Null_Is_Auto_Local_Is_This_Device_And_A_Node_Id_Is_That_Node()
    {
        async Task<string?> DefaultAsync()
        {
            using var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync());
            // the web serializer omits nulls: no key = auto
            return doc.RootElement.TryGetProperty("default", out var d) ? d.GetString() : null;
        }

        Assert.Null(await DefaultAsync()); // missing = auto
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"default":"local"}""")).StatusCode);
        Assert.Equal("local", await DefaultAsync()); // this device — the leak-guard's yield
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"default":"node-a"}""")).StatusCode);
        Assert.Equal("node-a", await DefaultAsync());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"default":null}""")).StatusCode);
        Assert.Null(await DefaultAsync()); // null clears back to auto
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
        var keep = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"rules":[{"id":"l1","kind":"ip","match":"10.8.0.0/16","action":"local"}]}""");
        Assert.Equal(HttpStatusCode.OK, keep.StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("tcp", doc.RootElement.GetProperty("transport").GetString());
        }

        // …an unknown value or a wrong type is a 400 that saves NOTHING — not even the body's other valid slots
        var bad = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"rules":[{"id":"l2","kind":"ip","match":"10.9.0.0/16","action":"local"}],"transport":"quic"}""");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("unknown transport", await bad.Content.ReadAsStringAsync());
        var wrongType = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"transport":1}""");
        Assert.Equal(HttpStatusCode.BadRequest, wrongType.StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("tcp", doc.RootElement.GetProperty("transport").GetString());
            Assert.Equal(["10.8.0.0/16"], doc.RootElement.GetProperty("rules").EnumerateArray().Select(e => e.GetProperty("match").GetString()!).ToArray()); // the 400 saved nothing, not even the body's other slots
        }

        // …and switching back to udp lands as udp
        var udp = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"transport":"udp"}""");
        Assert.Equal(HttpStatusCode.OK, udp.StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("udp", doc.RootElement.GetProperty("transport").GetString());
        }
    }

    // ---- /api/routing: the retired advertisedSubnets key (#180) ----------------------------------

    [Fact]
    public async Task Routing_AdvertisedSubnets_Is_An_Unknown_Key_Put_Ignores_It_And_Other_Slots_Merge()
    {
        // Issue #180 AC3: no compat shim — the key is an ordinary unknown key. The PUT answers 200, saves the OTHER slots,
        // writes nothing of the advertised list, and the GET no longer carries the key at all.
        var res = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"advertisedSubnets":["192.168.50.0/24"],"rules":[{"id":"l1","kind":"ip","match":"10.9.0.0/16","action":"local"}]}""");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var doc = await GetJsonAsync("/api/routing");
        Assert.False(doc.TryGetProperty("advertisedSubnets", out _)); // gone from the contract
        Assert.Equal(["10.9.0.0/16"], doc.GetProperty("rules").EnumerateArray().Select(e => e.GetProperty("match").GetString()!).ToArray()); // the other slot merged

        Assert.DoesNotContain("AdvertisedSubnets", File.ReadAllText(_routingPath)); // and nothing of it reached disk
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
