using System.Net;
using IdNet.Client.App;
using IdNet.Client.Platform;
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
  /// <item>Exit node — refused by name: it is an iptables MASQUERADE feature with no Darwin equivalent, so the
  /// shared web UI can say so instead of silently doing nothing.</item>
/// <item>DNS redirection (per-domain exit routing) — a marker block in /etc/pf.conf (<see cref="PfDnsRedirect"/>): one rdr rule
///   capturing apps' loopback-bound DNS, excluded by the resolver's dedicated forward source since Darwin has no SO_MARK. Stub-resolver
///   hosts only; needs root (the client already is).</item>
/// </list>
 /// Everything here needs root (creating a utun, editing routes) — run under <c>sudo</c> or as the launchd
 /// LaunchDaemon.</summary>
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

    /// <summary>The pf form of the redirection: a marker block in /etc/pf.conf (see <see cref="PfDnsRedirect"/>). Only stub-resolver
    /// hosts are supported — macOS always fronts DNS with mDNSResponder at 127.0.0.53, so that is the norm; non-stub hosts refuse by name.</summary>
    public void SetupDnsRedirect(int localPort, bool escapeNonLocal = false) => PfDnsRedirect.Install(localPort, escapeNonLocal);

    public void TeardownDnsRedirect() => PfDnsRedirect.Remove(); // best-effort by contract — never throws (no block → nothing to do)

    public void CleanupRouting() => NetConfig.CleanupRouting();
}
