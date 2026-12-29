using System.Net;
using System.Text.Json;
using IdNet.Core.Net;
using IdNet.Client.App;
using IdNet.Client.Mac;
using IdNet.Client.Platform;
using IdNet.Client.Updates;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>The macOS client's platform layer (<c>idnet-client-mac</c>), verified off-macOS: everything asserted here is
/// either pure construction (the routing inputs) or a refusal, so no utun and no
/// ifconfig/route are ever touched. The real Darwin syscalls are covered by <see cref="MacTunFramingTests"/> /
/// <see cref="MacNetConfigTests"/> on the command-string level.</summary>
public class MacPlatformTests
{
    private static readonly MacPlatform Platform = new();

    // ---- the exit-node role: supported on macOS (pf NAT), refused only off-platform ------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Exit_Node_Is_Supported_By_Name() => Assert.Null(Platform.ExitNodeUnsupported); // plan desktop-platform-parity: pf marker block + ip forwarding, no iptables needed

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Setup_Exit_Node_Nat_Refuses_Off_MacOS_Before_Touching_Anything()
    {
        if (OperatingSystem.IsMacOS())
        {
            return; // on a real Mac the off-platform gate never fires and Install() would run sysctl/pfctl for root — covered by the manual macOS battery
        }

        Assert.Throws<PlatformNotSupportedException>(() => Platform.SetupExitNodeNat()); // the OS gate fires before route/pfctl/sysctl — safe to assert off-macOS
    }

