using System.Net;
using System.Runtime.InteropServices;
using Xunit;
using IdNet.Core.Net;
using IdNet.Core.Tun;

namespace IdNet.Tests;

/// <summary>The Windows routing computation (IP Helper rows) — verified off-Windows by asserting the pure route lists,
/// since the real iphlpapi.dll calls are Win32-only. The full-tunnel design is the /1 default split on the Wintun LUID
/// plus a per-server escape out the physical gateway and LAN-bypass routes (Windows has no SO_MARK/fwmark for
/// loop-avoidance — same reason as macOS, different API). Spec #624: these are tests of <c>IdNet.Core</c>'s own
/// <see cref="WinNetConfig"/> code, so they live here (ownership by where the code lives) — the two
/// <see cref="IdNet.Client.Windows"/> types of the export check
/// (<c>ServiceRuntime</c>, <c>WinNetworkMonitor</c>) stayed behind in IdNet.Client.Windows.Tests.</summary>
public class WinNetConfigTests
{
    private static readonly NetLuid Tun = new() { LowPart = 10 }; // arbitrary LUIDs: the pure functions only compare them
    private static readonly NetLuid Phys = new() { LowPart = 20 };

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void FullTunnel_Is_The_1_Split_Plus_A_Server_Escape_Route()
    {
        var routes = WinNetConfig.FullTunnelRoutes(Tun, Phys, IPAddress.Parse("203.0.113.10"), IPAddress.Parse("192.168.1.1"), null);

        Assert.Equal(3, routes.Count);
        // Escape FIRST (on the physical egress), then the flip — a half-installed state can never capture idnet's own traffic.
        var escape = routes[0];
        Assert.Equal(Phys.AsUlong, escape.IfLuid);
        Assert.Equal("203.0.113.10/32", escape.DestCidr);
        Assert.Equal(IPAddress.Parse("192.168.1.1"), escape.NextHop);

        var first = routes[1];
        Assert.Equal(Tun.AsUlong, first.IfLuid);
        Assert.Equal("0.0.0.0/1", first.DestCidr);
        Assert.Equal(IPAddress.Any, first.NextHop); // no gateway: the Wintun driver takes whole packets

        var second = routes[2];
        Assert.Equal(Tun.AsUlong, second.IfLuid);
        Assert.Equal("128.0.0.0/1", second.DestCidr);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void FullTunnel_With_Lan_Bypass_Puts_Them_First_On_The_Physical_Egress()
    {
        var routes = WinNetConfig.FullTunnelRoutes(Tun, Phys, IPAddress.Parse("203.0.113.10"), IPAddress.Parse("192.168.1.1"), ["192.168.1.0/24", "  ", "10.0.0.0/8"]);

        Assert.Equal(5, routes.Count);
        Assert.All(routes.Take(3), r => { Assert.Equal(Phys.AsUlong, r.IfLuid); Assert.Equal(IPAddress.Parse("192.168.1.1"), r.NextHop); });
        Assert.Equal(["192.168.1.0/24", "10.0.0.0/8", "203.0.113.10/32"], routes.Take(3).Select(r => r.DestCidr)); // blanks skipped
        Assert.Equal(["0.0.0.0/1", "128.0.0.0/1"], routes.Skip(3).Select(r => r.DestCidr));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_1_Halves_Are_Always_Ours_Regardless_Of_Interface() // crash recovery: matched by destination alone, on any LUID/gateway
    {
        Assert.True(WinNetConfig.IsOurRoute(IPAddress.Any, 1, null, null));
        Assert.True(WinNetConfig.IsOurRoute(IPAddress.Parse("128.0.0.0"), 1, null, null));
        // still ours when a full teardown (with inputs) runs — and NOT some other /1-shaped route
        Assert.False(WinNetConfig.IsOurRoute(IPAddress.Parse("64.0.0.0"), 1, IPAddress.Parse("203.0.113.10"), null));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Escape_Matches_Only_Own_Server()
    {
        var server = IPAddress.Parse("203.0.113.10");
        Assert.True(WinNetConfig.IsOurRoute(server, 32, server, null));
        Assert.False(WinNetConfig.IsOurRoute(IPAddress.Parse("203.0.113.11"), 32, server, null)); // a different host is not ours
        Assert.False(WinNetConfig.IsOurRoute(server, 32, IPAddress.Parse("198.51.100.7"), null)); // someone else's escape
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("192.168.1.0", "192.168.1.0/24")]   // exact network address + prefix match — what Windows installs for a bypass row
    [InlineData("172.16.0.0", "172.16.0.0/16")]     // the /16's own route: destination is its masked network address
    public void Lan_Bypass_Matches_The_Listed_Cidr(string destAddr, string cidr) =>
        Assert.True(WinNetConfig.IsOurRoute(IPAddress.Parse(destAddr), NetConfig.Prefix(cidr), null, [cidr]));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Lan_Bypass_Does_Not_Match_A_Foreign_Route()
    {
        string[] subnets = ["192.168.1.0/24"];
        Assert.False(WinNetConfig.IsOurRoute(IPAddress.Parse("172.16.0.0"), 16, null, subnets)); // different destination
        Assert.False(WinNetConfig.IsOurRoute(IPAddress.Parse("192.168.1.5"), 32, null, subnets)); // same network, wrong prefix length
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Direct_Host_Route_Carves_The_Destination_Out_Of_The_Tunnel()
    {
        var ip = IPAddress.Parse("93.184.216.34");
        var gw = IPAddress.Parse("192.168.1.1");

        // TUN-default mode: the /32 goes on the PHYSICAL LUID with its gateway — prefix length alone beats the /1 halves, no metric games.
        Assert.Equal(new WinNetConfig.RouteEntry(Phys.AsUlong, "93.184.216.34/32", gw, 0), WinNetConfig.DirectHostRoute(Phys, ip, gw));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tunnel_Host_Route_Sends_The_Destination_In_To_The_Tunnel()
    {
        var ip = IPAddress.Parse("198.51.100.7");

        // LOCAL-default mode: the /32 goes on the WINTUN LUID with NO next hop — the driver takes whole packets, same as the /1 halves.
        Assert.Equal(new WinNetConfig.RouteEntry(Tun.AsUlong, "198.51.100.7/32", IPAddress.Any, 0), WinNetConfig.TunnelHostRoute(Tun, ip));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tunnel_Prefix_Route_Sends_A_Whole_Cidr_In_To_The_Tunnel()
    {
        // LOCAL-default mode, issue #622: the CIDR goes on the WINTUN LUID with NO next hop — the driver takes whole packets, same as the /32 tunnel rows and the /1 halves; its prefix length beats the /1s by longest-prefix alone.
        Assert.Equal(new WinNetConfig.RouteEntry(Tun.AsUlong, "203.0.113.0/24", IPAddress.Any, 0), WinNetConfig.TunnelPrefixRoute(Tun, "203.0.113.0/24"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Per_Destination_Host_Routes_Are_Not_Swept_By_The_Full_Tunnel_Teardown()
    {
        // LocalExitRouter owns the per-/32 lifecycle: a teardown (live switch or crash recovery) must delete only /1 halves + escape/bypass, never these.
        var server = IPAddress.Parse("203.0.113.10");
        Assert.False(WinNetConfig.IsOurRoute(IPAddress.Parse("93.184.216.34"), 32, server, null)); // a direct-route /32 is not ours
        Assert.False(WinNetConfig.IsOurRoute(IPAddress.Parse("100.64.0.7"), 32, server, ["192.168.1.0/24"])); // an into-tunnel /32 neither — even with bypasses listed
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_V6_One_Halves_Are_Ours_But_No_Other_V6_Row_Is() // spec #639: the matcher grew the v6 /1 twins — everything else v6 stays foreign
    {
        Assert.True(WinNetConfig.IsOurRoute(IPAddress.IPv6Any, 1, IPAddress.Parse("203.0.113.10"), null));        // ::/1 — ours
        Assert.True(WinNetConfig.IsOurRoute(IPAddress.Parse("8000::"), 1, IPAddress.Parse("203.0.113.10"), null)); // 8000::/1 — ours
        Assert.False(WinNetConfig.IsOurRoute(IPAddress.IPv6Any, 0, IPAddress.Parse("203.0.113.10"), null));       // ::/0 — never ours: the split stops at /1, the real default is untouched
        Assert.False(WinNetConfig.IsOurRoute(IPAddress.Parse("2001:db8::"), 32, IPAddress.Parse("203.0.113.10"), ["::/0"])); // a foreign v6 row
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_V6_Overlays_Quiet_Delete_Targets_The_Row_The_Reassign_ReAdds() // spec #639: the reassignment convergence ConfigureInterface rides
    {
        // On overlay reassignment the server re-sequences the member's /128 but the network's /48 is stable, so the
        // second ConfigureInterface re-installs the identical /48 row — its quiet delete (the delete-then-add
        // AddTunnelPrefixRoute rides) must target exactly that row's identity, or the add dies on the stale row with
        // ERROR_IP_ENTRY_ALREADY_EXISTS and the reassignment watch loops its error forever without converging.
        var subnet = "fd6a:f42c:9107::/48";
        // The destination's sockaddr buffer built explicitly, as the marshaling tests build rows: the product row's
        // buffer is materialized by InitializeIpForwardEntry's marshal, which no off-Windows test can run.
        var delete = new WinNetConfig.MibIpForwardRow2
        {
            DestinationPrefix = new WinNetConfig.IpAddressPrefix { Prefix = new WinNetConfig.SockaddrInet() },
        };
        Assert.True(WinNetConfig.SetPrefixDeleteTarget(ref delete, Tun.AsUlong, subnet));

        var reAdd = WinNetConfig.OverlayV6Route(Tun, subnet); // the row ConfigureInterface re-installs
        Assert.True(WinNetConfig.TryParseCidr(reAdd.DestCidr, out var reAddAddr, out var reAddPrefix));

        Assert.Equal(23, delete.DestinationPrefix.Prefix.Family);               // AF_INET6 — an AF_INET delete matches no v6 row
        Assert.Equal(Tun.AsUlong, delete.InterfaceLuid);                        // the tunnel's own LUID
        Assert.Equal(reAddAddr, delete.DestinationPrefix.Prefix.Address());     // the masked /48 — the same destination the re-add carries
        Assert.Equal((byte)reAddPrefix, delete.DestinationPrefix.PrefixLength);
        Assert.Equal(48, delete.DestinationPrefix.PrefixLength);

        // The v4 shape the AddTunnelPrefixRoute delete has always carried stands unchanged beside it.
        var v4 = new WinNetConfig.MibIpForwardRow2
        {
            DestinationPrefix = new WinNetConfig.IpAddressPrefix { Prefix = new WinNetConfig.SockaddrInet() },
        };
        Assert.True(WinNetConfig.SetPrefixDeleteTarget(ref v4, Tun.AsUlong, "203.0.113.0/24"));
        Assert.Equal(2, v4.DestinationPrefix.Prefix.Family); // AF_INET
        Assert.Equal(IPAddress.Parse("203.0.113.0"), v4.DestinationPrefix.Prefix.Address());
        Assert.Equal(24, v4.DestinationPrefix.PrefixLength);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("192.168.1.5/24", "192.168.1.0")] // masked to the network address, like a route table row would be
    [InlineData("10.0.0.0/8", "10.0.0.0")]
    public void TryParseCidr_Masks_To_The_Network_Address(string cidr, string expected)
    {
        var ok = WinNetConfig.TryParseCidr(cidr, out var addr, out _);
        Assert.True(ok);
        Assert.Equal(IPAddress.Parse(expected), addr);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("")]
    [InlineData("/24")]
    [InlineData("not-an-ip/24")]
    public void TryParseCidr_Rejects_Garbage(string cidr) =>
        Assert.False(WinNetConfig.TryParseCidr(cidr, out _, out _));

    // Marshalled layouts vs netioapi.h (x64/arm64), MIB_IPFORWARD_ROW2 cross-checked against a raw GetBestRoute2 dump
    // (SOCKADDR_INET aligns to 4, so IP_ADDRESS_PREFIX is 32 bytes). A drift here makes the Set*/Create* calls fail with
    // ERROR_INVALID_PARAMETER(87): BOOLEAN is ONE byte, while the marshaller's default for bool is the 4-byte Win32 BOOL.
    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(typeof(WinNetConfig.SockaddrInet), 28)]
    [InlineData(typeof(WinNetConfig.IpAddressPrefix), 32)]
    [InlineData(typeof(WinNetConfig.MibUnicastIpAddressRow), 80)]
    [InlineData(typeof(WinNetConfig.MibIpForwardRow2), 104)]
    [InlineData(typeof(WinNetConfig.MibIpInterfaceRow), 168)]
    public void Iphlpapi_Rows_Marshal_To_The_Native_Size(Type row, int size) =>
        Assert.Equal(size, Marshal.SizeOf(row));

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(typeof(WinNetConfig.MibIpInterfaceRow), "RouterDiscoveryBehavior", 52)]
    [InlineData(typeof(WinNetConfig.MibIpInterfaceRow), "DadTransmits", 56)]
    [InlineData(typeof(WinNetConfig.MibIpInterfaceRow), "SitePrefixLength", 144)]
    [InlineData(typeof(WinNetConfig.MibIpInterfaceRow), "NlMtu", 152)]
    [InlineData(typeof(WinNetConfig.MibIpInterfaceRow), "ReachableTime", 160)]
    [InlineData(typeof(WinNetConfig.MibIpInterfaceRow), "DisableDefaultRoutes", 166)]
    [InlineData(typeof(WinNetConfig.MibUnicastIpAddressRow), "OnLinkPrefixLength", 60)]
    [InlineData(typeof(WinNetConfig.MibUnicastIpAddressRow), "SkipAsSource", 61)]
    [InlineData(typeof(WinNetConfig.MibUnicastIpAddressRow), "DadState", 64)]
    [InlineData(typeof(WinNetConfig.MibUnicastIpAddressRow), "CreationTimeStamp", 72)]
    [InlineData(typeof(WinNetConfig.MibIpForwardRow2), "DestinationPrefix", 12)]
    [InlineData(typeof(WinNetConfig.MibIpForwardRow2), "NextHop", 44)]
    [InlineData(typeof(WinNetConfig.MibIpForwardRow2), "SitePrefixLength", 72)]
    [InlineData(typeof(WinNetConfig.MibIpForwardRow2), "ValidLifetime", 76)]
    [InlineData(typeof(WinNetConfig.MibIpForwardRow2), "Metric", 84)]
    [InlineData(typeof(WinNetConfig.MibIpForwardRow2), "Loopback", 92)]
    [InlineData(typeof(WinNetConfig.MibIpForwardRow2), "Age", 96)]
    [InlineData(typeof(WinNetConfig.MibIpForwardRow2), "Origin", 100)]
    public void Iphlpapi_Row_Fields_Sit_At_The_Native_Offsets(Type row, string field, int offset) =>
        Assert.Equal(offset, (int)Marshal.OffsetOf(row, field));

    // Export names are case-sensitive: a typo ("UnicastIPAddress" vs "UnicastIpAddress") only surfaces as an
    // EntryPointNotFoundException mid-connect. System DLLs only — wintun.dll is not in the test output.
    // The IdNet.Client.Windows types (ServiceRuntime, WinNetworkMonitor) are checked by the matching test in
    // IdNet.Client.Windows.Tests — their code lives there, so that is where they are verified.
    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(typeof(WinNetConfig))]
    [InlineData(typeof(WinTun))]
    [InlineData(typeof(WinDnsOverride))] // safe to pin since plan windows-exit-rules-dns-observation task 03: the dead SetCurrentAddressEntries import (absent from Win11 24H2+ iphlpapi) is gone — only documented exports remain
    public void Every_System_PInvoke_Resolves_To_A_Real_Export(Type owner)
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the exports only exist on Windows
        }

        var imports = owner.GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
            .Select(m => (Method: m, Import: m.GetCustomAttributes(typeof(DllImportAttribute), false).Cast<DllImportAttribute>().SingleOrDefault()))
            .Where(x => x.Import is not null && x.Import.Value != "wintun.dll")
            .ToList();
        Assert.NotEmpty(imports);

        var missing = imports
            .Where(x => !NativeLibrary.TryGetExport(NativeLibrary.Load(x.Import!.Value), x.Import.EntryPoint ?? x.Method.Name, out _))
            .Select(x => $"{x.Import!.Value}!{x.Import.EntryPoint ?? x.Method.Name}");
        Assert.Empty(missing);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Sockaddr_Puts_The_Ipv4_Address_After_The_Port()
    {
        var sa = new WinNetConfig.SockaddrInet();
        sa.SetAddress(IPAddress.Parse("100.64.0.8"));

        Assert.Equal(2, sa.Family);
        Assert.Equal(new byte[] { 0, 0, 100, 64, 0, 8 }, sa._rest[..6]); // port 0, then s_addr in network order (sockaddr offset 4)
        Assert.Equal(IPAddress.Parse("100.64.0.8"), sa.Address());
    }

    // Reads the host's live tables (no elevation needed): with a wrong row stride only row 0 decodes and the rest is
    // garbage — which silently turned full-tunnel teardown into a no-op.
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Live_Route_Table_Decodes_Every_Row()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var rows = WinNetConfig.ForwardTable4();
        Assert.NotEmpty(rows);
        Assert.All(rows, r => { Assert.Equal(2, r.DestinationPrefix.Prefix.Family); Assert.InRange(r.DestinationPrefix.PrefixLength, 0, 32); Assert.NotEqual(0UL, r.InterfaceLuid); });
        Assert.Contains(rows, r => r.DestinationPrefix.PrefixLength == 8 && IPAddress.Parse("127.0.0.0").Equals(r.DestinationPrefix.Prefix.Address()));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Best_Route_Resolves_To_An_Interface_In_The_Live_Table()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var best = WinNetConfig.GetBestRoute4(IPAddress.Loopback);
        Assert.NotNull(best);
        Assert.NotEqual(0UL, best.Value.IfLuid.AsUlong);
        Assert.Contains(WinNetConfig.ForwardTable4(), r => r.InterfaceLuid == best.Value.IfLuid.AsUlong);
        Assert.Equal(IPAddress.Any, best.Value.NextHop); // loopback is on-link: no gateway
    }

    // The bytes CreateIpForwardEntry2 actually reads, laid out as a live GetBestRoute2 row showed them: getting NextHop
    // two bytes early made Windows read family 0 (AF_UNSPEC) and install the server escape as an on-link /32 with metric 256.
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Forward_Row_Marshals_NextHop_And_Metric_At_The_Native_Offsets()
    {
        var row = new WinNetConfig.MibIpForwardRow2
        {
            DestinationPrefix = new WinNetConfig.IpAddressPrefix { Prefix = new WinNetConfig.SockaddrInet(), PrefixLength = 32 },
            NextHop = new WinNetConfig.SockaddrInet(),
            Metric = 7,
        };
        row.DestinationPrefix.Prefix.SetAddress(IPAddress.Parse("138.16.166.242"));
        row.NextHop.SetAddress(IPAddress.Parse("10.10.92.1"));

        var bytes = new byte[Marshal.SizeOf<WinNetConfig.MibIpForwardRow2>()];
        var mem = Marshal.AllocHGlobal(bytes.Length);
        try { Marshal.StructureToPtr(row, mem, false); Marshal.Copy(mem, bytes, 0, bytes.Length); }
        finally { Marshal.FreeHGlobal(mem); }

        Assert.Equal(new byte[] { 2, 0, 0, 0, 138, 16, 166, 242 }, bytes[12..20]); // DestinationPrefix.Prefix: family, port, s_addr
        Assert.Equal(32, bytes[40]);                                                  // DestinationPrefix.PrefixLength
        Assert.Equal(new byte[] { 2, 0, 0, 0, 10, 10, 92, 1 }, bytes[44..52]);        // NextHop: family, port, s_addr
        Assert.Equal(7u, BitConverter.ToUInt32(bytes, 84));                          // Metric
    }

    // The server escape route is installed with exactly this next hop: 0.0.0.0 here would make Windows ARP for the
    // server on the LAN (an on-link /32) and black-hole the control link the moment full tunnel comes up.
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Best_Route_To_The_Internet_Carries_The_Default_Gateway()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var dflt = WinNetConfig.ForwardTable4()
            .Where(r => r.DestinationPrefix.PrefixLength == 0 && r.NextHop.Address() is { } nh && !nh.Equals(IPAddress.Any))
            .OrderBy(r => r.Metric).FirstOrDefault();
        if (dflt.NextHop._rest is null)
        {
            return; // no default gateway on this host — nothing to compare
        }

        var best = WinNetConfig.GetBestRoute4(IPAddress.Parse("198.51.100.1")); // TEST-NET-2: routed via the default, never on-link
        Assert.NotNull(best);
        Assert.NotEqual(IPAddress.Any, best.Value.NextHop);
        Assert.Contains(WinNetConfig.ForwardTable4(), r => r.InterfaceLuid == best.Value.IfLuid.AsUlong && best.Value.NextHop.Equals(r.NextHop.Address()));
    }

    // LPCWSTR parameters need CharSet.Unicode: the DllImport default (ANSI) hands the callee single-byte text that it
    // reads as UTF-16 — wintun created its adapter under a garbled name that way.
    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(typeof(WinNetConfig))]
    [InlineData(typeof(WinTun))]
    [InlineData(typeof(WintunSys))]
    public void String_PInvokes_Marshal_As_Utf16(Type owner)
    {
        var ansi = owner.GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
            .Where(m => m.GetParameters().Any(p => p.ParameterType == typeof(string)))
            .Where(m => m.GetCustomAttributes(typeof(DllImportAttribute), false).Cast<DllImportAttribute>().SingleOrDefault() is { CharSet: not CharSet.Unicode })
            .Select(m => m.Name);
        Assert.Empty(ansi);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Live_Address_Table_Decodes_Every_Row()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var rows = WinNetConfig.UnicastTable4();
        Assert.NotEmpty(rows);
        Assert.All(rows, r => { Assert.Equal(2, r.Address.Family); Assert.InRange(r.OnLinkPrefixLength, 0, 32); Assert.NotEqual(0UL, r.InterfaceLuid); });
        Assert.Contains(rows, r => IPAddress.Loopback.Equals(r.Address.Address()));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Tunnel_Mtu_Keeps_Encapsulation_Headroom() =>
        Assert.Equal(1400, WinNetConfig.TunnelMtu); // same as Linux/Mac: mesh packets are UDP-encapsulated + handshake overhead
}
