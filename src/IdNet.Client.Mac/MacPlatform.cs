using System.Net;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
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
/// <item>Exit node — a marker block in /etc/pf.conf (<see cref="PfNat"/>): NATs the overlay space out the WAN interface and passes its flows, plus ip forwarding on. The pf twin of Linux' iptables MASQUERADE; needs root (the client already is).</item>
/// <item>DNS redirection (per-domain exit routing) — a marker block in /etc/pf.conf (<see cref="PfDnsRedirect"/>): one rdr rule
///   capturing apps' loopback-bound DNS, excluded by the resolver's dedicated forward source since Darwin has no SO_MARK. Stub-resolver
///   hosts only; needs root (the client already is).</item>
/// </list>
/// Everything here needs root (creating a utun, editing routes) — run under <c>sudo</c> or as the launchd
/// LaunchDaemon.</summary>
public sealed class MacPlatform : IClientPlatform
{
    // Per-destination local-exit routing (plan local-exit-node): the session context live mode switches need, captured while it is still resolvable.
    private IPAddress? _physicalGw;  // resolved BEFORE any /1 split exists — afterwards every lookup answers with the utun itself
    private IPAddress? _serverIp;    // whose escape route goes with the global tunnel default (live mode switches)
    private IPAddress? _overlayIp;   // the gateway for into-tunnel host routes in local-default mode
    private IReadOnlyList<string>? _localSubnets; // LAN bypass CIDRs — a live switch to full tunnel must install them with the /1s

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
        if (r.ServerIp is null)
        {
            throw new Exception("full tunnel on macOS needs the resolved server IP (for the loop-avoidance escape route)");
        }

        if (r.OverlayIp is null)
        {
            throw new Exception("full tunnel on macOS needs the overlay IP (macOS 26 route(8) no longer accepts interface names as gateways)");
        }

        _serverIp = r.ServerIp; _overlayIp = r.OverlayIp; _localSubnets = r.LocalSubnets;
        _physicalGw = MacNetConfig.ResolveGateway(r.ServerIp); // captured for per-destination direct routes — BEFORE the /1s exist (SetupFullTunnel re-resolves internally afterwards, which is still pre-/1 thanks to its teardown-first)
        if (_physicalGw is null)
        {
            throw new Exception($"could not resolve the physical gateway for {r.ServerIp}"); // fail early with a clear message; SetupFullTunnel would refuse anyway
        }

        MacNetConfig.SetupFullTunnel(r.Interface, r.ServerIp, r.OverlayIp, r.LocalSubnets);
    }

    public void TeardownFullTunnel(TunnelRouting r) => MacNetConfig.TeardownFullTunnel(r.ServerIp, r.LocalSubnets);

    public string? ExitNodeUnsupported => null;

    /// <summary>The pf form of the exit-node role (see <see cref="PfNat"/>): NATs the overlay space out the WAN interface, passes its flows and turns ip forwarding on. Throws with the failing command's stderr — the engine logs it and keeps the session up.</summary>
    public void SetupExitNodeNat() => PfNat.Install();

    /// <summary>The pf form of the redirection: a marker block in /etc/pf.conf (see <see cref="PfDnsRedirect"/>). Only stub-resolver
    /// hosts are supported — macOS always fronts DNS with mDNSResponder at 127.0.0.53, so that is the norm; non-stub hosts refuse by name.</summary>
    public void SetupDnsRedirect(int localPort, bool escapeNonLocal = false) => PfDnsRedirect.Install(localPort, escapeNonLocal);

    public void TeardownDnsRedirect() => PfDnsRedirect.Remove(); // best-effort by contract — never throws (no block → nothing to do)

    /// <summary>Per-destination local-exit routing (plan local-exit-node): host routes, the same shape as the server escape route.</summary>
    public string? LocalExitUnsupported => null;

    /// <summary>The macOS local-default base needs no kernel work — without the /1 split everything already exits directly. It only remembers what a later live switch to full tunnel will need.</summary>
    public void SetupLocalExitBase(TunnelRouting r)
    {
        _serverIp = r.ServerIp; _overlayIp = r.OverlayIp; _localSubnets = r.LocalSubnets;
        // Best-effort capture of the physical gateway for a LATER live switch to full tunnel (direct routes need it). Pure-local operation never uses it, so — unlike SetupFullTunnel, whose absence would black-hole the control link — this must not throw.
        if (r.ServerIp is { } server)
        {
            _physicalGw = MacNetConfig.ResolveGateway(server); // still pre-/1 here: nothing has split the default yet
        }
    }

    public void InstallGlobalTunnelDefault()
    {
        if (_serverIp is null || _overlayIp is null)
        {
            throw new Exception("installing the global tunnel default needs an active session first (the server and overlay IPs are captured at setup)"); // live switch only — see IClientPlatform docs
        }

        MacNetConfig.InstallGlobalTunnelDefault(_serverIp, _overlayIp, _localSubnets); // resolves the physical gateway itself — BEFORE its own /1 install; LAN bypass routes come with it (see method docs)
    }

    public void RemoveGlobalTunnelDefault() => MacNetConfig.RemoveGlobalTunnelDefault(_serverIp, _localSubnets); // best effort by contract; null server = never connected → quiet no-ops

    public void AddDirectRoute(IPAddress ip)
    {
        if (_physicalGw is null)
        {
            throw new Exception("a direct route needs an active full-tunnel session first (the physical gateway is captured at setup)");
        }

        MacNetConfig.AddDirectRoute(ip, _physicalGw);
    }

    public void AddTunnelRoute(IPAddress ip)
    {
        if (_overlayIp is null)
        {
            throw new Exception("a tunnel route needs an active local-default session first (the overlay IP is captured at setup)");
        }

        MacNetConfig.AddTunnelRoute(ip, _overlayIp);
    }

    // Plan exit-node-lan-access v1 scope: advertised-LAN subnet routing ships for Linux desktop only. The router catches this once and degrades to per-IP rules (a macOS `route -net` port is the natural follow-up).
    public void AddTunnelSubnet(string cidr) => throw new PlatformNotSupportedException("advertised-LAN subnet routing is not supported on macOS in v1");

    public void RemoveDirectRoute(IPAddress ip) => MacNetConfig.RemoveDirectRoute(ip); // best effort by contract — destination-matched delete needs no stored state
    public void RemoveTunnelRoute(IPAddress ip) => MacNetConfig.RemoveTunnelRoute(ip);
    public void RemoveTunnelSubnet(string cidr) { } // nothing was ever installed on this platform — best-effort by contract

    public void CleanupRouting() { NetConfig.CleanupRouting(); PfDnsRedirect.Remove(); PfNat.Remove(); LocalExitRouter.CleanupLeftovers(this); DohProviderRoutes.CleanupLeftovers(this); } // + DoH provider host routes (plan client-dns-modes); both pf marker blocks a killed run left behind (DNS redirection + exit-node NAT) and per-destination host routes (plan local-exit-node)
}
