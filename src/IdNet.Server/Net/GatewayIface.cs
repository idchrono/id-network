using System.Net;
using IdNet.Core.Net;

namespace IdNet.Server.Net;

/// <summary>The embedded exit node's host shape (plan server-embedded-exit-node step 2.2; the f1a6e45 GatewayIface
/// restored in single-network terms): address the gateway TUN device and route the overlay subnet through it. Kept out
/// of Program.cs so the composition root stays about wiring, not `ip` invocations. ADDRESS + SUBNET ROUTE ONLY — never
/// a default route, never DNS, no iptables here: the exit node must not capture the host's own traffic (the
/// blackholing guard), and NAT is a separate concern (<see cref="ExitNode.SetupNat"/>).</summary>
public static class GatewayIface
{
    /// <summary>Address the TUN and route the one hosted network's overlay subnet through it. The subnet comes from
    /// the server's Registered reply (today always the default network's 100.64.0.0/16). TUN is layer-3, so one route
    /// for the whole subnet — no ARP. Delegates to <see cref="NetConfig.ConfigureInterface"/> — the exact contract
    /// (addr add / link set up mtu / route replace) — so the client and the embedded exit apply host shape through
    /// one code path.</summary>
    public static void Configure(string iface, IPAddress ip, string subnet = "100.64.0.0/16") =>
        NetConfig.ConfigureInterface(iface, ip, subnet);
}
