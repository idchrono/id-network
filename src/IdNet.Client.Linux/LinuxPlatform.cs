using System.Net;
using IdNet.Core.Net;
using IdNet.Core.Tun;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;

namespace IdNet.Client.Linux;

/// <summary>The Linux OS layer of <see cref="ClientHost"/>: a <see cref="LinuxTun"/> device via
/// <c>/dev/net/tun</c>, <c>ip</c> addressing and full-tunnel policy routing, iptables MASQUERADE for the exit-node
/// role. Everything here needs root or CAP_NET_ADMIN — exactly what the binary already required. No behavioural
/// change: each member forwards to the helper the engine used to call directly.</summary>
public sealed class LinuxPlatform : IClientPlatform
{
    // LAN bypass CIDRs of the current session (plan local-exit-node): a live mode switch must install/remove them with the global rule.
    private IReadOnlyList<string>? _localSubnets;

    public string Name => "Linux";

    public ITun CreateTun()
    {
        try { return new LinuxTun("idnet%d"); }
        catch (Exception ex) { throw new Exception($"{ex.Message} (run as root or grant CAP_NET_ADMIN)", ex); }
    }

    public void ConfigureInterface(string iface, IPAddress ip, string subnet) => NetConfig.ConfigureInterface(iface, ip, subnet);

    public void SetupFullTunnel(TunnelRouting r) { _localSubnets = r.LocalSubnets; NetConfig.SetupFullTunnel(r.Interface, localSubnets: r.LocalSubnets); }

    public void TeardownFullTunnel(TunnelRouting r) => NetConfig.TeardownFullTunnel(localSubnets: r.LocalSubnets);

    public string? ExitNodeUnsupported => null;

    public void SetupExitNodeNat() => ExitNode.SetupNat();

    /// <summary>The IDNETDNS nat chain (plan exit-node-domain-rules): the host's udp/tcp 53 → local resolver, with a mark
    /// exclusion so idnet's own marked sockets escape it. Needs CAP_NET_ADMIN — throws on failure, as the interface says.</summary>
    public void SetupDnsRedirect(int localPort, bool escapeNonLocal = false) => DnsRedirect.Install(localPort, escapeNonLocal);

    public void TeardownDnsRedirect() => DnsRedirect.Remove(); // best effort by contract; cleanup-routing covers crashes too

    /// <summary>Per-destination local-exit routing (plan local-exit-node): dynamic ip-rule management — the exact commands live in NetConfig.</summary>
    public string? LocalExitUnsupported => null;
    public void SetupLocalExitBase(TunnelRouting r) { _localSubnets = r.LocalSubnets; NetConfig.SetupLocalExitBase(r.Interface); } // remembers the CIDRs for a later live switch to full tunnel (see IClientPlatform docs)
    public void InstallGlobalTunnelDefault() => NetConfig.InstallGlobalTunnelDefault(_localSubnets); // LAN bypass rules come with the catch-all — captured at setup time (see IClientPlatform docs)
    public void RemoveGlobalTunnelDefault() => NetConfig.RemoveGlobalTunnelDefault(_localSubnets);
    public void AddDirectRoute(IPAddress ip) => NetConfig.AddDirectRoute(ip);
    public void AddTunnelRoute(IPAddress ip) => NetConfig.AddTunnelRoute(ip);
    public void AddTunnelSubnet(string cidr) => NetConfig.AddTunnelSubnet(cidr); // plan exit-node-lan-access: own priority slot, see Rt.PrioTunnelSubnet
    public void RemoveDirectRoute(IPAddress ip) => NetConfig.RemoveDirectRoute(ip);
    public void RemoveTunnelRoute(IPAddress ip) => NetConfig.RemoveTunnelRoute(ip);
    public void RemoveTunnelSubnet(string cidr) => NetConfig.RemoveTunnelSubnet(cidr); // best effort by contract — destination-matched delete needs no stored state

    public void CleanupRouting() { NetConfig.CleanupRouting(); LocalExitRouter.CleanupLeftovers(this); DohProviderRoutes.CleanupLeftovers(this); } // per-destination routes a killed run left behind (plan local-exit-node) + tunnel-doh provider routes (plan client-dns-modes)
}
