using System.Net;
using IdNet.Core.Net;
using IdNet.Core.Tun;

namespace IdNet.Client.Linux;

/// <summary>The Linux OS layer of <see cref="ClientHost"/>: a <see cref="LinuxTun"/> device via
/// <c>/dev/net/tun</c>, <c>ip</c> addressing and policy routing, the <c>IDNETDNS</c> iptables chain for system
/// DNS, iptables MASQUERADE for the exit-node role and the full extended mode (per-app cgroup marking +
/// per-domain DNS interception). Everything here needs root or CAP_NET_ADMIN — exactly what the binary already
/// required. No behavioural change: each member forwards to the helper the engine used to call directly.</summary>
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

    public string? ExtendedModeUnsupported => null;

    public IExtendedModeRuntime CreateExtendedMode(Action<string> log) => new LinuxExtendedMode(log);

    public string InstallDnsRedirect(int localPort)
    {
        DnsRedirect.Install(localPort);
        return "system DNS redirected";
    }

    public void RemoveDnsRedirect() => DnsRedirect.Remove();

    public void CleanupRouting() => NetConfig.CleanupRouting();
}
