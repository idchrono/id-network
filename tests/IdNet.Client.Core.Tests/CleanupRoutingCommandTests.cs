using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Core;
using IdNet.Core.Net;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #319 task 01: the manual <c>cleanup-routing</c> command is drain + guard lift — the routing/DNS half
/// (<see cref="IClientPlatform.CleanupRouting"/>, which no longer touches the guard) runs FIRST, then the guard's own
/// debris half (<see cref="IClientPlatform.CleanupLeakGuardDebris"/>), and <c>--keep-leak-guard</c> skips exactly that
/// second half. Spec #337 adds the exit-node NAT teardown (<see cref="IClientPlatform.TeardownExitNodeNat"/>) to that
/// shared sequence in BOTH modes — the NAT is crash debris, not state a standing desire owns. The leftover verification
/// then treats the guard chains as markers only for a run that was allowed to lift them — so a Linux host whose only
/// standing idnet state is the guard chains exits 0 under the flag (the systemd
/// <c>ExecStopPost=… cleanup-routing --keep-leak-guard</c> line the next task installs must stay honest there) and exits
/// 1 naming sudo for a plain run whose removal was not permitted. Real <see cref="ClientHost.RunAsync"/> one-shot runs
/// against a recording platform + the pure Linux parser over realistic <c>iptables -S</c> text (no root).
/// Serialized in engine-shared: RunAsync seeds the process-wide AppLog level statics the other classes in that collection own.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public sealed class CleanupRoutingCommandTests
{
    private const string Binary = "idnet-client-test";
    private const string Usage = "idnet-client-test  start: profiles + web UI | cleanup-routing | -h | -v";

    /// <summary>The one-shot's two halves recorded in call order; the guard seam is real (implements
    /// <see cref="ILeakGuard"/>) so the interface default for CleanupLeakGuardDebris exercises, and
    /// RoutingLeftoversPresent(includeLeakGuard) answers the Linux guard-only state: the guard chains stand until this
    /// process removes them, and count as leftovers exactly when the caller asked to include them.</summary>
    private sealed class GuardOnlyHost : IClientPlatform, ILeakGuard
    {
        private readonly List<string> _calls = [];

        public IReadOnlyList<string> Calls { get { lock (_calls) { return [.. _calls]; } } }
        public bool GuardRemoved { get { lock (_calls) { return _calls.Contains("guard-remove"); } } }
        private void Record(string call) { lock (_calls) { _calls.Add(call); } }

        public string Name => "guard-only-host";
        public Exception? DrainFailure { get; init; }
        public void CleanupRouting()
        {
            Record("cleanup-routing");
            if (DrainFailure is { } ex)
            {
                throw ex;
            }
        }

        public void TeardownExitNodeNat() => Record("exit-node-nat"); // #337: the shared reset tears the exit-node NAT down in both modes

        public void Install(GuardPolicy policy) => Record("guard-install");
        public bool Remove() { Record("guard-remove"); return true; }
        public bool GuardInstalled => !GuardRemoved;

        public bool RoutingLeftoversPresent(bool includeLeakGuard = true) => !GuardRemoved && includeLeakGuard; // guard chains only: clean once lifted, or when the run kept them on purpose

        public ITun CreateTun() => throw new PlatformNotSupportedException("a one-shot cleanup test must not open a TUN");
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

    private static async Task<(string Out, string Error, int Code)> RunAsync(IClientPlatform platform, params string[] args)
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Cleanup_Routing_Runs_The_Drain_Then_Lifts_The_Guard()
    {
        var platform = new GuardOnlyHost();

        var (output, _, code) = await RunAsync(platform, "cleanup-routing");

        Assert.Equal(["cleanup-routing", "guard-remove", "exit-node-nat"], platform.Calls); // both halves, drain first: CleanupRouting no longer lifts the guard itself (#319); the exit-node NAT leaves too (#337)
        Assert.Equal(0, code);
        Assert.Contains("left behind removed.", output);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Keep_Leak_Guard_Runs_Only_The_Routing_Half()
    {
        var platform = new GuardOnlyHost();

        var (output, _, code) = await RunAsync(platform, "cleanup-routing", "--keep-leak-guard");

        Assert.Equal(["cleanup-routing", "exit-node-nat"], platform.Calls); // the guard block stands — the service stop hook's contract — but the crash-debris NAT still goes (#337)
        Assert.Equal(0, code);
        Assert.Contains("--keep-leak-guard", output); // the kept guard says so — not a silent "removed everything"
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Guard_Only_Leftovers_Exit_Zero_Under_Keep_Leak_Guard()
    {
        // The Linux ExecStopPost case: the ONLY idnet state left is the guard chains — a --keep-leak-guard run leaves
        // them on purpose, so the verification must not turn the stop hook into a nightly exit-1.
        var platform = new GuardOnlyHost();

        var (_, error, code) = await RunAsync(platform, "cleanup-routing", "--keep-leak-guard");

        Assert.Equal(0, code);
        Assert.DoesNotContain("sudo", error);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Plain_Run_Still_Exits_One_When_Its_Guard_Removal_Was_Not_Permitted()
    {
        // CleanupLeakGuardDebris is best-effort: on a host where the guard survives the run (the unprivileged case),
        // the plain command's probe keeps counting the guard chains — the honest exit 1 + sudo hint stays.
        var platform = new GuardOnlyHostDenied();

        var (_, error, code) = await RunAsync(platform, "cleanup-routing");

        Assert.Equal(1, code);
        Assert.Contains($"sudo {Binary} cleanup-routing", error);
        Assert.Contains(NetworkReset.LeftoversDetail, error); // spec #337 F2: the verdict's own sentence rides a separate stderr line
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Throwing_Drain_Prints_Its_Message_Beside_The_Sudo_Hint()
    {
        // Spec #337 F2: NetworkReset.Run turns the boundary fault into a result — the CLI must not swallow that Detail
        // behind the generic sudo line, or an unprivileged nft/permission failure reads as a plain leftover.
        var platform = new GuardOnlyHost { DrainFailure = new InvalidOperationException("nft: operation not permitted") };

        var (output, error, code) = await RunAsync(platform, "cleanup-routing");

        Assert.Equal(1, code);
        Assert.Contains($"sudo {Binary} cleanup-routing", error);      // the existing hint stays verbatim…
        Assert.Contains("nft: operation not permitted", error);        // …and the real reason follows on its own line
        Assert.DoesNotContain("left behind removed.", output);         // a failed run never claims success
    }

    /// <summary>Same guard-only state, but the guard removal is NOT permitted (the unprivileged run): the chains stand
    /// and the plain command's verification keeps counting them — the honest exit 1 + sudo hint stays.</summary>
    private sealed class GuardOnlyHostDenied : IClientPlatform, ILeakGuard
    {
        public string Name => "guard-only-host-denied";
        public void CleanupRouting() { }

        public void Install(GuardPolicy policy) { }
        public bool Remove() { return false; } // spec #349: an unprivileged run changes nothing — the honest answer is "NOT verified", the chains stand
        public bool GuardInstalled => true;

        public bool RoutingLeftoversPresent(bool includeLeakGuard = true) => includeLeakGuard; // the guard chains stand

        public ITun CreateTun() => throw new PlatformNotSupportedException("a one-shot cleanup test must not open a TUN");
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

    // ---- the Linux pure parser over realistic listings (#319): the guard chains are markers only when included -----

    // `ip rule show` on a host where idnet's routing drained clean, plus a real guarded host's ip6tables listing —
    // the published chain, its rotation-slot twin, and the v6 pair (LeakGuardLinuxTests pins these as leftovers today).
    private const string CleanRules = "0:\tfrom all lookup local\n32766:\tfrom all lookup main\n32767:\tfrom all lookup default\n";

    private static IReadOnlyList<string?> GuardOnlyListings() =>
        ["-P OUTPUT ACCEPT\n", "-P OUTPUT ACCEPT\n", "-N IDNETGUARD\n-A OUTPUT -j IDNETGUARD\n-N IDNETGUARD6\n-A OUTPUT -j IDNETGUARD6\n"];

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Guard_Chains_Are_Leftovers_When_The_Run_Was_To_Lift_Them()
    {
        Assert.True(NetConfig.RoutingLeftoversPresent(CleanRules, GuardOnlyListings()));                 // the plain command (includeLeakGuard default)
        Assert.True(NetConfig.RoutingLeftoversPresent(CleanRules, GuardOnlyListings(), includeLeakGuard: true));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Guard_Chains_Are_Not_Leftovers_For_A_Keep_Leak_Guard_Run()
    {
        Assert.False(NetConfig.RoutingLeftoversPresent(CleanRules, GuardOnlyListings(), includeLeakGuard: false));
        // …including the rotation slots' substring twins (#246): IDNETGUARD2 ⊃ IDNETGUARD, IDNETGUARD62 ⊃ IDNETGUARD6.
        Assert.False(NetConfig.RoutingLeftoversPresent(CleanRules, [null, null, "-N IDNETGUARD2\n-N IDNETGUARD62\n"], includeLeakGuard: false));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Keep_Leak_Guard_Still_Counts_Every_Non_Guard_Marker()
    {
        // The flag skips the guard, not the drain's verification: an app chain or an idnet-owned rule slot that
        // survived the routing half still exits 1 under --keep-leak-guard.
        Assert.True(NetConfig.RoutingLeftoversPresent(CleanRules + "100:\tfrom all lookup 200\n", [null, null, null], includeLeakGuard: false));
        Assert.True(NetConfig.RoutingLeftoversPresent(CleanRules, ["-N IDNETAPP\n", null, "-N IDNETGUARD\n"], includeLeakGuard: false));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // spec #373: the carve-out chains ride the guard's umbrella — debris WITHOUT a guard is a leftover the
    // plain run must report (the cleanup-routing verdict for stranded per-destination allows), while a
    // --keep-leak-guard run's kept guard carries the jump line into IDNETCARVE (and its standing jump keeps the
    // emptied shell undeletable — a flush succeeds, the -X fails busy), and neither may fail the run.
    public void Carve_Chains_Follow_The_Guard_Into_Or_Out_Of_The_Marker_Set()
    {
        const string carveDebris = "-N IDNETCARVE\n-A IDNETCARVE -d 198.51.100.7/32 -j ACCEPT\n";
        Assert.True(NetConfig.RoutingLeftoversPresent(CleanRules, [carveDebris, null, null])); // a plain run counts the debris…
        Assert.True(NetConfig.RoutingLeftoversPresent(CleanRules, [carveDebris, null, null], includeLeakGuard: true));

        IReadOnlyList<string?> keptGuardPlusCarveShell =
        [
            "-P OUTPUT ACCEPT\n",
            "-P OUTPUT ACCEPT\n",
            "-N IDNETGUARD6\n-A IDNETGUARD6 -j IDNETCARVE6\n-N IDNETCARVE6\n", // the kept guard's jump + its undeletable emptied shell
        ];
        Assert.False(NetConfig.RoutingLeftoversPresent(CleanRules, keptGuardPlusCarveShell, includeLeakGuard: false)); // …the keep run does not
        Assert.True(NetConfig.RoutingLeftoversPresent(CleanRules, keptGuardPlusCarveShell)); // …while a plain run still counts the guard chains themselves
    }
}
