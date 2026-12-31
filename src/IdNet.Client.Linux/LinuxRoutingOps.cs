using System.Net;
using IdNet.Core.Net;

namespace IdNet.Client.Linux;

/// <summary>The kernel routing steps <see cref="LinuxPlatform"/>'s session members take (plan linux-per-app-split-tunnel step 6).
/// A seam so the per-session app-mode decision — which step runs for a given allowlist, in which order — is unit-tested on any
/// OS with a recording fake; production is <see cref="NetConfigRoutingOps"/>, a one-line forward per step.</summary>
internal interface ILinuxRoutingOps
{
    // ---- the two bases and the live flip between them (every session) ----
    /// <summary><paramref name="subnetIpv6"/> (spec #639) is the session's IPv6 overlay /48 — null against an old
    /// (v4-only) server: the v6 route/rule half is then skipped and the v4 shape is unchanged.</summary>
    void SetupFullTunnel(string iface, IReadOnlyList<string>? localSubnets, string? subnetIpv6 = null);
    void TeardownFullTunnel(IReadOnlyList<string>? localSubnets);
    void SetupLocalExitBase(string iface, string? subnetIpv6 = null);
    void InstallGlobalTunnelDefault(IReadOnlyList<string>? localSubnets, string? subnetIpv6 = null);
    void RemoveGlobalTunnelDefault(IReadOnlyList<string>? localSubnets);
    void AddTunnelRoute(IPAddress ip);

    /// <summary>The full <c>cleanup-routing</c> drain (idnet's own rule forms, chains and DNS redirection — best effort, never
    /// throws; foreign prio-100 rules survive). Plan service-start-cleanup-drain #148: the base-install retry uses it when a
    /// killed run left a rule the idempotent teardown's single prio-100 delete could not converge over.</summary>
    void CleanupRouting();

    // ---- app mode (app groups routing at least one app, plan traffic-rules-app-groups), on top of either base ----

    /// <summary>Is ip6tables usable on this host — the leak guard's own #245-bounded probe pair
    /// (<see cref="LeakGuard.Ip6TablesAvailable"/>). Read once per app session (#451): false skips app mode's IPv6
    /// half whole (the <see cref="NetConfig.AppV6Chain"/> setup and the watcher's <c>ip6tables-restore</c>), the
    /// posture the guard itself takes on such a host.</summary>
    bool Ip6TablesAvailable();

    /// <summary><paramref name="ipv6"/> carries the session's one <see cref="Ip6TablesAvailable"/> answer into the
    /// setup commands (#451).</summary>
    void SetupAppMode(string iface, IPAddress overlayIp, bool ipv6);
    void TeardownAppMode();

    /// <summary>The app rule at <see cref="Rt.PrioAppTunnel"/> plus the LAN bypass rules at <see cref="Rt.PrioLanBypass"/> (the LOCAL
    /// base has none of its own, and without them a selected app's LAN traffic would match the app rule) — never the prio-100
    /// catch-all, which stays the base's business (plan full-tunnel-app-domain-rules).</summary>
    void InstallAppTunnelDefault(IReadOnlyList<string>? localSubnets);

    /// <summary>Remove the app rule (best effort, never throws). The LAN bypass rules stay — the session teardown removes them.</summary>
    void RemoveAppTunnelDefault();

    /// <summary>The "this device" apps' rule at <see cref="Rt.PrioDirect"/> (plan traffic-rules-app-groups), after draining any a killed
    /// run left — installed for the whole app session, whatever the routes say right now (a group may turn to "this device" live).</summary>
    void InstallAppLocalRule();
}

/// <summary>Production <see cref="ILinuxRoutingOps"/>: forwards to <see cref="NetConfig"/> exactly as <see cref="LinuxPlatform"/> did before the seam.</summary>
internal sealed class NetConfigRoutingOps : ILinuxRoutingOps
{
    public static readonly NetConfigRoutingOps Instance = new();
    private NetConfigRoutingOps() { }

    public void SetupFullTunnel(string iface, IReadOnlyList<string>? localSubnets, string? subnetIpv6 = null) => NetConfig.SetupFullTunnel(iface, localSubnets: localSubnets, subnetIpv6: subnetIpv6);
    public void TeardownFullTunnel(IReadOnlyList<string>? localSubnets) => NetConfig.TeardownFullTunnel(localSubnets: localSubnets);
    public void SetupLocalExitBase(string iface, string? subnetIpv6 = null) => NetConfig.SetupLocalExitBase(iface, subnetIpv6);
    public void InstallGlobalTunnelDefault(IReadOnlyList<string>? localSubnets, string? subnetIpv6 = null) => NetConfig.InstallGlobalTunnelDefault(localSubnets, subnetIpv6);
    public void RemoveGlobalTunnelDefault(IReadOnlyList<string>? localSubnets) => NetConfig.RemoveGlobalTunnelDefault(localSubnets);
    public void AddTunnelRoute(IPAddress ip) => NetConfig.AddTunnelRoute(ip);
    public void CleanupRouting() => NetConfig.CleanupRouting();

    public bool Ip6TablesAvailable() => LeakGuard.Ip6TablesAvailable();
    public void SetupAppMode(string iface, IPAddress overlayIp, bool ipv6) => NetConfig.SetupAppMode(iface, overlayIp, ipv6);
    public void TeardownAppMode() => NetConfig.TeardownAppMode();

    public void InstallAppTunnelDefault(IReadOnlyList<string>? localSubnets)
    {
        NetConfig.InstallLanBypass(localSubnets); // delete-then-add: on the TUN base SetupFullTunnel already added them, this converges
        NetConfig.InstallAppTunnelDefault();
    }

    public void RemoveAppTunnelDefault() => NetConfig.RemoveAppTunnelDefault();

    public void InstallAppLocalRule() => NetConfig.InstallAppLocalRule();
}
