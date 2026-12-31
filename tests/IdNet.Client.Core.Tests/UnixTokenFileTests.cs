using System.Net;
using System.Net.Sockets;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Cli;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
using IdNet.Client.Web;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan manage-running-client task 04 — the token file on the Unix clients. The mechanics (write keeps the
/// Windows <c>{url}\n{token}</c> format and lands 0600 on this OS; the token is the file's LAST non-empty line for
/// reader and writer alike; precedence flag &gt; env &gt; file &gt; generated; the start banner never prints a secret
/// the run generated) are driven here, plus one live use case: <c>status</c> authenticates from the file the host
/// wrote, in either format. The <see cref="ClientHost.TokenFileActionFor"/> clear matrix stays as TokenFileTests
/// pins it. A full <see cref="ClientHost.RunAsync"/> start (banner + journal cleanliness on a real service) cannot
/// complete in the suite — same documented limit as TokenFileTests — so it is a manual check in the task Result.
/// Serialized in engine-shared: the live case captures the process-wide Console like ManageCliTests.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public class UnixTokenFileTests : IAsyncLifetime
{
    private const string Binary = "idnet-client-test";
    private const string Token = "unix-token-file-test-token";

    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-unix-token-").FullName;
    private readonly DesktopApp _app;
    private ClientWebServer _web = null!;
    private int _port;

    public UnixTokenFileTests()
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
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _web.DisposeAsync();
        _app.Engine.Shutdown();
        _app.Dispose();
        try { Directory.Delete(_dir, true); } catch { /* temp cleanup */ }
    }

    // ---- AC 1: the write lands {url}\n{token} at mode 0600 on this OS ------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Write_Persists_Url_Then_Token_At_Mode_0600()
    {
        var path = Path.Combine(_dir, "web-token");

        ClientHost.WriteTokenFile(path, "http://127.0.0.1:8788", "0123456789abcdef");

        Assert.Equal("http://127.0.0.1:8788\n0123456789abcdef", File.ReadAllText(path));
        if (OperatingSystem.IsWindows())
        {
            return; // file mode bits are a Unix concept; GetUnixFileMode throws PlatformNotSupportedException there
        }

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path)); // exactly 0600, not the umask's 0644
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Restart_Write_Tightens_A_Preexisting_Loose_Token_File()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the 0644 preexisting file (older build, foreign umask) and the tightening are Unix mechanics
        }

        var path = Path.Combine(_dir, "web-token");
        File.WriteAllText(path, "http://127.0.0.1:8788\nstale-token");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        ClientHost.WriteTokenFile(path, "http://127.0.0.1:8788", "fresh-token"); // the token-reuse restart rewrites it

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    // ---- AC 2: precedence — flag/env beat the token file, which beats generating ---------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Operator_Token_Beats_The_Token_File_Which_Beats_Generating()
    {
        // CliOptions already folds flag > env IDNET_WEB_TOKEN into one operator token (pinned by
        // WebTokenEnvFallbackTests); this is the remaining leg: operator > file > generated (null = mint one).
        Assert.Equal("operator", ClientHost.ResolveWebToken("operator", $"http://127.0.0.1:8788\n{Token}"));
        Assert.Equal(Token, ClientHost.ResolveWebToken(null, $"http://127.0.0.1:8788\n{Token}"));
        Assert.Null(ClientHost.ResolveWebToken(null, null)); // no flag/env, no file → generate
        Assert.Null(ClientHost.ResolveWebToken(null, "\n \n")); // file present without a token line → generate
    }

    // ---- the one content contract both consumers share (reconciliation note) -------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Token_Is_The_Last_NonEmpty_Line_In_Either_Format()
    {
        Assert.Equal("abcd1234", ClientHost.TokenFileToken("http://127.0.0.1:8788\nabcd1234")); // the {url}\n{token} format WriteTokenFile writes
        Assert.Equal("abcd1234", ClientHost.TokenFileToken("http://127.0.0.1:8788\r\nabcd1234\r\n")); // Windows line endings
        Assert.Equal("abcd1234", ClientHost.TokenFileToken("abcd1234\n")); // a token-only file
        Assert.Equal("abcd1234", ClientHost.TokenFileToken("abcd1234"));
        Assert.Null(ClientHost.TokenFileToken(null)); // absent file reads as unset, like empty/blank ones
        Assert.Null(ClientHost.TokenFileToken(" \n\t\n"));
    }

    // ---- AC 3: the start banner keeps the run's own secret off stdout --------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Auto_Token_Banner_Prints_Url_And_File_Path_Never_The_Token()
    {
        var file = "/root/.config/idnet/web-token";

        var lines = ClientHost.FormatWebUiBanner("http://127.0.0.1:8788", "abcd1234secret", file);

        Assert.All(lines, line => Assert.DoesNotContain("abcd1234secret", line));
        Assert.Contains("http://127.0.0.1:8788", lines[0]);
        Assert.Contains(file, lines[0]);
        Assert.Contains("http://127.0.0.1:8788/?token=<", lines[1]); // the ready-to-open URL stays, the token is a placeholder
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Operator_Token_Banner_Still_Prints_The_Ready_To_Open_Url()
    {
        // TokenFile stays null for an operator token (flag/env) — today's output stands, it is their own secret.
        var lines = ClientHost.FormatWebUiBanner("http://127.0.0.1:8788", "abcd1234secret", null);

        Assert.Equal("web ui    : http://127.0.0.1:8788   token: abcd1234secret", lines[0]);
        Assert.Equal("open      : http://127.0.0.1:8788/?token=abcd1234secret   (SSH-tunnel in from another machine, like the server ui)", lines[1]);
    }

    // ---- the consumer use case: status authenticates from the host's file, either format --------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Status_Authenticates_From_The_Hosts_Token_File_In_Either_Format()
    {
        var previous = ConfigPaths.OverrideDirectory;
        var previousEnv = Environment.GetEnvironmentVariable("IDNET_WEB_TOKEN");
        var previousOut = Console.Out;
        var previousErr = Console.Error;
        try
        {
            Console.SetOut(new StringWriter()); // status echoes to the Console; the observable outcome here is the exit code
            Console.SetError(new StringWriter());
            ConfigPaths.OverrideDirectory = _dir;
            var tokenFile = ConfigPaths.File("web-token"); // exactly where ClientHost persists it — inside the override
            Environment.SetEnvironmentVariable("IDNET_WEB_TOKEN", null); // an env token would mask the fallback (process-global env writes: the same discipline WebTokenEnvFallbackTests carries)

            // the two-line {url}\n{token} file ClientHost.WriteTokenFile persists:
            File.WriteAllText(tokenFile, $"{_web.BaseUrl}\n{Token}");
            Assert.Equal(0, await RunStatusAsync());

            // the same secret as a bare token-only file:
            File.WriteAllText(tokenFile, $"{Token}\n");
            Assert.Equal(0, await RunStatusAsync());

            // and the file really is the auth source — without it the stub answers 401 → the established exit 1:
            File.Delete(tokenFile);
            Assert.Equal(1, await RunStatusAsync());
        }
        finally
        {
            ConfigPaths.OverrideDirectory = previous;
            Environment.SetEnvironmentVariable("IDNET_WEB_TOKEN", previousEnv);
            Console.SetOut(previousOut);
            Console.SetError(previousErr);
        }
    }

    // The production entry of the one-shot command (ClientHost's dispatch is the one-line `case "status":`).
    private Task<int> RunStatusAsync() => StatusCommand.RunAsync(["status", "--web-port", _port.ToString()], Binary);

    /// <summary>Loopback-TUN platform (the ManageCliTests fixture): an idle <c>/api/state</c> never touches the kernel.</summary>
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void WriteTokenFile_Is_Atomic_0600_And_A_Planted_Loose_Tmp_Survives_Unadopted()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // mode bits are a Unix concept
        }

        const string url = "http://127.0.0.1:8788";
        var path = Path.Combine(_dir, "web-token");
        const UnixFileMode secret = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        File.WriteAllText(path + ".tmp", "planted"); // #211: a planted tmp must never be adopted at its own mode
        File.SetUnixFileMode(path + ".tmp", secret | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        ClientHost.WriteTokenFile(path, url, Token);

        Assert.Equal(url + "\n" + Token, File.ReadAllText(path)); // format unchanged
        Assert.Equal(secret, File.GetUnixFileMode(path)); // born 0600, no chmod window — the planted 0644 temp was never adopted (#442: it survives as debris the *.tmp reclaimer owns)
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Preexisting_Loose_Token_File_Is_Tightened_On_Load_Read()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // mode bits are a Unix concept
        }

        const string url = "http://127.0.0.1:8788";
        var path = Path.Combine(_dir, "web-token");
        const UnixFileMode secret = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        File.WriteAllText(path, url + "\n" + Token); // an older build's 0644 file…
        File.SetUnixFileMode(path, secret | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        var contents = ClientHost.ReadTokenFileContents(path); // …the load-time read self-heals it (#211)

        Assert.Equal(Token, ClientHost.ResolveWebToken(null, contents)); // the read survives its own repair
        Assert.Equal(secret, File.GetUnixFileMode(path)); // tightened on load, not only on a rewrite
    }
}
