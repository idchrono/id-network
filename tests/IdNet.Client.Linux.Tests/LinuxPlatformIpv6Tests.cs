using System.Net;
using IdNet.Client.Linux;
using IdNet.Client.Platform;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #639 AC 5: a Linux full-tunnel connect installs the v6 overlay route (the network's /48 through the
/// TUN, table 200 + the catch-all rule) and the v6 leak-guard block (the IDNETGUARD6 ip6tables chain); disconnect
/// removes both. The kernel steps go through the <see cref="ILinuxRoutingOps"/> seam (recorded here, never executed)
/// and the command shapes are asserted on the pure builders — the same discipline as
/// <see cref="LinuxPlatformAppModeTests"/> — so the tests run on any OS.</summary>
public class LinuxPlatformIpv6Tests
{
    private const string Iface = "idnet0";
    private const string Lan = "192.168.1.0/24";
    private const string V48 = "fd6a:f42c:9107::/48";
    private const string OverlayV6 = "fd6a:f42c:9107::7";

    private static readonly IPAddress ServerIp = IPAddress.Parse("203.0.113.1");
    private static readonly IPAddress Overlay = IPAddress.Parse("100.64.0.7");
    private static readonly IPAddress Overlay6 = IPAddress.Parse(OverlayV6);

    private readonly List<string> _steps = [];
    private readonly LinuxPlatform _platform;

    public LinuxPlatformIpv6Tests()
    {
        _platform = new LinuxPlatform { Routing = new RecordingOps(Record) };
    }

    private void Record(string step) => _steps.Add(step);

    private TunnelRouting Routing(bool withV6 = true) => new(Iface, ServerIp, Overlay, [Lan], withV6 ? Overlay6 : null, withV6 ? V48 : null);

    /// <summary>Records the seam steps; the v6 /48 rides the base installs when the session carries one (spec #639).</summary>
    private sealed class RecordingOps(Action<string> record) : ILinuxRoutingOps
    {
        public void SetupFullTunnel(string iface, IReadOnlyList<string>? localSubnets, string? subnetIpv6 = null) =>
            record($"SetupFullTunnel {iface} {string.Join(",", localSubnets ?? [])}{(subnetIpv6 is null ? "" : " " + subnetIpv6)}");

        public void TeardownFullTunnel(IReadOnlyList<string>? localSubnets) => record($"TeardownFullTunnel {string.Join(",", localSubnets ?? [])}");
        public void SetupLocalExitBase(string iface, string? subnetIpv6 = null) => record($"SetupLocalExitBase {iface}{(subnetIpv6 is null ? "" : " " + subnetIpv6)}");
        public void InstallGlobalTunnelDefault(IReadOnlyList<string>? localSubnets, string? subnetIpv6 = null) => record($"InstallGlobalTunnelDefault{(subnetIpv6 is null ? "" : " " + subnetIpv6)}");
        public void RemoveGlobalTunnelDefault(IReadOnlyList<string>? localSubnets) => record("RemoveGlobalTunnelDefault");
        public void AddTunnelRoute(IPAddress ip) => record($"AddTunnelRoute {ip}");
        public void CleanupRouting() => record("CleanupRouting");
        public bool Ip6TablesAvailable() => true;
        public void SetupAppMode(string iface, IPAddress overlayIp, bool ipv6) => record("SetupAppMode");
        public void TeardownAppMode() { }
        public void InstallAppTunnelDefault(IReadOnlyList<string>? localSubnets) { }
        public void RemoveAppTunnelDefault() { }
        public void InstallAppLocalRule() { }
    }

