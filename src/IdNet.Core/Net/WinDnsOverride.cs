using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32;

namespace IdNet.Core.Net;

/// <summary>The Windows form of system-DNS redirection (plan desktop-platform-parity, extended by plan
/// windows-exit-rules-dns-observation): while per-domain exit routing is active, EVERY UP adapter that carries a DNS
/// server list gets that list pointed at this host's local resolver — the Windows DNS Client queries all adapters'
/// lists in parallel, so a single-adapter override lets unobserved answers race past the IP→domain map. No kernel-mode
/// code: reads are documented IP Helper calls (the ifindex→GUID conversion, <c>GetAdaptersAddresses</c>) plus registry
/// reads; the WRITE runs a documented external tool behind an injectable exec seam — powershell's
/// <c>Set-DnsClientServerAddress</c> (DnsClient module) — picked over netsh because it keys by interface INDEX (the
/// identifier the state file persists: restore survives adapter renames and needs no friendly-name quoting surface at
/// all) and writes/resets the whole list in one atomic call (netsh's set+add chain can leave a list half-written).
/// The v1 write path is gone: its undocumented iphlpapi export (<c>SetCurrentAddressEntries</c>) does not exist on
/// Windows 11 24H2+.
/// <para/>
/// An interface's DNS server list has NO per-server port — apps always ask &lt;server&gt;:53 — so this override can only
/// target loopback port 53 (the elevated client binds its resolver there while the override is live).
/// <para/>
/// Snapshot + restore is exact and crash-safe: every overridden adapter's previous STATIC list (null = DHCP-assigned —
/// DHCP servers are never written as static) is persisted to a state file BEFORE anything is changed; teardown and
/// <c>cleanup-routing</c> restore from it (static list re-set, or the adapter reset to DHCP source). A per-adapter
/// write failure during install quiet-restores every adapter already written in that run and rethrows the first error —
/// all-or-nothing. The pure parts (state shape, marker detection, upstream union, tool command lines) are testable
/// off-Windows; the install/remove flows keep their Windows gate (it IS the contract) but run entirely on seams when
/// tested — no test ever touches a real adapter. Execution needs elevation (the client already is — the tool child
/// inherits this process's token).</summary>
public static class WinDnsOverride
{
    /// <summary>The only port this override can target: adapter DNS entries carry no port field.</summary>
    public const int OverridePort = 53;

    private const string TcpipParametersPath = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters"; // per-adapter keys live under \Interfaces\<GUID>

    private const ushort AfInet = 2;              // AF_INET — the mesh is IPv4-only (same constant as WinNetConfig)
    private const int IfOperStatusUp = 1;         // IF_OPER_STATUS.Up (ifdef.h) — only UP adapters are capture/override surface
    private const uint ErrorBufferOverflow = 111; // GetAdaptersAddresses' sizing answer: "buffer too small — here is the size you need"

    /// <summary>The crash-recovery memory of an active override: one snapshot per overridden adapter (which interface it was
    /// and what its STATIC DNS server list WAS — null = DHCP-assigned, nothing static to restore) plus the loopback marker
    /// address when the resolver bound one instead of plain 127.0.0.1. Strings only — the same on-disk discipline as
    /// LocalExitRouter's state file.</summary>
    internal sealed record State(List<AdapterSnapshot> Adapters, string? MarkerIp);

    /// <summary>One adapter's entry in the state file: interface index + previous static server list (null = DHCP-assigned).</summary>
    internal sealed record AdapterSnapshot(uint InterfaceIndex, IReadOnlyList<string>? PreviousStaticServers);

    /// <summary>The v1 flat record ({InterfaceIndex, PreviousServers}, one adapter, no marker) — kept only so <see cref="LoadState"/>
    /// can read a state file written by an older build and migrate it to a one-adapter list.</summary>
    private sealed record LegacyState(uint InterfaceIndex, IReadOnlyList<string>? PreviousServers);

    /// <summary>One adapter's live DNS shape as the enumeration seam hands it over: ifindex + server strings in list order.</summary>
    internal readonly record struct AdapterDns(uint IfIndex, IReadOnlyList<string> DnsServers);

    /// <summary>Test hook: replaces the ifindex→GUID conversion (null in production, where the documented IP Helper
    /// conversion below runs) so fakes drive the primary registry-key path — and the null that forces the InterfaceIdx
    /// scan fallback — off-Windows. Same posture as SystemNameservers.UpstreamSourceOverride.</summary>
    internal static Func<uint, string?>? GuidResolverOverride;

    /// <summary>Test hook: replaces the GetAdaptersAddresses walk (null in production). The production contract: one entry
    /// per UP IPv4 adapter that carries a DNS server list, in iphlpapi link order — fakes arrive pre-shaped the same and
    /// both paths flow through the same pure filter (<see cref="KeepIpv4DnsCarrying"/>).</summary>
    internal static Func<IReadOnlyList<AdapterDns>>? AdapterEnumerationOverride;

