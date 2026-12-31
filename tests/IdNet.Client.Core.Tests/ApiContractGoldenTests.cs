using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Maintenance;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Client.Web;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Golden contract harness for the OS-neutral client API registry (plan android-web-ui-parity tasks 02–03): drives every migrated
/// route through the DESKTOP adapter (<see cref="ClientWebServer"/>) against a real DesktopApp over temp paths — RecordingPlatform so no
/// kernel surface is touched even on the accepted-connect path — and pins each response envelope (method, path, status, content-type, body)
/// byte-for-byte against a checked-in fixture under tests/IdNet.Client.Core.Tests/goldens/. Task 02 pinned the tunnel trio; task 03 extended the table
/// until EVERY registered route has a success pin plus the documented error shapes (400 validation texts, 404s, 409 collisions per the API
/// table in knowledge-base/clients/desktop-client.md). These goldens are the cross-host drift guard: when the Android dispatcher (task 04+)
/// answers from the same registry, its bytes must match these files too.
/// Determinism: scenarios pin idle or far-past-window state so bodies carry no live timestamps (see <see cref="Normalize"/>), and generated
/// ids / build stamps are normalized to explicit placeholders before pinning.
/// Re-running the suite rewrites nothing; after changing a wire shape deliberately, regenerate with
/// <c>IDNET_REGOLDEN=1 dotnet test --filter ApiContractGoldenTests</c> and review the diff.</summary>
public sealed class ApiContractGoldenTests
{
    private const string Token = "golden-contract-token";

    // pretty + relaxed escaping → readable fixtures whose apostrophes etc. stay literal; ordering is insertion order, stable by construction.
    // NewLine pinned to LF: WriteIndented otherwise uses Environment.NewLine, so the capture would be CRLF on Windows while the
    // checked-in fixtures are LF everywhere (.gitattributes eol=lf).
    private static readonly JsonSerializerOptions GoldenJson = new() { WriteIndented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static bool Regenerate => Environment.GetEnvironmentVariable("IDNET_REGOLDEN") == "1";

    // ---- state ---------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task State_Idle_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("state-idle", HttpMethod.Get, "/api/state", fx => fx.SendAsync(HttpMethod.Get, "/api/state"));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task State_Unauthorized_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("state-unauthorized", HttpMethod.Get, "/api/state", fx => fx.Http.GetAsync("/api/state"));

    // Plan #71 task 02: `profile` (DesktopApp.GetState: the live session's Engine.ProfileLabel) is the ADDITIVE /api/state field the
    // Connection hero names the SESSION with — state-idle pins it absent (null is serialized away), this pins it present on a live-
    // session frame. The session stays Connecting for the capture: the listener accepts the dial into its backlog but never Accept()s,
    // so the Noise handshake only gives up at the node's 10 s m2 timeout — GET /api/state lands milliseconds after the 202, far inside.
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task State_Connecting_Golden()
        => await CaptureAsync("state-connecting", HttpMethod.Get, "/api/state", async fx =>
        {
            using var hanging = new TcpListener(IPAddress.Loopback, 0);
            hanging.Start();
            var id = fx.AddProfile("golden-live", tcpPort: ((IPEndPoint)hanging.LocalEndpoint).Port); // the listener's port is ephemeral — Normalize folds it
            var accepted = await fx.SendAsync(HttpMethod.Post, "/api/connect", new { profileId = id });
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode); // the frame below is meaningless unless the session was accepted
            return await fx.SendAsync(HttpMethod.Get, "/api/state");
        });

    // ---- connect (success 202 + the error shapes: validation refusal 409, no profile 400, auth 401) --

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Connect_Accepted_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("connect-accepted", HttpMethod.Post, "/api/connect", async fx =>
        {
            var id = fx.AddProfile("golden-tunnel"); // passes every validation check; the loopback-TUN session's dial to port 1 fails in the background — the RESPONSE shape is what's pinned here
            return await fx.SendAsync(HttpMethod.Post, "/api/connect", new { profileId = id });
        });

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Connect_Stale_Profile_Id_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("connect-stale-profile-id", HttpMethod.Post, "/api/connect", async fx =>
        {
            fx.AddProfile("golden-tunnel"); // #351: the store holds the ONE profile…
            return await fx.SendAsync(HttpMethod.Post, "/api/connect", new { profileId = "does-not-exist" }); // …and a stale id resolves to it — the answer is the plain 202, not the old 409
        });

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Connect_Missing_Server_Key_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("connect-missing-server-key", HttpMethod.Post, "/api/connect", async fx =>
        {
            var id = fx.AddProfile("golden-nokey", serverPubHex: ""); // refused inside RequestConnect before anything starts — message names only the fixed profile name
            return await fx.SendAsync(HttpMethod.Post, "/api/connect", new { profileId = id });
        });

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Connect_No_Profile_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("connect-no-profile", HttpMethod.Post, "/api/connect", fx => fx.SendAsync(HttpMethod.Post, "/api/connect", new { })); // fresh store: nothing imported, no selection → 400 asking for an import

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Connect_Unauthorized_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("connect-unauthorized", HttpMethod.Post, "/api/connect", fx => fx.Http.PostAsync("/api/connect", Content(new { profileId = "x" })));

