using System.Net;
using System.Runtime.InteropServices;
using IdNet.Core.Tun;

namespace IdNet.Core.Net;

/// <summary>The Windows net layer for the Wintun adapter, driven entirely by IP Helper P/Invoke (iphlpapi.dll) — no
/// console parsing, atomic installs, and teardown/crash-recovery that matches routes statelessly. Layouts below are
/// the x64/arm64 (LP64) ones from netioapi.h, cross-checked against wireguard-windows' production marshalling of the
/// same structs; 32-bit Windows is not a target.</summary>
public static class WinNetConfig
{
    /// <summary>The tunnel MTU — same as Linux/Mac: mesh packets are encapsulated (UDP + handshake overhead), so keep
    /// headroom under typical physical MTUs. Set on the adapter via SetIpInterfaceEntry, not netsh.</summary>
    internal const int TunnelMtu = 1400;

    private const ushort AfInet = 2;     // AF_INET (ADDRESS_FAMILY) — the mesh is IPv4-only (ushort: assigns to Family fields, widens for P/Invoke params)
    private const int DadStatePreferred = 4;   // NL_DAD_STATE.PREFERRED (C enum = int): our static address skips the tentative phase

    /// <summary>One full-tunnel route to install on a specific interface LUID.</summary>
    internal readonly record struct RouteEntry(ulong IfLuid, string DestCidr, IPAddress NextHop, uint Metric);

    /// <summary>A resolved egress: where traffic for a destination leaves this host — the physical gateway (0.0.0.0 =
    /// directly connected), the interface LUID to install on it, and its numeric index (the registry key mapping in
    /// <see cref="WinDnsOverride"/> works off ifindex, not LUID).</summary>
    public readonly record struct Egress(IPAddress NextHop, NetLuid IfLuid, uint InterfaceIndex);

    // ---- pure route computation (testable off-Windows — mirrors MacNetConfig's command-list pattern) --------

    /// <summary>The ordered routes for full tunnel. LAN-bypass + server escape FIRST on the physical egress, then
    /// the /1 default split LAST on the tunnel: with the escapes in place before the flip, a half-installed state can
    /// never capture idnet's own traffic (the order matters exactly as it does on macOS).</summary>
    internal static IReadOnlyList<RouteEntry> FullTunnelRoutes(NetLuid tunIf, NetLuid physIf, IPAddress serverIp, IPAddress physicalGateway, IReadOnlyList<string>? localSubnets)
    {
        var list = new List<RouteEntry>();
        if (localSubnets is not null)
        {
            foreach (var cidr in localSubnets)
            {
                var trimmed = cidr.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }
                // LAN bypass: keep the listed subnets on the physical egress. Directly-connected ones already win by
                // prefix length over the /1 halves — these rows matter for non-direct CIDRs in routing.json.
                list.Add(new RouteEntry(physIf.AsUlong, trimmed, physicalGateway, 0));
            }
        }

        // Host escape: idnet's own control/data traffic to the server must stay on the wire (Windows has no SO_MARK /
        // fwmark exemption — same reason macOS needs this). A /32 beats both /1 halves by prefix length.
        list.Add(new RouteEntry(physIf.AsUlong, $"{serverIp}/32", physicalGateway, 0));