    // ---- full tunnel needs both addresses (macOS has no fwmark to exempt idnet's own traffic) --

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(null, "100.64.0.5", "server IP")]
    [InlineData("203.0.113.10", null, "overlay IP")]
    public void Full_Tunnel_Refuses_Without_The_Loop_Avoidance_Inputs(string? serverIp, string? overlayIp, string expected)
    {
        var routing = new TunnelRouting("utun7",
            serverIp is null ? null : IPAddress.Parse(serverIp),
            overlayIp is null ? null : IPAddress.Parse(overlayIp),
            null);

        var ex = Assert.Throws<Exception>(() => Platform.SetupFullTunnel(routing));
        Assert.Contains(expected, ex.Message);
    }

    // ---- the shared web UI asks the platform what it can do ------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void State_Reports_The_Platform_Capabilities_To_The_Shared_Ui()
    {
        var app = NewApp(out _);

        var platform = JsonSerializer.SerializeToElement(app.GetState()).GetProperty("platform");

        Assert.Equal("macOS", platform.GetProperty("name").GetString());
        Assert.True(platform.GetProperty("exitNode").GetBoolean()); // plan desktop-platform-parity: pf NAT block, no iptables needed
        Assert.True(platform.GetProperty("localExit").GetBoolean());
        Assert.False(platform.GetProperty("apps").GetBoolean()); // not wired by ClientHost here → no inventory published yet (see the app-group tests below)
    }

    // ---- per-destination /32 escape routes (plan lan-direct #178) — the direct-endpoint owner's platform side ---------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Direct_Route_Without_A_Session_Is_Refused_And_Removal_Is_Quiet()
    {
        var ex = Assert.Throws<Exception>(() => Platform.AddDirectRoute(IPAddress.Parse("192.168.50.7"))); // no captured physical gateway — the guard fires before any route call (safe off-macOS): direct endpoints only get rows inside a full-tunnel session
        Assert.Contains("physical gateway", ex.Message);
        Platform.RemoveDirectRoute(IPAddress.Parse("192.168.50.7")); // destination-matched delete needs no stored state — cleanup and crash recovery call it with none (RunIpcQuiet never throws)
    }

    // ---- self-update daemon probe stays bounded (#245) ----------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Self_Update_With_The_Production_Daemon_Probe_Falls_Back_To_Reexec_When_Launchd_Is_Unreachable()
    {
        if (OperatingSystem.IsMacOS())
        {
            return; // on a real Mac `launchctl print` answers for the live host — the loaded/unloaded battery is the manual macOS check
        }

        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "idnet-mac-daemon-probe-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var exe = Path.Combine(dir, "idnet-client-mac");
            File.WriteAllBytes(exe, new byte[] { 1 });
            var staged = Path.Combine(dir, "staged");
            File.WriteAllBytes(staged, new byte[] { 2 });

            SelfRestart? plan = null;
            var platform = new MacPlatform
            {
                ExecutablePathProvider = () => exe,
                RestartRunner = p => { plan = p; return null; }, // recorded — CI never restarts anything
                // DaemonActiveProbe deliberately NOT injected: the production probe runs, and off macOS its `launchctl` spawn
                // fails (and a hung launchctl would now time out) — #245 must keep both as "not loaded", never a throw out of install.
            };

            var err = await platform.InstallSelfUpdateAsync(staged, CancellationToken.None);

            Assert.Null(err); // the probe's failure posture is a decision, not an exception
            Assert.NotNull(plan);
            Assert.False(plan!.ViaService); // unreachable launchd → the re-exec branch, exactly like "no daemon loaded"
            Assert.Equal(exe, plan.Executable);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- system-DNS override on the active network service (spec #322): loopback :53 instead of a pf rdr ------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Setup_Dns_Redirect_Hands_The_Override_The_Bound_Address_And_Teardown_Removes_That_Same_State_File()
    {
        // Spec #322 AC4 wiring: the platform is the ONE owner of the state path — install, teardown and cleanup-routing all
        // name the same file, so a killed session is restorable by the next start (the restore/Empty sequencing itself is
        // MacDnsOverride's, pinned in MacDnsOverrideTests).
        var statePath = TempPath();
        var installed = new List<(int Port, string StatePath, IPAddress? Target)>();
        var removed = new List<string>();
        var platform = new MacPlatform
        {
            DnsOverrideStatePathOverride = statePath,
            DnsOverrideInstaller = (port, path, target) => installed.Add((port, path, target)),
            DnsOverrideRemover = path => removed.Add(path),
        };
        var bound = IPAddress.Parse("127.0.0.2"); // the bind ladder's pick, not always 127.0.0.1

        Assert.True(platform.DnsRedirectUsesSystemResolver); // the engine's proof switch (spec #322: prove through the system resolver)

        platform.SetupDnsRedirect(MacDnsOverride.OverridePort, bound);
        var first = Assert.Single(installed);
        Assert.Equal(MacDnsOverride.OverridePort, first.Port);   // a service's DNS list carries no port — :53 or nothing
        Assert.Equal(statePath, first.StatePath);
        Assert.Equal(bound, first.Target);

        platform.SetupDnsRedirectWithPlainEscape(MacDnsOverride.OverridePort, bound); // no rdr is left to escape (§4): the same install
        Assert.Equal(2, installed.Count);
        Assert.Equal(bound, installed[1].Target);

        platform.TeardownDnsRedirect();

        Assert.Equal([statePath], removed); // one snapshot, one restore — by name, through the module
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Cleanup_Routing_Restores_A_Crashed_Sessions_Override_And_Flushes_The_Legacy_Anchor()
    {
        // Spec #322 AC4b/AC7: the start-time drain restores a killed session's DNS snapshot (the same state file the
        // install wrote) and still flushes an older build's com.apple/000.idnet-dns anchor — while installing no rule itself.
        // Spec #373 delegation pin: the carve-table drain is CleanupRouting's OWN step (not inside the stubbed
        // HostStateCleanup), so recording the quiet pfctl seam pins it end-to-end — the stub is what keeps the moved
        // drain from running the real pfctl on a macOS dev host.
        var statePath = TempPath();
        File.WriteAllText(statePath, """{"services":[{"name":"Wi-Fi","previous":["8.8.8.8"]}]}"""); // a session killed after the install
        var removed = new List<string>();
        var hostCleanups = 0;
        var flushes = 0;
        var carveFlushes = new List<string>();
        var platform = new MacPlatform
        {
            DnsOverrideStatePathOverride = statePath,
            DnsOverrideRemover = path => removed.Add(path),
            HostStateCleanup = () => hostCleanups++,  // the routing rules / pf NAT / leak guard / host routes: recorded, never run
            LegacyDnsAnchorFlush = () => flushes++,   // the only pf touch left on the macOS DNS path
            PfctlQuiet = (cmd, args) => carveFlushes.Add($"{cmd} {args}"), // spec #373: the carve-table drain rides the quiet pfctl seam — recorded, never run for real
        };

        platform.CleanupRouting();

        Assert.Equal(1, hostCleanups);
        Assert.Equal(1, flushes);
        Assert.Equal([$"pfctl {PfLeakGuard.CarveTableFlushArgs}"], carveFlushes); // CleanupRouting drains the carve-out table through its own step, not the stubbed CleanupHostState
        Assert.Equal([statePath], removed); // the crashed session's snapshot is restored by name from exactly that file
    }

    // ---- the guard's carve-out table (spec #373): the pfctl seams the router's per-destination allows ride ----

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Carve_Allow_Rides_The_Throwing_Seam_And_Remove_The_Quiet_One()
    {
        // The router composes allow-then-route, so the ADD throws on failure (a failed allow leaves no half-carved
        // destination and the router retries on its next change); the REMOVE is best-effort — the quiet runner swallows
        // every failure, a stale entry is inert without its route.
        var pfctl = new List<string>();
        var quiet = new List<string>();
        var platform = new MacPlatform
        {
            Pfctl = (cmd, args) => pfctl.Add($"{cmd} {args}"),
            PfctlQuiet = (cmd, args) => quiet.Add($"{cmd} {args}"),
        };

        platform.AddCarveAllow(IPAddress.Parse("198.51.100.7"));
        Assert.Equal([$"pfctl {PfLeakGuard.CarveTableAddArgs(IPAddress.Parse("198.51.100.7"))}"], pfctl);
        Assert.Empty(quiet); // the allow never rides the quiet seam

        platform.RemoveCarveAllow(IPAddress.Parse("198.51.100.7"));
        Assert.Equal([$"pfctl {PfLeakGuard.CarveTableRemoveArgs(IPAddress.Parse("198.51.100.7"))}"], quiet);
        Assert.Single(pfctl); // the remove never touches the throwing seam

        // A failing add propagates — the router's retry-on-next-change contract depends on it. The remove's best effort
        // is the quiet seam's: production pairs it with MacNetConfig.RunIpcQuiet (swallows every failure), so a stale
        // entry's delete failure never escapes into session teardown (cf. RemoveDirectRoute, best effort by contract).
        var throwing = new MacPlatform { Pfctl = (_, _) => throw new Exception("pfctl add failed") };
        Assert.Throws<Exception>(() => throwing.AddCarveAllow(IPAddress.Parse("198.51.100.7")));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Resync_Carve_Allows_Flushes_Then_Adds_Every_Destination_And_An_Empty_Set_Only_Flushes()
    {
        // pf's runtime-table membership across the guard anchor's reload is not guaranteed, so the re-sync is
        // deterministic: flush FIRST (quiet — a table pf already garbage-collected fails silently), then add every
        // applied destination (throwing — the arm/refresh path logs it and the next refresh retries). One recording
        // tagged by seam pins the whole sequence: the flush precedes the adds, and the adds follow the set's order.
        var calls = new List<string>();
        var platform = new MacPlatform
        {
            Pfctl = (cmd, args) => calls.Add($"throwing {cmd} {args}"),
            PfctlQuiet = (cmd, args) => calls.Add($"quiet {cmd} {args}"),
        };

        platform.ResyncCarveAllows([IPAddress.Parse("198.51.100.7"), IPAddress.Parse("203.0.113.5")]);
        Assert.Equal([
            $"quiet pfctl {PfLeakGuard.CarveTableFlushArgs}",
            $"throwing pfctl {PfLeakGuard.CarveTableAddArgs(IPAddress.Parse("198.51.100.7"))}",
            $"throwing pfctl {PfLeakGuard.CarveTableAddArgs(IPAddress.Parse("203.0.113.5"))}",
        ], calls); // flush first (quiet), then one add per destination (throwing), in order

        platform.ResyncCarveAllows([]); // the last destination gone: the table empties, nothing is added
        Assert.Equal([
            $"quiet pfctl {PfLeakGuard.CarveTableFlushArgs}",
            $"throwing pfctl {PfLeakGuard.CarveTableAddArgs(IPAddress.Parse("198.51.100.7"))}",
            $"throwing pfctl {PfLeakGuard.CarveTableAddArgs(IPAddress.Parse("203.0.113.5"))}",
            $"quiet pfctl {PfLeakGuard.CarveTableFlushArgs}",
        ], calls); // the second re-sync is a lone flush — no adds touch the throwing seam
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Cleanup_Drain_Empties_The_Carve_Table_Through_The_Quiet_Seam()
    {
        // The cleanup-routing drain (CleanupRouting → DrainCarveOuts) empties the guard's carve-out table through the
        // QUIET seam — production pairs it with MacNetConfig.RunIpcQuiet (swallows every failure), so cleanup never fails
        // on a table pf already drained; the per-destination allows are session-scoped kernel state and die with the
        // session under BOTH --keep-leak-guard and a manual cleanup, while the guard anchor itself stands (#319).
        var quiet = new List<string>();
        var platform = new MacPlatform { PfctlQuiet = (cmd, args) => quiet.Add($"{cmd} {args}") };
        platform.DrainCarveOuts();
        Assert.Equal([$"pfctl {PfLeakGuard.CarveTableFlushArgs}"], quiet);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Network_Change_Re_Applies_The_Override_To_The_New_Active_Service_Before_The_Host_Reacts()
    {
        // Spec #322 AC5: the reachability callback first moves the override to the service that now carries the default
        // route (the module restores the previous one), then forwards to the host's own handler — and only while an override
        // is live, so a host with none never sees a DNS write.
        var reapplied = new List<(string StatePath, IPAddress Target)>();
        var order = new List<string>();
        Action? onChange = null;
        var platform = new MacPlatform
        {
            DnsOverrideStatePathOverride = TempPath(),
            DnsOverrideInstaller = (_, _, _) => order.Add("install"),
            DnsOverrideReapplier = (path, target) => { reapplied.Add((path, target)); order.Add("reapply"); return true; },
            NetworkMonitorFactory = callback => { onChange = callback; return null; }, // no real SystemConfiguration run loop
        };
        platform.WatchNetworkChanges(() => order.Add("host"));

        Assert.NotNull(onChange);
        onChange!(); // nothing overridden yet: the host's event is not ours to reinterpret
        Assert.Empty(reapplied);
        Assert.Equal(["host"], order);

        var bound = IPAddress.Parse("127.0.0.2");
        platform.SetupDnsRedirect(MacDnsOverride.OverridePort, bound);
        onChange(); // a handover: the new active service must point at the resolver we still hold

        var call = Assert.Single(reapplied);
        Assert.Equal(platform.DnsOverrideStatePath, call.StatePath); // the file the current snapshot lives in
        Assert.Equal(bound, call.Target);                            // the address the resolver actually holds
        Assert.Equal(["host", "install", "reapply", "host"], order);  // before the host's own reaction, never instead of it

        platform.TeardownDnsRedirect();
        onChange();
        Assert.Single(reapplied); // the override is gone — nothing left to move
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void System_Dns_Detection_Substitutes_The_Recorded_Servers_While_The_Override_Is_Live()
    {
        // Spec #322 AC3, platform half: while the active service points at us, `scutil` can only report our own loopback —
        // the snapshot's real servers must stand in, and after a network-change re-apply it is still those (never the
        // override address), so the `system` provider entry cannot dial the resolver it expands into.
        var statePath = TempPath();
        var platform = new MacPlatform
        {
            DnsOverrideStatePathOverride = statePath,
            SystemDnsDetector = () => [new SystemDnsServer("8.8.4.4", "Wi-Fi"), new SystemDnsServer("127.0.0.2", "Wi-Fi")],
        };

        Assert.Equal(["8.8.4.4"], platform.DetectSystemDns().Select(s => s.Address)); // no override recorded: the live answer, our marker dropped

        File.WriteAllText(statePath, """{"services":[{"name":"Wi-Fi","previous":["1.1.1.1","8.8.8.8"]}]}""");
        var overridden = platform.DetectSystemDns();
        Assert.Equal(["1.1.1.1", "8.8.8.8"], overridden.Select(s => s.Address)); // the REAL servers, recorded before the override
        Assert.Equal("Wi-Fi", overridden[0].Source);                             // …attributed to the service they belong to
        Assert.DoesNotContain(overridden, s => s.Address == "127.0.0.2");        // never the override's own address

        File.WriteAllText(statePath, "{ torn "); // a crash mid-write is "nothing recorded", never a throw
        Assert.Equal(["8.8.4.4"], platform.DetectSystemDns().Select(s => s.Address));
    }


    // ---- traffic-rule app groups (plan macos-app-groups, phase 1) -----------------------------------------------

    private const byte Tcp = 6;
    private const byte Icmp = 1;
    private static readonly uint Overlay = Ipv4Cidr.ToUInt32(IPAddress.Parse("100.64.0.7"));
    private static readonly uint Remote = Ipv4Cidr.ToUInt32(IPAddress.Parse("93.184.216.34"));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void App_Group_Capabilities_Are_Node_Pinning_And_Paths_But_Not_This_Device_Yet()
    {
        Assert.Null(Platform.AppSplitUnsupported);
        Assert.Null(Platform.AppExitNodesUnsupported);
        Assert.True(Platform.AppPaths);
        Assert.Equal(MacPlatform.AppLocalPendingReason, Platform.AppLocalUnsupported);
        Assert.Equal("this device for app groups on macOS is awaiting verification on macOS 26", MacPlatform.AppLocalPendingReason);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Inventory_Is_The_App_Bundle_Scanner_Built_Once()
    {
        var platform = new MacPlatform();

        Assert.IsType<MacAppInventory>(platform.Inventory);
        Assert.Same(platform.Inventory, platform.Inventory);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Bundle_Ids_Pass_Through_Without_Touching_The_File_System()
    {
        var (id, error) = MacPlatform.NormalizeAppId("com.google.Chrome",
            _ => throw new InvalidOperationException("resolver must not run"), _ => throw new InvalidOperationException("probe must not run"));

        Assert.Equal("com.google.Chrome", id);
        Assert.Null(error);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Path_Is_Stored_As_Its_Resolved_Target()
    {
        var (id, error) = MacPlatform.NormalizeAppId("/usr/local/bin/tool",
            p => p == "/usr/local/bin/tool" ? "/opt/homebrew/Cellar/tool/1.0/bin/tool" : p,
            p => p == "/opt/homebrew/Cellar/tool/1.0/bin/tool");

        Assert.Equal("/opt/homebrew/Cellar/tool/1.0/bin/tool", id);
        Assert.Null(error);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Missing_Path_Or_A_Directory_Is_Refused_With_The_Callers_Spelling()
    {
        var (id, error) = MacPlatform.NormalizeAppId("/usr/bin/nope", p => p, _ => false);

        Assert.Null(id);
        Assert.Equal("app “/usr/bin/nope” does not exist on this Mac", error);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Unresolvable_Path_Is_Refused_Not_Thrown()
    {
        var (id, error) = MacPlatform.NormalizeAppId("/loop/tool", _ => throw new IOException("too many levels of symbolic links"), _ => true);

        Assert.Null(id);
        Assert.Contains("cannot be resolved on this Mac", error);
        Assert.Contains("too many levels", error);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Real_Normalizer_Refuses_A_Path_That_Does_Not_Exist() // host-agnostic: GetFullPath roots it on any OS, and nothing is there
    {
        var missing = "/idnet-missing-" + Guid.NewGuid().ToString("N") + "/tool";

        var (id, error) = Platform.NormalizeAppId(missing);

        Assert.Null(id);
        Assert.Equal($"app “{missing}” does not exist on this Mac", error);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Profile_Left_By_An_Earlier_Sudo_Run_Is_Named()
    {
        // issue #453: after the pin a root run reads /var/root/.config/idnet — the pure check behind the start-up
        // Warn names the profile an earlier sudo run left in the caller's ~/.config/idnet (never migrated: key material).
        const string configDir = "/var/root/.config/idnet";
        const string home = "/Users/alice";
        var callerProfiles = Path.Combine(home, ".config", "idnet", "profiles.json");

        var hint = MacPlatform.SudoProfileHint(configDir, home, p => p == callerProfiles);

        Assert.NotNull(hint);
        Assert.Contains(Path.Combine(home, ".config", "idnet"), hint); // the leftover directory…
        Assert.Contains(configDir, hint); // …and the directory this run uses
        Assert.Contains($"sudo cp {callerProfiles} {configDir}/profiles.json", hint); // the copy command

        Assert.Null(MacPlatform.SudoProfileHint(configDir, home, _ => false)); // no leftover profile — silence
        Assert.Null(MacPlatform.SudoProfileHint(configDir, home, _ => true)); // the pinned directory has one too — not a leftover
        Assert.Null(MacPlatform.SudoProfileHint(configDir, "/var/root", _ => true)); // the caller's home IS root's home
        Assert.Null(MacPlatform.SudoProfileHint(configDir, null, _ => true)); // no HOME to compare
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Real_Path_Resolves_A_Symlinked_Directory_And_File()
    {
        var root = Path.Combine(Path.GetTempPath(), "idnet-mac-realpath-" + Guid.NewGuid().ToString("N"));
        var bin = Directory.CreateDirectory(Path.Combine(root, "cellar", "bin")).FullName;
        var tool = Path.Combine(bin, "tool");
        File.WriteAllText(tool, "#!/bin/sh\n");
        // $TMPDIR may itself run through a symlink (/var → /private/var on macOS) — compare against the resolved target
        var realTool = MacPlatform.RealPath(Path.GetFullPath(tool));
        try
        {
            Assert.Equal(realTool, MacPlatform.RealPath(tool)); // no link anywhere → the full path itself
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(root, "linked"), Path.Combine(root, "cellar"));
                File.CreateSymbolicLink(Path.Combine(root, "cellar", "alias"), tool);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                return; // Windows without Developer Mode cannot create symlinks — the macOS / Linux hosts cover the link walk
            }

            Assert.Equal(realTool, MacPlatform.RealPath(Path.Combine(root, "linked", "bin", "tool")));     // a linked directory
            Assert.Equal(realTool, MacPlatform.RealPath(Path.Combine(root, "linked", "alias")));           // a linked dir + a linked file
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void App_For_A_Non_Tcp_Udp_Flow_Asks_No_Owner()
    {
        var sysctlReads = 0;
        var platform = new MacPlatform { SocketOwner = new MacSocketOwner(readSysctl: _ => { sysctlReads++; return []; }, nowMs: () => 0) };
        platform.AppRoutesProvider = () => AppRoutes.FromRules([new RoutingSettings.RuleRecord("work", "app", "com.google.Chrome", "gateway", "abcd")]);

        Assert.Null(platform.AppFor(new FlowKey(Icmp, Overlay, 0, Remote, 0)));
        Assert.Equal(0, sysctlReads);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void App_For_Without_App_Routes_Asks_No_Owner()
    {
        var sysctlReads = 0;
        var platform = new MacPlatform { SocketOwner = new MacSocketOwner(readSysctl: _ => { sysctlReads++; return []; }, nowMs: () => 0) };

        Assert.Null(platform.AppFor(new FlowKey(Tcp, Overlay, 50_123, Remote, 443))); // not wired = AppRoutes.Empty
        platform.AppRoutesProvider = () => AppRoutes.Empty;
        Assert.Null(platform.AppFor(new FlowKey(Tcp, Overlay, 50_124, Remote, 443)));
        Assert.Equal(0, sysctlReads);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void App_For_Names_The_Owning_App_The_Table_Decides_What_It_Does()
    {
        var blob = new MacSocketOwnerTests.PcbBlob().Socket(Overlay, 50_123, Remote, 443, lastPid: 812, ePid: 0, tcp: true).Build();
        var platform = new MacPlatform
        {
            SocketOwner = new MacSocketOwner(
                readSysctl: name => name == MacSocketOwner.TcpPcbListSysctl ? blob : new MacSocketOwnerTests.PcbBlob().Build(),
                nowMs: () => 0,
                executableOf: pid => pid == 812 ? "/Applications/Google Chrome.app/Contents/Frameworks/Helpers/Google Chrome Helper.app/Contents/MacOS/Google Chrome Helper" : null,
                bundleIdOf: bundle => bundle == "/Applications/Google Chrome.app" ? "com.google.Chrome" : null),
        };
        platform.AppRoutesProvider = () => AppRoutes.FromRules([new RoutingSettings.RuleRecord("work", "app", "com.google.Chrome", "gateway", "abcd")]);

        Assert.Equal("com.google.Chrome", platform.AppFor(new FlowKey(Tcp, Overlay, 50_123, Remote, 443))); // helper inside the bundle → the app's id (the row on it says what it does)
        Assert.Null(platform.AppFor(new FlowKey(Tcp, Overlay, 50_999, Remote, 443)));                       // no socket → no identity
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void App_For_Answers_Null_When_The_Owner_Lookup_Fails()
    {
        var platform = new MacPlatform { SocketOwner = new MacSocketOwner(readSysctl: _ => throw new IOException("sysctlbyname failed"), nowMs: () => 0) };
        platform.AppRoutesProvider = () => AppRoutes.FromRules([new RoutingSettings.RuleRecord("work", "app", "/usr/bin/curl", "gateway", "abcd")]);

        Assert.Null(platform.AppFor(new FlowKey(Tcp, Overlay, 50_123, Remote, 443))); // never throws into the packet path
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Host_Wiring_Publishes_The_Inventory_And_The_App_Group_Capabilities()
    {
        var platform = new MacPlatform();
        var app = TestClientApp.Create(TempPath(), statsPath: TempPath(), routingPath: TempPath(), platform: platform, updateSettingsPath: TempPath()); // a temp routing.json — the real ~/.config/idnet must stay untouched

        Assert.True(platform.CurrentAppRoutes().IsEmpty); // not wired yet
        ClientHost.WireAppSplitTunnel(app, platform);

        Assert.Same(platform.Inventory, app.Apps);
        var state = JsonSerializer.SerializeToElement(app.GetState()).GetProperty("platform");
        Assert.True(state.GetProperty("apps").GetBoolean());
        Assert.True(state.GetProperty("appExitNodes").GetBoolean());
        Assert.True(state.GetProperty("appPaths").GetBoolean());
        Assert.False(state.GetProperty("appLocal").GetBoolean());
        Assert.Equal(MacPlatform.AppLocalPendingReason, state.GetProperty("appLocalReason").GetString());
        Assert.Null(app.Routing.MergeRules([new RoutingSettings.RuleRecord("a1", "app", "com.google.Chrome", "gateway", "gw-1")], setDefault: false, defaultRaw: null));
        Assert.Equal(["com.google.Chrome"], platform.CurrentAppRoutes().TunnelApps.Keys); // read fresh, not captured at wiring time
    }

    // ---- "this device" for app groups: the userspace termination relay (issue #19) ------------------------------------------

    private static readonly IPAddress OverlayIp = IPAddress.Parse("100.64.0.7");
    private static readonly IPAddress RemoteIp = IPAddress.Parse("93.184.216.34");
    private static readonly IPAddress WanIp = IPAddress.Parse("192.0.2.55"); // the fake egress interface's address
    private static readonly TunnelRouting AppRouting = new("utun7", IPAddress.Parse("203.0.113.10"), OverlayIp, null);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Implements_App_Local_Egress_But_This_Device_Stays_Gated_Off_Until_Host_Verification()
    {
        Assert.IsAssignableFrom<IAppLocalEgress>(Platform);
        Assert.Equal(MacPlatform.AppLocalPendingReason, Platform.AppLocalUnsupported); // the rewrite ships gated off until host verification (#19)
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Install_App_Direct_Starts_The_Relay_On_The_Escape_Route_Wan_Then_Answers_Local_No_pf()
    {
        var starts = new List<string>();
        var platform = RelayingPlatform(starts);

        var mapsFlow = new FlowKey(Tcp, Overlay, 50_123, Remote, 443);
        Assert.Equal("com.apple.Maps", platform.AppFor(mapsFlow)); // identity needs no relay: the NAME rides every query; the reflection verdict is the engine's LocalEgress wiring, not the resolver's word
        Assert.Null(platform.Relay);

        platform.InstallAppDirect(AppRouting);

        var relay = Assert.IsType<MacLocalRelay>(platform.Relay);
        Assert.Equal(["relay on en0"], starts); // the WAN of the server escape route; no pf rule is installed — the relay terminates, nothing is redirected
        Assert.True(platform.AppDirectInstalled);
        Assert.Equal("com.apple.Maps", platform.AppFor(mapsFlow)); // identity is stable across the install — the local row + the wired sink now reflect its packets

        platform.InstallAppDirect(AppRouting with { OverlayIp = IPAddress.Parse("100.64.0.9") }); // overlay reassigned: re-install

        Assert.Same(relay, platform.Relay); // the running relay is kept: it follows the packets' source, there is no block to rewrite
        Assert.Single(starts);
        Assert.Equal(RelayAction.Consumed, relay.Handle(MacLocalRelayTests.TcpPacket(OverlayIp, 50_123, RemoteIp, 443, flags: 0x02))); // still running

        platform.RemoveAppDirect();
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Remove_App_Direct_Stripps_The_Legacy_Block_Disposes_The_Relay_And_Switches_Back()
    {
        var removes = 0;
        var platform = RelayingPlatform([], remove: () => removes++); // the legacy PfAppDirect.Remove stand-in still runs: sessions of older versions leave a block
        var mapsFlow = new FlowKey(Tcp, Overlay, 50_123, Remote, 443);
        platform.InstallAppDirect(AppRouting);
        var relay = platform.Relay!;

        platform.RemoveAppDirect();

        Assert.Equal(1, removes);
        Assert.False(platform.AppDirectInstalled);
        Assert.Equal("com.apple.Maps", platform.AppFor(mapsFlow)); // identity survives — packets simply leave by the tail while no sink is wired
        Assert.Null(platform.Relay);
        Assert.Equal(RelayAction.Dropped, relay.Handle(MacLocalRelayTests.TcpPacket(OverlayIp, 50_123, RemoteIp, 443, flags: 0x10))); // disposed: a racing Reflect drops, never throws
        platform.Reflect(MacLocalRelayTests.TcpPacket(OverlayIp, 50_123, RemoteIp, 443, flags: 0x10)); // no relay any more: dropped quietly
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Install_App_Direct_Refuses_Without_Server_Or_Overlay_Before_Starting_Anything()
    {
        var starts = new List<string>();
        var platform = RelayingPlatform(starts);

        Assert.Throws<Exception>(() => platform.InstallAppDirect(AppRouting with { OverlayIp = null }));
        Assert.Throws<Exception>(() => platform.InstallAppDirect(AppRouting with { ServerIp = null }));

        Assert.Empty(starts); // nothing was resolved, no relay was started
        Assert.Null(platform.Relay);
        Assert.False(platform.AppDirectInstalled);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Failing_Relay_Start_Leaves_Nothing_Half_Started_And_The_Resolver_Off()
    {
        var starts = new List<string>();
        var platform = RelayingPlatform(starts,
            relayFactory: (_, _) => throw new IOException("cannot open /dev/bpf0 on en0"));

        var ex = Assert.Throws<IOException>(() => platform.InstallAppDirect(AppRouting));

        Assert.Contains("/dev/bpf0", ex.Message); // rethrown as is
        Assert.Null(platform.Relay); // nothing half-started behind
        Assert.False(platform.AppDirectInstalled);
        Assert.Equal("com.apple.Maps", platform.AppFor(new FlowKey(Tcp, Overlay, 50_123, Remote, 443))); // identity is independent of the failed relay — with no sink wired, its local row simply carries no verdict
        platform.RemoveAppDirect(); // the engine's follow-up after a failed install: never throws
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Remove_App_Direct_Never_Throws()
    {
        var stripAttempts = 0;
        var platform = new MacPlatform { AppDirectRemover = () => { stripAttempts++; throw new IOException("pf.conf is read-only"); } };

        platform.RemoveAppDirect(); // the failing pf strip is swallowed — the teardown still runs to completion

        Assert.Equal(1, stripAttempts); // the strip was attempted exactly once: the failure was absorbed AT the strip step, not before it

        new MacPlatform().RemoveAppDirect(); // the real remover (PfAppDirect.Remove) off-macOS: a quiet no-op
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Reflect_Terminates_In_The_Relay_And_Writes_Nothing_Back_Itself()
    {
        var tun = new RecordingTun();
        var platform = RelayingPlatform([], tun: tun);
        platform.InstallAppDirect(AppRouting);
        var tcp = MacLocalRelayTests.TcpPacket(OverlayIp, 50_123, RemoteIp, 443, flags: 0x02);
        var udp = UdpOverIpv4.Build(OverlayIp, RemoteIp, 50_124, 53, [1, 2, 3]);

        platform.Reflect(udp); // the fake egress answers nothing → no reply to inject
        platform.Reflect(tcp); // the SYN terminates: the utun sees only the relay's own SYN-ACK, never the packet itself

        var written = Assert.Single(tun.Written); // exactly one packet — the reflected ones were not written back
        Assert.NotEqual(tcp, written);
        Assert.Equal(0x12, written[33]); // SYN-ACK from the terminating relay …
        Assert.Equal(MacLocalRelayTests.U32(OverlayIp), MacLocalRelayTests.ReadU32(written, 16)); // … at the only deliverable destination
        Assert.True(platform.Relay!.HasUdpSession(50_124)); // the UDP datagram terminated in the relay too
        platform.RemoveAppDirect();
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Relays_Replies_Go_Into_The_Sessions_Tun()
    {
        var tun = new RecordingTun();
        Action<byte[]>? sink = null;
        var platform = new MacPlatform
        {
            Tun = tun,
            WanResolver = _ => "en0",
            RelayFactory = (_, reply) =>
            {
                sink = reply;
                return new MacLocalRelay(new MacLocalRelayTests.FakeEgress(MacLocalRelayTests.U32(WanIp)), reply, diag: _ => { });
            },
            AppDirectRemover = () => { },
        };
        platform.InstallAppDirect(AppRouting);
        byte[] reply = [0x45, 0, 0, 20, 9, 9, 9, 9];

        sink!(reply);

        Assert.Equal([reply], tun.Written);
        platform.RemoveAppDirect();
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Reflect_Never_Throws_Without_A_Relay_Without_A_Tun_Or_On_A_Failed_Write()
    {
        var tcp = MacLocalRelayTests.TcpPacket(OverlayIp, 50_123, RemoteIp, 443, flags: 0x10);
        var noRelay = new RecordingTun();
        new MacPlatform { Tun = noRelay }.Reflect(tcp); // not installed: dropped, not written
        Assert.Empty(noRelay.Written);

        var noTun = RelayingPlatform([]);
        noTun.InstallAppDirect(AppRouting);
        noTun.Reflect(tcp); // no Tun at all (no session): the relay runs, its injection has nowhere to go — no throw
        var relay = noTun.Relay!;
        noTun.RemoveAppDirect();
        Assert.Equal(RelayAction.Dropped, relay.Handle(tcp)); // disposed: a racing Reflect drops, never throws

        var platform = RelayingPlatform([], tun: new RecordingTun { Fail = true });
        platform.InstallAppDirect(AppRouting);
        for (var i = 0; i < 100; i++)
        {
            platform.Reflect(MacLocalRelayTests.TcpPacket(OverlayIp, 50_123, RemoteIp, 443, flags: 0x02)); // dead utun under load: every SYN-ACK write fails, dropped quietly (the warning is rate-limited)
        }

        platform.RemoveAppDirect();
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Platform_Injects_Only_Local_Destinations_End_To_End()
    {
        // plan AC5 on the platform side: with a real relay over the fake egress, everything Reflect + the tap put into the utun
        // carries dst = the overlay address — TCP handshake and splice, UDP, ICMP echo. Nothing else ever reaches the utun.
        var egress = new MacLocalRelayTests.FakeEgress(MacLocalRelayTests.U32(WanIp));
        var tun = new RecordingTun();
        var platform = RelayingPlatform([], tun: tun,
            relayFactory: (wan, reply) => new MacLocalRelay(egress, reply, diag: _ => { }));
        platform.InstallAppDirect(AppRouting);

        platform.Reflect(MacLocalRelayTests.TcpPacket(OverlayIp, 50_123, RemoteIp, 443, flags: 0x02, seq: 1000));
        var upstream = Assert.Single(egress.SentAll());
        var localPort = MacLocalRelayTests.ReadU16(upstream, 20); // the relay-chosen upstream source port
        egress.Tap(MacLocalRelayTests.ServerToEgressTcp(5, 1, 0x12, RemoteIp, WanIp, 443, localPort));
        platform.Reflect(MacLocalRelayTests.TcpPacket(OverlayIp, 50_123, RemoteIp, 443, flags: 0x10, seq: 1001));
        platform.Reflect(UdpOverIpv4.Build(OverlayIp, RemoteIp, 50_124, 53, [7, 8]));
        egress.Tap(MacLocalRelayTests.ServerToEgressUdp(RemoteIp, WanIp, 53, 50_124, [9]));

        var syn = MacLocalRelayTests.TcpPacket(OverlayIp, 50_123, RemoteIp, 443, flags: 0x02, seq: 1000);
        Assert.DoesNotContain(tun.Written, p => p.SequenceEqual(syn)); // nothing reflected is ever written back (#19)
        Assert.Equal(2, tun.Written.Count); // SYN-ACK + UDP answer — and no write-backs of the reflected packets
        foreach (var written in tun.Written)
        {
            Assert.Equal(MacLocalRelayTests.U32(OverlayIp), MacLocalRelayTests.ReadU32(written, 16)); // AC5: every injected dst is the overlay
        }

        platform.RemoveAppDirect();
    }

    /// <summary>A /etc/pf.conf as an older idnet build left it behind a killed app-mode session. Nothing writes this any more
    /// (issue #19: the relay terminates in userspace), so the doctor reads it as a stale run in either mode.</summary>
    // The marker pair pinned verbatim from PfAppDirect (IdNet.Core) — this assembly cannot see its internals (spec #624),
    // and the doctor's stale-block detection (MacProbe.HasAppDirectBlock, reached through RoutingProbe) matches exactly
    // this text: if the production marker ever changes, the block below is no longer recognised, the doctor tests go red,
    // and the fixture is updated with the marker — that is the reconciliation point.
    private const string StaleAppDirectConf = "# idnet app direct begin — managed by the idnet client; do not edit between markers\n" +
        "pass in quick on utun7 route-to (lo0 127.0.0.1) inet proto tcp from 100.64.0.7/32 to ! 100.64.0.0/10 keep state\n" +
        "# idnet app direct end\n";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Doctor_Flags_A_Leftover_App_Direct_Block_Outside_App_Mode()
    {
        var platform = new MacPlatform { PfConfReader = () => StaleAppDirectConf };

        var result = platform.RoutingProbe(null);

        Assert.False(result.Ok);
        Assert.Contains("stale app-direct pf block", result.Detail);
        Assert.Contains("cleanup-routing", result.Detail);
        // no block: the probe adds nothing of its own — whatever it says, it never mentions app-direct
        Assert.DoesNotContain("app-direct", new MacPlatform { PfConfReader = () => "" }.RoutingProbe(null).Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Doctor_Expects_No_pf_Block_In_App_Mode_Either()
    {
        var conf = "";
        var platform = RelayingPlatform([], pfConf: () => conf);
        platform.InstallAppDirect(AppRouting); // the relay runs — and installs no pf block (#19)

        var clean = platform.RoutingProbe(null);
        Assert.DoesNotContain("app-direct", clean.Detail); // the app-mode signature is now a clean pf.conf: nothing to expect, nothing to say

        conf = StaleAppDirectConf; // the same stale block an older version left, seen while an app-mode session runs
        var stale = platform.RoutingProbe(null);
        Assert.False(stale.Ok);
        Assert.Contains("stale app-direct pf block", stale.Detail);
        Assert.Contains("cleanup-routing", stale.Detail); // the same note as outside app mode — the verdict no longer branches on it
        platform.RemoveAppDirect();
    }

    /// <summary>A platform whose Maps app (pid 812, owner of the flow 100.64.0.7:50123 → 93.184.216.34:443) sits in a "this device"
    /// group, with the WAN resolved to <c>en0</c> and the relay replaced by one over a fake egress (recorded in
    /// <paramref name="starts"/> as "relay on &lt;wan&gt;"). There is no pf installer seam any more — nothing installs a block;
    /// <paramref name="remove"/> counts the legacy <c>PfAppDirect.Remove</c> that strips stale ones.</summary>
    private static MacPlatform RelayingPlatform(List<string> starts, Action? remove = null,
        Func<string, Action<byte[]>, MacLocalRelay>? relayFactory = null, IdNet.Core.Tun.ITun? tun = null, Func<string>? pfConf = null)
    {
        var blob = new MacSocketOwnerTests.PcbBlob().Socket(Overlay, 50_123, Remote, 443, lastPid: 812, ePid: 0, tcp: true).Build();
        var platform = new MacPlatform
        {
            SocketOwner = new MacSocketOwner(
                readSysctl: name => name == MacSocketOwner.TcpPcbListSysctl ? blob : new MacSocketOwnerTests.PcbBlob().Build(),
                nowMs: () => 0,
                executableOf: pid => pid == 812 ? "/System/Applications/Maps.app/Contents/MacOS/Maps" : null,
                bundleIdOf: bundle => bundle == "/System/Applications/Maps.app" ? "com.apple.Maps" : null),
            Tun = tun,
            WanResolver = _ => "en0",
            RelayFactory = relayFactory ?? ((wan, reply) =>
            {
                starts.Add($"relay on {wan}");
                return new MacLocalRelay(new MacLocalRelayTests.FakeEgress(MacLocalRelayTests.U32(WanIp)), reply, diag: _ => { });
            }),
            AppDirectRemover = remove ?? (() => { }),
            PfConfReader = pfConf,
        };
        platform.AppRoutesProvider = () => AppRoutes.FromRules([new RoutingSettings.RuleRecord("direct", "app", "com.apple.Maps", "local")]);
        return platform;
    }


    private sealed class RecordingTun : IdNet.Core.Tun.ITun
    {
        public List<byte[]> Written { get; } = [];
        public bool Fail { get; init; }
        public string Name => "utun7";
        public Task RunAsync(Func<byte[], int, CancellationToken, ValueTask> onPacket, CancellationToken ct) => Task.CompletedTask;

        public void Write(ReadOnlySpan<byte> ipPacket)
        {
            if (Fail)
            {
                throw new ObjectDisposedException("MacTun");
            }

            Written.Add(ipPacket.ToArray());
        }

        public void Dispose() { }
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static DesktopApp NewApp(out string profilesPath)
    {
        profilesPath = TempPath();
        return TestClientApp.Create(profilesPath, statsPath: TempPath(), platform: new MacPlatform(), updateSettingsPath: TempPath());
    }

    private static string TempPath() => Path.Combine(TestTempDir.Create("client-mac"), "idnet-client-mac-test-" + Guid.NewGuid().ToString("N") + ".json");
}
