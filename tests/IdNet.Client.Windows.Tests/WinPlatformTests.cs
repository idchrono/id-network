using System.Net;
using System.Security.Principal;
using System.Text.Json;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using Xunit;

namespace IdNet.Tests;

/// <summary>The Windows client's platform layer (<c>idnet-client-win</c>), verified off-Windows: everything asserted here is
/// either pure construction, a refusal by name, or a best-effort call whose P/Invoke failures the net layer swallows — so no
/// Wintun adapter and no iphlpapi call are ever actually made. The real Win32 calls (Wintun P/Invoke in <see cref="IdNet.Core.Tun.WinTun"/>,
/// IP Helper rows) live behind the same seams macOS covers with its command-string tests — here they are asserted at the route-list
/// level by <c>WinNetConfigTests</c>.</summary>
public class WinPlatformTests
{
    private static readonly IdNet.Client.Windows.WinPlatform Platform = new();

    // ---- what Windows cannot do is refused BY NAME, not silently no-oped ------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Exit_Node_Is_Refused_With_A_Reason()
    {
        Assert.NotNull(Platform.ExitNodeUnsupported);
        Assert.Contains("WFP", Platform.ExitNodeUnsupported); // deferred to v2: NATting the overlay range needs a kernel-mode callout driver
        Assert.Throws<PlatformNotSupportedException>(() => Platform.SetupExitNodeNat());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Connect_As_An_Exit_Node_Is_Refused_Before_Any_Kernel_Call()
    {
        var app = NewApp(out _);
        app.ExitNode = true;
        var profile = ValidProfile(app);

        var err = app.RequestConnect(profile);

        Assert.NotNull(err);
        Assert.Contains("exit-node", err);
        Assert.Equal(TunnelState.Idle, app.Engine.State); // no Wintun adapter was even attempted
    }

    // ---- full tunnel needs the server IP (Windows has no fwmark/SO_MARK to exempt idnet's own traffic) --

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Full_Tunnel_Refuses_Without_ServerIp()
    {
        var routing = new TunnelRouting("idnet", null, IPAddress.Parse("100.64.3.4"), null);

        var ex = Assert.Throws<Exception>(() => Platform.SetupFullTunnel(routing)); // before any LUID lookup — safe off-Windows
        Assert.Contains("server IP", ex.Message);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Routing_A_Refused_When_This_Process_Never_Created_The_Adapter()
    {
        var routing = new TunnelRouting("somebody-elses-tun", IPAddress.Parse("203.0.113.10"), IPAddress.Parse("100.64.3.4"), null);

        Assert.Throws<Exception>(() => Platform.SetupFullTunnel(routing)); // _tun is null here — the LUID guard fires first
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Teardown_Is_Best_Effort_And_Never_Throws() => // meaningfulness: the assertion is the absence of a throw — full-tunnel teardown is best-effort by contract
        Platform.TeardownFullTunnel(new TunnelRouting("idnet", null, null, ["192.168.1.0/24"])); // no LUID needed: routes match by destination

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Cleanup_Routing_Is_Best_Effort_And_Never_Throws() // crash recovery calls it unconditionally
    {
        var drained = 0;
        Platform.CarveDrain = () => drained++; // record the sweep's carve drain instead of touching the firewall store
        try
        {
            Platform.CleanupRouting();
        }
        finally
        {
            Platform.CarveDrain = null; // the production seam back for the next test
        }

        Assert.Equal(1, drained); // the unconditional sweep ran through to the carve drain — it did not return early without doing its job
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Cleanup_Routing_Drains_The_Carve_Out_Group_Through_Its_Seam()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // on Windows the rest of CleanupRouting would touch the REAL firewall store — and the delegation itself is OS-independent, pinned off-Windows (cf. Dns_Redirection_Refuses_Off_Windows_By_Name)
        }

        // Spec #373: the carve-out group is global firewall-store state — swept even when the state file that listed it was lost.
        var drained = 0;
        var platform = new IdNet.Client.Windows.WinPlatform { CarveDrain = () => drained++ };
        platform.CleanupRouting();
        Assert.Equal(1, drained);
    }

    // ---- local-exit routing + system-DNS redirection: now supported, refused only where a session is missing --

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Local_Exit_Is_Supported_By_Name() => Assert.Null(Platform.LocalExitUnsupported); // plan desktop-platform-parity: per-/32 forward entries on the Wintun vs physical LUIDs

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Per_Destination_Routes_Refuse_Before_Any_Kernel_Call_Without_A_Session()
    {
        var ex = Assert.Throws<Exception>(() => Platform.AddDirectRoute(IPAddress.Parse("93.184.216.34"))); // no captured egress — the guard fires before any iphlpapi call (safe off-Windows)
        Assert.Contains("active session", ex.Message);

        var ex2 = Assert.Throws<Exception>(() => Platform.AddTunnelRoute(IPAddress.Parse("93.184.216.34"))); // no open adapter LUID — same guard shape
        Assert.Contains("active session", ex2.Message);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Per_Destination_Route_Removal_Is_Best_Effort_And_Never_Throws() // meaningfulness: the assertion is the absence of a throw — per-destination route removal is best-effort by contract
    {
        Platform.RemoveDirectRoute(IPAddress.Parse("93.184.216.34")); // destination-matched delete needs no stored state — crash recovery calls these with none
        Platform.RemoveTunnelRoute(IPAddress.Parse("93.184.216.34"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Install_Global_Tunnel_Default_Refuses_Without_A_Session() => // live switch only: the server IP + adapter LUID are captured at setup
        Assert.Throws<Exception>(() => Platform.InstallGlobalTunnelDefault());

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Remove_Global_Tunnel_Default_Is_Best_Effort_And_Never_Throws() => // meaningfulness: the assertion is the absence of a throw — removing the global tunnel default is best-effort (quiet no-ops with no context)
        Platform.RemoveGlobalTunnelDefault(); // null context = never connected → quiet no-ops, even off-Windows (the P/Invoke layer swallows its own failures)

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Local_Exit_Base_Needs_No_Kernel_Work_And_Survives_Off_Platforms()
    {
        Platform.SetupLocalExitBase(new TunnelRouting("idnet", null, IPAddress.Parse("100.64.3.4"), ["192.168.1.0/24"])); // without a /1 split everything already exits directly; the egress capture is skipped when there is no server IP

        // The base installed no kernel state and captured no egress: the platform is exactly as session-less as before —
        // the live switch and the direct routes still refuse for want of a session.
        var ex = Assert.Throws<Exception>(() => Platform.InstallGlobalTunnelDefault());
        Assert.Contains("active session", ex.Message);
        var ex2 = Assert.Throws<Exception>(() => Platform.AddDirectRoute(IPAddress.Parse("93.184.216.34")));
        Assert.Contains("active session", ex2.Message);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Dns_Redirection_Refuses_Off_Windows_By_Name()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // on Windows the premise is false: this would run the REAL install — and elevated, mutate this host's adapter DNS (plan windows-exit-rules-dns-observation task 03); the production write path never runs from the suite — WinDnsOverrideTests covers it on seams
        }

        Assert.Throws<PlatformNotSupportedException>(() => Platform.SetupDnsRedirect(53)); // adapter-DNS override needs the IP Helper API + the external write tool — the OS gate fires before any state file is touched
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Teardown_Dns_Redirection_Is_A_No_Op_Off_Windows_And_Never_Throws() => // meaningfulness: the assertion is the absence of a throw — DNS-redirection teardown is a no-op off-Windows by contract
        Platform.TeardownDnsRedirect(); // best-effort by contract: no state file → nothing to do, on any platform

    [Fact(Timeout = TestTimeouts.DefaultMs)] // spec #373
    public void Add_Carve_Allow_Refuses_Off_Windows_By_Name()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // on Windows the premise is false: this would run the REAL carve-out add — elevated, mutate this host's firewall store; the flow's posture (exact call, throw with the tool's output) is pinned on the seams in LeakGuardWinTests
        }

        Assert.Throws<PlatformNotSupportedException>(() => Platform.AddCarveAllow(IPAddress.Parse("203.0.113.9"))); // the OS gate fires before any spawn — same shape as Install
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // spec #373
    public void Remove_Carve_Allow_Never_Throws_Off_Windows() // meaningfulness: the assertion is the absence of a throw — carve-allow removal is a silent no-op off-Windows by contract
    {
        if (OperatingSystem.IsWindows())
        {
            return; // on Windows this would spawn the REAL powershell firewall tooling; the never-throws posture (spawn failure, non-zero exit) is pinned on the seams in LeakGuardWinTests
        }

        Platform.RemoveCarveAllow(IPAddress.Parse("203.0.113.9")); // silent no-op by contract — crash recovery and the router call these with nothing installed
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Is_Elevated_Agrees_With_The_Token_Predicate_Authority()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the check is a Win32 token query
        }

        // The authority for "elevated": LocalSystem, or the token carries the Administrators role (UAC-filtered
        // tokens do not — that is the point of the check). IsElevated must agree — this is what catches it
        // drifting off TokenElevation again (a wrong TOKEN_INFORMATION_CLASS answered with an unrelated DWORD).
        using var identity = WindowsIdentity.GetCurrent();
        var expected = identity.IsSystem || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);

        Assert.Equal(expected, IdNet.Client.Windows.WinPlatform.IsElevated());
    }

    // ---- the shared web UI asks the platform what it can do ------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void State_Reports_The_Platform_Capabilities_To_The_Shared_Ui()
    {
        var app = NewApp(out _);

        var platform = JsonSerializer.SerializeToElement(app.GetState()).GetProperty("platform");

        Assert.Equal("Windows", platform.GetProperty("name").GetString());
        Assert.False(platform.GetProperty("exitNode").GetBoolean()); // still deferred to v2 (WFP callout driver)
        Assert.True(platform.GetProperty("localExit").GetBoolean()); // plan desktop-platform-parity: per-destination routing is in
        Assert.False(platform.GetProperty("apps").GetBoolean()); // plan linux-per-app-split-tunnel: no per-app inventory on Windows → /api/apps 404, card hidden
    }

    // ---- spec #639 AC 6: the v6 overlay route plan — Wintun is dual-stack native, the rows ride the same IP Helper API ----

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Full_Tunnel_Routes_Grow_The_V6_One_Split_On_The_Tunnel()
    {
        var tun = IdNet.Core.Tun.NetLuid.FromUlong(1);
        var phys = IdNet.Core.Tun.NetLuid.FromUlong(2);
        var routes = IdNet.Core.Net.WinNetConfig.FullTunnelRoutes(tun, phys, IPAddress.Parse("203.0.113.10"), IPAddress.Parse("192.168.1.1"), null, IPAddress.Parse("fd6a:f42c:9107::7"));
        Assert.Contains(routes, r => r.DestCidr == "::/1" && r.IfLuid == tun.AsUlong && IPAddress.IPv6Any.Equals(r.NextHop)); // no next hop: the Wintun driver takes whole packets
        Assert.Contains(routes, r => r.DestCidr == "8000::/1" && r.IfLuid == tun.AsUlong);
        Assert.Contains(routes, r => r.DestCidr == "0.0.0.0/1" && r.IfLuid == tun.AsUlong); // the v4 split stands beside it

        var v4Only = IdNet.Core.Net.WinNetConfig.FullTunnelRoutes(tun, phys, IPAddress.Parse("203.0.113.10"), IPAddress.Parse("192.168.1.1"), null);
        Assert.DoesNotContain(v4Only, r => r.DestCidr.Contains(':', StringComparison.Ordinal)); // AC 8: against an old server the plan is byte-identical to before #639
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Overlay_V6_Route_Is_An_OnLink_Row_On_The_Tunnel()
    {
        // A /128 address creates no connected route of its own — the network's /48 goes through the tunnel explicitly.
        var route = IdNet.Core.Net.WinNetConfig.OverlayV6Route(IdNet.Core.Tun.NetLuid.FromUlong(1), "fd6a:f42c:9107::/48");
        Assert.Equal("fd6a:f42c:9107::/48", route.DestCidr);
        Assert.Equal(1UL, route.IfLuid);
        Assert.Equal(IPAddress.IPv6Any, route.NextHop); // no gateway — the driver takes whole packets
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static DesktopApp NewApp(out string profilesPath)
    {
        profilesPath = TempPath();
        return TestClientApp.Create(profilesPath, statsPath: TempPath(), platform: Platform, updateSettingsPath: TempPath());
    }

    /// <summary>A profile that passes every credential check, so a refusal can only come from the platform.</summary>
    private static Profile ValidProfile(DesktopApp app) => app.AddProfile(new Profile
    {
        Name = "win",
        Host = "192.0.2.10", // TEST-NET-1: never resolved here — the platform refusal comes first
        ServerPubHex = ControlClient.ServerPubHexPlaceholder,
        NodeKeyHex = new string('b', 64),
        Network = "default",
    });

    private static string TempPath() => Path.Combine(TestTempDir.Create("client-win"), "state.json");
}