        // The full-tunnel default: the classic /1 split (macOS pattern) — all of IPv4 WITHOUT touching the real
        // 0.0.0.0/0, so it wins by prefix length alone and no interface-metric manipulation is needed at all.
        list.Add(new RouteEntry(tunIf.AsUlong, "0.0.0.0/1", IPAddress.Any, 0));
        list.Add(new RouteEntry(tunIf.AsUlong, "128.0.0.0/1", IPAddress.Any, 0));
        return list;
    }

    /// <summary>True when a forward-table row is one this client installs — the stateless teardown/crash-recovery
    /// matcher (it works even if we died before saving anything). The /1 halves are always ours: nothing else in the
    /// world installs 0.0.0.0/1 + 128.0.0.0/1 pairs; escape/bypass rows match by destination.</summary>
    internal static bool IsOurRoute(IPAddress? destAddr, int prefixLength, IPAddress? serverIp, IReadOnlyList<string>? localSubnets)
    {
        if (destAddr is null || destAddr.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return false; // v4 table only — skip anything else
        }

        // The /1 halves — always ours.
        if (prefixLength == 1 && (destAddr.Equals(IPAddress.Any) || destAddr.GetAddressBytes()[0] == 128))
        {
            return true;
        }

        // The per-server host escape.
        if (serverIp is not null && prefixLength == 32 && destAddr.Equals(serverIp))
        {
            return true;
        }

        // LAN-bypass rows: exact destination+prefix match against the configured CIDRs.
        if (localSubnets is not null)
        {
            foreach (var cidr in localSubnets)
            {
                var trimmed = cidr.Trim();
                if (trimmed.Length == 0 || !TryParseCidr(trimmed, out var netAddr, out var len))
                {
                    continue;
                }

                if (len == prefixLength && destAddr.Equals(netAddr))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Split a CIDR ("192.168.1.0/24") into its network address + prefix length.</summary>
    internal static bool TryParseCidr(string cidr, out IPAddress netAddr, out int prefixLength)
    {
        var slash = cidr.IndexOf('/');
        if (slash <= 0 || !IPAddress.TryParse(cidr[..slash], out var addr)) { netAddr = default!; prefixLength = 0; return false; }
        prefixLength = NetConfig.Prefix(cidr);
        // Mask to the network address so "192.168.1.5/24" matches a route installed for 192.168.1.0/24.
        var maskBytes = new byte[4];
        for (var i = 0; i < 4; i++)
        {
            maskBytes[i] = prefixLength >= i * 8 + 8 ? (byte)0xFF : prefixLength <= i * 8 ? (byte)0x00 : (byte)(0xFF << (8 - (prefixLength - i * 8)));
        }

        var a = addr.GetAddressBytes();
        netAddr = new IPAddress([(byte)(a[0] & maskBytes[0]), (byte)(a[1] & maskBytes[1]), (byte)(a[2] & maskBytes[2]), (byte)(a[3] & maskBytes[3])]);
        return true;
    }

    // ---- addressing + MTU ---------------------------------------------------------------------------

    /// <summary>Every entry point takes the adapter's LUID directly — read from the open Wintun handle by
    /// <c>WinTun.Luid</c> (wireguard-go's approach: no name lookup, and .NET 10's managed NetworkInterface exposes no
    /// numeric ifindex to look one up with anyway).</summary>

    // ---- addressing + MTU ---------------------------------------------------------------------------

    /// <summary>Address the Wintun adapter: tunnel MTU on the interface row (wireguard-windows' exact production
    /// pattern — no netsh), then flush+add our unicast address. Adding it also auto-creates the on-link route for the
    /// overlay subnet, so mesh names resolve to routable IPs without extra work.</summary>
    public static void ConfigureInterface(NetLuid luid, IPAddress ip, string subnet)
    {
        SetTunnelMtu(luid);
        FlushAddresses(luid); // idempotent: a reused adapter may still carry stale addresses from before a crash
        AddAddress(luid, ip, NetConfig.Prefix(subnet));
    }

    private static void SetTunnelMtu(NetLuid luid)
    {
        var row = new MibIpInterfaceRow();
        InitializeIpInterfaceEntry(ref row); // OS defaults (wireguard's Init())
        row.Family = AfInet;
        row.InterfaceLuid = luid.AsUlong;
        Check(GetIpInterfaceEntry(ref row), "GetIpInterfaceEntry");

        row.SitePrefixLength = 0;        // Get reports 64 even for IPv4, but Set rejects anything but 0 there (ERROR_INVALID_PARAMETER)
        row.NlMtu = TunnelMtu;
        row.RouterDiscoveryBehavior = 0; // RNDISABLED: no IPv6 router discovery on the tunnel interface (wireguard sets this too)
        row.DadTransmits = 0;            // our address is static — skip DAD entirely (wireguard does this too)
        Check(SetIpInterfaceEntry(ref row), "SetIpInterfaceEntry");
    }

    private static void AddAddress(NetLuid luid, IPAddress ip, int prefixLength)
    {
        var row = new MibUnicastIpAddressRow();
        InitializeUnicastIpAddressEntry(ref row); // OS defaults (wireguard's Init())
        row.Address.SetAddress(ip);
        row.InterfaceLuid = luid.AsUlong;
        row.OnLinkPrefixLength = (byte)prefixLength;
        row.ValidLifetime = uint.MaxValue;   // wireguard's values: infinite lifetimes, DAD preferred
        row.PreferredLifetime = uint.MaxValue;
        row.DadState = DadStatePreferred;
        Check(CreateUnicastIpAddressEntry(ref row), "CreateUnicastIpAddressEntry");
    }

    private static void FlushAddresses(NetLuid luid) // best effort — a leftover address is re-flushed on the next ConfigureInterface anyway
    {
        try
        {
            foreach (var r in UnicastTable4())
            {
                if (r.InterfaceLuid != luid.AsUlong)
                {
                    continue;
                }

                var row = r;
                DeleteUnicastIpAddressEntry(ref row); // matches on address+LUID — OnLinkPrefixLength is ignored by the API
            }
        }
        catch { /* best effort */ }
    }

    // ---- full tunnel ---------------------------------------------------------------------------

    /// <summary>Full tunnel: LAN-bypass + server-escape routes on the physical egress, then the /1 default split on
    /// the Wintun adapter. Throws when no physical route for the server can be resolved — installing the flip without
    /// an escape would black-hole idnet's own control link (the engine then keeps the tunnel up mesh-only).</summary>
    public static void SetupFullTunnel(NetLuid tunIf, IPAddress serverIp, IReadOnlyList<string>? localSubnets)
    {
        TeardownFullTunnel(serverIp, localSubnets); // idempotent: clear stale state from a previous/crashed session first

        // Resolve the physical egress BEFORE flipping anything — at this point the current table still routes to the
        // internet physically. (GetBestRoute returns dwNextHop=0 for directly-connected destinations; that is correct.)
        var best = GetBestRoute4(serverIp) ?? throw new InvalidOperationException($"could not resolve a physical route for {serverIp}");

        foreach (var entry in FullTunnelRoutes(tunIf, best.IfLuid, serverIp, best.NextHop, localSubnets))
        {
            InstallRoute(entry);
        }
    }

    private static void InstallRoute(RouteEntry e)
    {
        var row = new MibIpForwardRow2();
        InitializeIpForwardEntry(ref row); // OS defaults: Protocol etc. (wireguard's Init())
        row.InterfaceLuid = e.IfLuid;
        if (!TryParseCidr(e.DestCidr, out var destAddr, out var prefixLength))
        {
            throw new Exception($"bad route destination '{e.DestCidr}'");
        }

        row.DestinationPrefix.Prefix.SetAddress(destAddr);
        row.DestinationPrefix.PrefixLength = (byte)prefixLength;
        // 0.0.0.0 next hop on the tunnel interface = "no gateway" — the driver takes whole packets
        row.NextHop.SetAddress(e.NextHop);
        row.Metric = e.Metric;       // 0: the /1 halves win by prefix length, not metric
        Check(CreateIpForwardEntry2(ref row), "CreateIpForwardEntry2");
    }

    /// <summary>Undo full tunnel (best effort, never throws): delete exactly the rows we install — matched statelessly
    /// by destination+prefix on any interface. Without a server IP only the /1 halves are removed (crash recovery).</summary>
    public static void TeardownFullTunnel(IPAddress? serverIp = null, IReadOnlyList<string>? localSubnets = null)
    {
        try
        {
            foreach (var r in ForwardTable4())
            {
                if (IsOurRoute(r.DestinationPrefix.Prefix.Address(), r.DestinationPrefix.PrefixLength, serverIp, localSubnets))
                {
                    var row = r; // copy: the API takes ref, and a struct copy IS the exact table row — matches unambiguously
                    DeleteIpForwardEntry2(ref row);
                }
            }
        }
        catch { /* teardown/cleanup path */ }
    }

    /// <summary>Re-establish the server escape row after an OS route change (plan #177): converge the escape /32 onto the
    /// CURRENT physical egress, delete-then-add, with every decision taken by the pure <see cref="RefreshEscapePlan"/> over
    /// a forward-table snapshot. Best effort like the teardown — the re-dial that awaits this reports its own outcome.</summary>
    public static void RefreshControlEscape(IPAddress serverIp)
    {
        try
        {
            var table = ForwardTable4();
            var plan = RefreshEscapePlan(
                table.Select(r => new RouteRowView(r.DestinationPrefix.Prefix.Address() ?? IPAddress.Any, r.DestinationPrefix.PrefixLength, r.NextHop.Address() ?? IPAddress.Any, r.InterfaceLuid, r.Metric)),
                serverIp);
            if (plan is not { } carve)
            {
                return; // converged, or the uplink is not readable yet — leave the old line, the next event retries
            }

            foreach (var r in table)
            {
                if (r.DestinationPrefix.PrefixLength == 32 && serverIp.Equals(r.DestinationPrefix.Prefix.Address()))
                {
                    DeleteRowCopyQuietly(r); // the stale escape (old gateway, dead adapter LUID) goes first — delete-then-add, like every converge here
                }
            }

            InstallRoute(new RouteEntry(carve.EgressLuid, $"{serverIp}/32", carve.Gateway, 0));
        }
        catch { /* best effort by contract */ }
    }

    /// <summary>A forward-table row in the shape the refresh decision needs (test fixture input; the real rows arrive via
    /// <see cref="ForwardTable4"/>).</summary>
    internal readonly record struct RouteRowView(IPAddress Dest, int PrefixLength, IPAddress NextHop, ulong IfLuid, uint Metric);

    /// <summary>The pure judgement behind <see cref="RefreshControlEscape"/> over a table snapshot: the physical default is
    /// the real 0.0.0.0/0 with an actual next hop (our /1 halves are prefix 1 — the split deliberately never moves the
    /// default; lowest metric wins, same pick as <see cref="DefaultRouteEgress"/>), the current escape is the server /32.
    /// Re-carve onto the default when they differ; NO-OP when the default is absent (mid-handover) or the escape already
    /// rides it — the equality answer is what terminates the notification loop our own re-carving opens.</summary>
    internal static (IPAddress Gateway, ulong EgressLuid)? RefreshEscapePlan(IEnumerable<RouteRowView> forwardTable, IPAddress serverIp)
    {
        RouteRowView? def = null;
        RouteRowView? esc = null;
        foreach (var r in forwardTable)
        {
            if (r.PrefixLength == 0 && !IPAddress.Any.Equals(r.NextHop) && (def is null || r.Metric < def.Value.Metric))
            {
                def = r;
            }
            else if (r.PrefixLength == 32 && r.Dest.Equals(serverIp) && esc is null)
            {
                esc = r;
            }
        }

        if (def is not { } d)
        {
            return null;
        }

        return esc is { } e && e.NextHop.Equals(d.NextHop) && e.IfLuid == d.IfLuid ? null : (d.NextHop, d.IfLuid);
    }

    /// <summary>Crash recovery for the <c>cleanup-routing</c> command: flush whatever full-tunnel state a killed process
    /// left behind (the /1 halves, matched by destination — they are always ours). Per-server escape/bypass rows need
    /// inputs this path does not have; they point at the physical gateway and are harmless duplicates of what Windows
    /// would compute anyway. Best effort throughout.</summary>
    public static void CleanupRouting() => TeardownFullTunnel(null, null);

    // ---- local exit node: per-destination host routes (plan desktop-platform-parity) ------------------------------
    // The Windows full tunnel is a /1 split in the main table — so "carve one destination out" and "send one
    // destination into the tunnel" are both plain /32 forward entries, exactly like the server escape row: direct exit
    // on the physical LUID (next hop = its gateway), into-tunnel on the Wintun LUID (no next hop — the driver takes whole
    // packets). A /32 beats the /1 halves by prefix length alone; no interface-metric manipulation anywhere.

    /// <summary>The forward entry carving one destination OUT of the tunnel (direct exit) — TUN-default mode, for domains
    /// whose rule says local.</summary>
    internal static RouteEntry DirectHostRoute(NetLuid physIf, IPAddress ip, IPAddress physicalGw) =>
        new(physIf.AsUlong, $"{ip}/32", physicalGw, 0);

    /// <summary>The forward entry sending one destination INTO the tunnel — LOCAL-default mode, for domains whose rule
    /// names a real node. No next hop: on the Wintun LUID that means "the driver takes whole packets" (same as the /1 halves).</summary>
    internal static RouteEntry TunnelHostRoute(NetLuid tunIf, IPAddress ip) =>
        new(tunIf.AsUlong, $"{ip}/32", IPAddress.Any, 0);

    /// <summary>Add ONLY the global default-via-tunnel piece — LAN-bypass + server-escape rows on the physical egress,
    /// then the /1 split on the Wintun LUID (the exact <see cref="FullTunnelRoutes"/> order: escapes in place BEFORE the
    /// flip) — so a live session can switch local-default → full-tunnel without reconnecting. The egress is resolved
    /// FRESH here, before any /1 exists from this call; returns it because subsequent direct routes need its LUID + gateway.</summary>
    public static Egress InstallGlobalTunnelDefault(NetLuid tunIf, IPAddress serverIp, IReadOnlyList<string>? localSubnets)
    {
        var egress = GetEgress(serverIp) ?? throw new InvalidOperationException($"could not resolve a physical route for {serverIp}"); // pre-/1: the lookup still answers with the real default path
        foreach (var entry in FullTunnelRoutes(tunIf, egress.IfLuid, serverIp, egress.NextHop, localSubnets))
        {
            InstallRoute(entry);
        }

        return egress;
    }

    /// <summary>Remove ONLY the global default-via-tunnel piece — best effort, never throws (the live full-tunnel →
    /// local-default switch). Per-destination /32 rows are NOT ours to sweep here: they match no IsOurRoute pattern and
    /// LocalExitRouter owns their lifecycle.</summary>
    public static void RemoveGlobalTunnelDefault(IPAddress? serverIp = null, IReadOnlyList<string>? localSubnets = null) =>
        TeardownFullTunnel(serverIp, localSubnets); // stateless: deletes exactly the /1 halves + escape/bypass rows

    /// <summary>Add a per-destination host route (delete-then-add: idempotent over stale state). Throws on failure — the
    /// caller (<c>LocalExitRouter</c>) retries it on its next change.</summary>
    public static void AddHostRoute(NetLuid ifLuid, IPAddress ip, IPAddress nextHop)
    {
        DeleteRowQuietly(ifLuid.AsUlong, ip); // a stale row (crashed run / mode switch) must not make the add fail with ERROR_IP_ENTRY_ALREADY_EXISTS
        InstallRoute(new RouteEntry(ifLuid.AsUlong, $"{ip}/32", nextHop, 0));
    }

    /// <summary>Remove a per-destination host route (best effort, never throws). Matched by DESTINATION on any interface
    /// — the same semantics as macOS' destination-only <c>route delete -host</c>: LocalExitRouter only ever asks us to
    /// remove IPs we installed ourselves, and rows die with their interface when the egress changes mid-session.</summary>
    public static void RemoveHostRoute(IPAddress ip)
    {
        try
        {
            foreach (var r in ForwardTable4())
            {
                if (r.DestinationPrefix.PrefixLength == 32 && ip.Equals(r.DestinationPrefix.Prefix.Address()))
                {
                    DeleteRowCopyQuietly(r); // the exact table row — unambiguous match, whatever interface it sits on
                }
            }
        }
        catch { /* teardown/cleanup path */ }
    }

    /// <summary>The forward entry sending a whole CIDR INTO the tunnel — LOCAL-default mode, for ip rows that name a
    /// real node (issue #622). No next hop: on the Wintun LUID that means "the driver takes whole packets" (same as the
    /// /32 tunnel rows and the /1 halves); the CIDR's prefix length beats the /1 halves by longest-prefix alone.</summary>
    internal static RouteEntry TunnelPrefixRoute(NetLuid tunIf, string cidr) => new(tunIf.AsUlong, cidr, IPAddress.Any, 0);

    /// <summary>Add a prefix tunnel entry (delete-then-add: idempotent over stale state). Throws on failure — the
    /// caller (<c>LocalExitRouter</c>) retries it on its next change.</summary>
    public static void AddTunnelPrefixRoute(NetLuid tunIf, string cidr)
    {
        DeletePrefixRowQuietly(tunIf.AsUlong, cidr); // a stale row (crashed run / mode switch) must not make the add fail with ERROR_IP_ENTRY_ALREADY_EXISTS
        InstallRoute(TunnelPrefixRoute(tunIf, cidr));
    }

    /// <summary>Remove a prefix tunnel entry (best effort, never throws). Matched by DESTINATION+PREFIX on any
    /// interface — the same semantics as <see cref="RemoveHostRoute"/> at the row's own prefix length.</summary>
    public static void RemoveTunnelPrefixRoute(string cidr)
    {
        try
        {
            if (!TryParseCidr(cidr, out var netAddr, out var prefixLength)) { return; } // not a CIDR we could ever have installed — nothing to match
            foreach (var r in ForwardTable4())
            {
                if (r.DestinationPrefix.PrefixLength == prefixLength && netAddr.Equals(r.DestinationPrefix.Prefix.Address()))
                {
                    DeleteRowCopyQuietly(r); // the exact table row — unambiguous match, whatever interface it sits on
                }
            }
        }
        catch { /* teardown/cleanup path */ }
    }

    private static void DeletePrefixRowQuietly(ulong ifLuid, string cidr)
    {
        try
        {
            if (!TryParseCidr(cidr, out var netAddr, out var prefixLength)) { return; }
            var row = new MibIpForwardRow2();
            InitializeIpForwardEntry(ref row); // OS defaults (wireguard's Init()) — only LUID + destination identify the route for deletion
            row.InterfaceLuid = ifLuid;
            row.DestinationPrefix.Prefix.SetAddress(netAddr);
            row.DestinationPrefix.PrefixLength = (byte)prefixLength;
            DeleteIpForwardEntry2(ref row); // absent → ERROR_IP_ENTRY_NOT_FOUND(4890): fine, the add below converges anyway
        }
        catch { /* best effort — a leftover is re-deleted here on every retry */ }
    }

    private static void DeleteRowQuietly(ulong ifLuid, IPAddress ip)
    {
        try
        {
            var row = new MibIpForwardRow2();
            InitializeIpForwardEntry(ref row); // OS defaults (wireguard's Init()) — only LUID + destination identify the route for deletion
            row.InterfaceLuid = ifLuid;
            row.DestinationPrefix.Prefix.SetAddress(ip);
            row.DestinationPrefix.PrefixLength = 32;
            DeleteIpForwardEntry2(ref row); // absent → ERROR_IP_ENTRY_NOT_FOUND(4890): fine, the add below converges anyway
        }
        catch { /* best effort — a leftover is re-deleted here on every retry */ }
    }

    private static void DeleteRowCopyQuietly(MibIpForwardRow2 row)
    {
        try { var copy = row; DeleteIpForwardEntry2(ref copy); } // struct copy IS the exact table row (same as TeardownFullTunnel's matcher)
        catch { /* best effort */ }
    }

    // ---- table enumeration + helpers ---------------------------------------------------------------------------

    /// <summary>The live IPv4 route table (read-only — no elevation needed).</summary>
    internal static List<MibIpForwardRow2> ForwardTable4() =>
        GetIpForwardTable2(AfInet, out var tablePtr) != 0 || tablePtr == IntPtr.Zero ? [] : ReadMibTable<MibIpForwardRow2>(tablePtr);

    /// <summary>The live IPv4 unicast address table (read-only — no elevation needed).</summary>
    internal static List<MibUnicastIpAddressRow> UnicastTable4() =>
        GetUnicastIpAddressTable(AfInet, out var tablePtr) != 0 || tablePtr == IntPtr.Zero ? [] : ReadMibTable<MibUnicastIpAddressRow>(tablePtr);

    /// <summary>Copy out a MIB_*_TABLE and free it: ULONG NumEntries, then the rows from offset 8 (every row here
    /// aligns to 8), each <c>sizeof(row)</c> apart.</summary>
    private static List<T> ReadMibTable<T>(IntPtr tablePtr) where T : struct
    {
        try
        {
            var count = Marshal.ReadInt32(tablePtr);
            var size = Marshal.SizeOf<T>();
            var rows = new List<T>(count);
            for (var i = 0; i < count; i++)
            {
                rows.Add(Marshal.PtrToStructure<T>(tablePtr + 8 + i * size));
            }

            return rows;
        }
        finally { FreeMibTable(tablePtr); }
    }

    /// <summary>The current best route to <paramref name="dest"/> in the live table — the physical egress we carve the
    /// server back out with (next hop 0.0.0.0 = directly connected). GetBestRoute2 works on the same ROW2/SOCKADDR_INET
    /// layouts as the rest of this file and hands back the egress LUID directly. Null when unresolvable.</summary>
    internal static (IPAddress NextHop, NetLuid IfLuid)? GetBestRoute4(IPAddress dest) =>
        GetEgress(dest) is { } e ? (e.NextHop, e.IfLuid) : null;

    /// <summary>The full best-route resolution incl. the interface's numeric index — what the local-exit surface and
    /// <see cref="WinDnsOverride"/> need on top of <see cref="GetBestRoute4"/>.</summary>
    public static Egress? GetEgress(IPAddress dest)
    {
        var sa = new SockaddrInet();
        sa.SetAddress(dest);
        if (GetBestRoute2(IntPtr.Zero, 0, IntPtr.Zero, ref sa, 0, out var row, out _) != 0)
        {
            return null;
        }

        return new Egress(row.NextHop.Address() ?? IPAddress.Any, NetLuid.FromUlong(row.InterfaceLuid), row.InterfaceIndex);
    }

    /// <summary>The interface owning the REAL default route (prefix length 0 with an actual next hop, lowest metric wins)
    /// — always the physical egress: our full tunnel is a /1 split that deliberately never touches 0.0.0.0/0, so even in
    /// TUN-default mode this scan skips over the Wintun LUID (which carries only our /1 halves + per-/32 rows). Null when
    /// no default route exists at all (offline host — nothing to resolve against).</summary>
    public static Egress? DefaultRouteEgress()
    {
        MibIpForwardRow2? best = null;
        foreach (var r in ForwardTable4())
        {
            if (r.DestinationPrefix.PrefixLength == 0 && !IPAddress.Any.Equals(r.NextHop.Address()))
            {
                if (best is not { } b || r.Metric < b.Metric)
                {
                    best = r; // lowest metric wins — the route Windows actually uses for internet traffic
                }
            }
        }

        return best is { } row ? new Egress(row.NextHop.Address() ?? IPAddress.Any, NetLuid.FromUlong(row.InterfaceLuid), row.InterfaceIndex) : null;
    }

    /// <summary>The route-change filter of the Windows network watch (#407): does this <c>NotifyRouteChange2</c> callback row
    /// (a <c>PMIB_IPFORWARD_ROW2</c>) describe a change of a DEFAULT route? A null row carries no data and signals (a
    /// change we cannot rule out); otherwise only a <c>/0</c> does. A handover always adds, removes or re-metrics a
    /// <c>0.0.0.0/0</c> — the row <see cref="DefaultRouteEgress"/> reads — while idnet never writes one on Windows (its
    /// /1 halves, /32 escape and /32 host routes are filtered out), so its own route writes cannot re-trigger the watch.
    /// Public because its caller lives in IdNet.Client.Windows while <see cref="MibIpForwardRow2"/> is internal here.</summary>
    public static bool IsDefaultRouteChange(IntPtr row) =>
        row == IntPtr.Zero || Marshal.PtrToStructure<MibIpForwardRow2>(row).DestinationPrefix.PrefixLength == 0;

    /// <summary>NETIO_STATUS success is ERROR_SUCCESS(0); anything else IS the Win32 error code.</summary>
    private static void Check(uint status, string what)
    {
        if (status != 0)
        {
            throw new Exception($"{what} failed: Win32 error={status}{(status == 5 ? " — run as administrator" : "")}");
        }
    }

    // ---- iphlpapi.dll P/Invoke ---------------------------------------------------------------------------

    [DllImport("iphlpapi.dll", SetLastError = true)] private static extern uint CreateUnicastIpAddressEntry(ref MibUnicastIpAddressRow row);
    [DllImport("iphlpapi.dll", SetLastError = true)] private static extern uint DeleteUnicastIpAddressEntry(ref MibUnicastIpAddressRow row);
    [DllImport("iphlpapi.dll")] private static extern void InitializeUnicastIpAddressEntry(ref MibUnicastIpAddressRow row);

    [DllImport("iphlpapi.dll", SetLastError = true)] private static extern uint GetIpForwardTable2(uint family, out IntPtr table); // caller frees with FreeMibTable
    [DllImport("iphlpapi.dll")] private static extern void FreeMibTable(IntPtr table);

    [DllImport("iphlpapi.dll", SetLastError = true)] private static extern uint CreateIpForwardEntry2(ref MibIpForwardRow2 row);
    [DllImport("iphlpapi.dll", SetLastError = true)] private static extern uint DeleteIpForwardEntry2(ref MibIpForwardRow2 row);
    [DllImport("iphlpapi.dll")] private static extern void InitializeIpForwardEntry(ref MibIpForwardRow2 row);

    // InterfaceLuid / SourceAddress are optional pointers: IntPtr.Zero = "any interface, OS-chosen source".
    [DllImport("iphlpapi.dll")] private static extern uint GetBestRoute2(IntPtr interfaceLuid, uint interfaceIndex, IntPtr sourceAddress, ref SockaddrInet destinationAddress, uint addressSortOptions, out MibIpForwardRow2 bestRoute, out SockaddrInet bestSourceAddress);

    [DllImport("iphlpapi.dll", SetLastError = true)] private static extern uint GetUnicastIpAddressTable(uint family, out IntPtr table);
    [DllImport("iphlpapi.dll")] private static extern void InitializeIpInterfaceEntry(ref MibIpInterfaceRow row);
    [DllImport("iphlpapi.dll", SetLastError = true)] private static extern uint GetIpInterfaceEntry(ref MibIpInterfaceRow row);
    [DllImport("iphlpapi.dll", SetLastError = true)] private static extern uint SetIpInterfaceEntry(ref MibIpInterfaceRow row);

    // ---- marshalled structs (x64/arm64 layouts per netioapi.h; explicit pads keep them deterministic) --------
    // Every BOOLEAN is ONE byte: the ByValArray fields make these rows non-blittable, and the marshaller's default for
    // bool is the 4-byte Win32 BOOL — hence [MarshalAs(U1)] on each. WinNetConfigTests pins sizes and offsets.

    /// <summary>SOCKADDR_INET as used for IPv4: family(2)+port(2, network order)+s_addr(4, NETWORK byte order)+zero[8]
    /// = 16 bytes, padded to the union's 28 (sockaddr_in6 size). NATIVE alignment is 4 (sockaddr_in6 carries ULONGs),
    /// but this managed mirror only aligns to 2 — every struct embedding it pads explicitly to the native offsets.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct SockaddrInet
    {
        public ushort Family;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 26)] internal byte[] _rest = new byte[26]; // port(2)+s_addr(4, network order)+zero[8]+pad -> 26 bytes after family

        /// <summary>Required by C# 14 for structs with field initializers; also guarantees the array exists when this
        /// struct is default-initialized as a nested field of one of the rows below.</summary>
        public SockaddrInet() { }

        /// <summary>The IPv4 address carried by this sockaddr (null for a non-IPv4 family).</summary>
        internal IPAddress? Address() => Family == AfInet ? new IPAddress(_rest.AsSpan(AddrOffset, 4)) : null;

        /// <summary>Make this an AF_INET sockaddr for <paramref name="ip"/> (port 0). GetAddressBytes is already network order.</summary>
        internal void SetAddress(IPAddress ip)
        {
            Family = AfInet;
            Array.Clear(_rest);
            ip.GetAddressBytes().CopyTo(_rest, AddrOffset);
        }

        private const int AddrOffset = 2; // s_addr sits at sockaddr offset 4 = after family(2) + port(2) -> index 2 in _rest
    }

    /// <summary>IP_ADDRESS_PREFIX: SOCKADDR_INET(28) + UINT8 PrefixLength, padded to SOCKADDR_INET's alignment 4 -> 32
    /// bytes (verified against a live GetBestRoute2 row: the next field starts at +32).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct IpAddressPrefix
    {
        public SockaddrInet Prefix;
        public byte PrefixLength;
        private byte _pad1, _pad2, _pad3; // trailing pad: C rounds the struct up to its alignment (4) -> sizeof == 32
    }

    /// <summary>MIB_UNICASTIPADDRESS_ROW — x64 layout. LUID is a raw u64 here because NET_LUID's union carries an
    /// UINT64 member (alignment 8 on LP64); the managed NetLuid value type only has alignment 4 and would misplace it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct MibUnicastIpAddressRow
    {
        public SockaddrInet Address;          // @0..27   (align 2)
        private byte _p1, _p2, _p3, _p4; // -> LUID aligns to 8 on x64/arm64
        public ulong InterfaceLuid;          // @32..39
        public uint InterfaceIndex;          // @40..43
        public uint PrefixOrigin;            // @44..47 (NL_PREFIX_ORIGIN enum = int)
        public uint SuffixOrigin;            // @48..51
        public uint ValidLifetime;           // @52..55
        public uint PreferredLifetime;       // @56..59
        public byte OnLinkPrefixLength;      // @60
        [MarshalAs(UnmanagedType.U1)] public bool SkipAsSource;            // @61
        private byte _p5, _p6;       // -> DadState (int) aligns to 4
        public int DadState;                 // @64..67 (NL_DAD_STATE enum = int)
        public uint ScopeId;                 // @68..71
        public long CreationTimeStamp;       // @72..79 (LARGE_INTEGER, i64 aligns to 8 -> offset 72 is a multiple of 8)
    }

    /// <summary>MIB_IPFORWARD_ROW2 — x64 layout, offsets verified byte-for-byte against a live GetBestRoute2 row.
    /// sizeof == 104 (already a multiple of the LUID's alignment 8 — no trailing pad).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct MibIpForwardRow2
    {
        public ulong InterfaceLuid;          // @0..7   (align 8, offset 0)
        public uint InterfaceIndex;          // @8..11
        public IpAddressPrefix DestinationPrefix; // @12..43 (32 bytes, align 4)
        public SockaddrInet NextHop;         // @44..71 (align 4 — offset 44 is a multiple of 4)
        public byte SitePrefixLength;        // @72
        private byte _p1, _p2, _p3;          // -> ValidLifetime (u32) aligns to 4
        public uint ValidLifetime;           // @76..79
        public uint PreferredLifetime;       // @80..83
        public uint Metric;                  // @84..87
        public uint Protocol;                // @88..91 (NL_ROUTE_PROTOCOL enum = int)
        [MarshalAs(UnmanagedType.U1)] public bool Loopback;                // @92
        [MarshalAs(UnmanagedType.U1)] public bool AutoconfigureAddress;    // @93
        [MarshalAs(UnmanagedType.U1)] public bool Publish;                 // @94
        [MarshalAs(UnmanagedType.U1)] public bool Immortal;                // @95
        public uint Age;                     // @96..99
        public uint Origin;                  // @100..103 (NL_ROUTE_ORIGIN enum = int)
    }

    /// <summary>MIB_IPINTERFACE_ROW — x64 layout. NL_INTERFACE_OFFLOAD_ROD is a one-byte bitfield struct in nldef.h,
    /// NOT an enum; sizeof == 168 after rounding the raw 167 bytes up to the LUID's alignment 8.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct MibIpInterfaceRow
    {
        public ushort Family;                // @0..1   (ADDRESS_FAMILY)
        private byte _p1, _p2, _p3, _p4, _p5, _p6; // -> LUID aligns to 8 on x64/arm64
        public ulong InterfaceLuid;          // @8..15
        public uint InterfaceIndex;          // @16..19
        public uint MaxReassemblySize;       // @20..23 (offset 24 is a multiple of 8 -> no pad before the u64)
        public ulong InterfaceIdentifier;    // @24..31
        public uint MinRouterAdvertisementInterval;   // @32..35
        public uint MaxRouterAdvertisementInterval;   // @36..39
        [MarshalAs(UnmanagedType.U1)] public bool AdvertisingEnabled;      // @40
        [MarshalAs(UnmanagedType.U1)] public bool ForwardingEnabled;       // @41
        [MarshalAs(UnmanagedType.U1)] public bool WeakHostSend;            // @42
        [MarshalAs(UnmanagedType.U1)] public bool WeakHostReceive;         // @43
        [MarshalAs(UnmanagedType.U1)] public bool UseAutomaticMetric;      // @44
        [MarshalAs(UnmanagedType.U1)] public bool UseNeighborUnreachabilityDetection;  // @45
        [MarshalAs(UnmanagedType.U1)] public bool ManagedAddressConfigurationSupported; // @46
        [MarshalAs(UnmanagedType.U1)] public bool OtherStatefulConfigurationSupported;  // @47
        [MarshalAs(UnmanagedType.U1)] public bool AdvertiseDefaultRoute;   // @48
        private byte _p7, _p8, _p9; // -> RouterDiscoveryBehavior (int) aligns to 4
        public uint RouterDiscoveryBehavior; // @52..55 (NL_ROUTER_DISCOVERY_BEHAVIOR enum = int)
        public uint DadTransmits;            // @56..59
        public uint BaseReachableTime;       // @60..63
        public uint RetransmitTime;          // @64..67
        public uint PathMtuDiscoveryTimeout; // @68..71 (offset 72 is a multiple of 4 -> no pad)
        public uint LinkLocalAddressBehavior;   // @72..75 (NL_LINK_LOCAL_ADDRESS_BEHAVIOR enum = int)
        public uint LinkLocalAddressTimeout;    // @76..79
        /// <summary>C# 14 requires an explicit constructor on structs with field initializers; it also guarantees the
        /// array exists when this row is default-initialized.</summary>
        public MibIpInterfaceRow() { }

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] private uint[] ZoneIndices = new uint[16]; // @80..143 (ScopeLevelCount == 16)
        public uint SitePrefixLength;        // @144..147
        public uint Metric;                  // @148..151
        public uint NlMtu;                   // @152..155
        [MarshalAs(UnmanagedType.U1)] public bool Connected;               // @156
        [MarshalAs(UnmanagedType.U1)] public bool SupportsWakeUpPatterns;  // @157
        [MarshalAs(UnmanagedType.U1)] public bool SupportsNeighborDiscovery; // @158
        [MarshalAs(UnmanagedType.U1)] public bool SupportsRouterDiscovery; // @159 (offset 160 is a multiple of 4 -> no pad)
        public uint ReachableTime;           // @160..163
        private byte _roTx, _roRx;           // NL_INTERFACE_OFFLOAD_ROD: one-byte bitfield structs (nldef.h), NOT enums
        [MarshalAs(UnmanagedType.U1)] public bool DisableDefaultRoutes;    // @166
        private byte _t1;                // trailing pad -> sizeof == 168 (multiple of the LUID's alignment 8)
    }
}