    // ---- disconnect -------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Disconnect_Accepted_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("disconnect-accepted", HttpMethod.Post, "/api/disconnect", fx => fx.SendAsync(HttpMethod.Post, "/api/disconnect"));

    // The reconnect banner's drop half: the SAME 202 bytes with the optional {"keepLeakGuard":true} payload (the guard
    // stands through the gap) — pinning that the body is accepted and answered identically on both hosts.
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Disconnect_Keep_Guard_Accepted_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("disconnect-keep-guard-accepted", HttpMethod.Post, "/api/disconnect", fx => fx.SendAsync(HttpMethod.Post, "/api/disconnect", new { keepLeakGuard = true }));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Disconnect_Unauthorized_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("disconnect-unauthorized", HttpMethod.Post, "/api/disconnect", fx => fx.Http.PostAsync("/api/disconnect", null));

    // ---- gateway listing (task 03) ---------------------------------------------------------------
    // #347 removed the /api/gateway/select goldens with the client's live-switch path: the exit target saves through
    // /api/routing (its own goldens + the save-time gates in DesktopWebApiTests) and applies at the next connect.

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Gateways_Idle_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("gateways-idle", HttpMethod.Get, "/api/gateways", fx => fx.SendAsync(HttpMethod.Get, "/api/gateways"));

    // ---- profiles (#351: the list route only — selection/rename/delete are gone) --------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Profiles_Empty_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("profiles-empty", HttpMethod.Get, "/api/profiles", fx => fx.SendAsync(HttpMethod.Get, "/api/profiles")); // fresh store: no seeded profile, null activeId

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Profiles_Idle_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("profiles-idle", HttpMethod.Get, "/api/profiles", async fx =>
        {
            fx.AddProfile("golden-profile"); // one stored profile pins the per-profile wire shape (profiles-empty pins the empty store)
            return await fx.SendAsync(HttpMethod.Get, "/api/profiles");
        });

    // #351: the selection route, the profile rename (PUT) and the profile delete (DELETE) are retired with the
    // multi-profile surface — they answer the host's unknown-route text (404 family), pinned like the create-route gap.
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Selection_Gone_Golden() // meaningfulness: asserts via CaptureTextAsync — the byte-for-byte golden fixture comparison
        => await CaptureTextAsync("selection-gone", HttpMethod.Post, "/api/selection", fx => fx.SendAsync(HttpMethod.Post, "/api/selection", new { profileId = "nope" }));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ProfileUpdate_Gone_Golden() // meaningfulness: asserts via CaptureTextAsync — the byte-for-byte golden fixture comparison
        => await CaptureTextAsync("profile-update-gone", HttpMethod.Put, "/api/profiles/{id}", fx => fx.SendAsync(HttpMethod.Put, "/api/profiles/golden-profile", new { name = "x" }));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ProfileDelete_Gone_Golden() // meaningfulness: asserts via CaptureTextAsync — the byte-for-byte golden fixture comparison
        => await CaptureTextAsync("profile-delete-gone", HttpMethod.Delete, "/api/profiles/no-such-id", fx => fx.SendAsync(HttpMethod.Delete, "/api/profiles/no-such-id"));

    // Plan #20 (import-only profiles): no create route — POST /api/profiles falls through to the host's unknown-route answer, pinned
    // as text because that answer need not be JSON (desktop: ASP.NET's 405 for a known path under an unregistered method).
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ProfileCreate_Gone_Golden() // meaningfulness: asserts via CaptureTextAsync — the byte-for-byte golden fixture comparison
        => await CaptureTextAsync("profile-create-gone", HttpMethod.Post, "/api/profiles", fx => fx.SendAsync(HttpMethod.Post, "/api/profiles",
            new { name = "golden", host = "h.example", tcpPort = 7000, udpPort = 7001, pskHex = new string('a', 64) }));

