using System.Net;
using System.Text;
using IdNet.Core.Coordination;
using IdNet.Core.Logging;
using IdNet.Core.Settings;
using IdNet.Server.Logging;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>GET/PUT /api/logs/level over real HTTP (plan sqlite-storage-and-server-dashboard task 06), following the LogsWebApiTests
/// harness against a temp data dir with a wired <see cref="SettingsStore"/>. Covers: auth on both verbs; the fresh-state answer
/// {warn, default} (spec #236: the server ships at warn); PUT debug revealing sub-info lines live through the ring without any restart;
/// source precedence — flag/env beat a
/// configured setting (simulated exactly how Program seeds: StartupLogLevel.Resolve applied to ServerLog) and a successful PUT moves the
/// effective source to "settings"; the established `bad 'level' — expected debug|info|warn|error` 400 wording for bad tokens AND malformed
/// bodies with nothing changed; persistence of the PUT value across a SettingsStore reopen plus the next-boot resolve picking it up. Shares
/// [Collection("server-log")] — this class mutates the process-wide ServerLog level switch and LevelSource.</summary>
[Collection("server-log")] // process-wide ServerLog state (level switch + source) — serialized against every other class touching it
public class LogLevelWebApiTests : IAsyncLifetime
{
    private const string Token = "level-web-test-token";

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly StubClientAdmin _clients = new();
    private string _dataDir = null!;
    private WebServer _web = null!;
    private HttpClient _http = null!;
    private SettingsStore _settings = null!;

    public LogLevelWebApiTests() => ServerLog.ResetForTests(); // clean switch/source even if a previous test died mid-PUT.

