using System.Net;
using IdNet.Client;
using IdNet.Core.Net;
using IdNet.Core.Tun;

namespace IdNet.Client.Mac;

/// <summary>The macOS OS layer of <see cref="ClientHost"/>. Darwin has no <c>/dev/net/tun</c>, no <c>fwmark</c>
/// and no iptables, so each piece has its own shape:
/// <list type="bullet">
/// <item>TUN — a <see cref="MacTun"/> unit on the built-in <c>utun</c> kernel control socket (what
///   wireguard-go/OpenVPN use: no kext, no NetworkExtension entitlement, no consent dialog).</item>
/// <item>Routing — <c>ifconfig</c>/<c>route</c> via <see cref="MacNetConfig"/>; full tunnel is the classic
///   <c>0.0.0.0/1 + 128.0.0.0/1</c> split (all of IPv4 without touching the real default route) plus a host
///   route for the server out the physical gateway, which is Darwin's answer to the Linux fwmark escape — hence
///   the server and overlay addresses this platform insists on.</item>
/// <item>Mesh DNS — <c>/etc/resolver/idnet</c>, the only macOS mechanism that can point a domain at a resolver
///   on a non-53 port. Foreign names keep the system's own DNS path (the gateway still answers them for a
///   full-tunnel host, through the resolver's mesh upstream).</item>
/// <item>Exit node and extended mode — refused by name: both are iptables/nftables + cgroup features with no
///   Darwin equivalent, so the shared web UI can say so instead of silently doing nothing.</item>
/// </list>
/// Everything here needs root (creating a utun, editing routes, writing <c>/etc/resolver</c>) — run under
/// <c>sudo</c> or as the launchd LaunchDaemon.</summary>
public sealed class MacPlatform : IClientPlatform
{
    public string Name => "macOS";

    public ITun CreateTun()
    {
        try { return new MacTun(); }
        catch (Exception ex) { throw new Exception($"{ex.Message} (run as root — creating a utun needs it)", ex); }
    }

    public void ConfigureInterface(string iface, IPAddress ip, string subnet) => NetConfig.ConfigureInterface(iface, ip, subnet);

    public void SetupFullTunnel(TunnelRouting r)
    {
        // Without both addresses the /1 defaults would swallow idnet's own control/data traffic (no fwmark to
        // exempt it) — refuse rather than install a tunnel that cuts off the server it depends on.
        if (r.ServerIp is null) throw new Exception("full tunnel on macOS needs the resolved server IP (for the loop-avoidance escape route)");
        if (r.OverlayIp is null) throw new Exception("full tunnel on macOS needs the overlay IP (macOS 26 route(8) no longer accepts interface names as gateways)");
        MacNetConfig.SetupFullTunnel(r.Interface, r.ServerIp, r.OverlayIp, r.LocalSubnets);
    }

    public void TeardownFullTunnel(TunnelRouting r) => MacNetConfig.TeardownFullTunnel(r.ServerIp, r.LocalSubnets);

    public string? ExitNodeUnsupported =>
        "it needs iptables MASQUERADE for the overlay range, which macOS has no equivalent of — run the exit node on the Linux server or a Linux member";

    public void SetupExitNodeNat() => throw new PlatformNotSupportedException(ExitNodeUnsupported);

    public string? ExtendedModeUnsupported =>
        "per-app routing needs cgroup v2 + nftables socket marking and per-domain routing needs an nftables IP set — macOS has neither; use split or full tunnel";

    public IExtendedModeRuntime CreateExtendedMode(Action<string> log) => throw new PlatformNotSupportedException(ExtendedModeUnsupported);

    public string InstallDnsRedirect(int localPort)
    {
        MacNetConfig.InstallResolver(localPort);
        return $"*.{MacNetConfig.MeshZone} via {MacNetConfig.ResolverPath}; other names keep the system resolver";
    }

    public void RemoveDnsRedirect() => MacNetConfig.RemoveResolver();

    public void CleanupRouting() => NetConfig.CleanupRouting();
}