    /// <summary>Test hook: replaces the live STATIC-list registry read (null in production, where the
    /// <c>Tcpip\Parameters\Interfaces</c> walk below answers) so install tests script the previous lists a fresh snapshot
    /// records without this machine's HKLM. Same posture as <see cref="GuidResolverOverride"/>.</summary>
    internal static Func<uint, IReadOnlyList<string>?>? StaticServersReadOverride;

    /// <summary>Test hook: replaces the default-route ifindex resolution (null in production, where
    /// <see cref="WinNetConfig.DefaultRouteEgress"/> answers). Ordering-only input for the upstream capture — null means
    /// "no default route" and the union falls back to pure link order.</summary>
    internal static Func<uint?>? DefaultRouteIfIndexOverride;

    /// <summary>One external-tool call's answer: the process exit code + its combined output (the failure text the
    /// actionable error is composed from).</summary>
    internal readonly record struct ExecResult(int ExitCode, string Output);

    /// <summary>Test hook: replaces the external-tool run (null in production, where the child process below runs —
    /// elevated exactly as far as this process is: the client is elevated and children inherit its token). Fakes record
    /// invocations and script results, so install/restore tests never touch a real adapter. The marker-alias netsh calls
    /// (task 04 of plan windows-exit-rules-dns-observation) dispatch through the same seam.</summary>
    internal static Func<string, string, ExecResult>? ExecOverride;

    // ---- pure / testable off-Windows ---------------------------------------------------------------

    /// <summary>Split a space-separated REG_SZ server list (the <c>DhcpNameServer</c> shape, and the stray single-string
    /// <c>NameServer</c> shape some tools write) into servers; tolerant of leading/trailing/repeated whitespace.
    /// Null or empty (whitespace included) → null — absence means "DHCP-assigned", not "empty static list".</summary>
    internal static IReadOnlyList<string>? ParseServerList(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length > 0 ? [.. parts] : null;
    }

    /// <summary>The JSON shape of the state file (atomic temp+rename at write time — a crash never leaves half a file).</summary>
    internal static string SerializeState(State s) => JsonSerializer.Serialize(s);

