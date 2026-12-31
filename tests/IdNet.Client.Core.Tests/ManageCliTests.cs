using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Cli;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Client.Web;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan manage-running-client task 03 — the one-shot <c>status</c> / <c>connect</c> / <c>disconnect</c>
/// commands driven through the real CLI entry point (<see cref="ClientHost.RunAsync"/>, Console captured like
/// <c>ClientHostCliTests</c>) against a live stub of the RUNNING instance: a real <see cref="ClientWebServer"/> on
/// port 0 over a temp-path <see cref="DesktopApp"/> (the DesktopWebApiTests / ApiContractGoldenTests fixture
/// pattern) with a loopback-TUN platform, so an accepted connect never touches the kernel. A profile's control port
/// is a hanging loopback listener (the golden State_Connecting scenario): the dial parks in the backlog, the session
/// stays connecting, and every state transition stays observable over the stub's own api. Serialized in
/// engine-shared: this captures the process-wide Console.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public class ManageCliTests : IAsyncLifetime, IDisposable
{
    private const string Binary = "idnet-client-test";
    private const string Usage = "idnet-client-test  start: profiles + web UI | cleanup-routing | -h | -v";
    private const string Token = "manage-cli-test-token";

    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-manage-cli-").FullName;
    private readonly DesktopApp _app;
    private readonly List<TcpListener> _listeners = [];
    private ClientWebServer _web = null!;
    private HttpClient _http = null!;
    private int _port;

    public ManageCliTests()
    {
        _app = TestClientApp.Create(Path.Combine(_dir, "profiles.json"), Path.Combine(_dir, "stats.json"),
            Path.Combine(_dir, "routing.json"),
            new LoopbackPlatform(), Path.Combine(_dir, "update-settings.json"), Path.Combine(_dir, "connection-state.json"));
        // Keep every engine-side state file out of the real user config dir (the ApiContractGoldenTests discipline).
        _app.Engine.DohProviderRoutesStatePath = Path.Combine(_dir, "doh-routes.json");
        _app.Engine.LocalExitStatePath = Path.Combine(_dir, "local-exit.json");
        _app.Engine.ProviderHostResolver = _ => []; // no network, no local resolver in this test
    }

    public ValueTask InitializeAsync()
    {
        _web = new ClientWebServer(new WebOptions("127.0.0.1", 0, Token, _app));
        _web.Start();
        _port = new Uri(_web.BaseUrl).Port;
        _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var l in _listeners)
        {
            l.Stop();
        }

        _http.Dispose();
        await _web.DisposeAsync();
        _app.Engine.Shutdown(); // cancel any pump an accepted connect started — nothing outlives the fixture
        _app.Dispose();
        try { Directory.Delete(_dir, true); } catch { /* temp cleanup */ }
    }

    public void Dispose()
    {
        // Disposal runs through DisposeAsync (IAsyncLifetime); nothing sync to release.
    }

    // ---- the CLI under test: ClientHost's real dispatch, Console captured ------------------------------------

    private async Task<(string Out, string Error, int Code)> RunCliAsync(params string[] args)
    {
        var @out = new StringWriter();
        var err = new StringWriter();
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        var prevDir = ConfigPaths.OverrideDirectory;
        try
        {
            Console.SetOut(@out);
            Console.SetError(err);
            // #447: the one-shot target resolves off the token file's URL line — the fixture temp dir holds no
            // web-token, so a real config dir can never steer the target (the OneShotTokenFallbackTests discipline).
            ConfigPaths.OverrideDirectory = _dir;
            var code = await ClientHost.RunAsync(args, new ClientHostOptions(Binary, Usage, new NeverTouchedPlatform()));
            return (@out.ToString(), err.ToString(), code);
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
            ConfigPaths.OverrideDirectory = prevDir;
        }
    }

    private string[] Target(params string[] args) => [.. args, "--web-port", _port.ToString(), "--web-token", Token];

    // ---- the stub instance's own api (the running app the command must reach) ---------------------------------

    private async Task<string> StateAsync()
    {
        var res = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/state")
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
        });
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("state").GetString()!;
    }

    /// <summary>A profile straight into the running app's store (the golden-fixture pattern); <paramref name="controlPort"/>
    /// is a hanging listener so the session parks in Connecting, the dead port 1 fails it in the background.</summary>
    private string AddProfile(string name, int controlPort = 1) =>
        _app.AddProfile(new Profile
        {
            Name = name,
            Host = "127.0.0.1",
            TcpPort = controlPort,
            UdpPort = 1,
            ServerPubHex = new string('e', 64),
            NodeKeyHex = new string('b', 64),
            Network = "default",
        }).Id;

    /// <summary>A loopback listener that accepts the dial into its backlog but never Accept()s — the handshake waits,
    /// the session stays Connecting (the golden State_Connecting trick).</summary>
    private int HangingPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        _listeners.Add(l);
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    /// <summary>A port a listener had and gave back — nothing can be listening on it (loopback: refused on connect).</summary>
    private static int ClosedPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    // ---- AC 1: status echoes the running session's fields ------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Status_Echoes_Every_Field_Of_The_Idle_Session()
    {
        var (output, _, code) = await RunCliAsync(Target("status"));

        Assert.Equal(0, code);
        Assert.Contains("state      : idle", output);
        Assert.Contains("profile    : —", output);
        Assert.Contains("overlay IP : —", output);
        Assert.Contains("gateway    : —", output);
        Assert.Contains($"web ui     : http://127.0.0.1:{_port}", output);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Status_Echoes_A_Live_Session_State_And_Profile()
    {
        var id = AddProfile("office", HangingPort()); // connected-looking as far as this env reaches: a live Connecting session
        var seeded = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/connect")
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
            Content = new StringContent(JsonSerializer.Serialize(new { profileId = id }), Encoding.UTF8, "application/json"),
        });
        Assert.Equal(HttpStatusCode.Accepted, seeded.StatusCode);

        var (output, _, code) = await RunCliAsync(Target("status"));

        Assert.Equal(0, code);
        Assert.Contains("state      : connecting", output);
        Assert.Contains("profile    : office", output);
    }

    // ---- AC 2: status against no instance -----------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Status_On_A_Closed_Port_Says_Start_The_Client_First_With_The_Port()
    {
        var closed = ClosedPort();

        var (_, error, code) = await RunCliAsync("status", "--web-port", closed.ToString());

        Assert.Equal(1, code);
        // #447: the error names the host and port actually tried and both correcting flags.
        Assert.Contains($"error: cannot reach the running {Binary} web ui at 127.0.0.1:{closed}:", error);
        Assert.Contains("start the client first (or pass --web-host IP / --web-port PORT)", error);
    }

    // ---- AC 3/4: connect drives the running instance's POST /api/connect ----------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Connect_By_Profile_Name_Resolves_To_The_Id_And_Starts_The_Session()
    {
        AddProfile("office", HangingPort());

        var (output, error, code) = await RunCliAsync(Target("connect", "office"));

        Assert.Equal(0, code);
        Assert.Contains("connect requested", output);
        // The request reached the running app — and the NAME was resolved before sending: #351 resolves any argument
        // to the one profile either way, and the stub's own api proves the request landed (Connecting + the stored label).
        Assert.Equal("connecting", await StateAsync());
        Assert.Equal("office", await GetActiveProfileLabelAsync()); // the live session carries the named profile
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Connect_Unknown_Name_Resolves_To_The_One_Profile_And_Starts_It()
    {
        AddProfile("office", HangingPort()); // the store holds the ONE profile…

        var (_, _, code) = await RunCliAsync(Target("connect", "nosuchprofile")); // …and an unknown name is a compatibility seam (#351): the server resolves it to the one profile

        Assert.Equal(0, code); // accepted — the "unknown profile" refusal is gone with the multi-profile surface
        Assert.Equal("connecting", await StateAsync());
        Assert.Equal("office", await GetActiveProfileLabelAsync()); // the live session carries the stored profile, not the raw name
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Connect_With_An_Empty_Store_Echoes_The_Import_Refusal_And_Exits_Two()
    {
        var (_, error, code) = await RunCliAsync(Target("connect", "nosuchprofile")); // no profile imported — any name refuses the same way

        Assert.Equal(2, code);
        Assert.Contains("no profile — import a config first", error); // the server's refusal, verbatim, on stderr
    }

    // ---- AC 5: disconnect after a connect ------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Disconnect_After_Connect_Tears_The_Session_Down()
    {
        AddProfile("office", HangingPort());
        Assert.Equal(0, (await RunCliAsync(Target("connect", "office"))).Code);
        Assert.Equal("connecting", await StateAsync());

        var (output, _, code) = await RunCliAsync(Target("disconnect"));

        Assert.Equal(0, code);
        Assert.Contains("disconnect requested", output);
        Assert.Equal("idle", await WaitForStateAsync("idle")); // the POST reached the app: the session tears down
    }

    // ---- AC 6: unreachable + per-command help ---------------------------------------------------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("connect")]
    [InlineData("disconnect")]
    public async Task Connect_And_Disconnect_On_A_Closed_Port_Exit_One_With_The_Established_Error(string command)
    {
        var closed = ClosedPort();

        var (_, error, code) = await RunCliAsync(command, "--web-port", closed.ToString());

        Assert.Equal(1, code);
        Assert.Contains($"cannot reach the running {Binary} web ui", error);
        Assert.Contains(closed.ToString(), error);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("status", "idnet-client-test status [--web-port N] [--web-host IP]")]
    [InlineData("connect", "idnet-client-test connect [profile-name] [--web-port N] [--web-host IP]")]
    [InlineData("disconnect", "idnet-client-test disconnect [--web-port N] [--web-host IP]")]
    public async Task Each_Command_Prints_Its_Usage_On_Help_And_Exits_Zero(string command, string expected)
    {
        var (output, _, code) = await RunCliAsync(command, "--help");

        Assert.Equal(0, code);
        Assert.Contains($"usage: {expected}", output);
    }

    // ---- #447: the one-shot target — flags > the token file's URL line > loopback ---------------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(null, null, null, "http://127.0.0.1:8788")] // nothing given: the loopback default
    [InlineData("10.1.2.3", null, null, "http://10.1.2.3:8788")] // the host flag alone
    [InlineData(null, 7000, null, "http://127.0.0.1:7000")] // the port flag alone
    [InlineData("10.1.2.3", 7000, "http://127.0.0.2:9000\nT", "http://10.1.2.3:7000")] // the flags beat the file
    [InlineData(null, null, "http://127.0.0.2:9000\nT", "http://127.0.0.2:9000")] // the file's bind, no flags
    [InlineData(null, null, "http://0.0.0.0:9000\nT", "http://127.0.0.1:9000")] // an unspecified v4 bind is loopback
    [InlineData(null, null, "http://[::]:9000\nT", "http://[::1]:9000")] // an unspecified v6 bind is loopback
    [InlineData(null, null, "http://router.lan:9000\nT", "http://127.0.0.1:8788")] // a host name is not an IP literal
    [InlineData(null, null, "https://127.0.0.2:9000\nT", "http://127.0.0.1:8788")] // the web ui is plain http
    [InlineData(null, null, "T", "http://127.0.0.1:8788")] // a one-line file is a bare token, not {url}\n{token}
    [InlineData(null, 7000, "http://127.0.0.2:9000\nT", "http://127.0.0.2:7000")] // the port flag beats the file's port
    public void One_Shot_Target_Resolution(string? hostFlag, int? portFlag, string? tokenFileText, string expected)
    {
        Assert.Equal(new Uri(expected), OneShotClient.ResolveBaseUrl(hostFlag, portFlag, tokenFileText));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task One_Shot_Web_Host_Must_Be_An_Ip_Literal()
    {
        var (_, error, code) = await RunCliAsync("status", "--web-host", "example");

        Assert.Equal(2, code);
        Assert.Contains("error: --web-host 'example' is not an IP address", error);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task One_Shot_Web_Host_Needs_An_Value()
    {
        var (_, error, code) = await RunCliAsync("status", "--web-host");

        Assert.Equal(2, code);
        Assert.Contains("error: --web-host needs a HOST argument", error);
    }

    // ---- helpers over the stub's api ------------------------------------------------------------------------------

    /// <summary>The live session's profile label straight from GET /api/state — what the golden State_Connecting frame pins.</summary>
    private async Task<string?> GetActiveProfileLabelAsync()
    {
        var res = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/state")
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
        });
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("profile", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    }

    /// <summary>Waits (bounded) for the stub's session to reach <paramref name="expected"/> — the teardown is
    /// fire-and-forget server-side, so the observable outcome lands within a poll, not on the response.</summary>
    private async Task<string> WaitForStateAsync(string expected)
    {
        var state = await StateAsync();
        for (var i = 0; i < 50 && state != expected; i++)
        {
            await Task.Delay(100);
            state = await StateAsync();
        }

        return state;
    }

    /// <summary>Loopback-TUN platform (the ApiContractGoldenTests RecordingPlatform): an accepted connect runs on an
    /// in-memory TUN pair and never touches the kernel or the host's routing table.</summary>
    private sealed class LoopbackPlatform : IClientPlatform
    {
        public string Name => "loopback-test";
        public ITun CreateTun() => LoopbackTun.CreatePair().A;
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
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    /// <summary>The platform handed to <see cref="ClientHost.RunAsync"/> for the CLI side: every kernel-facing member
    /// refuses by name, so a one-shot command reaching anything past the dispatch switch fails the test instead of
    /// simulating a host start (the ClientHostCliTests DispatchPlatform discipline).</summary>
    private sealed class NeverTouchedPlatform : IClientPlatform
    {
        public string Name => "never-touched";
        public ITun CreateTun() => throw new PlatformNotSupportedException("a one-shot dispatch must not open a TUN");
        public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null) => throw new PlatformNotSupportedException();
        public void SetupFullTunnel(TunnelRouting r) => throw new PlatformNotSupportedException();
        public void TeardownFullTunnel(TunnelRouting r) { }
        public string? ExitNodeUnsupported => "test platform";
        public void SetupExitNodeNat() => throw new PlatformNotSupportedException();
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => throw new PlatformNotSupportedException();
        public void TeardownDnsRedirect() { }
        public string? LocalExitUnsupported => "test platform";
        public void SetupLocalExitBase(TunnelRouting r) => throw new PlatformNotSupportedException();
        public void InstallGlobalTunnelDefault() => throw new PlatformNotSupportedException();
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(IPAddress d) => throw new PlatformNotSupportedException();
        public void AddTunnelRoute(IPAddress d) => throw new PlatformNotSupportedException();
        public void RemoveDirectRoute(IPAddress d) { }
        public void RemoveTunnelRoute(IPAddress d) { }
        public void AddTunnelPrefixRoute(string cidr) => throw new PlatformNotSupportedException();
        public void RemoveTunnelPrefixRoute(string cidr) { }
        public void CleanupRouting() => throw new PlatformNotSupportedException();
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => throw new PlatformNotSupportedException();
    }
}
