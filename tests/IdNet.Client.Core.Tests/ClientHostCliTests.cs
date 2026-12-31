using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Cli;
using IdNet.Client.Platform;
using IdNet.Core.Logging;
using IdNet.Core.Net;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan silent-state-traps task 04 — the three CLI traps of <see cref="ClientHost.RunAsync"/>, driven through the
/// real entry points. (1) A bare run no longer prints Usage and exits — it falls through to <see cref="CliOptions.Parse"/>'s
/// defaults and reaches the single-instance gate (proven here against a live instance channel: "already running", exit 1 —
/// never the Usage banner). (2) A bare <c>idnet://</c> deep link with no reachable instance exits 2 with "no running client
/// instance" before the host starts; the hand-off branch over a live channel is unchanged. (3) <c>cleanup-routing</c>
/// verifies its own best-effort teardown through the new <see cref="IClientPlatform.RoutingLeftoversPresent"/> member:
/// surviving idnet-owned ip-rule slots / iptables chains exit 1 with a sudo hint. The Linux probe's pure parser runs on
/// realistic <c>ip rule show</c> / <c>iptables -S</c> text (no root); the real root and real-click outcomes are manual
/// checks (task file). Serialized in engine-shared: RunAsync seeds the process-wide AppLog level statics the other classes in that collection own.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public class ClientHostCliTests : IDisposable
{
    private const string Binary = "idnet-client-test";
    private const string Usage = "idnet-client-test  start: profiles + web UI | cleanup-routing | -h | -v";
    private const string DeepLink = "idnet://join?url=http%3A%2F%2F10.0.2.9%3A8888%2Fjoin%2FT0ken%2Fconfig";
    private const string DeepLinkUrl = "http://10.0.2.9:8888/join/T0ken/config";

    private readonly LogLevel _savedLevel = AppLog.MinimumLevel;
    private readonly string _savedSource = AppLog.LevelSource;

    public void Dispose()
    {
        AppLog.MinimumLevel = _savedLevel; // RunAsync seeds the process-wide level from settings/env — leave the lane as found
        AppLog.LevelSource = _savedSource;
    }

    private static ClientHostOptions Host(IClientPlatform platform) => new(Binary, Usage, platform);

    private static async Task<(string Out, string Error, int Code)> RunHostAsync(ClientHostOptions o, params string[] args)
    {
        var @out = new StringWriter();
        var err = new StringWriter();
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        try
        {
            Console.SetOut(@out);
            Console.SetError(err);
            var code = await ClientHost.RunAsync(args, o);
            return (@out.ToString(), err.ToString(), code);
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }
    }

    // ---- trap 1: bare start + help ---------------------------------------------------------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("-h")]
    [InlineData("--help")]
    public async Task Help_Still_Prints_Usage_And_Exits_Zero(string flag)
    {
        var (output, _, code) = await RunHostAsync(Host(new DispatchPlatform()), flag);

        Assert.Equal(0, code);
        Assert.Contains(Usage, output);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Parse_Of_No_Args_Yields_The_Default_Start_Options()
    {
        var (opts, error) = CliOptions.Parse([], Usage, _ => null); // what a bare run falls through to — the same defaults the --web desktop path uses

        Assert.Null(error);
        Assert.NotNull(opts);
        Assert.Null(opts!.ConfigPath);
        Assert.False(opts.ConfigFromDeepLink);
        Assert.Equal(CliOptions.DefaultWebPort, opts.WebPort);
        Assert.False(opts.WebOff);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Bare_Run_Falls_Through_Usage_Dispatch_To_The_Instance_Gate()
    {
        // The old trap: a bare run printed Usage and exited 0 before anything else. With an instance ahead of the gate a
        // bare run now reaches the single-instance block instead — "already running", exit 1 — and the Usage banner is
        // nowhere. (This is also the no-root stand-in for manual check (a): with the channel FREE the same fall-through
        // continues into the real host start.)
        using var owner = new UnixInstanceChannel();
        owner.TryBind(); // the default per-user channel; if a real client owns it, RunAsync still finds a non-owner and the asserts hold

        var (output, error, code) = await RunHostAsync(Host(new DispatchPlatform()));

        Assert.Equal(1, code);
        Assert.DoesNotContain(Usage, output);
        Assert.Contains("already running", error);
    }

    // ---- trap 2: bare idnet:// deep link ---------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Parse_Bare_Deep_Link_Is_Rewritten_And_Marked_As_Deep_Link()
    {
        var (opts, error) = CliOptions.Parse([DeepLink], Usage, _ => null);

        Assert.Null(error);
        Assert.Equal(DeepLinkUrl, opts!.ConfigPath);
        Assert.True(opts.ConfigFromDeepLink);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("--config", DeepLinkUrl)]
    [InlineData("--config", "/etc/idnet/config.json")]
    public void Parse_Explicit_Config_Is_Service_Mode_Not_A_Deep_Link(string flag, string value)
    {
        var (opts, error) = CliOptions.Parse([flag, value], Usage, _ => null);

        Assert.Null(error);
        Assert.Equal(value, opts!.ConfigPath);
        Assert.False(opts.ConfigFromDeepLink); // that run IS the instance — it keeps starting
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Deep_Link_With_No_Running_Instance_Exits_Two_Before_The_Host_Starts()
    {
        var dir = Directory.CreateTempSubdirectory("idnet-deeplink-").FullName;
        var prevDir = ConfigPaths.OverrideDirectory; // own config dir: its ctl.sock has no live peer, so this process owns its instance — the state after a scheme-handler click while the client is down
        ConfigPaths.OverrideDirectory = dir;
        try
        {
            var (output, error, code) = await RunHostAsync(Host(new DispatchPlatform()), DeepLink);

            Assert.Equal(2, code);
            Assert.Contains("no running client instance — start it first", error);
            Assert.DoesNotContain("web ui", output); // returned before the web plane (and, upstream of it, before any TUN/port bind)
        }
        finally
        {
            ConfigPaths.OverrideDirectory = prevDir;
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Deep_Link_Hand_Off_To_A_Running_Instance_Is_Unchanged()
    {
        using var owner = new UnixInstanceChannel();
        owner.TryBind();
        if (!owner.OwnsInstance)
        {
            return; // a live idnet instance owns this user's control channel (dev machine) — the hand-off would import into the REAL client.
                    // That real click is manual check (d); the non-owner branch without a URL stays pinned by the bare-run fact above.
        }

        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.UrlReceived += url => received.TrySetResult(url);

        var (output, _, code) = await RunHostAsync(Host(new DispatchPlatform()), DeepLink);

        Assert.Equal(0, code);
        Assert.Contains("handed to the running", output);
        Assert.Equal(DeepLinkUrl, await received.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    // ---- trap 3: cleanup-routing verifies ----------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Cleanup_Routing_Reports_Removed_Only_When_Verification_Says_Clean()
    {
        var platform = new DispatchPlatform();

        var (output, _, code) = await RunHostAsync(Host(platform), "cleanup-routing");

        Assert.Equal(0, code);
        Assert.Equal(1, platform.CleanupCalls);
        Assert.Equal(1, platform.VerifyCalls);
        Assert.Contains("left behind removed.", output);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Cleanup_Routing_Exits_One_With_A_Sudo_Hint_When_Leftovers_Remain()
    {
        var platform = new DispatchPlatform { RoutingLeftovers = true }; // the unprivileged run: best-effort teardown was not permitted

        var (output, error, code) = await RunHostAsync(Host(platform), "cleanup-routing");

        Assert.Equal(1, code);
        Assert.Equal(1, platform.CleanupCalls);
        Assert.DoesNotContain("left behind removed.", output);
        Assert.Contains($"sudo {Binary} cleanup-routing", error); // names sudo, actionable
    }

    // ---- the Linux leftover detection on realistic tool output (pure, no root) -----------------------------------

    // `ip rule show` on a host where idnet never ran: the kernel's own slots only.
    private const string CleanRules = "0:\tfrom all lookup local\n32766:\tfrom all lookup main\n32767:\tfrom all lookup default\n";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Leftovers_Are_Absent_On_A_Clean_Host()
    {
        Assert.False(NetConfig.RoutingLeftoversPresent(CleanRules, ["-P OUTPUT ACCEPT\n-N DOCKER\n", "-P OUTPUT ACCEPT\n", null]));
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)] // one rule per idnet-owned slot (Rt.PrioLanBypass..Rt.PrioTunnel), real `ip rule show` shapes
    [InlineData("96:\tfrom all to 192.168.1.0/24 lookup main")] // LAN bypass
    [InlineData("97:\tfrom all fwmark 0x4945/0xffff lookup 200")] // app tunnel
    [InlineData("98:\tfrom all to 93.184.215.14/32 lookup main")] // direct carve-out / "this device"
    [InlineData("99:\tfrom all fwmark 0x4944/0xffffffff lookup main")] // idnet's own sockets
    [InlineData("100:\tfrom all lookup 200")] // tunnel catch-all
    public void Leftovers_Are_Found_Per_Owned_Rule_Slot(string leftoverRule)
    {
        Assert.True(NetConfig.RoutingLeftoversPresent(CleanRules + leftoverRule + "\n"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Leftovers_Are_Found_In_Chain_Listings_Even_With_Clean_Rules()
    {
        Assert.True(NetConfig.RoutingLeftoversPresent(CleanRules, ["-N IDNETAPPNAT\n-A IDNETAPPNAT -o tun0 -p udp -m mark --mark 0x4945 -j SNAT --to-source 100.64.0.5\n", null, null]));
        Assert.True(NetConfig.RoutingLeftoversPresent(CleanRules, [null, "-N IDNETAPP\n-N IDNETAPPS\n", null]));
        Assert.True(NetConfig.RoutingLeftoversPresent(CleanRules, ["-A OUTPUT -p udp --dport 53 -j IDNETDNS\n", null, "-N IDNETAPP6\n"]));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Exit_Node_Chains_Are_Not_Cleanup_Routing_Leftovers()
    {
        // IDNET/IDFWD belong to the exit-node NAT role — cleanup-routing never claims to remove them, so their presence
        // must not turn the command honest-run into a false failure.
        Assert.False(NetConfig.RoutingLeftoversPresent(CleanRules, ["-N IDNET\n-A IDNET -s 100.64.0.0/16 -j MASQUERADE\n", "-N IDFWD\n", null]));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Missing_Probes_Read_As_Clean()
    {
        // A probe that could not run (no permission, no ip6tables) reads as clean — verification never invents a failure.
        Assert.False(NetConfig.RoutingLeftoversPresent(null));
        Assert.False(NetConfig.RoutingLeftoversPresent(null, [null, null, null]));
        Assert.False(NetConfig.RoutingLeftoversPresent("", [null, null, null]));
    }

    /// <summary>The client platform the dispatch facts above run on: records the cleanup-routing pair and answers the
    /// leftover verification from a knob; every kernel-touching member refuses by name, so reaching any of them (a host
    /// start, a TUN, a route) fails the test instead of simulating a tunnel. The trap-2 test passing with this platform IS
    /// the proof that the deep-link refusal happens before anything kernel-facing is touched.</summary>
    private sealed class DispatchPlatform : IClientPlatform
    {
        public bool RoutingLeftovers { get; init; }
        public int CleanupCalls { get; private set; }
        public int VerifyCalls { get; private set; }

        public string Name => "test";
        public void CleanupRouting() => CleanupCalls++;
        public bool RoutingLeftoversPresent()
        {
            VerifyCalls++;
            return RoutingLeftovers;
        }

        public ITun CreateTun() => throw new PlatformNotSupportedException("a dispatch test must not open a TUN");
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
}