    // ---- the connect/teardown wiring: the /48 rides the session's base installs ------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Full_Tunnel_Connect_Installs_The_V6_Overlay_Route_And_Teardown_Removes_It()
    {
        _platform.SetupFullTunnel(Routing());
        Assert.Equal([$"SetupFullTunnel {Iface} {Lan} {V48}"], _steps); // the seam carries the session's /48 beside the LAN bypass

        _platform.TeardownFullTunnel(Routing());
        Assert.Equal([$"SetupFullTunnel {Iface} {Lan} {V48}", "TeardownFullTunnel 192.168.1.0/24"], _steps);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Old_Server_Session_Keeps_The_V4_Only_Steps()
    {
        // AC 8: against a v4-only server the session carries no /48 — the recorded steps are exactly the pre-#639 shape.
        _platform.SetupFullTunnel(Routing(withV6: false));
        Assert.Equal([$"SetupFullTunnel {Iface} {Lan}"], _steps);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Local_Base_And_Live_Flip_Carry_The_V48_Too()
    {
        _platform.SetupLocalExitBase(Routing());
        _platform.InstallGlobalTunnelDefault();
        _platform.RemoveGlobalTunnelDefault();
        Assert.Equal(
        [
            $"SetupLocalExitBase {Iface} {V48}",
            $"InstallGlobalTunnelDefault {V48}",
            "RemoveGlobalTunnelDefault",
        ], _steps);
    }

    // ---- the `ip -6 route` command shapes the seam forwards to -------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Full_Tunnel_V6_Commands_Are_The_Route_Rule_Pair_In_Table_Order()
    {
        Assert.Equal(
        [
            $"ip -6 route replace {V48} dev {Iface} table 200",
            $"ip -6 route replace default dev {Iface} table 200",
            "ip -6 rule add fwmark 18756/0xffffffff priority 99 lookup main", // 0x4944 — the same decimal interpolation the v4 marked-socket rule uses
            "ip -6 rule add priority 100 lookup 200",
        ], NetConfig.FullTunnelV6Commands(Iface, V48).Select(c => c.ToString()));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Teardown_V6_Commands_Are_Quiet_And_Match_The_Install()
    {
        Assert.Equal(
        [
            "ip -6 rule del priority 99",
            "ip -6 rule del priority 100",
            "ip -6 route flush table 200",
        ], NetConfig.TeardownFullTunnelV6Commands().Select(c => $"{c.Tool} {c.Arguments}"));
        Assert.All(NetConfig.TeardownFullTunnelV6Commands(), c => Assert.True(c.Quiet)); // best effort by contract — a v4-only kernel reads as clean
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Interface_V6_Commands_Address_The_Tun_And_Route_The_FortyEight()
    {
        Assert.Equal(
        [
            $"ip -6 addr add {OverlayV6}/128 dev {Iface}",
            $"ip -6 route replace {V48} dev {Iface}",
        ], NetConfig.OverlayV6Commands(Iface, Overlay6, V48).Select(c => c.ToString()));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Local_Base_V6_Commands_Install_No_Catch_All_Rule()
    {
        Assert.Equal(
        [
            $"ip -6 route replace {V48} dev {Iface} table 200",
            $"ip -6 route replace default dev {Iface} table 200",
            "ip -6 rule add fwmark 18756/0xffffffff priority 99 lookup main", // 0x4944 — the v4 marked-socket escape's twin
        ], NetConfig.LocalExitBaseV6Commands(Iface, V48).Select(c => c.ToString())); // no `rule add priority 100` — local-default mode
    }

    // ---- the ip6tables leak-guard block: installed with the session, removed with it --------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_V6_Leak_Guard_Block_Drops_Everything_But_The_Tunnel_And_The_Lan()
    {
        var policy = new GuardPolicy(Iface, [], 7443, 7443, null, ["fe80::/64"]);
        var rules = LeakGuard.InstallCommandsV6(policy);
        Assert.Contains($"-t filter -A {LeakGuard.ChainV6} -o {Iface} -j ACCEPT", rules); // the session's own path passes while the block stands
        Assert.Contains($"-t filter -A {LeakGuard.ChainV6} -d fe80::/64 -j ACCEPT", rules);
        Assert.EndsWith("-t filter -A IDNETGUARD6 -j DROP", rules[^1]);                   // the catch-all: v6 internet is NOT reachable while the guard stands
        Assert.StartsWith("-t filter -F IDNETGUARD6", rules[0]);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_V6_Leak_Guard_Teardown_Removes_Both_Rotation_Jumps()
    {
        var teardown = LeakGuard.TeardownCommandsV6();
        Assert.Contains($"-t filter -D OUTPUT -j {LeakGuard.ChainV6}", teardown);
        Assert.Contains($"-t filter -D OUTPUT -j {LeakGuard.ChainV6Alt}", teardown);
        Assert.Contains($"-t filter -X {LeakGuard.ChainV6}", teardown);
    }
}
