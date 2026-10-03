using System.Net;
using IdNet.Core.Net;
using IdNet.Core.Tun;
using IdNet.Client.Platform;

namespace IdNet.Client.Linux;

/// <summary>The Linux OS layer of <see cref="ClientHost"/>: a <see cref="LinuxTun"/> device via
/// <c>/dev/net/tun</c>, <c>ip</c> addressing and full-tunnel policy routing, iptables MASQUERADE for the exit-node
/// role. Everything here needs root or CAP_NET_ADMIN — exactly what the binary already required. No behavioural
/// change: each member forwards to the helper the engine used to call directly.</summary>
public sealed class LinuxPlatform : IClientPlatform
{
    public string Name => "Linux";

    public ITun CreateTun()
    {
        try { return new LinuxTun("idnet%d"); }
        catch (Exception ex) { throw new Exception($"{ex.Message} (run as root or grant CAP_NET_ADMIN)", ex); }
    }

    public void ConfigureInterface(string iface, IPAddress ip, string subnet) => NetConfig.ConfigureInterface(iface, ip, subnet);

    public void SetupFullTunnel(TunnelRouting r) => NetConfig.SetupFullTunnel(r.Interface, localSubnets: r.LocalSubnets);

    public void TeardownFullTunnel(TunnelRouting r) => NetConfig.TeardownFullTunnel(localSubnets: r.LocalSubnets);

    public string? ExitNodeUnsupported => null;

    public void SetupExitNodeNat() => ExitNode.SetupNat();

    /// <summary>The IDNETDNS nat chain (plan exit-node-domain-rules): the host's udp/tcp 53 → local resolver, with a mark
    /// exclusion so idnet's own marked sockets escape it. Needs CAP_NET_ADMIN — throws on failure, as the interface says.</summary>
    public void SetupDnsRedirect(int localPort, bool escapeNonLocal = false) => DnsRedirect.Install(localPort, escapeNonLocal);

    public void TeardownDnsRedirect() => DnsRedirect.Remove(); // best effort by contract; cleanup-routing covers crashes too

    public void CleanupRouting() => NetConfig.CleanupRouting();
}
