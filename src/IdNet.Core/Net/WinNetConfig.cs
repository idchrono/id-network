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

    // ---- pure route computation (testable off-Windows — mirrors MacNetConfig's command-list pattern) --------

    /// <summary>The ordered routes for full tunnel. LAN-bypass + server escape FIRST on the physical egress, then
    /// the /1 default split LAST on the tunnel: with the escapes in place before the flip, a half-installed state can
    /// never capture idnet's own traffic (the order matters exactly as it does on macOS).</summary>
    internal static IReadOnlyList<RouteEntry> FullTunnelRoutes(NetLuid tunIf, NetLuid physIf, IPAddress serverIp, IPAddress physicalGateway, IReadOnlyList<string>? localSubnets)
    {
        var list = new List<RouteEntry>();
        if (localSubnets is not null)
            foreach (var cidr in localSubnets)
            {
                var trimmed = cidr.Trim();
                if (trimmed.Length == 0) continue;
                // LAN bypass: keep the listed subnets on the physical egress. Directly-connected ones already win by
                // prefix length over the /1 halves — these rows matter for non-direct CIDRs in routing.json.
                list.Add(new RouteEntry(physIf.AsUlong, trimmed, physicalGateway, 0));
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
        if (destAddr is null || destAddr.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false; // v4 table only — skip anything else

        // The /1 halves — always ours.
        if (prefixLength == 1 && (destAddr.Equals(IPAddress.Any) || destAddr.GetAddressBytes()[0] == 128)) return true;

        // The per-server host escape.
        if (serverIp is not null && prefixLength == 32 && destAddr.Equals(serverIp)) return true;

        // LAN-bypass rows: exact destination+prefix match against the configured CIDRs.
        if (localSubnets is not null)
            foreach (var cidr in localSubnets)
            {
                var trimmed = cidr.Trim();
                if (trimmed.Length == 0 || !TryParseCidr(trimmed, out var netAddr, out var len)) continue;
                if (len == prefixLength && destAddr.Equals(netAddr)) return true;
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
            maskBytes[i] = prefixLength >= i * 8 + 8 ? (byte)0xFF : prefixLength <= i * 8 ? (byte)0x00 : (byte)(0xFF << (8 - (prefixLength - i * 8)));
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
                if (r.InterfaceLuid != luid.AsUlong) continue;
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
        if (ConvertInterfaceIndexToLuid(best.ForwardingIfIndex, out var physLuid) != 0)
            throw new Exception($"cannot map the egress interface ({best.ForwardingIfIndex}) to an LUID: error={Marshal.GetLastWin32Error()}");

        foreach (var entry in FullTunnelRoutes(tunIf, physLuid, serverIp, best.NextHop, localSubnets))
            InstallRoute(entry);
    }

    private static void InstallRoute(RouteEntry e)
    {
        var row = new MibIpForwardRow2();
        InitializeIpForwardEntry(ref row); // OS defaults: Protocol etc. (wireguard's Init())
        row.InterfaceLuid = e.IfLuid;
        if (!TryParseCidr(e.DestCidr, out var destAddr, out var prefixLength)) throw new Exception($"bad route destination '{e.DestCidr}'");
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
                if (IsOurRoute(r.DestinationPrefix.Prefix.Address(), r.DestinationPrefix.PrefixLength, serverIp, localSubnets))
                {
                    var row = r; // copy: the API takes ref, and a struct copy IS the exact table row — matches unambiguously
                    DeleteIpForwardEntry2(ref row);
                }
        }
        catch { /* teardown/cleanup path */ }
    }

    /// <summary>Crash recovery for the <c>cleanup-routing</c> command: flush whatever full-tunnel state a killed process
    /// left behind (the /1 halves, matched by destination — they are always ours). Per-server escape/bypass rows need
    /// inputs this path does not have; they point at the physical gateway and are harmless duplicates of what Windows
    /// would compute anyway. Best effort throughout.</summary>
    public static void CleanupRouting() => TeardownFullTunnel(null, null);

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
                rows.Add(Marshal.PtrToStructure<T>(tablePtr + 8 + i * size));
            return rows;
        }
        finally { FreeMibTable(tablePtr); }
    }

    /// <summary>The current best route to <paramref name="dest"/> in the live table — the physical egress we carve the
    /// server back out with. Null when unresolvable.</summary>
    internal static (IPAddress NextHop, uint ForwardingIfIndex)? GetBestRoute4(IPAddress dest)
    {
        var row = new MibIpForwardRow(); // classic v4 row — addresses are LITTLE-ENDIAN host order per iphlpapi.h
        if (GetBestRoute(EncodeLe(dest), 0, out row) != 0) return null;
        return (DecodeLe(row.NextHop), row.ForwardingIfIndex);
    }

    private static uint EncodeLe(IPAddress ip) // MIB_IPFORWARDROW encodes IPv4 little-endian (host order on x86/arm64)
    {
        var b = ip.GetAddressBytes(); // big-endian array -> reverse into a host-order u32
        return (uint)((b[3] << 24) | (b[2] << 16) | (b[1] << 8) | b[0]);
    }

    private static IPAddress DecodeLe(uint v) => new([unchecked((byte)(v >> 24)), unchecked((byte)(v >> 16)), unchecked((byte)(v >> 8)), (byte)v]);

    /// <summary>NETIO_STATUS success is ERROR_SUCCESS(0); anything else IS the Win32 error code.</summary>
    private static void Check(uint status, string what)
    {
        if (status != 0) throw new Exception($"{what} failed: Win32 error={status}{(status == 5 ? " — run as administrator" : "")}");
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

    [DllImport("iphlpapi.dll", SetLastError = true)] private static extern uint GetBestRoute(uint destAddr, uint sourceAddr, out MibIpForwardRow bestRoute);
    [DllImport("iphlpapi.dll", SetLastError = true)] private static extern uint ConvertInterfaceIndexToLuid(uint ifIndex, out NetLuid luid);

    [DllImport("iphlpapi.dll", SetLastError = true)] private static extern uint GetUnicastIpAddressTable(uint family, out IntPtr table);
    [DllImport("iphlpapi.dll")] private static extern void InitializeIpInterfaceEntry(ref MibIpInterfaceRow row);
    [DllImport("iphlpapi.dll", SetLastError = true)] private static extern uint GetIpInterfaceEntry(ref MibIpInterfaceRow row);
    [DllImport("iphlpapi.dll", SetLastError = true)] private static extern uint SetIpInterfaceEntry(ref MibIpInterfaceRow row);

    // ---- marshalled structs (x64/arm64 layouts per netioapi.h; explicit pads keep them deterministic) --------
    // Every BOOLEAN is ONE byte: the ByValArray fields make these rows non-blittable, and the marshaller's default for
    // bool is the 4-byte Win32 BOOL — hence [MarshalAs(U1)] on each. WinNetConfigTests pins sizes and offsets.

    /// <summary>SOCKADDR_INET as used for IPv4: family(2)+port(2, network order)+s_addr(4, NETWORK byte order)+zero[8]
    /// = 16 bytes, padded to the union's 28 (sockaddr_in6 size). Alignment 2.</summary>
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

    /// <summary>IP_ADDRESS_PREFIX: SOCKADDR_INET(28) + UINT8 PrefixLength, padded to alignment 2 -> 30 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct IpAddressPrefix
    {
        public SockaddrInet Prefix;
        public byte PrefixLength;
        private byte _pad; // trailing pad: C rounds the struct up to its alignment (2) -> sizeof == 30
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

    /// <summary>MIB_IPFORWARD_ROW2 — x64 layout. sizeof == 104: the trailing pad rounds up to the LUID's alignment 8.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct MibIpForwardRow2
    {
        public ulong InterfaceLuid;          // @0..7   (align 8, offset 0)
        public uint InterfaceIndex;          // @8..11
        public IpAddressPrefix DestinationPrefix; // @12..41 (30 bytes, align 2 — offset 12 is even)
        public SockaddrInet NextHop;         // @42..69 (align 2 — offset 42 is even)
        public byte SitePrefixLength;        // @70
        private byte _p1;                // -> ValidLifetime (u32) aligns to 4
        public uint ValidLifetime;           // @72..75
        public uint PreferredLifetime;       // @76..79
        public uint Metric;                  // @80..83
        public uint Protocol;                // @84..87 (NL_ROUTE_PROTOCOL enum = int — offset 84 is a multiple of 4)
        [MarshalAs(UnmanagedType.U1)] public bool Loopback;                // @88
        [MarshalAs(UnmanagedType.U1)] public bool AutoconfigureAddress;    // @89
        [MarshalAs(UnmanagedType.U1)] public bool Publish;                 // @90
        [MarshalAs(UnmanagedType.U1)] public bool Immortal;                // @91
        public uint Age;                     // @92..95 (offset 92 is a multiple of 4)
        public uint Origin;                  // @96..99 (NL_ROUTE_ORIGIN enum = int)
        private byte _t1, _t2, _t3, _t4; // trailing pad -> sizeof == 104 (multiple of the LUID's alignment 8)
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

    /// <summary>MIB_IPFORWARDROW — the classic v4 route row GetBestRoute fills. Addresses are little-endian host order.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct MibIpForwardRow
    {
        public uint DestAddr;                // @0..3   (little-endian encoded IPv4)
        public uint Mask;                    // @4..7   (little-endian encoded mask)
        public byte Metric;                  // @8
        private byte _p1, _p2, _p3; // -> u32 aligns to 4
        public uint ForwardingIfIndex;       // @12..15
        public uint NextHop;                 // @16..19 (little-endian encoded; 0 == directly connected)
        public uint Type;                    // @20..23 (route type: RTT_STATIC=3, RTT_DYNAMIC=4)
    }
}