    public ValueTask InitializeAsync()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), $"idnet-levelweb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataDir);
        _settings = SettingsStore.Open(Path.Combine(_dataDir, "settings.json")); // same file Program opens: <data>/settings.json
        _web = new WebServer(new WebOptions(0, Token, _registry, _clients, Settings: _settings));
        _web.Start();
        _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _web.DisposeAsync();
        ServerLog.ResetForTests(); // never leave a switched level or a source label behind for other suites.
        try { Directory.Delete(_dataDir, recursive: true); } catch { }
    }

    private HttpRequestMessage Req(HttpMethod m, string path, string? body = null) =>
        new(m, path)
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
            Content = body is null ? null : new StringContent(body, Encoding.UTF8, "application/json"),
        };

    private async Task<System.Text.Json.JsonDocument> SendAsync(HttpMethod m, string path, string? body = null)
    {
        using var res = await _http.SendAsync(Req(m, path, body));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return System.Text.Json.JsonDocument.Parse(await res.Content.ReadAsStringAsync());
    }

    /// <summary>Puts a level and asserts the 200 answer shape `{level, source}` — returns it.</summary>
    private async Task<(string Level, string Source)> PutLevelAsync(string jsonBody)
    {
        using var doc = await SendAsync(HttpMethod.Put, "/api/logs/level", jsonBody);
        var root = doc.RootElement;
        return (root.GetProperty("level").GetString()!, root.GetProperty("source").GetString()!);
    }

    // ---- auth ------------------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Get_And_Put_Level_Without_Token_Are_401()
    {
        using var get = await _http.GetAsync("/api/logs/level");
        Assert.Equal(HttpStatusCode.Unauthorized, get.StatusCode);

        using var put = await _http.PutAsync("/api/logs/level", new StringContent("""{"level":"error"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, put.StatusCode);
        Assert.Equal(LogLevel.Warn, ServerLog.MinimumLevel); // the refused PUT changed nothing (reset state = the default warn, spec #236).
    }

    // ---- default state -----------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fresh_State_Answers_Default_Warn()
    {
        using var doc = await SendAsync(HttpMethod.Get, "/api/logs/level");
        Assert.Equal("warn", doc.RootElement.GetProperty("level").GetString()); // IdNetLogging.DefaultLevel after ResetForTests…
        Assert.Equal("default", doc.RootElement.GetProperty("source").GetString()); // …nobody configured anything.
    }

    // ---- live switching ----------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Put_Debug_Reveals_Sub_Info_Lines_Live_Without_Restart()
    {
        Assert.Equal(("info", "settings"), await PutLevelAsync("""{"level":"info"}""")); // answer carries the GET shape with source settings.
        var hidden = $"hidden-{Guid.NewGuid():N}";
        ServerLog.Debug(hidden); // below the floor: never enters ring or store — that IS the switch taking effect immediately.
        using (var before = await SendAsync(HttpMethod.Get, $"/api/logs?q={Uri.EscapeDataString(hidden)}"))
        {
            Assert.Empty(before.RootElement.GetProperty("entries").EnumerateArray());
        }

        Assert.Equal(("debug", "settings"), await PutLevelAsync("""{"level":"debug"}""")); // no restart happens anywhere in this test.
        var revealed = $"revealed-{Guid.NewGuid():N}";
        ServerLog.Debug(revealed); // same process, same endpoints: debug now passes the LoggingLevelSwitch into the ring…
        using var after = await SendAsync(HttpMethod.Get, $"/api/logs?q={Uri.EscapeDataString(revealed)}");
        Assert.Equal([revealed], after.RootElement.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("message").GetString()!).ToArray());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Level_Tokens_Are_Case_Insensitive_And_Trimmable_Like_The_Flag_Parser()
    {
        Assert.Equal(("warn", "settings"), await PutLevelAsync("""{"level":" WARN "}""")); // TryParseLevel semantics shared with --log-level.
        using var doc = await SendAsync(HttpMethod.Get, "/api/logs/level");
        Assert.Equal("warn", doc.RootElement.GetProperty("level").GetString());
    }

    // ---- source precedence -------------------------------------------------------------------------------------------

    /// <summary>Simulates a boot exactly like Program.cs does it: resolve over flag/env/settings-token and apply to ServerLog.</summary>
    private void SeedStartupLevel(string? flagValue, string? envValue)
    {
        var (level, source) = StartupLogLevel.Resolve(flagValue, envValue, _settings.Get<string?>(SettingsStore.LogLevelKey, null));
        ServerLog.MinimumLevel = level;
        ServerLog.LevelSource = source;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Flag_Beats_Settings_At_Startup_And_Put_Then_Wins_For_This_Process()
    {
        _settings.LogLevel = LogLevel.Warn; // settings.json says warn…
        SeedStartupLevel(flagValue: "error", envValue: null); // …but the operator passed --log-level error → hard override for this boot.

        using (var doc = await SendAsync(HttpMethod.Get, "/api/logs/level"))
        {
            Assert.Equal("error", doc.RootElement.GetProperty("level").GetString()); // GET reflects the EFFECTIVE (flag) level…
            Assert.Equal("flag", doc.RootElement.GetProperty("source").GetString()); // …and names its source.
        }

        Assert.Equal(("info", "settings"), await PutLevelAsync("""{"level":"info"}""")); // a PUT applies now and reports source settings —
        using (var afterPut = await SendAsync(HttpMethod.Get, "/api/logs/level"))         // the effective value genuinely comes from there on;
        {
            Assert.Equal("info", afterPut.RootElement.GetProperty("level").GetString());  // the flag only re-asserts at the NEXT boot.
            Assert.Equal("settings", afterPut.RootElement.GetProperty("source").GetString());
        }

        Assert.Equal(LogLevel.Info, ServerLog.MinimumLevel); // the live switch moved with it.
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Env_Beats_Settings_And_Settings_Beat_Default_In_Resolution()
    {
        _settings.LogLevel = LogLevel.Warn;
        SeedStartupLevel(flagValue: null, envValue: "error"); // IDNET_LOG_LEVEL is still a hard override over the setting.
        using (var doc = await SendAsync(HttpMethod.Get, "/api/logs/level"))
        {
            Assert.Equal("error", doc.RootElement.GetProperty("level").GetString());
            Assert.Equal("env", doc.RootElement.GetProperty("source").GetString());
        }

        // The full precedence table pinned directly (same call Program makes):
        Assert.Equal((LogLevel.Error, StartupLogLevel.SourceFlag), StartupLogLevel.Resolve("error", "warn", "debug"));
        Assert.Equal((LogLevel.Error, StartupLogLevel.SourceEnv), StartupLogLevel.Resolve(null, "error", "warn"));
        Assert.Equal((LogLevel.Warn, StartupLogLevel.SourceSettings), StartupLogLevel.Resolve(null, null, "warn"));
        Assert.Equal((IdNetLogging.DefaultLevel, StartupLogLevel.SourceDefault), StartupLogLevel.Resolve(null, null, null));
        Assert.Equal((IdNetLogging.DefaultLevel, StartupLogLevel.SourceDefault), StartupLogLevel.Resolve(null, "  ", "garbage")); // blank env + garbage setting read as unset.
    }

    // ---- bad input ---------------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Bad_Level_Token_Is_400_With_Established_Wording_And_Changes_Nothing()
    {
        var before = ServerLog.MinimumLevel;
        foreach (var body in new[] { """{"level":"trace"}""", """{"level":5}""", "{}", "not json at all", "", """{"level":null}""", """{"other":"info"}""" })
        {
            using var res = await _http.SendAsync(Req(HttpMethod.Put, "/api/logs/level", body));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal("bad 'level' — expected debug|info|warn|error", // exact established wording…
                System.Text.Json.JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
            Assert.Equal(before, ServerLog.MinimumLevel);                 // …and neither the switch nor settings moved.
            Assert.False(File.Exists(Path.Combine(_dataDir, "settings.json")));
        }
    }

    // ---- persistence across reopen -------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Put_Persists_Across_Settings_Reopen_And_Seeds_The_Next_Boot()
    {
        Assert.Equal(("warn", "settings"), await PutLevelAsync("""{"level":"warn"}"""));

        // Simulated reopen: a FRESH SettingsStore over the same file sees exactly what the PUT wrote (canonical lowercase token on disk).
        var reopened = SettingsStore.Open(Path.Combine(_dataDir, "settings.json"));
        Assert.Equal(LogLevel.Warn, reopened.LogLevel);
        Assert.Contains("\"logLevel\": \"warn\"", File.ReadAllText(Path.Combine(_dataDir, "settings.json")));

        // Next boot WITHOUT flag/env picks it up as source "settings"; WITH them the override still wins (hard-override contract).
        Assert.Equal((LogLevel.Warn, StartupLogLevel.SourceSettings), StartupLogLevel.Resolve(null, null, reopened.Get<string?>(SettingsStore.LogLevelKey, null)));
        Assert.Equal((LogLevel.Error, StartupLogLevel.SourceFlag), StartupLogLevel.Resolve("error", null, reopened.Get<string?>(SettingsStore.LogLevelKey, null)));
    }

    // Stub: the level tests only need the registry for auth plumbing; the admin surfaces are never hit.
    private sealed class StubClientAdmin : IClientAdmin
    {
        public ClientConfig CreateClient(string name, string serverHost) => throw new NotSupportedException();
        public IReadOnlyList<ClientRecord> GetClients() => [];
        public bool RevokeClient(string clientId) => false;
    }
}