    /// <summary>Load + validate the state file; null when absent or corrupt (a corrupt file means "nothing to restore" —
    /// it is deleted by the caller either way, like LocalExitRouter's cleanup). A v1 flat record is migrated to a
    /// one-adapter list; a zeroed interface index — old or new shape — invalidates the whole record.</summary>
    internal static State? LoadState(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var json = File.ReadAllText(path);
            var s = JsonSerializer.Deserialize<State>(json);
            if (s?.Adapters is { } adapters)
            {
                // A zeroed interface index is not a real adapter — treat the record as unusable rather than restore into "interface 0".
                return adapters.All(a => a is { InterfaceIndex: > 0 }) ? s : null;
            }

            var legacy = JsonSerializer.Deserialize<LegacyState>(json); // no "Adapters" property = the old flat shape
            return legacy is { InterfaceIndex: > 0 } ? new State([new AdapterSnapshot(legacy.InterfaceIndex, legacy.PreviousServers)], null) : null;
        }
        catch { return null; }
    }

    /// <summary>True when a live DNS server list IS our own stale marker — a single loopback entry (plain 127.0.0.1, or a
    /// 127.0.0.5x alias from the bind-fallback chain; never 127.0.0.53, Win11's dnscache stub, which we never bind) — the
    /// case after a crash + reboot with the override still in place and no state file left to trust: snapshotting it would
    /// make "restore" point DNS at this host's dead resolver forever. Any stale single-loopback list is not worth snapshotting.</summary>
    internal static bool IsOurMarker(IReadOnlyList<string>? servers) =>
        servers is { Count: 1 } && IPAddress.TryParse(servers[0], out var ip) && IPAddress.IsLoopback(ip);

    /// <summary>Which subkey of <c>Tcpip\Parameters\Interfaces</c> holds one adapter's DNS values — pure composition
    /// (testable off-Windows; the "which key path would be opened" string IS the seam boundary): the resolved GUID wins
    /// when its key exists — the primary mapping is the documented IP Helper ifindex→LUID→GUID conversion — else the
    /// legacy <c>InterfaceIdx</c> DWORD scan runs (documented fallback for hosts where the conversion fails or the GUID
    /// key does not exist). Null = neither mapping found anything → the caller throws the actionable no-adapter error.</summary>
    internal static string? ResolveAdapterSubKey(uint interfaceIndex, Func<uint, string?> guidResolver, Func<string, bool> guidKeyExists, Func<uint, string?> interfaceIdxScan)
    {
        if (guidResolver(interfaceIndex) is { } guid && guidKeyExists(guid))
        {
            return guid; // Interfaces\{GUID} directly — the InterfaceIdx scan never runs
        }

        return interfaceIdxScan(interfaceIndex);
    }

    /// <summary>The adapters the multi-adapter surface may touch: per adapter keep only the parseable IPv4 server strings
    /// (the mesh is IPv4-only — an AAAA entry would break the direct-UDP forwarder), then drop adapters whose list came
    /// out empty. Source order (= iphlpapi link order) is preserved. Runs on BOTH enumeration paths; the UP + has-servers
    /// gate itself lives in the live walk (OperStatus) — the seam contract asks fakes to arrive pre-shaped the same.</summary>
    internal static IReadOnlyList<AdapterDns> KeepIpv4DnsCarrying(IEnumerable<AdapterDns> adapters)
    {
        var kept = new List<AdapterDns>();
        foreach (var adapter in adapters)
        {
            var v4 = new List<string>();
            foreach (var server in adapter.DnsServers)
            {
                if (IPAddress.TryParse(server, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    v4.Add(server);
                }
            }

            if (v4.Count > 0)
            {
                kept.Add(new AdapterDns(adapter.IfIndex, v4));
            }
        }

        return kept;
    }

    /// <summary>The local forwarding resolver's upstream nameserver list: the deduped UNION of every adapter's effective
    /// servers — the default-route adapter's list FIRST (its servers answer first for the internet), then every other
    /// adapter in iphlpapi link order. IPv4-only, port 53 (adapter DNS lists carry no port), dedup preserving first-seen
    /// order (two adapters sharing a server forward through it once). Null only when nothing anywhere resolves — the
    /// session then runs zone-only.</summary>
    internal static IReadOnlyList<IPEndPoint>? UnionUpstreams(IReadOnlyList<AdapterDns> adapters, uint? defaultRouteIfIndex)
    {
        IReadOnlyList<AdapterDns> ordered = defaultRouteIfIndex is { } idx
            ? [.. adapters.Where(a => a.IfIndex == idx), .. adapters.Where(a => a.IfIndex != idx)]
            : adapters; // no default route (offline host) — ordering is a preference, link order stands

        var seen = new List<IPEndPoint>();
        foreach (var adapter in ordered)
        {
            foreach (var server in adapter.DnsServers)
            {
                if (IPAddress.TryParse(server, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    var endpoint = new IPEndPoint(ip, 53); // adapter DNS is always port 53 — there is no other option on this platform
                    if (!seen.Contains(endpoint))
                    {
                        seen.Add(endpoint); // dedupe like the resolv.conf path: a doubled entry would double every forward
                    }
                }
            }
        }

        return seen.Count > 0 ? [.. seen] : null; // the mesh is IPv4-only — an AAAA entry would break the direct-UDP forwarder
    }

    /// <summary>The powershell command line that writes one adapter's WHOLE static DNS server list in one call
    /// (<c>Set-DnsClientServerAddress</c>, DnsClient module — documented, ifindex-keyed, atomic: netsh's set+add chain
    /// can leave a list half-written). <c>-ErrorAction Stop</c> makes any cmdlet error terminating so powershell.exe's
    /// exit code IS the failure signal (a non-terminating error would exit 0 — a silent no-override);
    /// <c>-ExecutionPolicy Bypass</c> keeps a locked-down script policy off the inline command; <c>-NoProfile
    /// -NonInteractive</c>: no profile side effects, no prompts.</summary>
    internal static string SetDnsArgs(uint interfaceIndex, IReadOnlyList<string> servers) =>
        $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"Set-DnsClientServerAddress -InterfaceIndex {interfaceIndex} -ServerAddresses {ServerListArgument(servers)} -ErrorAction Stop\"";

    /// <summary>The powershell command line that hands one adapter's DNS back to automatic configuration
    /// (<c>-ResetServerAddresses</c> clears the static list — DHCP re-supplies its servers). This is the restore of a
    /// snapshot that recorded null, and it never writes DHCP servers as static.</summary>
    internal static string ResetDnsArgs(uint interfaceIndex) =>
        $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"Set-DnsClientServerAddress -InterfaceIndex {interfaceIndex} -ResetServerAddresses -ErrorAction Stop\"";

    /// <summary>The server list as one powershell array literal: single-quoted entries (literal quotes doubled per
    /// powershell's escape rule — server strings are IPs, but the seam stays honest), comma-joined.</summary>
    private static string ServerListArgument(IReadOnlyList<string> servers) =>
        string.Join(',', servers.Select(s => $"'{s.Replace("'", "''")}'"));

    // ---- live reads (Windows only; no elevation needed — table + registry are world-readable) -------

    /// <summary>This machine's upstream nameservers for the local forwarding resolver: the deduped union of every UP
    /// adapter's DNS servers, the default-route adapter's first (<see cref="UnionUpstreams"/>) — read BEFORE any override
    /// is installed, so it IS the original lists. Per adapter that is the EFFECTIVE list: the static servers when
    /// configured, else the DHCP-assigned ones (the GetAdaptersAddresses chain reports whichever is live — the v1 blind
    /// spot where DHCP-only hosts read as "no upstreams" is gone). Null only when nothing anywhere resolves — the session
    /// then runs zone-only, exactly as before this feature. Never throws.</summary>
    public static IReadOnlyList<IPEndPoint>? CaptureUpstreams()
    {
        try
        {
            // Both dispatches degenerate to empty/null off-Windows (their real implementations are OS-gated) → null,
            // the old explicit OS gate's answer; SystemNameservers gates on OS before calling anyway.
            return UnionUpstreams(EnumerateAdapterDns(), DefaultRouteIfIndex());
        }
        catch { return null; } // best effort: zone-only rather than a failed session start (adapter gone mid-session, table unreadable…)
    }

    /// <summary>The ifindex of the interface owning the default route — the ordering preference of the upstream capture,
    /// null when no default route exists (offline host) and the union falls back to pure link order. Seam-dispatched:
    /// production asks the live route table; tests inject <see cref="DefaultRouteIfIndexOverride"/>.</summary>
    internal static uint? DefaultRouteIfIndex() => (DefaultRouteIfIndexOverride ?? RealDefaultRouteIfIndex)();

    private static uint? RealDefaultRouteIfIndex()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null; // defensive — same posture as RealEnumerateAdapterDns
        }

        try { return WinNetConfig.DefaultRouteEgress()?.InterfaceIndex; }
        catch { return null; } // an unreadable table reads as "no default route" — ordering is a preference, never a correctness property
    }

    /// <summary>Ifindex → the adapter's registry-name-form GUID string ("{…}"), or null when IP Helper cannot convert
    /// (the adapter went away, or the index came from a stale table). Seam-dispatched: production runs the documented
    /// conversion below; tests inject <see cref="GuidResolverOverride"/>.</summary>
    internal static string? ResolveInterfaceGuid(uint interfaceIndex) => (GuidResolverOverride ?? RealResolveInterfaceGuid)(interfaceIndex);

    private static string? RealResolveInterfaceGuid(uint interfaceIndex)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null; // defensive: production callers gate on OS already, and tests inject the seam off-Windows
        }

        if (ConvertInterfaceIndexToLuid(interfaceIndex, out var luid) != 0)
        {
            return null; // NETIO_STATUS IS the Win32 error — an unconvertible index simply has no GUID path
        }

        return ConvertInterfaceLuidToGuid(ref luid, out var guid) == 0 ? guid.ToString("B") : null; // "B" = the {braced} form the registry subkeys are named in (matching is case-insensitive)
    }

    /// <summary>Every UP IPv4 adapter that carries DNS servers: (ifindex, IPv4 server strings) in iphlpapi link order —
    /// the enumeration the multi-adapter capture/override composes over. Seam-dispatched; the live path is a
    /// GetAdaptersAddresses walk (no elevation needed — the table is world-readable). Never throws: any failure reads
    /// as "no adapters", matching WinNetConfig's table-enumeration posture.</summary>
    internal static IReadOnlyList<AdapterDns> EnumerateAdapterDns() => KeepIpv4DnsCarrying((AdapterEnumerationOverride ?? RealEnumerateAdapterDns)());

    private static IReadOnlyList<AdapterDns> RealEnumerateAdapterDns()
    {
        if (!OperatingSystem.IsWindows())
        {
            return []; // defensive — same posture as RealResolveInterfaceGuid
        }

        // The documented two-call pattern: the sizing call fails with ERROR_BUFFER_OVERFLOW and reports the needed bytes,
        // the fill call writes them. Flags 0: the DNS server chain is included by default (GAA_FLAG_SKIP_DNS_SERVER is
        // NOT set); no WINS/gateway/prefix extras.
        var size = 0u;
        if (GetAdaptersAddresses(AfInet, 0, IntPtr.Zero, IntPtr.Zero, ref size) != ErrorBufferOverflow)
        {
            return []; // ERROR_NO_DATA (no IPv4 at all) or any other failure — "no adapters" as data, never an exception
        }

        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (GetAdaptersAddresses(AfInet, 0, IntPtr.Zero, buffer, ref size) != 0)
            {
                return []; // the list outgrew the sizing between the calls, or vanished — best-effort consumers re-enumerate on the next connect
            }

            var adapters = new List<AdapterDns>();
            for (var ptr = buffer; ptr != IntPtr.Zero;)
            {
                var row = Marshal.PtrToStructure<IpAdapterAddressesPrefix>(ptr);
                ptr = row.Next; // advance the chain FIRST — none of the filters below may break the walk
                if (row.IfIndex == 0 || row.OperStatus != IfOperStatusUp)
                {
                    continue; // no IPv4 presence (index 0 = the IPv6-only shape) or not UP
                }

                var servers = ReadDnsServerChain(row.FirstDnsServerAddress);
                if (servers.Count > 0)
                {
                    adapters.Add(new AdapterDns(row.IfIndex, servers)); // link order IS the contract — no sorting here
                }
            }

            return adapters;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    /// <summary>One adapter's DNS chain: IP_ADAPTER_DNS_SERVER_ADDRESS nodes each carrying a raw SOCKADDR pointer — keep
    /// AF_INET entries only (IPv4 server strings), in chain order.</summary>
    private static List<string> ReadDnsServerChain(IntPtr firstDns)
    {
        var servers = new List<string>();
        for (var node = firstDns; node != IntPtr.Zero;)
        {
            var entry = Marshal.PtrToStructure<IpAdapterDnsServerAddress>(node);
            node = entry.Next;
            if (entry.Sockaddr == IntPtr.Zero || (ushort)Marshal.ReadInt16(entry.Sockaddr) != AfInet)
            {
                continue; // family first: only a sockaddr_in carries sin_addr at +4
            }

            var address = new byte[4];
            Marshal.Copy(entry.Sockaddr + 4, address, 0, 4); // sin_addr — already network order, exactly what the IPAddress ctor wants
            servers.Add(new IPAddress(address).ToString());
        }

        return servers;
    }

    /// <summary>The adapter's statically configured DNS servers (the NameServer value under its registry key), or
    /// null when nothing static is set — DHCP-assigned, so there is no static list to snapshot/restore (DHCP servers
    /// are NEVER written as static — restore resets to DHCP source). The key mapping: the IP Helper conversion's GUID
    /// opens <c>Interfaces\{GUID}</c> directly; the legacy <c>InterfaceIdx</c> scan is only the documented fallback
    /// (the incident shape is a host with no InterfaceIdx values at all — conversion is the primary mapping, not a
    /// convenience). Seam-dispatched: production runs the registry walk below; tests inject
    /// <see cref="StaticServersReadOverride"/>.</summary>
    internal static IReadOnlyList<string>? ReadDnsServers(uint interfaceIndex)
    {
        if (StaticServersReadOverride is { } seam)
        {
            return seam(interfaceIndex);
        }

        return OperatingSystem.IsWindows() ? RealReadDnsServers(interfaceIndex) : null; // defensive off-Windows — same posture as RealResolveInterfaceGuid: production callers gate on OS, tests inject the seam
    }

    [SupportedOSPlatform("windows")] // guarded at the dispatch above; the lambdas inside need the attribute's context (CA1416 does not flow method guards into lambdas)
    private static IReadOnlyList<string>? RealReadDnsServers(uint interfaceIndex)
    {
        using var baseKey = Registry.LocalMachine.OpenSubKey(TcpipParametersPath + @"\Interfaces") ?? throw new Exception("cannot read the TCP/IP parameters registry key");
        var name = ResolveAdapterSubKey(interfaceIndex, ResolveInterfaceGuid, guid => SubKeyExists(baseKey, guid), idx => ScanByInterfaceIdx(baseKey, idx))
            ?? throw new Exception($"no network adapter with interface index {(int)interfaceIndex} found in the registry (it went away mid-session?)");

        using var key = baseKey.OpenSubKey(name) ?? throw new Exception($"the registry key of network adapter {name} vanished mid-read (it went away mid-session?)");
        // DHCP-assigned DNS leaves no NameServer value at all — that absence IS the "previous state" we must restore to.
        return ReadServersFromKey(key).Static;
    }

    /// <summary>Existence probe for the GUID primary path — the registry matches names case-insensitively, so the
    /// lowercase conversion GUID finds the uppercase key name.</summary>
    [SupportedOSPlatform("windows")]
    private static bool SubKeyExists(RegistryKey baseKey, string name)
    {
        using var key = baseKey.OpenSubKey(name);
        return key is not null;
    }

    /// <summary>The legacy ifindex→key mapping, demoted to fallback: each adapter subkey MAY carry an <c>InterfaceIdx</c>
    /// DWORD — scan them all for a match. Null when none does (the incident shape, and exactly why the GUID conversion
    /// above is primary).</summary>
    [SupportedOSPlatform("windows")]
    private static string? ScanByInterfaceIdx(RegistryKey baseKey, uint interfaceIndex)
    {
        foreach (var name in baseKey.GetSubKeyNames())
        {
            using var key = baseKey.OpenSubKey(name);
            if (key?.GetValue("InterfaceIdx") is uint idx && idx == interfaceIndex)
            {
                return name;
            }
        }

        return null;
    }

    /// <summary>Both DNS server lists of one adapter's <c>Tcpip\Parameters\Interfaces\{GUID}</c> key, kept separate: the
    /// static <c>NameServer</c> (REG_MULTI_SZ normally, or a space-separated REG_SZ written by third-party tools) and the
    /// DHCP-delivered <c>DhcpNameServer</c> (always a space-separated REG_SZ). Null member = that list is not configured.</summary>
    [SupportedOSPlatform("windows")]
    internal static (IReadOnlyList<string>? Static, IReadOnlyList<string>? Dhcp) ReadServersFromKey(RegistryKey key)
    {
        var staticServers = key.GetValue("NameServer") switch
        {
            string[] multi => ParseServerList(string.Join(' ', multi)), // REG_MULTI_SZ — join+split normalizes stray whitespace inside entries too
            string single => ParseServerList(single),                   // a space-separated REG_SZ written by tools that ignore the multi-sz shape
            _ => null,                                                  // absent or empty string — nothing static
        };
        return (staticServers, ParseServerList(key.GetValue("DhcpNameServer") as string));
    }

    // ---- install / remove --------------------------------------------------------------------------

    /// <summary>Point EVERY UP adapter that carries a DNS server list at this host's local resolver — the single entry
    /// <paramref name="target"/>, plain loopback by default (the bind-fallback chain passes its 127.0.0.5x marker alias
    /// when it holds one). Each adapter is snapshotted first (its previous STATIC list, null = DHCP-assigned) and the
    /// whole set is persisted to the state file BEFORE anything changes, so crash recovery has the originals in memory.
    /// Crash-recovery rules: an existing record for an adapter WINS over a live re-read (after a crash + reboot with our
    /// override still in place the live value IS our marker); stale records for adapters no longer enumerated (DOWN,
    /// unplugged, gone) are quietly restored first; a live list that <see cref="IsOurMarker"/>s with no usable record
    /// degrades to DHCP restore (null snapshot). All-or-nothing: a per-adapter write failure quiet-restores every adapter
    /// already written IN THIS RUN and rethrows the first error — the state file stays (a failed rollback must leave
    /// cleanup-routing its recovery memory; a successful one makes its restore a no-op). Throws on failure — the engine
    /// logs and continues without observation, exactly like its Linux/macOS twins.</summary>
    public static void Install(int localPort, string statePath, IPAddress? target = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("system DNS redirection on Windows needs the IP Helper API — run it on a Windows host");
        }
        // Adapter DNS entries carry no port field: apps always ask <server>:53. Anything else means the resolver is not where this override points.
        if (localPort != OverridePort)
        {
            throw new Exception($"the Windows adapter-DNS override can only target loopback port {OverridePort} — an interface's DNS server list has no per-server port, so apps always ask <server>:53; got {localPort}");
        }

        var adapters = EnumerateAdapterDns();
        if (adapters.Count == 0)
        {
            throw new Exception("no UP network adapter carrying a DNS server list found — nothing to redirect system DNS through");
        }

        var marker = target ?? IPAddress.Loopback;

        // Records a crashed run left for adapters NOT enumerated here any more (DOWN, unplugged, gone): restore those
        // first, then start fresh below — otherwise their overrides would point at our dead port until reboot. The old
        // state file is this restore's memory; a crash mid-restore leaves it in place for cleanup-routing.
        var state = LoadState(statePath);
        if (state is not null)
        {
            foreach (var stale in state.Adapters.Where(a => !adapters.Any(live => live.IfIndex == a.InterfaceIndex)))
            {
                SetDnsServersQuietly(stale.InterfaceIndex, stale.PreviousStaticServers);
            }
        }

        // Trust a previous run's snapshots over the live values: after a crash (+ reboot) with our override still in
        // place, re-snapshotting would record OUR marker as "the original list" and restore could never get back out.
        var snapshots = new List<AdapterSnapshot>();
        foreach (var adapter in adapters)
        {
            var recorded = state?.Adapters.FirstOrDefault(a => a.InterfaceIndex == adapter.IfIndex);
            if (recorded is not null)
            {
                snapshots.Add(recorded); // same adapter we overrode before — its record IS the original list; the live read never runs
            }
            else
            {
                var live = ReadDnsServers(adapter.IfIndex); // static-only, null = DHCP-assigned; throws its actionable error BEFORE any write below
                snapshots.Add(new AdapterSnapshot(adapter.IfIndex, IsOurMarker(live) ? null : live)); // a stale marker with no usable record: restore falls back to DHCP-assigned (documented degradation, beats pointing DNS at our dead port forever)
            }
        }

        // Only a non-plain-loopback marker names an alias teardown must delete (task 04's netsh call reads this field);
        // plain 127.0.0.1 needs no alias bookkeeping, and a non-loopback target never is one.
        var markerIp = IPAddress.IsLoopback(marker) && !marker.Equals(IPAddress.Loopback) ? marker.ToString() : null;
        SaveState(statePath, new State(snapshots, markerIp)); // BEFORE touching anything — crash recovery's only memory of the original lists; refusing without it is safer than changing system DNS blind

        var written = new List<AdapterSnapshot>();
        Exception? firstError = null;
        foreach (var snapshot in snapshots)
        {
            try
            {
                SetDnsServers(snapshot.InterfaceIndex, [marker.ToString()]); // throws on failure (the tool's own error text included) — state already persisted
                written.Add(snapshot);
            }
            catch (Exception ex)
            {
                firstError = ex;
                break; // all-or-nothing: the first failure stops the loop; the rollback below unwinds THIS run's writes
            }
        }

        if (firstError is not null)
        {
            foreach (var snapshot in written)
            {
                SetDnsServersQuietly(snapshot.InterfaceIndex, snapshot.PreviousStaticServers); // quiet rollback; the state file deliberately stays — a failed rollback must leave cleanup-routing its recovery memory
            }

            throw firstError; // the first error propagates verbatim (its message IS the actionable diagnosis)
        }
    }

    /// <summary>Restore EVERY adapter from the state file's snapshot list and clear it: a static list is re-set, a null
    /// snapshot resets the adapter to DHCP source so its DHCP-assigned servers return; a recorded loopback marker alias
    /// (<see cref="State.MarkerIp"/> — the bind-fallback chain's pick, <see cref="WinResolverBind"/>) is deleted
    /// best-effort through the same exec seam. Best effort by contract — never throws; a missing/corrupt file means
    /// nothing was installed.</summary>
    public static void Remove(string statePath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // best-effort by contract: teardown runs on every platform's code path shape, only Windows ever installs here
        }

        try
        {
            var state = LoadState(statePath);
            if (state is null)
            {
                return;
            }

            foreach (var adapter in state.Adapters)
            {
                SetDnsServersQuietly(adapter.InterfaceIndex, adapter.PreviousStaticServers); // null → -ResetServerAddresses: hands DNS back to DHCP instead of leaving the stale marker
            }

            // A recorded MarkerIp names the loopback alias the resolver held (WinResolverBind's chain step 3): delete it
            // best-effort AFTER the adapter restore, so nothing points at it while it goes. A killed process may leave
            // the alias assigned (the active store survives until reboot); the next run's add is idempotent — it reuses
            // the leftover and records it again. Without a MarkerIp (plain 127.0.0.1 bind, or a v1 state file) netsh is
            // never touched.
            if (state.MarkerIp is { } marker && IPAddress.TryParse(marker, out var markerIp))
            {
                WinResolverBind.RemoveMarker(markerIp);
            }
        }
        catch { /* best effort by contract */ }
        finally { DeleteStateFile(statePath); } // the override is gone either way — never leave a record that points at nothing (or at our dead port)
    }

    private static void SaveState(string path, State s)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir); // ConfigPaths does not create it on purpose; first write owns it
            }

            var tmp = path + ".tmp";
            File.WriteAllText(tmp, SerializeState(s));
            File.Move(tmp, path, overwrite: true); // atomic on POSIX and Windows alike — a crash never leaves a half-written file
        }
        catch (Exception ex) { throw new Exception($"could not persist the DNS-override state ({ex.Message}) — refusing to change system DNS without crash-recovery memory"); }
    }

    private static void DeleteStateFile(string path)
    {
        try { if (File.Exists(path)) { File.Delete(path); } } catch { /* best effort */ }
    }

    // ---- the actual write: a documented external tool behind the exec seam ----------------------------------------
    // The v1 mechanism — the undocumented iphlpapi export SetCurrentAddressEntries — does not exist on Windows 11 24H2+
    // (verified absent from iphlpapi.dll 10.0.26100), so the write dispatches to Set-DnsClientServerAddress (powershell,
    // DnsClient module) through the injectable exec seam: documented, ifindex-keyed (the state file's identifier — no
    // adapter-name plumbing or quoting), whole-list atomic. Cost: one powershell spawn (~0.5-1 s) per adapter write, on
    // one-shot session setup/teardown operations — an acceptable trade for a mechanism that exists.

    private const string PowerShellExe = "powershell.exe"; // Windows PowerShell: ships with every supported desktop SKU and carries the DnsClient module

    /// <summary>Write one adapter's DNS server list: null/empty = hand it back to DHCP (<c>-ResetServerAddresses</c> —
    /// clears the static configuration so DHCP re-supplies its servers), else the whole list becomes the static
    /// configuration (one call — never a half-written list). Throws with an actionable error carrying the tool's own
    /// failure text; the child runs elevated exactly as far as this process is (the client is — the token is inherited).</summary>
    internal static void SetDnsServers(uint interfaceIndex, IReadOnlyList<string>? servers)
    {
        var args = servers is { Count: > 0 } list ? SetDnsArgs(interfaceIndex, list) : ResetDnsArgs(interfaceIndex);
        var result = Exec(PowerShellExe, args);
        if (result.ExitCode != 0)
        {
            var detail = FirstLine(result.Output);
            throw new Exception($"writing the DNS server list of interface index {(int)interfaceIndex} failed: Set-DnsClientServerAddress exit={result.ExitCode}{(detail.Length > 0 ? $" — {detail}" : "")}");
        }
    }

    private static void SetDnsServersQuietly(uint interfaceIndex, IReadOnlyList<string>? servers)
    {
        try { SetDnsServers(interfaceIndex, servers); } catch { /* best effort by contract */ }
    }

    /// <summary>Run one external-tool call. Seam-dispatched: production starts the child process below; tests inject
    /// <see cref="ExecOverride"/> — install/restore tests never touch a real adapter.</summary>
    internal static ExecResult Exec(string fileName, string arguments) => (ExecOverride ?? RealExec)(fileName, arguments);

    private static ExecResult RealExec(string fileName, string arguments)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new ExecResult(-1, "the external DNS-write tool is Windows-only"); // defensive: production callers gate on OS already, and tests inject the seam
        }

        try
        {
            // No console window (a service session has none to pop); the tool's output is small, so the sequential
            // stdout-then-stderr drain is safe — WinPlatform's sc.exe query uses the same pattern.
            var psi = new ProcessStartInfo(fileName, arguments) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var process = Process.Start(psi) ?? throw new InvalidOperationException("the tool did not start");
            var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit();
            return new ExecResult(process.ExitCode, output.Trim());
        }
        catch (Exception ex) { throw new Exception($"could not run {fileName} ({ex.Message}) — the adapter-DNS write needs the documented external tool"); }
    }

    /// <summary>The first non-empty line of tool output — powershell/netsh print the actual error message first, then
    /// position/category noise; truncated so the composed error stays readable. Internal: WinResolverBind composes its
    /// netsh failure details through the same helper.</summary>
    internal static string FirstLine(string output)
    {
        var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        return line.Length > 200 ? line[..200] : line;
    }

    // ---- the documented reads: ifindex→GUID conversion + adapter enumeration (iphlpapi, netioapi.h/iptypes.h) -------

    [DllImport("iphlpapi.dll")] private static extern uint ConvertInterfaceIndexToLuid(uint interfaceIndex, out ulong interfaceLuid); // NET_LUID is a UINT64 union
    [DllImport("iphlpapi.dll")] private static extern uint ConvertInterfaceLuidToGuid(ref ulong interfaceLuid, out Guid interfaceGuid);
    [DllImport("iphlpapi.dll", SetLastError = true)] private static extern uint GetAdaptersAddresses(uint family, uint flags, IntPtr reserved, IntPtr adapterAddresses, ref uint sizePointer); // two-call pattern; caller frees the buffer it allocated

    // ---- marshalled mirrors (x64/arm64 layouts per iptypes.h; WinNetConfig's explicit-offset discipline) ------------
    // WinDnsOverrideTests pins sizes + offsets. IP_ADAPTER_ADDRESSES_LH is huge (ZoneIndices, link speeds, DHCP fields…)
    // but this walk only reads its prefix — PtrToStructure copies exactly sizeof(mirror) bytes, the tail is never touched.

    /// <summary>The read prefix of IP_ADAPTER_ADDRESSES_LH — every field naturally aligned, so no explicit pads; the
    /// native struct continues past OperStatus (Ipv6IfIndex @108, ZoneIndices @112, …).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct IpAdapterAddressesPrefix
    {
        public uint Length;                  // @0..3   (u union: ULONGLONG Alignment overlaps Length + IfIndex)
        public uint IfIndex;                 // @4..7
        public IntPtr Next;                  // @8..15
        public IntPtr AdapterName;           // @16..23
        public IntPtr FirstUnicastAddress;   // @24..31
        public IntPtr FirstAnycastAddress;   // @32..39
        public IntPtr FirstMulticastAddress; // @40..47
        public IntPtr FirstDnsServerAddress; // @48..55
        public IntPtr DnsSuffix;             // @56..63
        public IntPtr Description;           // @64..71
        public IntPtr FriendlyName;          // @72..79
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public byte[] PhysicalAddress = new byte[8]; // @80..87 (MAX_ADAPTER_ADDRESS_LENGTH)
        public uint PhysicalAddressLength;   // @88..91
        public uint Flags;                   // @92..95 (the DDNS/DHCP/IPV4-enabled bitfield union)
        public uint Mtu;                     // @96..99
        public uint IfType;                  // @100..103 (IFTYPE = u32)
        public int OperStatus;               // @104..107 (IF_OPER_STATUS enum = int; IfOperStatusUp == 1)

        /// <summary>C# 14 requires an explicit constructor on structs with field initializers; it also guarantees the
        /// array exists when the row is default-initialized.</summary>
        public IpAdapterAddressesPrefix() { }
    }

    /// <summary>IP_ADAPTER_DNS_SERVER_ADDRESS (_XP shape, unchanged since): the u union (Length + Reserved), Next, then
    /// SOCKET_ADDRESS as a raw pointer + length (ws2def.h — NOT an embedded SOCKADDR_STORAGE). The pointed-at sockaddr
    /// is: family u16 @0, then for AF_INET sin_port @2 + sin_addr @4 (network order). sizeof == 32 after the trailing
    /// pad to pointer alignment.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct IpAdapterDnsServerAddress
    {
        public uint Length;        // @0..3
        public uint Reserved;      // @4..7
        public IntPtr Next;        // @8..15
        public IntPtr Sockaddr;    // @16..23 (SOCKET_ADDRESS.lpSockaddr)
        public int SockaddrLength; // @24..27 (SOCKET_ADDRESS.iSockaddrLength)
        private uint _pad;         // trailing pad -> sizeof == 32 (pointer alignment 8)
    }
}
