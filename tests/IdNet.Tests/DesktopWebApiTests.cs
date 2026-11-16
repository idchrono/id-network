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
        _app = new DesktopApp(_profilesPath, accessRulesPath: _accessRulesPath, routingPath: _routingPath, portForwardsPath: _portForwardsPath, updateSettingsPath: tmp + "-update-settings.json");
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
            Assert.Equal(NodeKeyHex, p.GetProperty("nodeKeyHex").GetString());
            Assert.Equal("work", p.GetProperty("network").GetString());
            id = p.GetProperty("id").GetString()!;
        }

        var list = await SendAsync(HttpMethod.Get, "/api/profiles");
        using var ldoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        Assert.Equal(id, ldoc.RootElement.GetProperty("activeId").GetString());
    }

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

    // ---- /api/routing: exit-node rules — static per-gateway sections (plan static-exit-node-groups) -------------------

    [Fact]
    public async Task Routing_Rules_Roundtrip_Over_Http()
    {
        // the full UI-shaped save: default pick + two rules naming their gateways directly (wire format — `default` is a C# keyword)
        var put = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"default":"gw-def","rules":[{"pattern":"(?:^|.)youtube\\.com$","gateway":"gw-ru"},{"pattern":"mail\\.","gateway":"gw-x"}]}}""");
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        using var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync());
        var en = doc.RootElement.GetProperty("exitNodes");
        Assert.Equal("gw-def", en.GetProperty("default").GetString()); // camelCase over the wire…
        var rules = en.GetProperty("rules").EnumerateArray().ToList();
        Assert.Equal(2, rules.Count);
        Assert.Equal("gw-ru", rules[0].GetProperty("gateway").GetString()); // each rule names its gateway — the static section it belongs to
        Assert.False(rules[0].TryGetProperty("group", out _));              // no membership key survives on the wire
        Assert.Equal(0, en.GetProperty("domainOff").GetArrayLength());      // the off-lists and apps always serialize (even empty)
        Assert.Equal(0, en.GetProperty("appOff").GetArrayLength());
        Assert.Equal(0, en.GetProperty("apps").GetArrayLength());

        // a rule without a gateway is REJECTED on save (400, nothing persisted):
        var noGateway = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"rules":[{"pattern":"news[.]","gateway":"  "}]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, noGateway.StatusCode);
        Assert.Contains("the gateway must be a non-empty node id", await noGateway.Content.ReadAsStringAsync());

        // a rules-only PUT — no default key — must keep the stored pick: absent = keep, per slot
        var put2 = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"rules":[{"pattern":"news[.]","gateway":"gw-n"}]}}""");
        Assert.Equal(HttpStatusCode.OK, put2.StatusCode);
        using var doc2 = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync());
        var en2 = doc2.RootElement.GetProperty("exitNodes");
        Assert.Equal("gw-def", en2.GetProperty("default").GetString()); // the absent default key did not clear the pick…
        Assert.Single(en2.GetProperty("rules").EnumerateArray());       // …and the rules replaced wholesale

        // explicit values DO change things: null clears the pick, [] clears the rules — the tri-state is deliberate
        var cleared = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"default":null,"rules":[]}}""");
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        using var doc3 = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync());
        var en3 = doc3.RootElement.GetProperty("exitNodes");
        Assert.False(en3.TryGetProperty("default", out _)); // a null pick omits the key…
        Assert.Equal(0, en3.GetProperty("rules").GetArrayLength()); // …and an explicit empty list clears the rules
    }

    [Fact]
    public async Task Routing_Bad_Rules_And_Off_Lists_Are_400_And_Nothing_Is_Half_Saved()
    {
        // a bad regex is rejected with the store's message…
        var bad = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"rules":[{"pattern":"x[.]","gateway":"gw-x"},{"pattern":"(","gateway":"gw-y"}]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("rule #2: bad regex", await bad.Content.ReadAsStringAsync());

        // an off-list that is not an array of gateway id strings is a 400 too — the shape is checked before any write
        var notArray = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"domainOff":"gw-1"}}""");
        Assert.Equal(HttpStatusCode.BadRequest, notArray.StatusCode);
        Assert.Equal("exitNodes.domainOff must be an array of gateway ids", await ErrorAsync(notArray));

        var badElement = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"appOff":["gw-1",5]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, badElement.StatusCode);
        Assert.Equal("exitNodes.appOff[1] must be a gateway id string", await ErrorAsync(badElement));

        // and none of the rejected PUTs persisted anything (validation runs on the merged result before any write)
        using var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync());
        var en = doc.RootElement.GetProperty("exitNodes");
        Assert.Equal(0, en.GetProperty("rules").GetArrayLength());
        Assert.Equal(0, en.GetProperty("domainOff").GetArrayLength());
        Assert.Equal(0, en.GetProperty("appOff").GetArrayLength());

        // a domainOff-only save DOES apply — the partial path is not just for rejections: it lands and keeps what was stored
        var ok = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"rules":[{"pattern":"x[.]","gateway":"gw-x"}],"domainOff":["gw-1",""]}}""");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        using var doc2 = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync());
        var en2 = doc2.RootElement.GetProperty("exitNodes");
        Assert.Equal(new[] { "gw-1", "" }, en2.GetProperty("domainOff").EnumerateArray().Select(e => e.GetString())); // "" (follow-target) round-trips
        Assert.Single(en2.GetProperty("rules").EnumerateArray()); // …sent alongside, in the same write
    }

    // ---- /api/routing: the internet filter (plan internet-filter #161) --------------------------------------------------

    [Fact]
    public async Task Internet_Filter_Roundtrips_Set_Keeps_Absent_Keys_And_Clears()
    {
        // GET always emits the slot — off with empty lists when the block is unset…
        var fresh = await GetJsonAsync("/api/routing");
        var slot = fresh.GetProperty("internetFilter");
        Assert.Equal("off", slot.GetProperty("mode").GetString());
        Assert.Equal(0, slot.GetProperty("domains").GetArrayLength());
        Assert.Equal(0, slot.GetProperty("cidrs").GetArrayLength());

        // …a full set round-trips, CIDRs canonicalized…
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"internetFilter":{"mode":"whitelist","domains":[" ^mail\\. "],"cidrs":["203.0.113.7/24","203.0.113.0/24"]}}""")).StatusCode);
        var set = (await GetJsonAsync("/api/routing")).GetProperty("internetFilter");
        Assert.Equal("whitelist", set.GetProperty("mode").GetString());
        Assert.Equal(new[] { @"^mail\." }, set.GetProperty("domains").EnumerateArray().Select(d => d.GetString()));
        Assert.Equal(new[] { "203.0.113.0/24" }, set.GetProperty("cidrs").EnumerateArray().Select(c => c.GetString())); // duplicates collapse, host bits masked — the store's canonical form

        // …a partial PUT keeps the absent keys…
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"internetFilter":{"cidrs":["198.51.100.0/24"]}}""")).StatusCode);
        var partial = (await GetJsonAsync("/api/routing")).GetProperty("internetFilter");
        Assert.Equal("whitelist", partial.GetProperty("mode").GetString());
        Assert.Equal(new[] { @"^mail\." }, partial.GetProperty("domains").EnumerateArray().Select(d => d.GetString()));
        Assert.Equal(new[] { "198.51.100.0/24" }, partial.GetProperty("cidrs").EnumerateArray().Select(c => c.GetString()));

        // …an empty list clears just its own list…
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"internetFilter":{"domains":[]}}""")).StatusCode);
        var cleared = (await GetJsonAsync("/api/routing")).GetProperty("internetFilter");
        Assert.Equal("whitelist", cleared.GetProperty("mode").GetString());
        Assert.Equal(0, cleared.GetProperty("domains").GetArrayLength());
        Assert.Equal(1, cleared.GetProperty("cidrs").GetArrayLength());

        // …and mode "off" clears the whole block (the lists ride the block, not a hidden shelf).
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"internetFilter":{"mode":"off"}}""")).StatusCode);
        var off = (await GetJsonAsync("/api/routing")).GetProperty("internetFilter");
        Assert.Equal("off", off.GetProperty("mode").GetString());
        Assert.Equal(0, off.GetProperty("domains").GetArrayLength());
        Assert.Equal(0, off.GetProperty("cidrs").GetArrayLength());
    }

    [Fact]
    public async Task Internet_Filter_Bad_Entry_Is_400_Naming_It_And_Nothing_Is_Stored()
    {
        var badRegex = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"internetFilter":{"mode":"blacklist","domains":["ok[.]","("],"cidrs":["8.8.8.8/32"]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, badRegex.StatusCode);
        Assert.Contains("domain #2: ", await badRegex.Content.ReadAsStringAsync()); // the store's per-entry wording, 1-based

        var badCidr = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"internetFilter":{"mode":"blacklist","domains":[],"cidrs":["203.0.113.0/33"]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, badCidr.StatusCode);
        Assert.Contains("cidr #1: ", await badCidr.Content.ReadAsStringAsync());

        var badMode = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"internetFilter":{"mode":"everything"}}""");
        Assert.Equal(HttpStatusCode.BadRequest, badMode.StatusCode);
        Assert.Contains("unknown internet-filter mode 'everything'", await badMode.Content.ReadAsStringAsync());

        var notObject = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"internetFilter":"blacklist"}""");
        Assert.Equal(HttpStatusCode.BadRequest, notObject.StatusCode);

        // none of it stored anything:
        var slot = (await GetJsonAsync("/api/routing")).GetProperty("internetFilter");
        Assert.Equal("off", slot.GetProperty("mode").GetString());
        Assert.Equal(0, slot.GetProperty("domains").GetArrayLength());
    }

    [Fact]
    public async Task Internet_Filter_Check_Dry_Run_Reports_Errors_And_Draft_Verdicts()
    {
        // A draft is validated with the save path's rules — per-entry errors in filterErrors…
        var bad = await CheckAsync("""{"internetFilter":{"mode":"whitelist","domains":["^mail\\.","("],"cidrs":["1.1.1.1/33"]}}""");
        var errors = bad.GetProperty("filterErrors").EnumerateArray().ToList();
        Assert.Single(errors); // the first error stops the scan, like the save path
        Assert.Equal("domains", errors[0].GetProperty("field").GetString());
        Assert.Equal(1, errors[0].GetProperty("index").GetInt32());
        Assert.StartsWith("domain #2: ", errors[0].GetProperty("message").GetString());

        // …and a good draft answers the verdict for a test domain or IP — the spec's whitelist example: the listed domain
        // allows, everything else blocks; the CIDR side judges with no DNS at all.
        var draft = """{"internetFilter":{"mode":"whitelist","domains":["^bad\\."],"cidrs":["198.51.100.0/24"]},""";
        Assert.Equal("allow", (await CheckAsync(draft + """ "domain":"bad.example"}""")).GetProperty("internetFilter").GetProperty("verdict").GetString());
        Assert.Equal("block", (await CheckAsync(draft + """ "domain":"good.example"}""")).GetProperty("internetFilter").GetProperty("verdict").GetString());
        Assert.Equal("allow", (await CheckAsync(draft + """ "ip":"198.51.100.5"}""")).GetProperty("internetFilter").GetProperty("verdict").GetString()); // a listed CIDR allows with no DNS at all
        Assert.Equal("block", (await CheckAsync(draft + """ "ip":"8.8.8.8"}""")).GetProperty("internetFilter").GetProperty("verdict").GetString()); // fail-closed: unmapped and unlisted

        var black = """{"internetFilter":{"mode":"blacklist","domains":["^bad\\."],"cidrs":["198.51.100.0/24"]},""";
        Assert.Equal("block", (await CheckAsync(black + """ "ip":"198.51.100.5"}""")).GetProperty("internetFilter").GetProperty("verdict").GetString());
        Assert.Equal("allow", (await CheckAsync(black + """ "ip":"8.8.8.8"}""")).GetProperty("internetFilter").GetProperty("verdict").GetString());
        Assert.Equal("block", (await CheckAsync(black + """ "domain":"bad.example","ip":"8.8.8.8"}""")).GetProperty("internetFilter").GetProperty("verdict").GetString()); // the name alone condemns

        Assert.False((await CheckAsync("""{"internetFilter":{"mode":"all"}}""")).TryGetProperty("internetFilter", out _)); // no test target → no verdict (nulls ride off the wire, like match)
        var badIp = await CheckAsync("""{"internetFilter":{"mode":"all"},"ip":"not-an-ip"}""");
        Assert.Equal("ip", badIp.GetProperty("filterErrors").EnumerateArray().Single().GetProperty("field").GetString());

        // nothing was persisted — the draft never touched the store:
        Assert.Equal("off", ((await GetJsonAsync("/api/routing")).GetProperty("internetFilter")).GetProperty("mode").GetString());
    }

    [Fact]
    public async Task Internet_Filter_Domains_Refused_Where_Names_Are_Blind()
    {
        await using var blocked = new PlatformWeb(new FilterBlindPlatform());

        var domains = await blocked.PutRoutingAsync("""{"internetFilter":{"mode":"whitelist","domains":["^mail\\."],"cidrs":["8.8.8.8/32"]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, domains.StatusCode);
        Assert.Contains("the VPN profile resolves nothing observable", await domains.Content.ReadAsStringAsync());

        // a CIDR-only write — the whole method that DOES work there — passes…
        Assert.Equal(HttpStatusCode.OK, (await blocked.PutRoutingAsync("""{"internetFilter":{"mode":"blacklist","cidrs":["8.8.8.8/32"]}}""")).StatusCode);
        var slot = (await blocked.GetJsonAsync("/api/routing")).GetProperty("internetFilter");
        Assert.Equal("blacklist", slot.GetProperty("mode").GetString());
        Assert.Equal(new[] { "8.8.8.8/32" }, slot.GetProperty("cidrs").EnumerateArray().Select(c => c.GetString()));

        // …and clearing an existing domain list is not "adding a domain entry" — it passes too.
        Assert.Null(blocked.App.Routing.SetInternetFilter("whitelist", ["^mail\\."], null)); // behind-the-API seed: the platform gate belongs to the write path only
        Assert.Equal(HttpStatusCode.OK, (await blocked.PutRoutingAsync("""{"internetFilter":{"domains":[]}}""")).StatusCode);

        // and /api/state.platform carries the reason, mirrored like localExitReason:
        var platform = (await blocked.GetJsonAsync("/api/state")).GetProperty("platform");
        Assert.False(platform.GetProperty("filterDomains").GetBoolean());
        Assert.Equal("the VPN profile resolves nothing observable", platform.GetProperty("filterDomainsReason").GetString());
    }

    /// <summary>An Android-shaped stub (plan internet-filter #161): everything the per-app stub can do, plus the one voice the
    /// filter needs — domain filtering unsupported with a concrete reason.</summary>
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

    // ---- /api/routing: app assignments (plan static-exit-node-groups) -------------------------------

    private async Task<JsonElement> GetJsonAsync(string path)
    {
        using var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, path)).Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    /// <summary>GET /api/routing's <c>exitNodes.apps</c> as the flat wire list, "app@gateway | app@gateway | …".</summary>
    private static string AppsText(JsonElement routing) => string.Join(" | ", routing.GetProperty("exitNodes").GetProperty("apps").EnumerateArray()
        .Select(a => $"{a.GetProperty("app").GetString()}@{a.GetProperty("gateway").GetString()}"));

    private static async Task<string?> ErrorAsync(HttpResponseMessage res)
    {
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("error").GetString();
    }

    private const string KeptApps = """{"exitNodes":{"apps":[{"app":"com.kept","gateway":"local"}]}}""";

    [Fact]
    public async Task Routing_App_Assignments_Replace_On_Present_Keep_On_Absent_And_Clear_On_Empty()
    {
        var fresh = await GetJsonAsync("/api/routing");
        Assert.Equal(0, fresh.GetProperty("exitNodes").GetProperty("apps").GetArrayLength()); // [] when none

        // A present array replaces — stored trimmed, empty ids dropped, a repeat kept once.
        var put = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"apps":[{"app":" firefox ","gateway":"node-a"},{"app":"firefox","gateway":"node-a"},{"app":"","gateway":"node-a"},{"app":"steam","gateway":"local"},{"app":"chromium","gateway":""}]}}""");
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var routing = await GetJsonAsync("/api/routing");
        Assert.Equal("firefox@node-a | steam@local | chromium@", AppsText(routing));
        Assert.False(routing.TryGetProperty("allowedApps", out _)); // the old flat list is gone from the contract: exitNodes.apps is the only app slot

        // Absent or null keeps: a domain-rules save, an explicit null and an unrelated slot leave the assignments alone — and so do
        // the retired keys (groups/appGroups) and the old flat list, none of which is part of the contract any more.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"rules":[{"pattern":"x[.]","gateway":"gw"}]}}""")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"apps":null}}""")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"groups":[{"name":"Ghost","gateway":"gw"}],"appGroups":[{"name":"Ghost","gateway":"gw","apps":["ghost"]}]}}""")).StatusCode); // retired keys: ignored, nothing written
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"transport":"tcp"}""")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"allowedApps":["other"]}""")).StatusCode);
        routing = await GetJsonAsync("/api/routing");
        Assert.Equal("firefox@node-a | steam@local | chromium@", AppsText(routing));
        Assert.Single(routing.GetProperty("exitNodes").GetProperty("rules").EnumerateArray());

        // Another present array replaces the whole list.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: KeptApps)).StatusCode);
        Assert.Equal("com.kept@local", AppsText(await GetJsonAsync("/api/routing")));

        // [] clears.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"apps":[]}}""")).StatusCode);
        Assert.Equal("", AppsText(await GetJsonAsync("/api/routing")));
    }

    [Theory]
    [InlineData("""{"exitNodes":{"apps":[{"app":"firefox","gateway":"node-a"},{"app":" firefox ","gateway":"local"}]}}""", "app “firefox” is assigned to two gateways: “node-a” and “local”")]
    [InlineData("""{"exitNodes":{"apps":[{"app":"a1","gateway":"n1"},{"app":"a2","gateway":"n2"},{"app":"a3","gateway":"n3"},{"app":"a4","gateway":"n4"},{"app":"a5","gateway":"n5"},{"app":"a6","gateway":"n6"},{"app":"a7","gateway":"n7"},{"app":"a8","gateway":"n8"},{"app":"a9","gateway":"n9"}]}}""", "app assignments can use at most 8 different exit nodes (found 9)")]
    public async Task Routing_Invalid_App_Assignments_Are_400_And_Save_Nothing(string body, string message)
    {
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: KeptApps)).StatusCode);
        var before = (await GetJsonAsync("/api/routing")).GetRawText();
        var fileBefore = File.ReadAllText(_routingPath);

        var bad = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: body);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal(message, await ErrorAsync(bad));

        Assert.Equal(before, (await GetJsonAsync("/api/routing")).GetRawText()); // not one slot of the body landed…
        Assert.Equal(fileBefore, File.ReadAllText(_routingPath));               // …in memory or on disk
    }

    [Fact]
    public async Task Routing_A_Bad_Rule_Pattern_Leaves_The_Stored_App_Assignments_Unchanged()
    {
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: KeptApps)).StatusCode);

        // Valid app assignments next to a rule whose pattern does not compile: ONE merge validates both, so the 400 writes neither.
        var bad = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"rules":[{"pattern":"(","gateway":"gw"}],"apps":[{"app":"firefox","gateway":"node-a"}]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.StartsWith("rule #1: bad regex '('", await ErrorAsync(bad));

        var routing = await GetJsonAsync("/api/routing");
        Assert.Equal("com.kept@local", AppsText(routing));
        Assert.Equal(0, routing.GetProperty("exitNodes").GetProperty("rules").GetArrayLength());
        using var reloaded = new RoutingSettings(_routingPath); // and on disk
        Assert.Equal("local", Assert.Single(reloaded.AppGroups).Name);
    }

    // ---- /api/routing: section switches + per-gateway off lists (plan traffic-rules-switches + static-exit-node-groups) ---------------------

    private static string OffText(JsonElement routing, string kind) => string.Join(",", routing.GetProperty("exitNodes").GetProperty(kind).EnumerateArray().Select(g => g.GetString()));

    private const string SwitchedBody = """{"domainRulesEnabled":false,"appRulesEnabled":true,"exitNodes":{"rules":[{"pattern":"a[.]","gateway":"gw-2"}],"domainOff":["gw-2"],"apps":[{"app":"firefox","gateway":"node-a"}],"appOff":["node-a"]}}""";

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
        Assert.Equal("gw-2", OffText(routing, "domainOff")); // the per-gateway switches round-trip…
        Assert.Equal("node-a", OffText(routing, "appOff"));  // …as plain gateway-id lists
        using (var stored = new RoutingSettings(_routingPath)) // and on disk, through the store
        {
            Assert.False(stored.DomainRulesEnabled);
            Assert.Equal(["gw-2"], stored.DomainGroupsOff);
            Assert.Equal(["node-a"], stored.AppGroupsOff);
            Assert.Empty(stored.ActiveAppGroups);                                        // the only assignment sits behind a switched-off gateway…
            Assert.Equal("node-a", Assert.Single(stored.AppGroups).Name);                // …while the stored view keeps it (Name = the gateway)
            Assert.Equal(["firefox"], Assert.Single(stored.AppGroups).Apps);
        }

        // Absent section keys keep the stored values — an unrelated slot and an exit-block save without them change nothing.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"transport":"tcp","domainRulesEnabled":null}""")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"rules":[{"pattern":"b[.]","gateway":"gw-2"}]}}""")).StatusCode);
        routing = await GetJsonAsync("/api/routing");
        Assert.False(routing.GetProperty("domainRulesEnabled").GetBoolean());
        Assert.Equal("gw-2", OffText(routing, "domainOff")); // a rules-only save keeps the stored off-lists too

        // A switches-only save (no exitNodes at all) lands on its own and keeps the other switch.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"appRulesEnabled":false}""")).StatusCode);
        routing = await GetJsonAsync("/api/routing");
        Assert.False(routing.GetProperty("appRulesEnabled").GetBoolean());
        Assert.False(routing.GetProperty("domainRulesEnabled").GetBoolean());

        // A present off-list is the whole truth: [] switches every section back on; a present apps array replaces. Both sections on.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"appRulesEnabled":true,"domainRulesEnabled":true,"exitNodes":{"domainOff":[],"apps":[{"app":"steam","gateway":"node-b"}],"appOff":[]}}""")).StatusCode);
        routing = await GetJsonAsync("/api/routing");
        Assert.True(routing.GetProperty("appRulesEnabled").GetBoolean());
        Assert.True(routing.GetProperty("domainRulesEnabled").GetBoolean());
        Assert.Equal("", OffText(routing, "domainOff"));
        Assert.Equal("", OffText(routing, "appOff"));
        Assert.Equal("steam@node-b", AppsText(routing));
        var file = File.ReadAllText(_routingPath);
        Assert.DoesNotContain("AppRulesEnabled", file);    // all on → neither section key is written…
        Assert.DoesNotContain("DomainRulesEnabled", file);
        Assert.DoesNotContain("GroupsOff", file);          // …nor an off-list key while every section is on
    }

    [Theory]
    [InlineData("""{"appRulesEnabled":"false"}""", "appRulesEnabled must be true or false")]
    [InlineData("""{"localSubnets":["10.9.0.0/16"],"domainRulesEnabled":0}""", "domainRulesEnabled must be true or false")]
    [InlineData("""{"transport":"tcp","exitNodes":{"domainOff":"gw"}}""", "exitNodes.domainOff must be an array of gateway ids")]
    [InlineData("""{"exitNodes":{"appOff":{"a":1}}}""", "exitNodes.appOff must be an array of gateway ids")]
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

        // Android 8–9 shape: apps work, nodes per app do not — and an assignment without a gateway (follow the target) is still accepted there.
        await using (var older = new PlatformWeb(new AppNodesPlatform("choosing an exit node per app needs Android 10 or newer")))
        {
            platform = (await older.GetJsonAsync("/api/state")).GetProperty("platform");
            Assert.True(platform.GetProperty("apps").GetBoolean());
            Assert.False(platform.GetProperty("appExitNodes").GetBoolean());
            Assert.Equal("choosing an exit node per app needs Android 10 or newer", platform.GetProperty("appExitNodesReason").GetString());
            Assert.Equal(HttpStatusCode.OK, (await older.PutRoutingAsync("""{"exitNodes":{"apps":[{"app":"firefox","gateway":""}]}}""")).StatusCode);
        }

        // A capable host (Linux cgroup v2, Android 10+): per-app nodes on, no reason — and every app assignment must name a gateway.
        await using var capable = new PlatformWeb(new AppNodesPlatform(null));
        platform = (await capable.GetJsonAsync("/api/state")).GetProperty("platform");
        Assert.True(platform.GetProperty("appExitNodes").GetBoolean());
        Assert.False(platform.TryGetProperty("appExitNodesReason", out _));

        var noGateway = await capable.PutRoutingAsync("""{"exitNodes":{"apps":[{"app":"firefox","gateway":"node-a"},{"app":"chromium","gateway":" "}]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, noGateway.StatusCode);
        Assert.Equal("app “chromium” needs an exit node or this device — this host picks a node per app, so there is no follow-the-target section", await ErrorAsync(noGateway));
        Assert.Empty(capable.App.Routing.AppGroups); // nothing saved

        Assert.Equal(HttpStatusCode.OK, (await capable.PutRoutingAsync("""{"exitNodes":{"apps":[{"app":"firefox","gateway":"node-a"},{"app":"steam","gateway":"local"}]}}""")).StatusCode);
        Assert.Equal("firefox@node-a | steam@local", AppsText(await capable.GetJsonAsync("/api/routing")));

        // A stored assignment without a gateway (e.g. a hand edit) never blocks a domain-rules save that does not carry app assignments.
        Assert.Null(capable.App.Routing.MergeExitBlock(false, null, null, null, [new AppGroup("", "", ["firefox"])]));
        Assert.Equal(HttpStatusCode.OK, (await capable.PutRoutingAsync("""{"exitNodes":{"rules":[{"pattern":"x[.]","gateway":"gw"}]}}""")).StatusCode);
        Assert.Equal("firefox@", AppsText(await capable.GetJsonAsync("/api/routing")));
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
    public async Task Routing_App_On_This_Device_Is_Refused_When_The_Host_Cannot_And_Nothing_Is_Written()
    {
        // Plan macos-app-groups + static-exit-node-groups: the refusal runs before the first slot is written — the domain rules of the
        // same body are not saved either.
        await using var mac = new PlatformWeb(new AppNodesPlatform(null, MacLocalReason, appPaths: true));
        var res = await mac.PutRoutingAsync("""{"exitNodes":{"rules":[{"pattern":"x[.]","gateway":"gw"}],"apps":[{"app":"com.example.work","gateway":"node-a"},{"app":" com.example.steam ","gateway":" local "}]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal($"“this device” is not available on app-nodes for app rules — {MacLocalReason}", await ErrorAsync(res));
        Assert.Empty(mac.App.Routing.AppGroups);
        Assert.Empty(mac.App.Routing.ExitRules);

        // A node or "follow the target" is fine there.
        Assert.Equal(HttpStatusCode.OK, (await mac.PutRoutingAsync("""{"exitNodes":{"apps":[{"app":"com.example.work","gateway":"node-a"}]}}""")).StatusCode);
        Assert.Equal("com.example.work@node-a", AppsText(await mac.GetJsonAsync("/api/routing")));

        // The interface default (Linux / Android) keeps "this device".
        await using var linux = new PlatformWeb(new AppNodesPlatform(null));
        Assert.Equal(HttpStatusCode.OK, (await linux.PutRoutingAsync("""{"exitNodes":{"apps":[{"app":"steam","gateway":"local"}]}}""")).StatusCode);
        Assert.Equal("steam@local", AppsText(await linux.GetJsonAsync("/api/routing")));
    }

    [Fact]
    public async Task Routing_Path_App_Id_Is_Refused_Without_App_Paths_And_Nothing_Is_Written()
    {
        // Plan macos-app-groups: the interface default (Linux / Android) has no path ids.
        await using var linux = new PlatformWeb(new AppNodesPlatform(null));
        Assert.Equal(HttpStatusCode.OK, (await linux.PutRoutingAsync(KeptApps)).StatusCode);

        var res = await linux.PutRoutingAsync("""{"exitNodes":{"apps":[{"app":"firefox","gateway":"node-a"},{"app":" /usr/bin/curl ","gateway":"node-a"}]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal("app “/usr/bin/curl”: paths are not supported on this platform", await ErrorAsync(res));
        Assert.Equal("com.kept@local", AppsText(await linux.GetJsonAsync("/api/routing"))); // the stored assignments stay

        // A host with path ids takes it.
        await using var mac = new PlatformWeb(new AppNodesPlatform(null, MacLocalReason, appPaths: true));
        Assert.Equal(HttpStatusCode.OK, (await mac.PutRoutingAsync("""{"exitNodes":{"apps":[{"app":"/usr/bin/curl","gateway":"node-a"}]}}""")).StatusCode);
        Assert.Equal("/usr/bin/curl@node-a", AppsText(await mac.GetJsonAsync("/api/routing")));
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
            """{"exitNodes":{"apps":[{"app":" /usr/local/bin/tool ","gateway":"node-a"},{"app":"com.example.work","gateway":"node-a"}]}}""")).StatusCode);
        Assert.Equal("/opt/tool/bin/tool@node-a | com.example.work@node-a", AppsText(await mac.GetJsonAsync("/api/routing")));
        using (var reloaded = new RoutingSettings(mac.RoutingPath))
        {
            Assert.Equal(["/opt/tool/bin/tool", "com.example.work"], Assert.Single(reloaded.AppGroups).Apps); // and on disk
        }

        var missing = await mac.PutRoutingAsync("""{"exitNodes":{"apps":[{"app":"/missing","gateway":"node-b"}]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal("app “/missing” does not exist", await ErrorAsync(missing));
        Assert.Equal("/opt/tool/bin/tool@node-a | com.example.work@node-a", AppsText(await mac.GetJsonAsync("/api/routing"))); // nothing written

        // The link and its target are one app: assigning it to two gateways is a duplicate.
        var twice = await mac.PutRoutingAsync(
            """{"exitNodes":{"apps":[{"app":"/usr/local/bin/tool","gateway":"node-a"},{"app":"/opt/tool/bin/tool","gateway":"node-b"}]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, twice.StatusCode);
        Assert.Equal("app “/opt/tool/bin/tool” is assigned to two gateways: “node-a” and “node-b”", await ErrorAsync(twice));
    }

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
    /// device", path ids and the app-id normalizer (plan macos-app-groups, default = the interface defaults); the system-DNS
    /// detection answer (plan system-dns #167, default = the interface default "cannot know"); nothing here connects, so
    /// every kernel-touching member refuses.</summary>
    private sealed class AppNodesPlatform(string? appExitNodesUnsupported, string? appLocalUnsupported = null, bool appPaths = false,
        Func<string, (string? Id, string? Error)>? normalizeAppId = null, IReadOnlyList<SystemDnsServer>? systemDns = null) : IClientPlatform
    {
        public string Name => "app-nodes";
        public string? AppExitNodesUnsupported => appExitNodesUnsupported;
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

        // …and the save path reports the same text, prefixed with the 1-based rule number
        var put = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"exitNodes":{"rules":[{"pattern":"ok[.]","gateway":"gw-1"},{"pattern":"(","gateway":"gw-2"}]}}""");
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
    public async Task Routing_Check_Skips_Rules_Of_Switched_Off_Gateways() // plan traffic-rules-switches + static-exit-node-groups
    {
        // Rule #0 (gateway gw-off, named in domainOff) would win, but its static section is switched off: rule #1 wins, and gw-off
        // is not a candidate either. A gateway not listed in domainOff is on.
        var root = await CheckAsync("""{"rules":[{"pattern":"youtube","gateway":"gw-off"},{"pattern":"youtube","gateway":"gw-on"},{"pattern":"tube","gateway":"gw-free"}],"domainOff":["gw-off"],"default":"gw-def","domain":"www.youtube.com"}""");
        var match = root.GetProperty("match");
        Assert.Equal(1, match.GetProperty("ruleIndex").GetInt32());
        Assert.Equal("gw-on", match.GetProperty("gateway").GetString());
        Assert.Equal(new string?[] { "gw-on", "gw-free", "gw-def" }, match.GetProperty("candidates").EnumerateArray().Select(c => c.GetString()).ToArray());
        Assert.False(root.TryGetProperty("rulesOff", out _)); // no section key → omitted

        // A switched-off gateway's rules are still validated: errors report on every index.
        var errs = await CheckAsync("""{"rules":[{"pattern":"(","gateway":"gw-off"}],"domainOff":["gw-off"]}""");
        Assert.Equal(0, Assert.Single(errs.GetProperty("errors").EnumerateArray()).GetProperty("index").GetInt32());
    }

    [Fact]
    public async Task Routing_Check_Reports_Rules_Off_Only_When_The_Draft_Section_Is_Off() // plan traffic-rules-switches
    {
        var off = await CheckAsync("""{"rules":[{"pattern":"youtube","gateway":"gw-1"}],"domainRulesEnabled":false,"domain":"youtube.com"}""");
        Assert.True(off.GetProperty("rulesOff").GetBoolean());
        Assert.Equal(0, off.GetProperty("match").GetProperty("ruleIndex").GetInt32()); // the match is still shown — the UI adds the "off" suffix
        Assert.True((await CheckAsync("""{"rules":[],"domainRulesEnabled":false}""")).GetProperty("rulesOff").GetBoolean()); // without a domain too

        var on = await CheckAsync("""{"rules":[],"domainRulesEnabled":true,"domain":"youtube.com"}""");
        Assert.False(on.TryGetProperty("rulesOff", out _));

        // A non-boolean switch in the dry run is a 400 like any other wrong type.
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, "/api/routing/check", rawBody: """{"rules":[],"domainRulesEnabled":"no"}""")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, "/api/routing/check", rawBody: """{"rules":[],"domainOff":"gw"}""")).StatusCode); // an off-list of the wrong shape is a 400 too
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
        var keep = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"localSubnets":["10.0.0.0/8"]}""");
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
        Assert.Contains("dnsProviders[1]", await badItem.Content.ReadAsStringAsync());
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
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"routeMode":"mesh","localSubnets":["10.9.0.0/16"]}""")).StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.False(doc.RootElement.TryGetProperty("routeMode", out _));
            Assert.Equal(["10.9.0.0/16"], doc.RootElement.GetProperty("localSubnets").EnumerateArray().Select(e => e.GetString()).ToArray()); // the body's other slots DID land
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
        var keep = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"localSubnets":["10.8.0.0/16"]}""");
        Assert.Equal(HttpStatusCode.OK, keep.StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("tcp", doc.RootElement.GetProperty("transport").GetString());
        }

        // …an unknown value or a wrong type is a 400 that saves NOTHING — not even the body's other valid slots
        var bad = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"localSubnets":["10.9.0.0/16"],"transport":"quic"}""");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("unknown transport", await bad.Content.ReadAsStringAsync());
        var wrongType = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"transport":1}""");
        Assert.Equal(HttpStatusCode.BadRequest, wrongType.StatusCode);
        using (var doc = JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, "/api/routing")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("tcp", doc.RootElement.GetProperty("transport").GetString());
            Assert.Equal(["10.8.0.0/16"], doc.RootElement.GetProperty("localSubnets").EnumerateArray().Select(e => e.GetString()).ToArray()); // the 400 saved nothing, not even the body's other slots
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
        var res = await SendAsync(HttpMethod.Put, "/api/routing", rawBody: """{"advertisedSubnets":["192.168.50.0/24"],"localSubnets":["10.9.0.0/16"]}""");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var doc = await GetJsonAsync("/api/routing");
        Assert.False(doc.TryGetProperty("advertisedSubnets", out _)); // gone from the contract
        Assert.Equal(["10.9.0.0/16"], doc.GetProperty("localSubnets").EnumerateArray().Select(e => e.GetString()).ToArray()); // the other slot merged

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
