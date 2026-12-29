using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using IdNet.Client.Windows;
using IdNet.Core.Logging;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The pure data + seam-driven flows of the Windows adapter-DNS override (state file round-trip + validation,
/// server-list parsing, stale-marker detection, the upstream union ordering, the external-tool command lines,
/// the ifindex→registry-key resolution composition, the adapter-enumeration filter, the marshalled GetAdaptersAddresses
/// mirrors, and the multi-adapter install/restore/failure sequencing) — asserted like WinNetConfigTests asserts its rows.
/// The live registry walk + iphlpapi calls need a real machine and are not exercised here; the seams (GuidResolverOverride,
/// AdapterEnumerationOverride, StaticServersReadOverride, DefaultRouteIfIndexOverride, ExecOverride) are exactly that
/// boundary — with them faked, the install/remove flows never touch a real adapter, the registry, or a state path outside
/// the temp dir. Those flows keep their Windows OS gate (it IS the production contract — asserted off-Windows by
/// WinPlatformTests' refusal-by-name), so their tests early-return elsewhere.</summary>
public class WinDnsOverrideTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "idnet-windnstests-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best effort */ } }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Override_Targets_Loopback_Port_Fifty_Three_Because_An_Interface_Dns_List_Has_No_Ports() =>
        Assert.Equal(53, WinDnsOverride.OverridePort); // apps always ask <server>:53 — there is no other option on this platform

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ParseServerList_Splits_A_Space_Separated_Reg_Sz_Tolerantly()
    {
        Assert.Null(WinDnsOverride.ParseServerList(null)); // absent value = DHCP-assigned, not an empty static list
        Assert.Null(WinDnsOverride.ParseServerList(""));
        Assert.Null(WinDnsOverride.ParseServerList("   ")); // whitespace-only reads as absent too

        Assert.Equal(["8.8.8.8", "1.1.1.1"], WinDnsOverride.ParseServerList("8.8.8.8 1.1.1.1"));
        Assert.Equal(["8.8.8.8", "1.1.1.1"], WinDnsOverride.ParseServerList("  8.8.8.8 \t  1.1.1.1  ")); // stray/leading/trailing whitespace and repeated separators → clean list
        Assert.Equal(["8.8.8.8"], WinDnsOverride.ParseServerList(" 8.8.8.8 ")); // the single-server common case
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void State_Round_Trips_A_Static_Snapshot()
    {
        var path = Path.Combine(_dir, "static.json");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(path, WinDnsOverride.SerializeState(new WinDnsOverride.State([new WinDnsOverride.AdapterSnapshot(12, ["8.8.8.8", "9.9.9.9"])], MarkerIp: null)));

        var loaded = WinDnsOverride.LoadState(path);
        Assert.NotNull(loaded);
        var adapter = Assert.Single(loaded!.Adapters);
        Assert.Equal(12u, adapter.InterfaceIndex);
        Assert.Equal(["8.8.8.8", "9.9.9.9"], adapter.PreviousStaticServers); // order preserved — the resolver's forward order depends on it
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void State_Round_Trips_A_Dhcp_Assigned_Snapshot_As_Null()
    {
        var path = Path.Combine(_dir, "dhcp.json");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(path, WinDnsOverride.SerializeState(new WinDnsOverride.State([new WinDnsOverride.AdapterSnapshot(7, null)], MarkerIp: null)));

        var loaded = WinDnsOverride.LoadState(path);
        Assert.NotNull(loaded);
        var adapter = Assert.Single(loaded!.Adapters);
        Assert.Equal(7u, adapter.InterfaceIndex);
        Assert.Null(adapter.PreviousStaticServers); // absence IS the "DHCP-assigned" marker — restore must hand DNS back to DHCP, not an empty static list
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void State_Round_Trips_The_Marker_Ip()
    {
        var path = Path.Combine(_dir, "marker.json");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(path, WinDnsOverride.SerializeState(new WinDnsOverride.State([new WinDnsOverride.AdapterSnapshot(18, ["8.8.8.8"])], "127.0.0.54")));

        var loaded = WinDnsOverride.LoadState(path);
        Assert.NotNull(loaded);
        Assert.Equal("127.0.0.54", loaded!.MarkerIp); // the alias the resolver actually holds — teardown must delete exactly this
        Assert.Equal(18u, Assert.Single(loaded.Adapters).InterfaceIndex);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void LoadState_Returns_Null_When_Missing_Corrupt_Or_Zero_Indexed()
    {
        Directory.CreateDirectory(_dir);
        Assert.Null(WinDnsOverride.LoadState(Path.Combine(_dir, "absent.json"))); // no file → nothing to restore

        var corrupt = Path.Combine(_dir, "corrupt.json");
        File.WriteAllText(corrupt, "{ not json ");
        Assert.Null(WinDnsOverride.LoadState(corrupt)); // a torn write must read as "no record", never throw into the teardown path

        var noAdapters = Path.Combine(_dir, "no-adapters.json");
        File.WriteAllText(noAdapters, """{"InterfaceIndex":12,"PreviousServers":["8.8.8.8"]}""");
        Assert.Null(WinDnsOverride.LoadState(noAdapters)); // a record without an adapter list names nothing to restore

        var zeroed = Path.Combine(_dir, "zeroed.json");
        File.WriteAllText(zeroed, WinDnsOverride.SerializeState(new WinDnsOverride.State([new WinDnsOverride.AdapterSnapshot(0, ["8.8.8.8"])], MarkerIp: null)));
        Assert.Null(WinDnsOverride.LoadState(zeroed)); // interface 0 is not a real adapter: a zero-indexed list entry invalidates the whole record
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void IsOurMarker_Recognizes_Any_Single_Loopback_Entry()
    {
        Assert.True(WinDnsOverride.IsOurMarker(["127.0.0.1"])); // the override survived a crash + reboot with no state file left — snapshotting it would restore DNS to our dead port forever
        Assert.True(WinDnsOverride.IsOurMarker(["127.0.0.54"])); // the marker may be a bind-fallback alias (never 127.0.0.53 — Win11's dnscache stub — but any stale single-loopback list is not worth snapshotting)

        Assert.False(WinDnsOverride.IsOurMarker(null));          // nothing configured (DHCP)
        Assert.False(WinDnsOverride.IsOurMarker([]));            // empty static list
        Assert.False(WinDnsOverride.IsOurMarker(["8.8.8.8"]));   // a real server: the normal case to restore
        Assert.False(WinDnsOverride.IsOurMarker(["127.0.0.1", "8.8.8.8"])); // our marker PLUS something else is not OUR stale state — don't clobber it
    }

    // ---- the multi-adapter upstream capture: deduped union, default-route adapter first -----------------------------
    // CaptureUpstreams has no OS gate of its own any more — both its inputs are seam-dispatched, so the fakes below are
    // the whole story on any platform (the live walk + route table answer the same shape; task 02 pinned that boundary).

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Capture_Upstreams_Unions_Every_Adapter_With_The_Default_Route_First()
    {
        WinDnsOverride.AdapterEnumerationOverride = () =>
        [
            new WinDnsOverride.AdapterDns(6, ["8.8.8.8", "9.9.9.9"]), // a static list — capture reads the EFFECTIVE list: static when set…
            new WinDnsOverride.AdapterDns(7, ["223.5.5.5"]),          // …else the DHCP-assigned one (the incident shape's blind spot, gone)
            new WinDnsOverride.AdapterDns(18, ["1.1.1.1"]),           // the default-route adapter — deliberately NOT first in link order
            new WinDnsOverride.AdapterDns(9, []),                     // no servers anywhere → the filter drops it before the union sees it
        ];
        WinDnsOverride.DefaultRouteIfIndexOverride = () => 18;
        try
        {
            Assert.Equal(Endpoints("1.1.1.1", "8.8.8.8", "9.9.9.9", "223.5.5.5"), WinDnsOverride.CaptureUpstreams()); // default first, then link order, IPv4-only, port 53
        }
        finally { WinDnsOverride.AdapterEnumerationOverride = null; WinDnsOverride.DefaultRouteIfIndexOverride = null; }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Capture_Upstreams_Dedupes_Shared_Servers_And_Survives_A_Missing_Default_Route()
    {
        WinDnsOverride.AdapterEnumerationOverride = () =>
        [
            new WinDnsOverride.AdapterDns(6, ["8.8.8.8", "1.1.1.1"]),
            new WinDnsOverride.AdapterDns(18, ["1.1.1.1"]), // both adapters share 1.1.1.1 — one upstream, forwarded through once
        ];
        WinDnsOverride.DefaultRouteIfIndexOverride = () => null; // offline host: no default route — ordering falls back to pure link order
        try
        {
            Assert.Equal(Endpoints("8.8.8.8", "1.1.1.1"), WinDnsOverride.CaptureUpstreams()); // dedup preserving first-seen order
        }
        finally { WinDnsOverride.AdapterEnumerationOverride = null; WinDnsOverride.DefaultRouteIfIndexOverride = null; }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Capture_Upstreams_Is_Null_Only_When_Nothing_Anywhere_Resolves()
    {
        WinDnsOverride.AdapterEnumerationOverride = () =>
        [
            new WinDnsOverride.AdapterDns(9, []),     // no servers at all…
            new WinDnsOverride.AdapterDns(16, ["::1"]), // …and an IPv6-only list — both drop, nothing survives to union
        ];
        WinDnsOverride.DefaultRouteIfIndexOverride = () => 9;
        try
        {
            Assert.Null(WinDnsOverride.CaptureUpstreams()); // the session then runs zone-only, exactly as before this feature
        }
        finally { WinDnsOverride.AdapterEnumerationOverride = null; WinDnsOverride.DefaultRouteIfIndexOverride = null; }
    }

    private static IReadOnlyList<IPEndPoint> Endpoints(params string[] addresses) =>
        [.. addresses.Select(a => new IPEndPoint(IPAddress.Parse(a), 53))]; // adapter DNS is always port 53 — there is no other option on this platform

    // ---- the write path: Set-DnsClientServerAddress command lines + the exec seam dispatch --------------------------
    // The v1 mechanism (SetCurrentAddressEntries + its hand-built IP_ADDR_STRING chain) is gone — the export does not
    // exist on Windows 11 24H2+. What replaces it is a documented external tool behind ExecOverride: these tests pin the
    // command lines verbatim, then every install/restore test below drives the seam with fakes — no test ever runs the
    // real tool against a real adapter.

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Tool_Commands_Carry_The_Ifindex_The_Whole_List_And_The_Stop_Action()
    {
        // Pinned verbatim: ifindex-keyed (the state file's identifier — restore survives adapter renames, no name quoting),
        // the whole list in ONE call (netsh's set+add chain can leave a list half-written), -ErrorAction Stop so any cmdlet
        // error is terminating and powershell's exit code IS the failure signal, Bypass so script policy can't block it.
        Assert.Equal(
            "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"Set-DnsClientServerAddress -InterfaceIndex 18 -ServerAddresses '127.0.0.1' -ErrorAction Stop\"",
            WinDnsOverride.SetDnsArgs(18, ["127.0.0.1"]));
        Assert.Equal(
            "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"Set-DnsClientServerAddress -InterfaceIndex 6 -ServerAddresses '8.8.8.8','9.9.9.9' -ErrorAction Stop\"",
            WinDnsOverride.SetDnsArgs(6, ["8.8.8.8", "9.9.9.9"])); // list order preserved — the resolver's forward order depends on it
        Assert.Equal(
            "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"Set-DnsClientServerAddress -InterfaceIndex 7 -ResetServerAddresses -ErrorAction Stop\"",
            WinDnsOverride.ResetDnsArgs(7)); // the null-snapshot restore: hand DNS back to DHCP, never write DHCP servers as static
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Write_Dispatches_Set_Vs_Reset_And_Throws_With_The_Tool_Error()
    {
        var calls = new List<(string Exe, string Args)>();
        WinDnsOverride.ExecOverride = (exe, args) => { calls.Add((exe, args)); return new WinDnsOverride.ExecResult(0, ""); };
        try
        {
            WinDnsOverride.SetDnsServers(6, ["8.8.8.8"]);
            WinDnsOverride.SetDnsServers(7, null); // a null snapshot = DHCP-assigned → the reset form…
            WinDnsOverride.SetDnsServers(8, []);   // …and an empty list is the same contract

            Assert.Equal(["powershell.exe", "powershell.exe", "powershell.exe"], [.. calls.Select(c => c.Exe)]);
            Assert.Equal(WinDnsOverride.SetDnsArgs(6, ["8.8.8.8"]), calls[0].Args);
            Assert.Equal(WinDnsOverride.ResetDnsArgs(7), calls[1].Args);
            Assert.Equal(WinDnsOverride.ResetDnsArgs(8), calls[2].Args);
        }
        finally { WinDnsOverride.ExecOverride = null; }

        WinDnsOverride.ExecOverride = (_, _) => new WinDnsOverride.ExecResult(1, "Set-DnsClientServerAddress : The requested operation requires elevation (Run as Administrator).\r\nAt line:1 char:1\r\n+ CategoryInfo : NotSpecified");
        try
        {
            var ex = Assert.Throws<Exception>(() => WinDnsOverride.SetDnsServers(6, ["8.8.8.8"]));
            Assert.Contains("interface index 6", ex.Message);
            Assert.Contains("requires elevation", ex.Message); // the tool's own first line IS the actionable detail — the position/category noise stays out
            Assert.DoesNotContain("CategoryInfo", ex.Message);
        }
        finally { WinDnsOverride.ExecOverride = null; }
    }

    // ---- the #245 tokenizer feeding the REAL exec path (#245: RealExec now runs through the bounded runner's ArgumentList) --
    // Every install/restore test above fakes ExecOverride, so RealExec — and with it SplitCommandLine, which reproduces
    // the old ProcessStartInfo(string) quoting — never runs in CI unless the tokenization is pinned directly. These
    // tests feed the EXACT command lines the production code composes (the same builders the pins above use), so a
    // change to a builder breaks the tokenizer test, and a tokenizer change breaks the contract the builders rely on.

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void SplitCommandLine_Keeps_The_Powershell_Command_Payload_As_One_Argument()
    {
        // The shape SetDnsServers composes for the write: five flag tokens, then the whole -Command payload — embedded
        // single quotes and inner spaces included, boundary quotes stripped — as ONE argument, exactly as the old
        // quoted command-line start passed it to powershell.exe.
        Assert.Equal(
            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command",
             "Set-DnsClientServerAddress -InterfaceIndex 18 -ServerAddresses '8.8.8.8','9.9.9.9' -ErrorAction Stop"],
            WinDnsOverride.SplitCommandLine(WinDnsOverride.SetDnsArgs(18, ["8.8.8.8", "9.9.9.9"])));

        // The reset form (null-snapshot restore): same flag tokens, the payload survives whole.
        Assert.Equal(
            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command",
             "Set-DnsClientServerAddress -InterfaceIndex 7 -ResetServerAddresses -ErrorAction Stop"],
            WinDnsOverride.SplitCommandLine(WinDnsOverride.ResetDnsArgs(7)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void SplitCommandLine_Keeps_The_Quoted_Netsh_Interface_Name_As_One_Argument()
    {
        // The marker-alias line WinResolverBind composes: "Loopback Pseudo-Interface 1" is the whole contract — its
        // spaces must survive inside one argument (netsh takes the friendly name as a single token, boundary quotes stripped).
        Assert.Equal(
            ["interface", "ip", "add", "address", "Loopback Pseudo-Interface 1", "127.0.0.54", "255.255.255.255"],
            WinDnsOverride.SplitCommandLine(WinResolverBind.AddAliasArgs("127.0.0.54")));
        Assert.Equal(
            ["interface", "ip", "delete", "address", "Loopback Pseudo-Interface 1", "127.0.0.54"],
            WinDnsOverride.SplitCommandLine(WinResolverBind.DeleteAliasArgs("127.0.0.54")));
    }

    // Note on deliberately unpinned semantics: the tokenizer treats `\"` and a doubled `""` inside a quoted run the
    // simple toggle way, which differs from CommandLineToArgvW — no command line THIS code emits ever carries an inner
    // double quote (powershell payloads are single-quoted arrays, the netsh name is a fixed unquoted-inside string),
    // so that difference is unreachable from production and stays out of the pinned contract.

    // ---- the ifindex→registry-key mapping: GUID conversion primary, InterfaceIdx scan fallback ----------------------
    // Proven here as the pure resolver composition ("which key path WOULD be opened") — off-Windows there is no HKLM to
    // open; the live ReadDnsServers wires exactly these four functions (seam resolver, existence probe, scan, error).

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Resolved_Guid_Wins_The_Key_Path_And_The_InterfaceIdx_Scan_Never_Runs()
    {
        var scans = 0;
        var path = WinDnsOverride.ResolveAdapterSubKey(18, _ => "{b422da2f-db82-469f-a1e0-c8e80002740e}", _ => true, _ => { scans++; return "{SCANNED}"; });

        Assert.Equal("{b422da2f-db82-469f-a1e0-c8e80002740e}", path); // Interfaces\{GUID} is opened directly…
        Assert.Equal(0, scans);                                       // …and the legacy scan must never run when the primary mapping answered
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Failed_Conversion_Or_A_Missing_Guid_Key_Falls_Back_To_The_InterfaceIdx_Scan()
    {
        // Conversion fails (seam null — the incident-shape precondition) → the scan decides, with the same ifindex.
        Assert.Equal("{SCANNED}", WinDnsOverride.ResolveAdapterSubKey(18, _ => null, _ => throw new InvalidOperationException("a null GUID must not be probed for existence"), idx =>
        {
            Assert.Equal(18u, idx);
            return "{SCANNED}";
        }));

        // Conversion returned a GUID but its key does not exist under Interfaces → the documented fallback still runs.
        Assert.Equal("{SCANNED}", WinDnsOverride.ResolveAdapterSubKey(6, _ => "{GONE}", _ => false, _ => "{SCANNED}"));

        // Neither mapping answers → null: the caller throws today's actionable "no adapter with index N" error.
        Assert.Null(WinDnsOverride.ResolveAdapterSubKey(6, _ => null, _ => false, _ => null));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Guid_Resolver_Seam_Drives_ResolveInterfaceGuid()
    {
        WinDnsOverride.GuidResolverOverride = idx => idx == 42 ? "{SEAM}" : null;
        try
        {
            Assert.Equal("{SEAM}", WinDnsOverride.ResolveInterfaceGuid(42)); // tests drive the primary path off-Windows…
            Assert.Null(WinDnsOverride.ResolveInterfaceGuid(7));             // …and the null that forces the scan fallback
        }
        finally { WinDnsOverride.GuidResolverOverride = null; }
    }

    // ---- the adapter-enumeration seam: faked lists flow through the same pure filter the live walk's output does ----

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Faked_Adapters_Flow_Through_The_Ipv4_Only_Non_Empty_Filter_In_Source_Order()
    {
        WinDnsOverride.AdapterEnumerationOverride = () =>
        [
            new WinDnsOverride.AdapterDns(18, ["10.8.3.33", "fe80::1"]), // an IPv6 entry is dropped — the mesh is IPv4-only
            new WinDnsOverride.AdapterDns(6, []),                        // no servers → the adapter is dropped
            new WinDnsOverride.AdapterDns(50, ["garbage", "8.8.8.8"]),   // an unparseable entry is dropped
            new WinDnsOverride.AdapterDns(16, ["::1"]),                  // an IPv6-only list drops the whole adapter
        ];
        try
        {
            var adapters = WinDnsOverride.EnumerateAdapterDns();

            Assert.Equal([18u, 50u], [.. adapters.Select(a => a.IfIndex)]); // iphlpapi link (source) order preserved, dropped adapters gone
            Assert.Equal(["10.8.3.33"], adapters[0].DnsServers);            // surviving entries keep their order
            Assert.Equal(["8.8.8.8"], adapters[1].DnsServers);
        }
        finally { WinDnsOverride.AdapterEnumerationOverride = null; }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Adapter_Whose_Servers_Are_All_Ipv4_Survives_The_Filter_Untouched()
    {
        WinDnsOverride.AdapterEnumerationOverride = () => [new WinDnsOverride.AdapterDns(12, ["10.10.133.33", "10.8.3.33", "8.8.8.8"])];
        try
        {
            var adapter = Assert.Single(WinDnsOverride.EnumerateAdapterDns());
            Assert.Equal(12u, adapter.IfIndex);
            Assert.Equal(["10.10.133.33", "10.8.3.33", "8.8.8.8"], adapter.DnsServers); // list order = the resolver's forward order later — never re-sorted
        }
        finally { WinDnsOverride.AdapterEnumerationOverride = null; }
    }

    // ---- the multi-adapter install/restore flows: every seam faked, no real adapter, registry, or state path ---------
    // OS-gated early returns: Install/Remove keep their Windows gate (it IS the production contract — off-Windows the
    // refusal-by-name is asserted by WinPlatformTests), so these flows can only run on a Windows host — with the exec
    // seam faked, they change nothing on it either.

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Install_Snapshots_And_Overrides_Every_Dns_Carrying_Adapter_Before_Anything_Changes()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the OS gate is the production contract
        }

        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json");
        var calls = new List<(string Exe, string Args)>();
        var stateExistedBeforeFirstWrite = false;
        WinDnsOverride.AdapterEnumerationOverride = () =>
        [
            new WinDnsOverride.AdapterDns(6, ["8.8.8.8", "9.9.9.9"]), // static…
            new WinDnsOverride.AdapterDns(7, ["223.5.5.5"]),          // …DHCP-only…
            new WinDnsOverride.AdapterDns(18, ["1.1.1.1"]),           // …and the default-route adapter (Install overrides ALL — no egress involved)
            new WinDnsOverride.AdapterDns(9, []),                     // no server list → neither snapshotted nor written
        ];
        WinDnsOverride.StaticServersReadOverride = idx => idx == 6 ? ["8.8.8.8", "9.9.9.9"] : null; // 6 static; 7/18 DHCP-assigned
        WinDnsOverride.ExecOverride = (exe, args) =>
        {
            if (calls.Count == 0)
            {
                stateExistedBeforeFirstWrite = File.Exists(statePath); // the crash-recovery memory must be on disk before the first adapter changes
            }

            calls.Add((exe, args));
            return new WinDnsOverride.ExecResult(0, "");
        };
        try
        {
            WinDnsOverride.Install(53, statePath, IPAddress.Parse("127.0.0.54")); // task 04's bind-fallback marker shape

            Assert.True(stateExistedBeforeFirstWrite);
            Assert.Equal(
                [WinDnsOverride.SetDnsArgs(6, ["127.0.0.54"]), WinDnsOverride.SetDnsArgs(7, ["127.0.0.54"]), WinDnsOverride.SetDnsArgs(18, ["127.0.0.54"])],
                [.. calls.Select(c => c.Args)]); // every server-carrying adapter written the single marker entry, in link order, and nothing else
            Assert.All(calls, c => Assert.Equal("powershell.exe", c.Exe));

            var state = WinDnsOverride.LoadState(statePath);
            Assert.NotNull(state);
            Assert.Equal("127.0.0.54", state!.MarkerIp); // a loopback target other than 127.0.0.1 names the alias teardown must delete (task 04)
            Assert.Equal([6u, 7u, 18u], [.. state.Adapters.Select(a => a.InterfaceIndex)]); // one snapshot per WRITTEN adapter — ifindex 9 got none
            Assert.Equal(["8.8.8.8", "9.9.9.9"], state.Adapters[0].PreviousStaticServers); // the static list, exactly as read
            Assert.Null(state.Adapters[1].PreviousStaticServers); // DHCP-assigned: null — DHCP servers are NEVER written as static
            Assert.Null(state.Adapters[2].PreviousStaticServers);
        }
        finally { WinDnsOverride.AdapterEnumerationOverride = null; WinDnsOverride.StaticServersReadOverride = null; WinDnsOverride.ExecOverride = null; }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Install_Targets_Plain_Loopback_By_Default_And_Records_No_Marker()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json");
        var calls = new List<string>();
        WinDnsOverride.AdapterEnumerationOverride = () => [new WinDnsOverride.AdapterDns(6, ["8.8.8.8"])];
        WinDnsOverride.StaticServersReadOverride = _ => ["8.8.8.8"];
        WinDnsOverride.ExecOverride = (_, args) => { calls.Add(args); return new WinDnsOverride.ExecResult(0, ""); };
        try
        {
            WinDnsOverride.Install(53, statePath); // no target: WinPlatform.SetupDnsRedirect's shape until task 04 wires the marker

            Assert.Equal([WinDnsOverride.SetDnsArgs(6, ["127.0.0.1"])], calls);
            Assert.Null(WinDnsOverride.LoadState(statePath)!.MarkerIp); // plain loopback needs no alias bookkeeping
        }
        finally { WinDnsOverride.AdapterEnumerationOverride = null; WinDnsOverride.StaticServersReadOverride = null; WinDnsOverride.ExecOverride = null; }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Install_Refuses_A_Wrong_Port_And_A_Host_Without_Dns_Carrying_Adapters()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json");

        var ex = Assert.Throws<Exception>(() => WinDnsOverride.Install(15353, statePath));
        Assert.Contains("port 53", ex.Message); // adapter DNS lists carry no port — apps always ask <server>:53
        Assert.False(File.Exists(statePath));   // refused before any state or write

        WinDnsOverride.AdapterEnumerationOverride = () => [];
        WinDnsOverride.ExecOverride = (_, _) => throw new Exception("nothing may be written when no adapter carries DNS");
        try
        {
            var ex2 = Assert.Throws<Exception>(() => WinDnsOverride.Install(53, statePath));
            Assert.Contains("no UP network adapter", ex2.Message); // multi-adapter install needs no default route — but a host with zero DNS-carrying adapters has nothing to redirect
            Assert.False(File.Exists(statePath));
        }
        finally { WinDnsOverride.AdapterEnumerationOverride = null; WinDnsOverride.ExecOverride = null; }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Install_Trusts_Recorded_Snapshots_Over_Live_Values_And_Restores_Stale_Records_First()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json");
        File.WriteAllText(statePath, WinDnsOverride.SerializeState(new WinDnsOverride.State(
            [
                new WinDnsOverride.AdapterSnapshot(6, ["8.8.8.8"]),                                   // a crashed run's record: 6 (still here) + two pending records from a failed Disconnect (#420)
                new WinDnsOverride.AdapterSnapshot(99, ["10.9.9.9"], "{GONE}", RestorePending: true), // {GONE}'s adapter is STILL absent…
                new WinDnsOverride.AdapterSnapshot(98, ["10.8.8.8"], "{BACK}", RestorePending: true), // …while {BACK}'s adapter is back — at a NEW index (18)
            ], MarkerIp: null)));

        var calls = new List<string>();
        var reads = new List<uint>();
        WinDnsOverride.AdapterEnumerationOverride = () =>
        [
            new WinDnsOverride.AdapterDns(6, ["127.0.0.1"]),  // 6's LIVE list is our stale marker (crash + reboot shape)…
            new WinDnsOverride.AdapterDns(18, ["127.0.0.1"]), // …and so is the re-plugged adapter's — the RECORDED list must win over both
            new WinDnsOverride.AdapterDns(20, ["1.1.1.1"]),  // a genuinely new adapter — snapshotted from the live static list
        ];
        WinDnsOverride.IndexResolverOverride = guid => guid == "{BACK}" ? 18u : null; // {GONE} stays unresolvable — the adapter is absent
        WinDnsOverride.GuidResolverOverride = idx => idx == 6 ? "{G6}" : idx == 18 ? "{BACK}" : idx == 20 ? "{G20}" : null;
        WinDnsOverride.StaticServersReadOverride = idx =>
        {
            reads.Add(idx);
            if (idx == 6)
            {
                throw new Exception("the recorded snapshot must win — the live read must never run for a recorded adapter");
            }

            if (idx == 18)
            {
                throw new Exception("the pending record's list must win — the live read is our marker");
            }

            return ["1.1.1.1"]; // 20 is new → snapshotted from the live static list
        };
        WinDnsOverride.ExecOverride = (_, args) => { calls.Add(args); return new WinDnsOverride.ExecResult(0, ""); };
        try
        {
            WinDnsOverride.Install(53, statePath);

            Assert.Equal(
                [WinDnsOverride.SetDnsArgs(6, ["127.0.0.1"]), WinDnsOverride.SetDnsArgs(18, ["127.0.0.1"]), WinDnsOverride.SetDnsArgs(20, ["127.0.0.1"])],
                calls); // every live adapter written the marker — and NO tool call for the still-absent {GONE} record (#420: absent means no PowerShell runs against a stale index)

            Assert.Equal([20u], reads); // recorded adapters never hit the live read — including the pending one whose GUID resolved to 18…
            var state = WinDnsOverride.LoadState(statePath);
            Assert.NotNull(state);
            var six = state!.Adapters.First(a => a.InterfaceIndex == 6);
            Assert.Equal(["8.8.8.8"], six.PreviousStaticServers); // …so the record survived, not the marker
            Assert.Equal("{G6}", six.InterfaceGuid);              // every snapshot carries the adapter's GUID (#420)
            Assert.False(six.RestorePending);
            var back = state.Adapters.First(a => a.InterfaceIndex == 18);
            Assert.Equal(["10.8.8.8"], back.PreviousStaticServers); // the pending record's list became the snapshot — the live value (our marker) never was
            Assert.Equal("{BACK}", back.InterfaceGuid);
            Assert.False(back.RestorePending); // the adapter is live again — the pending flag cleared
            var gone = state.Adapters.First(a => a.InterfaceGuid == "{GONE}");
            Assert.True(gone.RestorePending); // #420: the still-absent pending record STAYS pending in the fresh state…
            Assert.Equal(["10.9.9.9"], gone.PreviousStaticServers);
            Assert.Equal(["1.1.1.1"], state.Adapters.First(a => a.InterfaceIndex == 20).PreviousStaticServers);
            Assert.Null(state.MarkerIp);
        }
        finally
        {
            WinDnsOverride.AdapterEnumerationOverride = null; WinDnsOverride.StaticServersReadOverride = null; WinDnsOverride.ExecOverride = null;
            WinDnsOverride.IndexResolverOverride = null; WinDnsOverride.GuidResolverOverride = null;
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Stale_Marker_Without_A_Record_Snapshots_As_Dhcp_Assigned()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json"); // no state file: a crash + reboot left the override with no memory
        WinDnsOverride.AdapterEnumerationOverride = () => [new WinDnsOverride.AdapterDns(6, ["127.0.0.1"])];
        WinDnsOverride.StaticServersReadOverride = _ => ["127.0.0.1"]; // the live static list IS our marker
        WinDnsOverride.ExecOverride = (_, _) => new WinDnsOverride.ExecResult(0, "");
        try
        {
            WinDnsOverride.Install(53, statePath);

            Assert.Null(WinDnsOverride.LoadState(statePath)!.Adapters.Single().PreviousStaticServers); // documented degradation: restore falls back to DHCP — beats pointing DNS at our dead port forever
        }
        finally { WinDnsOverride.AdapterEnumerationOverride = null; WinDnsOverride.StaticServersReadOverride = null; WinDnsOverride.ExecOverride = null; }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Remove_Replays_Every_Snapshot_And_Deletes_A_Recorded_Marker_Alias()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json");
        File.WriteAllText(statePath, WinDnsOverride.SerializeState(new WinDnsOverride.State(
            [new WinDnsOverride.AdapterSnapshot(6, ["8.8.8.8", "9.9.9.9"]), new WinDnsOverride.AdapterSnapshot(7, null), new WinDnsOverride.AdapterSnapshot(18, ["1.1.1.1"])],
            "127.0.0.54")));

        var calls = new List<(string Exe, string Args)>();
        WinDnsOverride.ExecOverride = (exe, args) => { calls.Add((exe, args)); return new WinDnsOverride.ExecResult(0, ""); };
        try
        {
            WinDnsOverride.Remove(statePath);

            Assert.Equal(
                [WinDnsOverride.SetDnsArgs(6, ["8.8.8.8", "9.9.9.9"]), WinDnsOverride.ResetDnsArgs(7), WinDnsOverride.SetDnsArgs(18, ["1.1.1.1"]), WinResolverBind.DeleteAliasArgs("127.0.0.54")],
                [.. calls.Select(c => c.Args)]); // adapter restores first, THEN the marker alias delete (nothing points at it while it goes)
            Assert.Equal(["powershell.exe", "powershell.exe", "powershell.exe", "netsh.exe"], [.. calls.Select(c => c.Exe)]);
            Assert.False(File.Exists(statePath)); // the record is deleted — never leave one pointing at nothing
        }
        finally { WinDnsOverride.ExecOverride = null; }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Remove_Without_A_Marker_Ip_Never_Touches_Netsh()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json");
        File.WriteAllText(statePath, WinDnsOverride.SerializeState(new WinDnsOverride.State(
            [new WinDnsOverride.AdapterSnapshot(6, ["8.8.8.8"])], MarkerIp: null))); // plain 127.0.0.1 bind

        var calls = new List<(string Exe, string Args)>();
        WinDnsOverride.ExecOverride = (exe, args) => { calls.Add((exe, args)); return new WinDnsOverride.ExecResult(0, ""); };
        try
        {
            WinDnsOverride.Remove(statePath);

            Assert.Single(calls);
            Assert.Equal("powershell.exe", calls[0].Exe); // only the adapter restore — no netsh
            Assert.False(File.Exists(statePath));
        }
        finally { WinDnsOverride.ExecOverride = null; }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Remove_Keeps_A_Failed_Restore_Pending()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the OS gate is the production contract
        }

        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json");
        File.WriteAllText(statePath, WinDnsOverride.SerializeState(new WinDnsOverride.State(
            [new WinDnsOverride.AdapterSnapshot(6, ["8.8.8.8"], "{A}"), new WinDnsOverride.AdapterSnapshot(7, ["9.9.9.9"], "{B}")],
            "127.0.0.54")));

        WinDnsOverride.IndexResolverOverride = guid => guid == "{A}" ? 16u : guid == "{B}" ? 17u : null; // both adapters back — at NEW indices; the GUID is the identity
        var calls = new List<(string Exe, string Args)>();
        var logged = new List<(LogLevel Level, string Message)>();
        RuntimeHelpers.RunClassConstructor(typeof(WinPlatform).TypeHandle); // the #420 log wiring runs once per process — force it before the capture below, or a parallel WinPlatform test could rewire LogSink mid-test
        WinDnsOverride.LogSink = (level, message) => logged.Add((level, message));
        WinDnsOverride.ExecOverride = (exe, args) =>
        {
            calls.Add((exe, args));
            return args.Contains("-InterfaceIndex 17") ? new WinDnsOverride.ExecResult(1, "scripted failure") : new WinDnsOverride.ExecResult(0, "");
        };
        try
        {
            WinDnsOverride.Remove(statePath); // teardown's contract: never throws, whatever the tool says

            Assert.Equal(
                [WinDnsOverride.SetDnsArgs(16, ["8.8.8.8"]), WinDnsOverride.SetDnsArgs(17, ["9.9.9.9"]), WinResolverBind.DeleteAliasArgs("127.0.0.54")],
                [.. calls.Select(c => c.Args)]); // the other adapter restored at its CURRENT index, the failed one attempted, the alias still deleted after the restores

            var state = WinDnsOverride.LoadState(statePath); // #420: the failed restore STAYS — the record is the only memory of the original list
            Assert.NotNull(state);
            var pending = Assert.Single(state!.Adapters);
            Assert.Equal(7u, pending.InterfaceIndex);
            Assert.Equal("{B}", pending.InterfaceGuid);
            Assert.Equal(["9.9.9.9"], pending.PreviousStaticServers);
            Assert.True(pending.RestorePending);
            Assert.Null(state.MarkerIp); // the alias is gone — a pending record must not name a resolver that is gone
            Assert.Contains(logged, l => l.Level == LogLevel.Warn && l.Message == "dns: adapter {B} absent — DNS restore pending");
        }
        finally
        {
            WinDnsOverride.IndexResolverOverride = null; WinDnsOverride.ExecOverride = null; WinDnsOverride.LogSink = null;
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Retry_Restores_Pending_Adapters_By_Guid_And_Leaves_Live_Overrides()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the OS gate is the production contract
        }

        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json");
        RuntimeHelpers.RunClassConstructor(typeof(WinPlatform).TypeHandle); // the #420 log wiring runs once per process — force it before the capture below, or a parallel WinPlatform test could rewire LogSink mid-test
        var logged = new List<(LogLevel Level, string Message)>();
        WinDnsOverride.LogSink = (level, message) => logged.Add((level, message));

        // A pending record whose adapter is BACK (at a different index) + a live record of a running session
        File.WriteAllText(statePath, WinDnsOverride.SerializeState(new WinDnsOverride.State(
            [
                new WinDnsOverride.AdapterSnapshot(99, ["10.9.9.9"], "{P}", RestorePending: true), // absent at Disconnect — back now at index 20
                new WinDnsOverride.AdapterSnapshot(6, ["8.8.8.8"], "{L}", RestorePending: false), // a LIVE record — the retry must never touch it
            ], MarkerIp: null)));
        WinDnsOverride.IndexResolverOverride = guid => guid == "{P}" ? 20u : null;
        var calls = new List<string>();
        WinDnsOverride.ExecOverride = (_, args) => { calls.Add(args); return new WinDnsOverride.ExecResult(0, ""); };
        try
        {
            WinDnsOverride.RetryPendingRestores(statePath);

            Assert.Equal([WinDnsOverride.SetDnsArgs(20, ["10.9.9.9"])], calls); // the pending record restored at its CURRENT index by GUID — the live record (6) never touched
            Assert.Contains(logged, l => l.Level == LogLevel.Info && l.Message == "dns: adapter {P} restored");
            var state = WinDnsOverride.LoadState(statePath);
            var live = Assert.Single(state!.Adapters); // the file stands with the live record only — a running session keeps its recovery memory
            Assert.Equal(6u, live.InterfaceIndex);
            Assert.Equal(["8.8.8.8"], live.PreviousStaticServers);
            Assert.False(live.RestorePending);
        }
        finally
        {
            WinDnsOverride.IndexResolverOverride = null; WinDnsOverride.ExecOverride = null; WinDnsOverride.LogSink = null;
        }

        // A pending record whose adapter is STILL absent: the retry lands nothing, runs no tool, rewrites nothing
        calls.Clear();
        File.WriteAllText(statePath, WinDnsOverride.SerializeState(new WinDnsOverride.State(
            [new WinDnsOverride.AdapterSnapshot(98, ["10.8.8.8"], "{ABSENT}", RestorePending: true)], MarkerIp: null)));
        WinDnsOverride.IndexResolverOverride = _ => null;
        WinDnsOverride.ExecOverride = (_, args) => { calls.Add(args); return new WinDnsOverride.ExecResult(0, ""); };
        try
        {
            WinDnsOverride.RetryPendingRestores(statePath);

            Assert.Empty(calls); // absent means no PowerShell runs at all (#420: no tool call against a stale index)
            Assert.True(Assert.Single(WinDnsOverride.LoadState(statePath)!.Adapters).RestorePending); // the record stands, flagged
        }
        finally
        {
            WinDnsOverride.IndexResolverOverride = null; WinDnsOverride.ExecOverride = null;
        }

        // Nothing pending (and nothing live) stands any more → the file is deleted
        File.WriteAllText(statePath, WinDnsOverride.SerializeState(new WinDnsOverride.State(
            [new WinDnsOverride.AdapterSnapshot(97, ["10.7.7.7"], "{G}", RestorePending: true)], MarkerIp: null)));
        WinDnsOverride.IndexResolverOverride = guid => guid == "{G}" ? 21u : null;
        WinDnsOverride.ExecOverride = (_, args) => { calls.Add(args); return new WinDnsOverride.ExecResult(0, ""); };
        try
        {
            WinDnsOverride.RetryPendingRestores(statePath);

            Assert.Equal([WinDnsOverride.SetDnsArgs(21, ["10.7.7.7"])], calls);
            Assert.False(File.Exists(statePath)); // the file goes once nothing is pending
        }
        finally
        {
            WinDnsOverride.IndexResolverOverride = null; WinDnsOverride.ExecOverride = null;
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Legacy_Index_Only_Records_Still_Restore()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the OS gate is the production contract
        }

        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json");
        File.WriteAllText(statePath, """{"Adapters":[{"InterfaceIndex":6,"PreviousStaticServers":["8.8.8.8"]}],"MarkerIp":null}"""); // the pre-#420 shape — no InterfaceGuid, no RestorePending

        var calls = new List<string>();
        WinDnsOverride.ExecOverride = (_, args) => { calls.Add(args); return new WinDnsOverride.ExecResult(0, ""); };
        try
        {
            WinDnsOverride.Remove(statePath);

            Assert.Equal([WinDnsOverride.SetDnsArgs(6, ["8.8.8.8"])], calls); // a legacy record restores by its STORED index — no GUID resolution runs (and none can)
            Assert.False(File.Exists(statePath)); // the restore landed — the file goes, as before
        }
        finally { WinDnsOverride.ExecOverride = null; }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void LoadState_Defaults_The_Guid_And_Pending_Fields_For_Legacy_Files()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "legacy.json");
        File.WriteAllText(path, """{"Adapters":[{"InterfaceIndex":6,"PreviousStaticServers":["8.8.8.8"]}],"MarkerIp":null}"""); // the pre-#420 shape

        var loaded = WinDnsOverride.LoadState(path);

        Assert.NotNull(loaded);
        var adapter = Assert.Single(loaded!.Adapters);
        Assert.Null(adapter.InterfaceGuid);    // additive JSON — older files load with null/false…
        Assert.False(adapter.RestorePending); // …exactly as the issue's scope promises
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Failed_Adapter_Write_Rolls_Back_This_Runs_Writes_And_Rethrows_The_First_Error()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json");
        var calls = new List<string>();
        WinDnsOverride.AdapterEnumerationOverride = () => [new WinDnsOverride.AdapterDns(6, ["8.8.8.8"]), new WinDnsOverride.AdapterDns(18, ["1.1.1.1"])];
        WinDnsOverride.StaticServersReadOverride = idx => idx == 6 ? ["8.8.8.8"] : null; // 6 static, 18 DHCP
        WinDnsOverride.ExecOverride = (_, args) =>
        {
            calls.Add(args);
            return args.Contains("-InterfaceIndex 18 -ServerAddresses") ? new WinDnsOverride.ExecResult(1, "scripted failure") : new WinDnsOverride.ExecResult(0, "");
        };
        try
        {
            var ex = Assert.Throws<Exception>(() => WinDnsOverride.Install(53, statePath));
            Assert.Contains("scripted failure", ex.Message); // the FIRST error propagates verbatim — its message is the actionable diagnosis

            Assert.Equal(
                [WinDnsOverride.SetDnsArgs(6, ["127.0.0.1"]), WinDnsOverride.SetDnsArgs(18, ["127.0.0.1"]), WinDnsOverride.SetDnsArgs(6, ["8.8.8.8"])],
                calls); // 6 written, 18 failed → 6 quiet-restored to its original list; 18 was never written so there is nothing to roll back

            Assert.True(File.Exists(statePath)); // deliberately kept: had the rollback itself failed, cleanup-routing must still have the originals
        }
        finally { WinDnsOverride.AdapterEnumerationOverride = null; WinDnsOverride.StaticServersReadOverride = null; WinDnsOverride.ExecOverride = null; }
    }

    // Marshalled mirrors vs iptypes.h (x64/arm64), cross-checked against a live GetAdaptersAddresses dump on a Windows
    // host. A drift here silently misreads IfIndex/OperStatus/the DNS chain — pinned exactly like WinNetConfigTests' rows.
    // The addresses mirror is a PREFIX of the native struct (which continues past OperStatus): its sizeof is the raw
    // 108 bytes rounded up to pointer alignment (8), not a native-struct size.
    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(typeof(WinDnsOverride.IpAdapterAddressesPrefix), 112)]
    [InlineData(typeof(WinDnsOverride.IpAdapterDnsServerAddress), 32)]
    public void Adapter_Enumeration_Mirrors_Marshal_To_The_Native_Size(Type row, int size) =>
        Assert.Equal(size, Marshal.SizeOf(row));

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(typeof(WinDnsOverride.IpAdapterAddressesPrefix), "IfIndex", 4)]
    [InlineData(typeof(WinDnsOverride.IpAdapterAddressesPrefix), "Next", 8)]
    [InlineData(typeof(WinDnsOverride.IpAdapterAddressesPrefix), "FirstDnsServerAddress", 48)]
    [InlineData(typeof(WinDnsOverride.IpAdapterAddressesPrefix), "OperStatus", 104)]
    [InlineData(typeof(WinDnsOverride.IpAdapterDnsServerAddress), "Next", 8)]
    [InlineData(typeof(WinDnsOverride.IpAdapterDnsServerAddress), "Sockaddr", 16)]
    public void Adapter_Enumeration_Fields_Sit_At_The_Native_Offsets(Type row, string field, int offset) =>
        Assert.Equal(offset, (int)Marshal.OffsetOf(row, field));

    // ---- WinResolverBind: the :53 bind-fallback chain + the marker alias (task 04) --------------------------------
    // Both seams faked (BindProbeOverride + ExecOverride): no test binds :53, runs netsh, or depends on this machine's
    // port owners. No OS gate either — the chain is OS-neutral composition over the two seams (production callers gate
    // on Windows; the live probe is a plain UDP socket bind).

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Bind_Chain_Picks_Plain_Loopback_When_The_Port_Is_Free_And_Never_Touches_Netsh()
    {
        var probes = new List<string>();
        WinResolverBind.BindProbeOverride = (ep, reuse) => { probes.Add($"{ep} {(reuse ? "reuse" : "plain")}"); return !reuse; }; // the plain loopback bind wins immediately
        WinDnsOverride.ExecOverride = (_, _) => throw new Exception("netsh must never run when plain :53 is free");
        try
        {
            var selection = WinResolverBind.Select();

            Assert.Equal(IPAddress.Loopback, selection.Address);
            Assert.False(selection.IsMarkerAlias);
            Assert.False(selection.ReuseAddress);
            Assert.Equal(["127.0.0.1:53 plain"], probes); // one probe, the first chain step — nothing else tried
        }
        finally { WinResolverBind.BindProbeOverride = null; WinDnsOverride.ExecOverride = null; }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Bind_Chain_Picks_The_Reuse_Bind_When_The_Plain_Bind_Loses()
    {
        WinResolverBind.BindProbeOverride = (_, reuse) => reuse; // the ICS shape: a wildcard holder refuses the plain bind but tolerates a specific-address reuse bind
        WinDnsOverride.ExecOverride = (_, _) => throw new Exception("netsh must never run for a loopback-address selection");
        try
        {
            var selection = WinResolverBind.Select();

            Assert.Equal(IPAddress.Loopback, selection.Address);
            Assert.False(selection.IsMarkerAlias);
            Assert.True(selection.ReuseAddress); // DnsServer must apply SO_REUSEADDR too, or the real bind fails where the probe succeeded
        }
        finally { WinResolverBind.BindProbeOverride = null; WinDnsOverride.ExecOverride = null; }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Bind_Chain_Takes_The_First_Marker_Alias_Only_After_Both_Loopback_Binds_Lose_Add_Before_Probe()
    {
        var events = new List<string>();
        WinResolverBind.BindProbeOverride = (ep, reuse) =>
        {
            events.Add($"probe {ep} {(reuse ? "reuse" : "plain")}");
            return ep.Address.Equals(IPAddress.Parse("127.0.0.54")) && !reuse; // only the first candidate's plain bind wins
        };
        WinDnsOverride.ExecOverride = (exe, args) => { events.Add($"{exe} {args}"); return new WinDnsOverride.ExecResult(0, ""); };
        try
        {
            var selection = WinResolverBind.Select();

            Assert.Equal(IPAddress.Parse("127.0.0.54"), selection.Address);
            Assert.True(selection.IsMarkerAlias);
            Assert.False(selection.ReuseAddress);
            Assert.Equal(
                [
                    "probe 127.0.0.1:53 plain",
                    "probe 127.0.0.1:53 reuse",
                    $"netsh.exe {WinResolverBind.AddAliasArgs("127.0.0.54")}", // the alias add runs BEFORE that candidate's probe…
                    "probe 127.0.0.54:53 plain",
                ],
                events); // …and no other candidate is touched: the chain stops at the first working address
            Assert.DoesNotContain(events, e => e.Contains("127.0.0.53") || e.Contains("delete")); // never the dnscache stub address, never a delete — Select only adds
        }
        finally { WinResolverBind.BindProbeOverride = null; WinDnsOverride.ExecOverride = null; }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Bind_Chain_Skips_A_Candidate_Whose_Alias_Add_Fails_And_Tries_The_Next_In_Order()
    {
        var events = new List<string>();
        WinResolverBind.BindProbeOverride = (ep, reuse) =>
        {
            events.Add($"probe {ep} {(reuse ? "reuse" : "plain")}");
            return ep.Address.Equals(IPAddress.Parse("127.0.0.55")) && reuse; // .55 wins, and only with reuse
        };
        WinDnsOverride.ExecOverride = (exe, args) =>
        {
            events.Add($"{exe} {args}");
            var ip = WinResolverBind.MarkerCandidates.First(c => args.Contains(c.ToString())).ToString();
            return ip == "127.0.0.54"
                ? new WinDnsOverride.ExecResult(1, "The requested operation requires elevation (Run as administrator).") // a hard failure → skip the candidate WITHOUT probing it
                : new WinDnsOverride.ExecResult(0, "");
        };
        try
        {
            var selection = WinResolverBind.Select();

            Assert.Equal(IPAddress.Parse("127.0.0.55"), selection.Address);
            Assert.True(selection.IsMarkerAlias);
            Assert.True(selection.ReuseAddress); // the reuse flag travels with the selection — DnsServer binds the same way
            Assert.Equal(
                [
                    "probe 127.0.0.1:53 plain",
                    "probe 127.0.0.1:53 reuse",
                    $"netsh.exe {WinResolverBind.AddAliasArgs("127.0.0.54")}", // add fails → no probe of .54 at all…
                    $"netsh.exe {WinResolverBind.AddAliasArgs("127.0.0.55")}", // …straight to the next candidate
                    "probe 127.0.0.55:53 plain",
                    "probe 127.0.0.55:53 reuse",
                ],
                events);
        }
        finally { WinResolverBind.BindProbeOverride = null; WinDnsOverride.ExecOverride = null; }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Already_Assigned_Alias_Is_Success_And_Schedules_No_Delete()
    {
        var events = new List<string>();
        WinResolverBind.BindProbeOverride = (ep, reuse) => !reuse && ep.Address.Equals(IPAddress.Parse("127.0.0.54")); // loopback steps lose; .54 plain wins
        WinDnsOverride.ExecOverride = (exe, args) =>
        {
            events.Add($"{exe} {args}");
            return new WinDnsOverride.ExecResult(1, "The object already exists."); // a crashed run left the alias — the idempotent answer
        };
        try
        {
            var selection = WinResolverBind.Select();

            Assert.Equal(IPAddress.Parse("127.0.0.54"), selection.Address); // no throw, no skip: already-assigned IS success…
            Assert.True(selection.IsMarkerAlias);
            Assert.DoesNotContain(events, e => e.Contains("delete")); // …and Select never deletes — the teardown delete is keyed off the state file's MarkerIp, which Install (not Select) records
            var add = Assert.Single(events); // exactly one add call (probes are not recorded here), despite its non-zero exit
            Assert.Equal($"netsh.exe {WinResolverBind.AddAliasArgs("127.0.0.54")}", add);
        }
        finally { WinResolverBind.BindProbeOverride = null; WinDnsOverride.ExecOverride = null; }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Every_Attempt_Failing_Throws_With_The_Attempts_Listed_And_No_Dnscache_Stub()
    {
        WinResolverBind.BindProbeOverride = (_, _) => false;                       // every bind loses…
        WinDnsOverride.ExecOverride = (_, _) => new WinDnsOverride.ExecResult(0, ""); // …while every alias add succeeds, so all five candidates reach their probes
        try
        {
            var ex = Assert.Throws<Exception>(() => WinResolverBind.Select());

            Assert.Contains("127.0.0.1:53 plain bind", ex.Message);
            Assert.Contains("127.0.0.1:53 SO_REUSEADDR", ex.Message);
            foreach (var candidate in WinResolverBind.MarkerCandidates)
            {
                Assert.Contains($"{candidate}:53", ex.Message); // every candidate's attempt is listed — the message IS the diagnosis
            }

            Assert.DoesNotContain("127.0.0.53", ex.Message); // the dnscache stub is never tried, so it is never listed
        }
        finally { WinResolverBind.BindProbeOverride = null; WinDnsOverride.ExecOverride = null; }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Already_Assigned_Matching_Covers_The_Known_Netsh_Answers_And_Rejects_Real_Failures()
    {
        Assert.True(WinResolverBind.IsAlreadyAssigned("The object already exists."));       // netsh's duplicate-object answer
        Assert.True(WinResolverBind.IsAlreadyAssigned("The address is already assigned.")); // the address-conflict phrasing
        Assert.True(WinResolverBind.IsAlreadyAssigned("Объект уже существует."));           // a Russian-locale netsh (localized output — a known incident-host shape)
        Assert.True(WinResolverBind.IsAlreadyAssigned("OBJECT ALREADY EXISTS"));            // case-insensitive

        Assert.False(WinResolverBind.IsAlreadyAssigned("The requested operation requires elevation (Run as administrator)."));
        Assert.False(WinResolverBind.IsAlreadyAssigned("There are no active interfaces with the specified name.")); // a localized-name mismatch reads as a hard failure — the chain throws loudly with this text
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Marker_Netsh_Command_Lines_Are_Pinned_Verbatim()
    {
        Assert.Equal("interface ip add address \"Loopback Pseudo-Interface 1\" 127.0.0.54 255.255.255.255", WinResolverBind.AddAliasArgs("127.0.0.54"));
        Assert.Equal("interface ip delete address \"Loopback Pseudo-Interface 1\" 127.0.0.54", WinResolverBind.DeleteAliasArgs("127.0.0.54"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void RemoveMarker_Runs_The_Netsh_Delete_Best_Effort_And_Never_Throws()
    {
        var calls = new List<(string Exe, string Args)>();
        WinDnsOverride.ExecOverride = (exe, args) => { calls.Add((exe, args)); return new WinDnsOverride.ExecResult(1, "scripted failure"); };
        try
        {
            WinResolverBind.RemoveMarker(IPAddress.Parse("127.0.0.54")); // a failing delete is silence — teardown must never fail on an alias

            var call = Assert.Single(calls);
            Assert.Equal("netsh.exe", call.Exe);
            Assert.Equal(WinResolverBind.DeleteAliasArgs("127.0.0.54"), call.Args);
        }
        finally { WinDnsOverride.ExecOverride = null; }

        WinDnsOverride.ExecOverride = (_, _) => throw new Exception("scripted seam failure");
        try
        {
            WinResolverBind.RemoveMarker(IPAddress.Parse("127.0.0.54")); // even a THROWING seam stays inside the best-effort contract
        }
        finally { WinDnsOverride.ExecOverride = null; }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Marker_Candidates_Are_The_Five_Aliases_Around_The_Dnscache_Stub()
    {
        Assert.Equal(["127.0.0.54", "127.0.0.55", "127.0.0.56", "127.0.0.57", "127.0.0.58"], [.. WinResolverBind.MarkerCandidates.Select(c => c.ToString())]); // attempt order pinned — and 127.0.0.53 (Win11's dnscache stub) is NOT among them
    }
}