    // ---- routing -------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Routing_Default_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("routing-default", HttpMethod.Get, "/api/routing", fx => fx.SendAsync(HttpMethod.Get, "/api/routing"));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Routing_Bad_Transport_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("routing-bad-transport", HttpMethod.Put, "/api/routing", fx => fx.SendAsync(HttpMethod.Put, "/api/routing", new { transport = "bogus" }));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Routing_Bad_LeakGuard_Golden() // issue #490: a present non-boolean leakGuard is a 400 that saves nothing // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("routing-bad-leakguard", HttpMethod.Put, "/api/routing", fx => fx.SendRawAsync(HttpMethod.Put, "/api/routing", """{"leakGuard":"yes"}"""));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Routing_Put_LeakGuard_Golden() // issue #490: {leakGuard:true} persists and the answer (the GET-shaped routing state) echoes true // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("routing-put-leakguard", HttpMethod.Put, "/api/routing", fx => fx.SendRawAsync(HttpMethod.Put, "/api/routing", """{"leakGuard":true}"""));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Routing_Garbage_Json_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("routing-garbage-json", HttpMethod.Put, "/api/routing", fx => fx.SendRawAsync(HttpMethod.Put, "/api/routing", "{not json"));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Routing_Empty_Body_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("routing-empty-body", HttpMethod.Put, "/api/routing", fx => fx.SendRawAsync(HttpMethod.Put, "/api/routing", ""));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Routing_Put_Full_Golden() // plan one-routing-table #283: the ONE table, kinds/actions/rows in order + the default // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("routing-put-full", HttpMethod.Put, "/api/routing", fx => fx.SendRawAsync(HttpMethod.Put, "/api/routing",
            """{"rules":[{"kind":"ip","match":"192.168.0.0/24","action":"local"},{"id":"d1","kind":"domain","match":"(?:^|[.])ok[.]example$","action":"gateway","nodeId":"gw-a"},{"id":"a1","kind":"app","match":"firefox","action":"gateway","nodeId":"node-a"},{"id":"b1","kind":"domain","match":"^bad\\.","action":"block","enabled":false}],"default":"gw-def","transport":"tcp","dnsMode":"dns-forwarding","dnsProviders":["cloudflare"]}"""));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Routing_Disabled_Row_Golden() // plan one-routing-table #283: a disabled row rides the table (enabled:false), never applied
        => await CaptureAsync("routing-disabled-row", HttpMethod.Get, "/api/routing", async fx =>
        {
            var put = await fx.SendRawAsync(HttpMethod.Put, "/api/routing",
                """{"rules":[{"id":"d1","kind":"domain","match":"a[.]","action":"gateway","nodeId":"gw-2","enabled":false},{"id":"a1","kind":"app","match":"firefox","action":"gateway","nodeId":"node-a"}]}""");
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            return await fx.SendAsync(HttpMethod.Get, "/api/routing");
        });

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Routing_Retired_Switch_Golden() // plan one-routing-table #283: the section switches answer 400 BY NAME — rows carry their own flag now // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("routing-retired-switch", HttpMethod.Put, "/api/routing", fx => fx.SendRawAsync(HttpMethod.Put, "/api/routing", """{"domainRulesEnabled":"off"}"""));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Routing_App_Block_Golden() // plan refuse-app-block-on-linux #285: on a host without per-flow app identity the dedicated block gate 400s an app→block row, naming its reason // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("routing-app-block", HttpMethod.Put, "/api/routing", fx => fx.SendRawAsync(HttpMethod.Put, "/api/routing",
            """{"rules":[{"id":"a1","kind":"app","match":"firefox","action":"block"}]}"""));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task RoutingCheck_Disabled_Row_Golden() // plan one-routing-table #283: a disabled draft row never answers — the next match wins // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("routing-check-disabled-row", HttpMethod.Post, "/api/routing/check", fx => fx.SendRawAsync(HttpMethod.Post, "/api/routing/check",
            """{"rules":[{"id":"b1","kind":"domain","match":"ok[.]example$","action":"gateway","nodeId":"gwOff","enabled":false},{"id":"g1","kind":"domain","match":"example$","action":"gateway","nodeId":"gwOn"}],"default":"gwDef","domain":"a.ok.example"}"""));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task RoutingCheck_Errors_And_Match_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("routing-check-errors-match", HttpMethod.Post, "/api/routing/check", fx => fx.SendRawAsync(HttpMethod.Post, "/api/routing/check",
            """{"rules":[{"kind":"domain","match":"["},{"kind":"domain","match":"(?:^|[.])ok[.]example$","action":"gateway","nodeId":"gwA"}],"default":"gwDef","domain":"a.ok.example"}"""));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task RoutingCheck_No_Domain_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("routing-check-no-domain", HttpMethod.Post, "/api/routing/check", fx => fx.SendRawAsync(HttpMethod.Post, "/api/routing/check", """{"rules":[{"kind":"domain","match":"*","action":"block"}]}"""));

    // ---- import ------------------------------------------------------------------------------------------

    private const string ImportCfg = """{"server":"192.0.2.50","tcpPort":7443,"udpPort":7443,"serverPubHex":"eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee","name":"office-pc","dns":["9.9.9.9"],"network":"work","clientId":"c-1","nodeKeyHex":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"}""";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Import_Config_Ok_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("import-config-ok", HttpMethod.Post, "/api/import", fx => fx.SendRawAsync(HttpMethod.Post, "/api/import", ImportCfg));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Import_Garbage_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("import-garbage", HttpMethod.Post, "/api/import", fx => fx.SendRawAsync(HttpMethod.Post, "/api/import", "not json at all"));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ImportLink_Missing_Url_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("import-link-missing-url", HttpMethod.Post, "/api/import-link", fx => fx.SendAsync(HttpMethod.Post, "/api/import-link", new { }));

    // ---- stats + logs ------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Stats_Idle_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("stats-idle", HttpMethod.Get, "/api/stats", fx => fx.SendAsync(HttpMethod.Get, "/api/stats"));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Stats_Clear_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("stats-clear", HttpMethod.Post, "/api/stats/clear", fx => fx.SendAsync(HttpMethod.Post, "/api/stats/clear"));

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("logs-bad-level", "/api/logs?level=bogus")]
    [InlineData("logs-bad-sort", "/api/logs?sort=mid")]
    [InlineData("logs-bad-limit", "/api/logs?limit=0")]
    [InlineData("logs-cursor-wrong-sort", "/api/logs?cursor=eA&sort=oldest")]
    [InlineData("logs-bad-cursor-shape", "/api/logs?cursor=%2B%2F%2F&sort=newest")]
    [InlineData("logs-bad-regex", "/api/logs?q=%5B&re=1")]
    public async Task Logs_Filter_Errors_Golden(string name, string path) // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync(name, HttpMethod.Get, path, fx => fx.SendAsync(HttpMethod.Get, path));

    // A window far in the past: file parts are empty (no day files for 2000), ring lines never fall inside it — deterministic {entries:[...]}
    // regardless of what other tests logged into the process-global AppLog.
    private const string PastWindow = "?from=2000-01-01T00:00:00Z&to=2000-01-02T00:00:00Z";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Logs_Window_Empty_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("logs-window-empty", HttpMethod.Get, "/api/logs" + PastWindow, fx => fx.SendAsync(HttpMethod.Get, "/api/logs" + PastWindow));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Logs_Newest_Window_Empty_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("logs-newest-window-empty", HttpMethod.Get, "/api/logs?sort=newest" + PastWindow, fx => fx.SendAsync(HttpMethod.Get, "/api/logs?sort=newest" + PastWindow));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task LogsDownload_Bad_Filter_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("logs-download-bad-filter", HttpMethod.Get, "/api/logs/download?level=bogus", fx => fx.SendAsync(HttpMethod.Get, "/api/logs/download?level=bogus"));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task LogsDownload_Empty_Window_Golden() // meaningfulness: asserts via CaptureTextAsync — the byte-for-byte golden fixture comparison
        => await CaptureTextAsync("logs-download-empty-window", HttpMethod.Get, "/api/logs/download" + PastWindow, fx => fx.SendAsync(HttpMethod.Get, "/api/logs/download" + PastWindow));

    // ---- peers ------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Peers_Idle_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("peers-idle", HttpMethod.Get, "/api/peers", fx => fx.SendAsync(HttpMethod.Get, "/api/peers"));

    // #361: the access-rules and port-forwards goldens left with the routes — every port to every peer is open,
    // and the 404 the unregistered routes answer is pinned in DesktopWebApiTests (the spec's AC).

    // ---- self update ------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Update_Idle_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("update-idle", HttpMethod.Get, "/api/update", async fx =>
        {
            // Spec #301: the snapshot carries the start-of-life check's recorded outcome, so the GET must not race that check —
            // a read landing first would omit lastCheck and pin a different body. Wait until the app's own check completed.
            await ControlClient.WaitUntilAsync(() => fx.App.Updates.LastCheck is not null, CancellationToken.None, 10_000);
            return await fx.SendAsync(HttpMethod.Get, "/api/update");
        });

    // The off-mesh check press on an idle app with no downloads source configured (plan #28): silent no-op fetch-wise, answers the GET snapshot body verbatim.
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Update_Check_Idle_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("update-check-idle", HttpMethod.Post, "/api/update/check", fx => fx.SendAsync(HttpMethod.Post, "/api/update/check"));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task UpdateSettings_Garbage_Json_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("update-settings-garbage-json", HttpMethod.Post, "/api/update/settings", fx => fx.SendRawAsync(HttpMethod.Post, "/api/update/settings", "{oops"));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task UpdateSettings_No_Key_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("update-settings-no-key", HttpMethod.Post, "/api/update/settings", fx => fx.SendAsync(HttpMethod.Post, "/api/update/settings", new { }));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task UpdateSettings_On_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("update-settings-on", HttpMethod.Post, "/api/update/settings", fx => fx.SendAsync(HttpMethod.Post, "/api/update/settings", new { autoUpdate = true }));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task UpdateRun_No_Offer_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("update-run-no-offer", HttpMethod.Post, "/api/update/run", fx => fx.SendAsync(HttpMethod.Post, "/api/update/run"));

    // ---- per-app allowlist candidates (task 09): an android capability — with none registered the route answers 404 here, and the
    // SPA never asks (platform-gated). Pinned so the desktop shape of that refusal is part of the cross-host contract too.
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Apps_Not_Supported_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("apps-not-supported", HttpMethod.Get, "/api/apps", fx => fx.SendAsync(HttpMethod.Get, "/api/apps"));


    // ---- diagnostics ("doctor") -------------------------------------------------------------------
    // Idle-state fixture: server-tcp Skips (the fresh store has no profile, so no host), control-session Fails its gate ("not connected (state:
    // idle)") so every higher layer reports Skip naming the blocker — all detail strings are static. Only run identity and durations
    // vary per execution; Normalize pins startedUtc to @iso@ and every durationMs to a numeric placeholder (runId collapses via @id@).

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task DiagRun_Idle_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("diag-run-idle", HttpMethod.Post, "/api/diag/run", fx => fx.SendAsync(HttpMethod.Post, "/api/diag/run"));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task DiagLast_Never_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("diag-last-never", HttpMethod.Get, "/api/diag/last", fx => fx.SendAsync(HttpMethod.Get, "/api/diag/last"));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task DiagLast_After_Run_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("diag-last-after-run", HttpMethod.Get, "/api/diag/last", async fx =>
        {
            await fx.SendAsync(HttpMethod.Post, "/api/diag/run"); // one completed run fills the cache — GET last now answers that very report
            return await fx.SendAsync(HttpMethod.Get, "/api/diag/last");
        });

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task DiagRun_Unauthorized_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("diag-run-unauthorized", HttpMethod.Post, "/api/diag/run", fx => fx.Http.PostAsync("/api/diag/run", null));

    // Spec #337: the manual network-settings reset (the CLI cleanup-routing remedy over the API). The recording host is
    // reset-capable and clean, so the 200 pins the verified-verdict envelope; the second pins the auth wall every registry
    // route inherits. A refusal (409) is body-shape-identical to the other 409s, covered by DiagnosticsApiTests.
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ResetNetwork_Ok_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("reset-network-ok", HttpMethod.Post, "/api/diag/reset-network", fx => fx.SendAsync(HttpMethod.Post, "/api/diag/reset-network"));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ResetNetwork_Unauthorized_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("reset-network-unauthorized", HttpMethod.Post, "/api/diag/reset-network", fx => fx.Http.PostAsync("/api/diag/reset-network", null));

    // ---- route trace (spec #300) ----------------------------------------------------------------------------------
    // The tracer runs over the RouteTracerTests fakes (scripted engine, probe and clock — no network): the trace JSON shape is
    // what these pin, the verdict semantics live in RouteTracerTests. Trace ids and node ids are 32-hex (@id@), startedUtc and
    // every durationMs are folded by Normalize.

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task DiagTrace_Ok_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("diag-trace-ok", HttpMethod.Post, "/api/diag/trace", fx =>
        {
            var host = TraceFakeHost.DomainRowToX();
            fx.App.RouteTracer = new IdNet.Client.Diagnostics.Trace.RouteTracer(host, new TraceFakeProbe(), host.Clock, () => []);
            return fx.SendAsync(HttpMethod.Post, "/api/diag/trace", new { url = "https://example.com/" });
        });

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task DiagTrace_Problem_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("diag-trace-problem", HttpMethod.Post, "/api/diag/trace", fx =>
        {
            var host = TraceFakeHost.DomainRowToX();
            host.Tap = new TraceFakeTap(new IdNet.Core.Mesh.FlowTapResult("peer", TraceFakeHost.Y, 4, 3)); // the engine sent it elsewhere
            fx.App.RouteTracer = new IdNet.Client.Diagnostics.Trace.RouteTracer(host, new TraceFakeProbe(), host.Clock, () => []);
            return fx.SendAsync(HttpMethod.Post, "/api/diag/trace", new { url = "https://example.com/search?q=private" });
        });

    // ---- temporary files (spec #237 S3) --------------------------------------------------------------
    // One seeded scenario pins both answers: the fake OS temp holds one aged idnet-update-* artifact (4096 B) and a fresh
    // one that is never old enough to be proven abandoned, the fake state dir one aged settings .tmp (512 B), and the exe
    // class resolves to no executable — so exactly two rows with fixed sizes ride on roots that are per-run directories.
    // Normalize collapses "root" (a key only these fixtures carry) to @root@; bytes/counts/labels stay pinned byte-for-byte.

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Temp_Report_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("temp-report", HttpMethod.Get, "/api/temp", fx =>
        {
            SeedTempDebris(fx);
            return fx.SendAsync(HttpMethod.Get, "/api/temp");
        });

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Temp_Clean_Golden() // meaningfulness: asserts via CaptureAsync — the byte-for-byte golden fixture comparison
        => await CaptureAsync("temp-clean", HttpMethod.Post, "/api/temp/clean", fx =>
        {
            SeedTempDebris(fx);
            return fx.SendAsync(HttpMethod.Post, "/api/temp/clean");
        });

    /// <summary>Aims the app's temp inventory at fixture-owned dirs with the pinned debris above (the internal-seam
    /// discipline of TempWebApiTests, sized down for one deterministic byte-pin).</summary>
    private static void SeedTempDebris(Fixture fx)
    {
        var temp = Path.Combine(fx.Dir, "tmp");
        var state = Path.Combine(fx.Dir, "state");
        Directory.CreateDirectory(temp);
        Directory.CreateDirectory(state);
        var stale = Path.Combine(temp, "idnet-update-golden-artifact"); // fixed name — deterministically listed, never swept live
        File.WriteAllBytes(stale, new byte[4096]);
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow - TimeSpan.FromHours(2));
        File.WriteAllBytes(Path.Combine(temp, "idnet-update-golden-streaming"), new byte[64]); // fresh: invisible to both routes
        var staleTmp = Path.Combine(state, "profiles.json.tmp"); // the atomic save's sibling, left by a crash
        File.WriteAllBytes(staleTmp, new byte[512]);
        File.SetLastWriteTimeUtc(staleTmp, DateTime.UtcNow - TimeSpan.FromHours(2));
        fx.App.Updates.TempDirectory = temp;
        fx.App.TempFiles = new TempFilesService(fx.App.Updates, state, executablePath: null);
    }


    // ---- capture / pin ------------------------------------------------------------------------------

    /// <summary>Runs one scenario on a fresh fixture and pins its response envelope against goldens/{name}.json (byte-for-byte after the
    /// documented normalization). Missing golden → loud failure with the regeneration command.</summary>
    private static async Task CaptureAsync(string name, HttpMethod method, string path, Func<Fixture, Task<HttpResponseMessage>> send)
    {
        using var fx = new Fixture();
        var res = await send(fx);
        var body = Normalize(await res.Content.ReadAsStringAsync());
        var actual = new JsonObject
        {
            ["method"] = method.Method,
            ["path"] = path,
            ["status"] = (int)res.StatusCode,
            ["contentType"] = res.Content.Headers.ContentType?.ToString(),
            ["body"] = JsonNode.Parse(body), // every pinned shape is JSON — parse + re-serialize canonically so formatting noise never leaks in
        }.ToJsonString(GoldenJson) + "\n";

        var file = Path.Combine(GoldenDir(), name + ".json");
        if (Regenerate)
        {
            Directory.CreateDirectory(GoldenDir());
            File.WriteAllText(file, actual);
            return;
        }

        Assert.True(File.Exists(file), $"golden fixture {file} missing — generate with: IDNET_REGOLDEN=1 dotnet test --filter ApiContractGoldenTests");
        Assert.Equal(File.ReadAllText(file), actual);
    }

    /// <summary>Volatile fields normalized before pinning so the fixtures stay deterministic across runs while their SHAPES stay pinned:
    /// appVersion/currentVersion drift with every release build; generated ids (profiles, access rules, forwards — 32-hex Guids) are random
    /// per run (their semantics are covered by the unit suites); download filenames carry the request instant. The diag report adds two:
    /// startedUtc pins to @iso@ (run instant) and every durationMs collapses to -1 (probe timings always move — the placeholder keeps the
    /// "number here" shape pinned). Neither key appears in any pre-existing golden, so these rules never touch older fixtures.</summary>
    private static string Normalize(string body)
    {
        body = System.Text.RegularExpressions.Regex.Replace(body, "\"appVersion\":\"[^\"]+\"", "\"appVersion\":\"@app-version@\"");
        body = System.Text.RegularExpressions.Regex.Replace(body, "\"currentVersion\":\"[^\"]+\"", "\"currentVersion\":\"@build-version@\"");
        body = System.Text.RegularExpressions.Regex.Replace(body, @"\b[0-9a-f]{32}\b", "@id@");
        body = System.Text.RegularExpressions.Regex.Replace(body, @"\d{8}T\d{6}Z", "@stamp@");
        body = System.Text.RegularExpressions.Regex.Replace(body, "\"startedUtc\":\"[^\"]*\"", "\"startedUtc\":\"@iso@\"");
        // spec #301: a check records its instant, so the update snapshot carries lastCheck.atUtc (an ISO DateTimeOffset, which the
        // \d{8}T\d{6}Z stamp rule above does not match) — fold the instant, the key and the outcome/detail shape stay pinned. Only the
        // two update fixtures carry the key today, so no older fixture is touched.
        body = System.Text.RegularExpressions.Regex.Replace(body, "\"atUtc\":\"[^\"]*\"", "\"atUtc\":\"@iso@\"");
        body = System.Text.RegularExpressions.Regex.Replace(body, "\"durationMs\":-?\\d+(?:\\.\\d+)?(?:[eE][-+]?\\d+)?", "\"durationMs\":-1");
        // plan android-notification-tap-shows-disconnected task 03: /api/state carries a monotonic per-process capture stamp (stateSeq)
        // that counts up with every request/frame in ANY run; collapse it to -1 so the "number here" shape stays pinned. The key appears
        // only in state frames, so no older fixture is touched.
        body = System.Text.RegularExpressions.Regex.Replace(body, "\"stateSeq\":-?\\d+", "\"stateSeq\":-1");
        // plan #71 task 02: a Connecting frame's status quotes the dialed endpoint, and state-connecting's control port is the OS-assigned
        // one of its hanging loopback listener — fold the two port numbers, the host and the words around them stay pinned. No other
        // golden carries a "control :" text, so older fixtures are untouched.
        body = System.Text.RegularExpressions.Regex.Replace(body, @"control :\d+, data udp :\d+", "control :@port@, data udp :@port@");
        // spec #237 S3: temp-source roots are per-run machine directories — the row's SHAPE (a string here) is what gets
        // pinned, the concrete folder is not. The "root" key exists only in the temp fixtures, so older fixtures are untouched.
        body = System.Text.RegularExpressions.Regex.Replace(body, "\"root\":\"[^\"]*\"", "\"root\":\"@root@\"");
        return body;
    }

    /// <summary>Pins a NON-JSON response (the text/plain log download): status + content-type + content-disposition + raw body as a string.
    /// The far-past-window scenarios keep the body empty and deterministic despite the process-global AppLog ring.</summary>
    private static async Task CaptureTextAsync(string name, HttpMethod method, string path, Func<Fixture, Task<HttpResponseMessage>> send)
    {
        using var fx = new Fixture();
        var res = await send(fx);
        var actual = new JsonObject
        {
            ["method"] = method.Method,
            ["path"] = path,
            ["status"] = (int)res.StatusCode,
            ["contentType"] = res.Content.Headers.ContentType?.ToString(),
            ["contentDisposition"] = Normalize(res.Content.Headers.ContentDisposition?.ToString() ?? ""),
            ["body"] = Normalize(await res.Content.ReadAsStringAsync()),
        }.ToJsonString(GoldenJson) + "\n";

        var file = Path.Combine(GoldenDir(), name + ".json");
        if (Regenerate)
        {
            Directory.CreateDirectory(GoldenDir());
            File.WriteAllText(file, actual);
            return;
        }

        Assert.True(File.Exists(file), $"golden fixture {file} missing — generate with: IDNET_REGOLDEN=1 dotnet test --filter ApiContractGoldenTests");
        Assert.Equal(File.ReadAllText(file), actual);
    }

    private static StringContent Content(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static string GoldenDir()
    {
        var dir = AppContext.BaseDirectory; // walk up to the repo root (the IdNet.slnx anchor) so the goldens resolve from any build output layout
        while (dir is not null && !File.Exists(Path.Combine(dir, "IdNet.slnx")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return Path.Combine(dir!, "tests", "IdNet.Client.Core.Tests", "goldens");
    }

    // ---- fixture: real DesktopApp + ClientWebServer over temp paths, recording platform --------------

    private sealed class Fixture : IDisposable
    {
        public readonly string Dir;
        public readonly DesktopApp App;
        public readonly ClientWebServer Web;
        public readonly HttpClient Http;

        public Fixture()
        {
            Dir = Directory.CreateTempSubdirectory("idnet-golden-").FullName;
            App = TestClientApp.Create(Path.Combine(Dir, "profiles.json"), Path.Combine(Dir, "stats.json"),
                Path.Combine(Dir, "routing.json"), new RecordingPlatform(),
                Path.Combine(Dir, "update-settings.json"), Path.Combine(Dir, "connection-state.json"),
                manifestFetcher: _ => Task.FromResult<string?>(null)); // spec #378: no source seeded → the start-of-life check falls back to the official feed; this fixture stays network-free (null answer → the check records unreachable)
            // Keep every engine-side state file out of the real user config dir (the DesiredConnectionStateTests discipline):
            App.Engine.DohProviderRoutesStatePath = Path.Combine(Dir, "doh-routes.json");
            App.Engine.LocalExitStatePath = Path.Combine(Dir, "local-exit.json");
            App.Engine.ProviderHostResolver = _ => []; // no network, no local resolver in this test
            Web = new ClientWebServer(new WebOptions("127.0.0.1", 0, Token, App));
            Web.Start();
            Http = new HttpClient { BaseAddress = new Uri(Web.BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
        }

        /// <summary>A profile straight into the store (the same object the endpoints drive); returns its id for connect bodies.
        /// A non-null serverPubHex is stored verbatim ("" = the refused missing-server-key case), null gets a valid one. The control
        /// port defaults to the deliberately dead 1; only the connecting-state scenario dials a live (hanging) listener instead.</summary>
        public string AddProfile(string name, string? serverPubHex = null, int tcpPort = 1)
        {
            var p = App.AddProfile(new Profile
            {
                Name = name,
                Host = "127.0.0.1",
                TcpPort = tcpPort, // default: a deliberately dead control port: deterministic "never really connects" without a server fixture
                UdpPort = 1,
                ServerPubHex = serverPubHex ?? new string('e', 64),
                NodeKeyHex = new string('b', 64),
                Network = "default",
            });
            return p.Id;
        }

        public Task<HttpResponseMessage> SendAsync(HttpMethod m, string path, object? body = null)
        {
            var req = new HttpRequestMessage(m, path)
            {
                Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
            };
            if (body is not null)
            {
                req.Content = Content(body);
            }

            return Http.SendAsync(req);
        }

        /// <summary>Sends an exact raw request body (garbage-JSON and verbatim-config scenarios) with a JSON content-type — what the
        /// adapter reads into <see cref="IdNet.Client.Web.Api.ApiRequest.Body"/> unchanged.</summary>
        public Task<HttpResponseMessage> SendRawAsync(HttpMethod m, string path, string body)
        {
            var req = new HttpRequestMessage(m, path)
            {
                Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };

            return Http.SendAsync(req);
        }

        public void Dispose()
        {
            Http.Dispose();
            Web.DisposeAsync().AsTask().GetAwaiter().GetResult();
            App.Engine.Shutdown(); // cancel any pump the accepted-connect scenario started — nothing outlives the fixture
            App.Dispose();         // stops the settings-file watchers
            try { Directory.Delete(Dir, true); } catch { /* temp cleanup */ }
        }
    }

    /// <summary>Records every kernel-facing call (the ClientDnsModesTests pattern): a connect runs on a loopback TUN pair with zero host footprint.</summary>
    private sealed class RecordingPlatform : IClientPlatform
    {
        public int TunCreations; // every CreateTun() call = one real connect attempt
        public string Name => "recording";
        public ITun CreateTun() { TunCreations++; return LoopbackTun.CreatePair().A; }
        public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null) { }
        public void SetupFullTunnel(TunnelRouting r) { }
        public void TeardownFullTunnel(TunnelRouting r) { }
        public string? ExitNodeUnsupported => null;
        public void SetupExitNodeNat() { }
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) { }
        public void TeardownDnsRedirect() { }
        public string? LocalExitUnsupported => null;
        public void SetupLocalExitBase(TunnelRouting r) { }
        public void InstallGlobalTunnelDefault() { }
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(IPAddress d) { }
        public void AddTunnelRoute(IPAddress d) { }
        public void RemoveDirectRoute(IPAddress d) { }
        public void RemoveTunnelRoute(IPAddress d) { }
        public void AddTunnelPrefixRoute(string cidr) { }
        public void RemoveTunnelPrefixRoute(string cidr) { }
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null); // present for the interface — this harness never installs anything
    }
}
