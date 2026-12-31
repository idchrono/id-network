using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Cli;
using IdNet.Client.Platform;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan manage-running-client #73 task 05 — the two lying edges of <see cref="CliOptions.Parse"/>:
/// (1) <c>--web abc</c> silently read as a bare <c>--web</c> and swallowed <c>abc</c> as the config path; now the
/// next non-flag argument IS the value and anything but <c>off</c>/a port is a usage error, while a following flag
/// keeps the bare-<c>--web</c> semantics. (2) An unknown option printed without the <c>error:</c> prefix every
/// other message carries. Pure-parse facts run through <see cref="CliOptions.Parse"/> with the env seam; the
/// exit-code proof runs through the real entry point <see cref="ClientHost.RunAsync"/>, whose platform stub
/// refuses by name — reaching it would fail the test, so a clean exit 2 also proves the refusal happens before
/// anything kernel-facing. Serialized in engine-shared: the exit-code tests capture Console like the host suites.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public class CliOptionsStrictTests
{
    private const string Binary = "idnet-client-test";
    private const string Usage = "idnet-client-test  start: profiles + web UI | cleanup-routing | -h | -v";

    // ---- criterion 1: `--web abc` is an honest usage error -----------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Web_With_A_Non_Port_Value_Is_A_Usage_Error()
    {
        var (opts, error) = CliOptions.Parse(["--web", "abc"], Usage, _ => null);

        Assert.Null(opts);
        Assert.Contains("bad --web port 'abc'", error);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Web_With_A_Non_Port_Value_Exits_Two_At_The_Host()
    {
        var (output, error, code) = await RunHostAsync("--web", "abc");

        Assert.Equal(2, code);
        Assert.Contains("error: bad --web port 'abc'", error);
        Assert.DoesNotContain(Usage, output);
    }

    // ---- criterion 2: unknown options carry the error: prefix ----------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Unknown_Option_Error_Starts_With_The_Error_Prefix_And_Keeps_Usage()
    {
        var (opts, error) = CliOptions.Parse(["--nope"], Usage, _ => null);

        Assert.Null(opts);
        Assert.StartsWith("error: unknown option: --nope", error);
        Assert.Contains(Usage, error); // the per-binary usage stays appended — the flag list is how an operator recovers
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Unknown_Option_Exits_Two_Printing_The_Prefixed_Message_At_The_Host()
    {
        var (_, error, code) = await RunHostAsync("--nope");

        Assert.Equal(2, code);
        Assert.Contains("error: unknown option: --nope", error);
    }

    // ---- criterion 3: the honest --web spellings and positional parsing are unchanged -----------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Bare_Web_Keeps_The_Default_Port()
    {
        var (opts, error) = CliOptions.Parse(["--web"], Usage, _ => null);

        Assert.Null(error);
        Assert.Equal(CliOptions.DefaultWebPort, opts!.WebPort);
        Assert.False(opts.WebOff);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Web_Port_Value_Is_Consumed_As_The_Port()
    {
        var (opts, error) = CliOptions.Parse(["--web", "9000"], Usage, _ => null);

        Assert.Null(error);
        Assert.Equal(9000, opts!.WebPort);
        Assert.False(opts.WebOff);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Web_Off_Is_Accepted_And_Consumed()
    {
        var (opts, error) = CliOptions.Parse(["--web", "off"], Usage, _ => null);

        Assert.Null(error);
        Assert.True(opts!.WebOff);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Web_FollowedBy_Another_Flag_Keeps_The_Bare_Web_Semantics()
    {
        var (opts, error) = CliOptions.Parse(["--web", "--exit-node"], Usage, _ => null);

        Assert.Null(error);
        Assert.Equal(CliOptions.DefaultWebPort, opts!.WebPort); // bare --web: default port, nothing swallowed
        Assert.False(opts.WebOff);
        Assert.True(opts.ExitNode);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Web_Port_Then_A_Bare_Config_Path_Still_Parses()
    {
        var (opts, error) = CliOptions.Parse(["--web", "9000", "node.json"], Usage, _ => null);

        Assert.Null(error);
        Assert.Equal(9000, opts!.WebPort);
        Assert.Equal("node.json", opts.ConfigPath); // the consumed value must not shift what the positional slot sees
        Assert.False(opts.ConfigFromDeepLink);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Bare_Deep_Link_Still_Rewrites_And_Is_Marked_As_Deep_Link()
    {
        var (opts, error) = CliOptions.Parse(["idnet://join?url=http%3A%2F%2F10.0.2.9%3A8888%2Fjoin%2FT0ken%2Fconfig"], Usage, _ => null);

        Assert.Null(error);
        Assert.Equal("http://10.0.2.9:8888/join/T0ken/config", opts!.ConfigPath);
        Assert.True(opts.ConfigFromDeepLink);
    }

    // ---- #220: --allow-insecure-config-url / IDNET_ALLOW_INSECURE_CONFIG_URL, the transport guard's escape hatch ----

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Allow_Insecure_Flag_Sets_The_Override()
    {
        var (opts, error) = CliOptions.Parse(["--config", "http://h:8787/join/t", "--allow-insecure-config-url"], Usage, _ => null);

        Assert.Null(error);
        Assert.True(opts!.AllowInsecureConfigUrl);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("1", true)]
    [InlineData("on", true)]
    [InlineData("0", false)]
    [InlineData("", false)]
    [InlineData("yes", false)] // unrecognized reads as unset — a typo must not silently open the transport
    public void Allow_Insecure_Env_Resolves_As_A_Bool_Flag(string env, bool expected)
    {
        var (opts, error) = CliOptions.Parse(["--config", "http://h:8787/join/t"], Usage, name => name == "IDNET_ALLOW_INSECURE_CONFIG_URL" ? env : null);

        Assert.Null(error);
        Assert.Equal(expected, opts!.AllowInsecureConfigUrl);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Neither_Flag_Nor_Env_Keeps_The_Guard_Armored()
        => Assert.False(CliOptions.Parse(["--config", "http://h:8787/join/t"], Usage, _ => null).Options!.AllowInsecureConfigUrl);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Flag_Wins_Over_A_Disallowing_Env()
        => Assert.True(CliOptions.Parse(["--config", "http://h:8787/join/t", "--allow-insecure-config-url"],
            Usage, name => name == "IDNET_ALLOW_INSECURE_CONFIG_URL" ? "0" : null).Options!.AllowInsecureConfigUrl);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Insecure_Fetch_Warns_Only_Where_The_Guard_Would_Have_Refused()
    {
        StartOptions WithHatch(bool open) => new("cfg", CliOptions.DefaultWebPort, false, "127.0.0.1", null, false, AllowInsecureConfigUrl: open);
        const string publicUrl = "http://203.0.113.10:8787/join/AbCdef1234567890123456/config";

        var warn = ClientHost.InsecureConfigFetchWarning(WithHatch(true), publicUrl);
        Assert.NotNull(warn); // the refused shape with the hatch open: exactly the fetch that earns the Warn
        Assert.Contains("--allow-insecure-config-url", warn);
        Assert.DoesNotContain("AbCdef1234567890123456", warn); // #211 rule: the warn line is token-free

        Assert.Null(ClientHost.InsecureConfigFetchWarning(WithHatch(false), publicUrl)); // hatch closed: the guard refuses, nothing warns
        Assert.Null(ClientHost.InsecureConfigFetchWarning(WithHatch(true), "https://203.0.113.10/join/t"));
        Assert.Null(ClientHost.InsecureConfigFetchWarning(WithHatch(true), "http://100.64.0.1:8787/join/t")); // overlay: allowed, nothing to warn about
        Assert.Null(ClientHost.InsecureConfigFetchWarning(WithHatch(true), "/etc/idnet/config.json")); // the file door never fetches
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Public_Plain_Http_Config_Url_Exits_Two_With_The_Rejection_And_Never_Talks()
    {
        // AC1, the CLI door: --config http://<public> exits non-zero with the rejection sentence — and the sentence IS
        // the zero-request proof: a attempted request (or DNS lookup) can only fail as a connect/resolver error.
        var dir = Path.Combine(Path.GetTempPath(), $"idnet-220-{Guid.NewGuid():N}");
        var prevOverride = ConfigPaths.OverrideDirectory; // ConfigPathsTests save/restore pattern: the real config dir stays untouched
        ConfigPaths.OverrideDirectory = dir; // empty profile store — the --config bootstrap branch reaches the fetch
        try
        {
            var (output, error, code) = await RunHostAsync(new GuardStubPlatform(), "--config", "http://203.0.113.10:8787/join/tok/config");

            Assert.Equal(2, code);
            Assert.Contains("bad --config", error);
            Assert.Contains("insecure config url:", error); // the stable prefix reaches stderr…
            Assert.Contains("https://", error);              // …with the fix…
            Assert.Contains("--allow-insecure-config-url", error); // …and the escape hatch named
            Assert.DoesNotContain("web ui", output); // exited before the web plane starts (and upstream of any TUN/port bind)
        }
        finally
        {
            ConfigPaths.OverrideDirectory = prevOverride;
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } // the settings/profile stores this run may have seeded in the temp dir
        }
    }

    // ---- the real entry point for the exit-code proofs -------------------------------------------------------------

    private static async Task<(string Out, string Error, int Code)> RunHostAsync(params string[] args)
    {
        var @out = new StringWriter();
        var err = new StringWriter();
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        try
        {
            Console.SetOut(@out);
            Console.SetError(err);
            var code = await ClientHost.RunAsync(args, new ClientHostOptions(Binary, Usage, new RefusalPlatform()));
            return (@out.ToString(), err.ToString(), code);
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }
    }

    /// <summary>Every kernel-touching member refuses by name: a parse error must return before the host ever asks the
    /// platform anything, so reaching any of these turns the exit-code test red instead of simulating a tunnel.</summary>
    private sealed class RefusalPlatform : IClientPlatform
    {
        public string Name => "test";
        public void CleanupRouting() => throw new PlatformNotSupportedException();
        public bool RoutingLeftoversPresent() => throw new PlatformNotSupportedException();

        public ITun CreateTun() => throw new PlatformNotSupportedException();
        public void ConfigureInterface(string iface, System.Net.IPAddress ip, string subnet, System.Net.IPAddress? ipv6 = null, string? subnetIpv6 = null) => throw new PlatformNotSupportedException();
        public void SetupFullTunnel(TunnelRouting routing) => throw new PlatformNotSupportedException();
        public void TeardownFullTunnel(TunnelRouting routing) => throw new PlatformNotSupportedException();
        public string? ExitNodeUnsupported => "test platform";
        public void SetupExitNodeNat() => throw new PlatformNotSupportedException();
        public void SetupDnsRedirect(int localPort, System.Net.IPAddress? serverAddress = null) => throw new PlatformNotSupportedException();
        public void TeardownDnsRedirect() => throw new PlatformNotSupportedException();
        public string? LocalExitUnsupported => "test platform";
        public void SetupLocalExitBase(TunnelRouting routing) => throw new PlatformNotSupportedException();
        public void InstallGlobalTunnelDefault() => throw new PlatformNotSupportedException();
        public void RemoveGlobalTunnelDefault() => throw new PlatformNotSupportedException();
        public void AddDirectRoute(System.Net.IPAddress destination) => throw new PlatformNotSupportedException();
        public void AddTunnelRoute(System.Net.IPAddress destination) => throw new PlatformNotSupportedException();
        public void RemoveDirectRoute(System.Net.IPAddress destination) => throw new PlatformNotSupportedException();
        public void RemoveTunnelRoute(System.Net.IPAddress destination) => throw new PlatformNotSupportedException();
        public void AddTunnelPrefixRoute(string cidr) => throw new PlatformNotSupportedException();
        public void RemoveTunnelPrefixRoute(string cidr) => throw new PlatformNotSupportedException();
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => throw new PlatformNotSupportedException();
    }

    /// <summary>#220: the start-flow stand-in — reaches the <c>--config</c> fetch without touching the kernel: the
    /// start's <c>CleanupRouting</c> is a no-op and teardown calls stay quiet, while anything that would build a
    /// session or a tunnel refuses by name (reaching one means the run got further than the rejection exit).</summary>
    private sealed class GuardStubPlatform : IClientPlatform
    {
        public string Name => "test";
        public void CleanupRouting() { }
        public bool RoutingLeftoversPresent() => false;

        public ITun CreateTun() => throw new PlatformNotSupportedException("a guard test must not open a TUN");
        public void ConfigureInterface(string iface, System.Net.IPAddress ip, string subnet, System.Net.IPAddress? ipv6 = null, string? subnetIpv6 = null) => throw new PlatformNotSupportedException();
        public void SetupFullTunnel(TunnelRouting routing) => throw new PlatformNotSupportedException();
        public void TeardownFullTunnel(TunnelRouting routing) { }
        public string? ExitNodeUnsupported => "test platform";
        public void SetupExitNodeNat() => throw new PlatformNotSupportedException();
        public void SetupDnsRedirect(int localPort, System.Net.IPAddress? serverAddress = null) => throw new PlatformNotSupportedException();
        public void TeardownDnsRedirect() { }
        public string? LocalExitUnsupported => "test platform";
        public void SetupLocalExitBase(TunnelRouting routing) => throw new PlatformNotSupportedException();
        public void InstallGlobalTunnelDefault() => throw new PlatformNotSupportedException();
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(System.Net.IPAddress destination) => throw new PlatformNotSupportedException();
        public void AddTunnelRoute(System.Net.IPAddress destination) => throw new PlatformNotSupportedException();
        public void RemoveDirectRoute(System.Net.IPAddress destination) { }
        public void RemoveTunnelRoute(System.Net.IPAddress destination) { }
        public void AddTunnelPrefixRoute(string cidr) => throw new PlatformNotSupportedException();
        public void RemoveTunnelPrefixRoute(string cidr) { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => throw new PlatformNotSupportedException();
    }

    /// <summary>The same in-process host harness as <see cref="RunHostAsync(string[])"/> but over a caller's platform
    /// stub — the #220 start-flow proof needs one that survives the start sequence up to the fetch.</summary>
    private static async Task<(string Out, string Error, int Code)> RunHostAsync(IClientPlatform platform, params string[] args)
    {
        var @out = new StringWriter();
        var err = new StringWriter();
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        try
        {
            Console.SetOut(@out);
            Console.SetError(err);
            var code = await ClientHost.RunAsync(args, new ClientHostOptions(Binary, Usage, platform));
            return (@out.ToString(), err.ToString(), code);
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }
    }
}
