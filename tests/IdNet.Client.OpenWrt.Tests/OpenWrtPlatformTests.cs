using System.Net;
using IdNet.Client;
using IdNet.Client.OpenWrt;
using IdNet.Client.Platform;
using IdNet.Core.Install;
using Xunit;

namespace IdNet.Tests;

/// <summary>The OpenWrt platform seam (spec #380): refuse-by-name (exit role, per-app rows), the system-resolver DNS
/// proof flag, the procd self-update restart plan, and the procd/UCI service install/uninstall
/// — all against temp paths and a recording runner, so no procd, no root and no real router are ever touched. The
/// real-host cases (reboot, fw4 reload) stay on the manual-checks list.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public class OpenWrtPlatformTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-openwrt-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    // ---- refuse-by-name + capability flags ------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Refuses_The_Exit_Role_And_Per_App_Rows_By_Name()
    {
        var p = new OpenWrtPlatform();
        Assert.Equal("OpenWrt", p.Name);

        Assert.NotNull(p.ExitNodeUnsupported);
        Assert.Contains("exit-node", p.ExitNodeUnsupported, StringComparison.Ordinal);
        Assert.Throws<PlatformNotSupportedException>(() => p.SetupExitNodeNat());

        Assert.NotNull(p.AppExitNodesUnsupported);
        Assert.Contains("per-app", p.AppExitNodesUnsupported, StringComparison.Ordinal);
        Assert.Contains("LAN devices' apps", p.AppExitNodesUnsupported, StringComparison.Ordinal);
        Assert.NotNull(((IClientPlatform)p).AppBlockUnsupported); // the block refusal rides the same flow-identity reason (a default interface member)

        // Per-destination local-exit routing IS available (domain rows steer LAN traffic through DNS observation).
        Assert.Null(p.LocalExitUnsupported);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Dns_Proof_Rides_The_System_Resolver_Through_Dnsmasq()
    {
        var p = new OpenWrtPlatform();
        Assert.True(p.DnsRedirectUsesSystemResolver); // a fresh name through dnsmasq counted by the session resolver
    }

    // ---- self-update restart plan ---------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Self_Restart_Goes_Via_Procd_When_The_Service_Manages_Us()
    {
        var plan = OpenWrtPlatform.PlanSelfRestart("/usr/bin/idnet-client-openwrt", ["--web", "8788"], serviceActive: true);
        Assert.True(plan.ViaService);
        Assert.Equal("/etc/init.d/idnet", plan.ServiceName);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Self_Restart_Reexecs_With_The_Original_Args_When_Not_A_Service()
    {
        var plan = OpenWrtPlatform.PlanSelfRestart("/usr/bin/idnet-client-openwrt", ["--web", "8788"], serviceActive: false);
        Assert.False(plan.ViaService);
        Assert.Equal(["--web", "8788"], plan.Args);
    }

    // ---- service install / uninstall ------------------------------------------------------------------------------

    private sealed class RecordingRunner : IProcessRunner
    {
        public List<(string File, string[] Args)> Calls { get; } = [];
        public Func<string, IReadOnlyList<string>, ProcessResult?>? Respond { get; set; }

        public ProcessResult Run(string fileName, IReadOnlyList<string> args, string? standardInput = null)
            => Record(fileName, args);

        public ProcessResult Run(string fileName, IReadOnlyList<string> args, TimeSpan timeout, string? standardInput = null)
            => Record(fileName, args);

        private ProcessResult Record(string fileName, IReadOnlyList<string> args)
        {
            Calls.Add((fileName, [.. args]));
            return Respond?.Invoke(fileName, args) ?? new ProcessResult(0, "", "");
        }

        public bool Ran(string file, params string[] args) =>
            Calls.Any(c => c.File == file && c.Args.SequenceEqual(args));
    }

    private OpenWrtPlatform Platform(RecordingRunner runner, string version = "2026.11.15.160000") => new()
    {
        InitPathOverride = Path.Combine(_dir, "init.d", "idnet"),
        UciPathOverride = Path.Combine(_dir, "config", "idnet"),
        StateDirectoryProvider = () => Path.Combine(_dir, "state"),
        IsRootProbe = () => true,
        ServiceRunner = runner,
        CurrentVersionProvider = () => version,
        ExecutablePathProvider = () => SourceBinary(),
        WaitPause = () => Task.CompletedTask,
    };

    private string SourceBinary()
    {
        var path = Path.Combine(_dir, "source", "idnet-client-openwrt");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path))
        {
            File.WriteAllText(path, "new-binary");
        }

        return path;
    }

    private string Prefix()
    {
        var p = Path.Combine(_dir, "bin");
        Directory.CreateDirectory(p);
        return p;
    }

    private string Target(string prefix) => Path.Combine(prefix, OpenWrtService.InstalledBinaryName);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Dry_Run_Prints_The_Plan_And_Runs_Nothing()
    {
        var runner = new RecordingRunner();
        var platform = Platform(runner);
        var prefix = Prefix();

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix, DryRun = true }, CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Contains(result.Lines, l => l.Contains("procd init", StringComparison.Ordinal));
        Assert.Empty(runner.Calls);
        Assert.False(File.Exists(Target(prefix)));
        Assert.False(File.Exists(platform.InitScriptPath));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fresh_Install_Copies_The_Binary_Writes_Procd_Init_And_Uci_Then_Enables_And_Starts()
    {
        var runner = new RecordingRunner();
        var platform = Platform(runner);
        var prefix = Prefix();

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix, WebHost = "192.168.1.1", Join = "https://srv/join/tok" }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("new-binary", File.ReadAllText(Target(prefix)));

        var init = File.ReadAllText(platform.InitScriptPath);
        Assert.Contains("USE_PROCD=1", init, StringComparison.Ordinal);
        Assert.Contains($"PROG='{Target(prefix)}'", init, StringComparison.Ordinal);
        Assert.Contains("DOTNET_BUNDLE_EXTRACT_BASE_DIR", init, StringComparison.Ordinal);

        var uci = File.ReadAllText(platform.UciConfigPath);
        Assert.Contains("option enabled '1'", uci, StringComparison.Ordinal);
        Assert.Contains("option web_host '192.168.1.1'", uci, StringComparison.Ordinal);
        Assert.Contains("option join 'https://srv/join/tok'", uci, StringComparison.Ordinal);

        Assert.True(runner.Ran(platform.InitScriptPath, "enable"));
        Assert.True(runner.Ran(platform.InitScriptPath, "start"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Non_Root_Install_Is_Refused_With_Sudo_Hint()
    {
        var runner = new RecordingRunner();
        var platform = Platform(runner);
        platform.IsRootProbe = () => false;

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = Prefix() }, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("root", result.Error!, StringComparison.Ordinal);
        Assert.Empty(runner.Calls);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Update_In_Place_Keeps_The_Uci_And_Restarts()
    {
        var runner = new RecordingRunner
        {
            // the installed binary reports an older version → the update path runs
            Respond = (file, args) => args.SequenceEqual(new[] { "--version" }) ? new ProcessResult(0, "idnet-client-openwrt v2020.01.01.000000", "") : new ProcessResult(0, "", ""),
        };
        var platform = Platform(runner);
        var prefix = Prefix();
        Directory.CreateDirectory(Path.GetDirectoryName(platform.InitScriptPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(platform.UciConfigPath)!);
        File.WriteAllText(platform.InitScriptPath, "# old init\n");
        File.WriteAllText(platform.UciConfigPath, "config idnet 'main'\n    option enabled '1'\n    option web_host '10.0.0.1'\n");
        File.WriteAllText(Target(prefix), "old-binary");

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("new-binary", File.ReadAllText(Target(prefix)));
        Assert.Equal("# old init\n", File.ReadAllText(platform.InitScriptPath)); // the init is never rewritten on update
        Assert.Contains("option web_host '10.0.0.1'", File.ReadAllText(platform.UciConfigPath), StringComparison.Ordinal); // the operator's UCI survives
        Assert.True(runner.Ran(platform.InitScriptPath, "stop"));
        Assert.True(runner.Ran(platform.InitScriptPath, "start"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Uninstall_Stops_Disables_Drains_And_Removes_The_Unit_Uci_And_Binary()
    {
        var runner = new RecordingRunner();
        var platform = Platform(runner);
        var prefix = Prefix();
        Directory.CreateDirectory(Path.GetDirectoryName(platform.InitScriptPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(platform.UciConfigPath)!);
        File.WriteAllText(platform.InitScriptPath, "# init\n");
        File.WriteAllText(platform.UciConfigPath, "config idnet 'main'\n");
        File.WriteAllText(Target(prefix), "binary");
        var drained = false;
        platform.RoutingDrain = () => drained = true;

        var result = await platform.UninstallServiceAsync(new ServiceUninstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.True(drained);
        Assert.True(runner.Ran(platform.InitScriptPath, "stop"));
        Assert.True(runner.Ran(platform.InitScriptPath, "disable"));
        Assert.False(File.Exists(platform.InitScriptPath));
        Assert.False(File.Exists(platform.UciConfigPath));
        Assert.False(File.Exists(Target(prefix)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Uninstall_Removes_The_Fw4_Zone_And_Reloads_The_Firewall()
    {
        var runner = new RecordingRunner();
        var platform = Platform(runner);
        var prefix = Prefix();
        var drainedAt = -1;
        platform.RoutingDrain = () => drainedAt = runner.Calls.Count;

        var result = await platform.UninstallServiceAsync(new ServiceUninstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.True(drainedAt >= 0);
        var after = runner.Calls.Skip(drainedAt).Select(c => $"{c.File} {string.Join(' ', c.Args)}").ToList();
        Assert.Equal(new[]
        {
            "uci delete firewall.idnet_lan",
            "uci delete firewall.idnet",
            "uci commit firewall",
            "/etc/init.d/firewall reload",
        }, after); // after the drain, in that order
        Assert.Contains(result.Lines, l => l.Contains("removed the fw4 zone 'idnet'", StringComparison.Ordinal));

        // --dry-run lists the step and runs nothing.
        var dryRunner = new RecordingRunner();
        var dry = await Platform(dryRunner).UninstallServiceAsync(new ServiceUninstallOptions { Prefix = prefix, DryRun = true }, CancellationToken.None);
        Assert.True(dry.Ok, dry.Error);
        Assert.Contains(dry.Lines, l => l.Contains("uci delete firewall.idnet_lan firewall.idnet + fw4 reload", StringComparison.Ordinal));
        Assert.Empty(dryRunner.Calls);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("uci commit firewall")]
    [InlineData("/etc/init.d/firewall reload")]
    public async Task Uninstall_Failed_Fw4_Zone_Commit_Or_Reload_Is_Reported_With_The_Manual_Recipe(string failingCommand)
    {
        var runner = new RecordingRunner
        {
            Respond = (file, args) => $"{file} {string.Join(' ', args)}" == failingCommand
                ? new ProcessResult(1, "", "commit boom")
                : new ProcessResult(0, "", ""),
        };
        var platform = Platform(runner);
        var prefix = Prefix();
        var drained = false;
        platform.RoutingDrain = () => drained = true;

        var result = await platform.UninstallServiceAsync(new ServiceUninstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.True(drained);
        Assert.DoesNotContain(result.Lines, l => l.Contains("removed the fw4 zone", StringComparison.Ordinal));
        Assert.Contains(result.Lines, l =>
            l.Contains("could not remove the fw4 zone 'idnet'", StringComparison.Ordinal)
            && l.Contains("commit boom", StringComparison.Ordinal)
            && l.Contains("remove it by hand: uci delete firewall.idnet_lan; uci delete firewall.idnet; uci commit firewall; /etc/init.d/firewall reload", StringComparison.Ordinal));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Setup_Full_Tunnel_And_Local_Exit_Base_Run_The_Firewall_Zone_Step_First()
    {
        var routing = new TunnelRouting("idnet0", IPAddress.Parse("203.0.113.7"), IPAddress.Parse("10.0.0.1"), ["192.168.1.0/24"]);
        var sentinel = new InvalidOperationException("failed before any routing");
        Action<OpenWrtPlatform>[] setups = [p => p.SetupFullTunnel(routing), p => p.SetupLocalExitBase(routing)];

        foreach (var setup in setups)
        {
            var platform = new OpenWrtPlatform { EnsureFirewallZoneAction = () => throw sentinel };

            var ex = Assert.Throws<InvalidOperationException>(() => setup(platform));

            Assert.Same(sentinel, ex); // the zone step throws before any routing starts
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_V6_Overlay_Route_Rides_The_Reused_NetConfig_Base_Both_Ways() // spec #639 AC 6
    {
        // OpenWrt reuses the Linux policy-routing base verbatim: SetupFullTunnel forwards the session's /48 to
        // NetConfig.SetupFullTunnel, whose v6 half is FullTunnelV6Commands — the overlay /48 and the default into
        // table 200, then the marked-socket escape and the catch-all rule. Teardown removes both rows.
        const string v48 = "fd6a:f42c:9107::/48";
        const string overlayV6 = "fd6a:f42c:9107::7";
        Assert.Equal(
        [
            $"ip -6 route replace {v48} dev idnet0 table 200",
            "ip -6 route replace default dev idnet0 table 200",
            "ip -6 rule add fwmark 18756/0xffffffff priority 99 lookup main", // 0x4944 — the v4 marked-socket escape's twin
            "ip -6 rule add priority 100 lookup 200",
        ], IdNet.Core.Net.NetConfig.FullTunnelV6Commands("idnet0", v48).Select(c => c.ToString()));
        Assert.Equal(3, IdNet.Core.Net.NetConfig.TeardownFullTunnelV6Commands().Count); // disconnect removes the v6 rows with the v4 ones

        // The interface half (ConfigureInterface → NetConfig.ConfigureInterface): the /128 address + the /48 mesh route.
        Assert.Equal(
        [
            $"ip -6 addr add {overlayV6}/128 dev idnet0",
            $"ip -6 route replace {v48} dev idnet0",
        ], IdNet.Core.Net.NetConfig.OverlayV6Commands("idnet0", IPAddress.Parse(overlayV6), v48).Select(c => c.ToString()));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Routing_Leftovers_Count_The_Offload_Snapshot_But_Not_On_A_Keep_Guard_Run()
    {
        var previous = ConfigPaths.OverrideDirectory;
        var state = Path.Combine(_dir, "state");
        ConfigPaths.OverrideDirectory = state;
        try
        {
            var p = new OpenWrtPlatform();
            var keepBefore = p.RoutingLeftoversPresent(includeLeakGuard: false);

            Directory.CreateDirectory(state);
            File.WriteAllText(Path.Combine(state, "openwrt-offload.json"), "{}");

            // A crashed run that left fw4 offloading disabled no longer reads as "clean"…
            Assert.True(p.RoutingLeftoversPresent());
            // …but the keep-leak-guard run leaves the disable standing on purpose (the guard's own state), so its
            // answer is unchanged by the snapshot (host-state independent: compared before/after, not to a literal).
            Assert.Equal(keepBefore, p.RoutingLeftoversPresent(includeLeakGuard: false));
        }
        finally
        {
            ConfigPaths.OverrideDirectory = previous;
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Scrub_Bootstrap_Clears_The_One_Time_Join_Option()
    {
        var runner = new RecordingRunner();
        var platform = Platform(runner);

        platform.ScrubBootstrapArgs();

        Assert.True(runner.Ran("uci", "delete", "idnet.main.join"));
        Assert.True(runner.Ran("uci", "commit", "idnet"));
    }
}
