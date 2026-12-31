using System.Net;
using IdNet.Core.Net;

namespace IdNet.Server.Net;

/// <summary>The embedded server node's host shape (plan server-embedded-exit-node step 2.2; the f1a6e45 ServerNodeIface
/// restored in single-network terms): address the node's TUN device and route the overlay subnet through it. Kept out
/// of Program.cs so the composition root stays about wiring, not `ip` invocations. ADDRESS + SUBNET ROUTE ONLY — never
/// a default route, never DNS, no iptables anywhere: this node hosts the mesh-bound surfaces, it never captures
/// the host's own traffic and never NATs anything.</summary>
public static class ServerNodeIface
{
    /// <summary>Address the TUN and route the one hosted network's overlay subnet through it. The subnet comes from
    /// the server's Registered reply (today always the default network's 100.64.0.0/16). TUN is layer-3, so one route
    /// for the whole subnet — no ARP. Delegates to <see cref="NetConfig.ConfigureInterface"/> — the exact contract
    /// (addr add / link set up mtu / route replace) — so the client and the server node apply host shape through
    /// one code path. <paramref name="ipv6"/> / <paramref name="subnetIpv6"/> (spec #639) carry the node's /128
    /// overlay IPv6 and the network's UULA /48 — null against an old server: the v4 shape stands, byte-identical.</summary>
    public static void Configure(string iface, IPAddress ip, string subnet = "100.64.0.0/16", IPAddress? ipv6 = null, string? subnetIpv6 = null) =>
        NetConfig.ConfigureInterface(iface, ip, subnet, ipv6: ipv6, subnetIpv6: subnetIpv6);
}
