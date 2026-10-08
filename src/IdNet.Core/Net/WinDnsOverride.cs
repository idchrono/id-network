using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32;

namespace IdNet.Core.Net;

/// <summary>The Windows form of system-DNS redirection (plan desktop-platform-parity): while per-domain exit routing is
/// active, the adapter that owns the default route gets its DNS server list pointed at this host's local resolver — so
/// every name lookup on the machine flows through it and feeds the IP→domain map. No kernel-mode code: one undocumented
/// iphlpapi export (<c>SetCurrentAddressEntries</c>, the same call netsh-class tools use) plus a registry read for the
/// snapshot; no netsh, no WMI.
/// <para/>
/// An interface's DNS server list has NO per-server port — apps always ask &lt;server&gt;:53 — so this override can only
/// target loopback port 53 (the elevated client binds its resolver there while the override is live), and it applies to
/// ONE adapter at a time: the one owning the default route. Multi-NIC hosts whose egress changes mid-session keep the old
/// override until re-setup/teardown (documented v1 limitation, same class as macOS' exit NAT).
/// <para/>
/// Snapshot + restore is exact and crash-safe: the previous server list is persisted to a state file BEFORE anything is
/// changed; teardown and <c>cleanup-routing</c> restore from it. A missing value in the snapshot means "DHCP-assigned" —
/// restoring an empty list hands DNS back to DHCP. The pure parts (state shape, marker detection) are testable off-Windows;
/// execution needs elevation (the client already is).</summary>
public static class WinDnsOverride
{
    /// <summary>The only port this override can target: adapter DNS entries carry no port field.</summary>
    public const int OverridePort = 53;

    private const string TcpipParametersPath = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters"; // per-adapter keys live under \Interfaces\<GUID>

    /// <summary>The crash-recovery memory of an active override: which interface was overridden and what its DNS server
    /// list WAS (null = DHCP-assigned, nothing static to restore). Strings only — the same on-disk discipline as
    /// LocalExitRouter's state file.</summary>
    internal sealed record State(uint InterfaceIndex, IReadOnlyList<string>? PreviousServers);

    // ---- pure / testable off-Windows ---------------------------------------------------------------

    /// <summary>The JSON shape of the state file (atomic temp+rename at write time — a crash never leaves half a file).</summary>
    internal static string SerializeState(State s) => JsonSerializer.Serialize(s);

    /// <summary>Load + validate the state file; null when absent or corrupt (a corrupt file means "nothing to restore" —
    /// it is deleted by the caller either way, like LocalExitRouter's cleanup).</summary>
    internal static State? LoadState(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var s = JsonSerializer.Deserialize<State>(File.ReadAllText(path));
            // A zeroed interface index is not a real adapter — treat the record as unusable rather than restore into "interface 0".
            return s is { InterfaceIndex: > 0 } ? s : null;
        }
        catch { return null; }
    }

    /// <summary>True when a live DNS server list IS our own stale marker (exactly [127.0.0.1]) — the case after a crash +
    /// reboot with the override still in place and no state file left to trust: snapshotting it would make "restore" point
    /// DNS at this host's dead resolver forever.</summary>
    internal static bool IsOurMarker(IReadOnlyList<string>? servers) =>
        servers is { Count: 1 } && IPAddress.TryParse(servers[0], out var ip) && ip.Equals(IPAddress.Loopback);

    // ---- live reads (Windows only; no elevation needed — table + registry are world-readable) -------

    /// <summary>This machine's upstream nameservers for the local forwarding resolver: the statically configured DNS
    /// servers of the adapter owning the default route, IPv4-only in file order. Null when unresolvable (offline host or a
    /// DHCP-assigned list we cannot read without WMI) — the session then runs zone-only, exactly as before this feature.</summary>
    public static IReadOnlyList<IPEndPoint>? CaptureUpstreams()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null; // defensive: SystemNameservers gates on OS already
        }

        try
        {
            var egress = WinNetConfig.DefaultRouteEgress();
            if (egress is not { } route)
            {
                return null;
            }

            var seen = new List<IPEndPoint>();
            foreach (var s in ReadDnsServers(route.InterfaceIndex)?.Distinct() ?? []) // dedupe like the resolv.conf path: a doubled entry would double every forward
            {
                if (IPAddress.TryParse(s, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    seen.Add(new IPEndPoint(ip, 53)); // adapter DNS is always port 53 — there is no other option on this platform
                }
            }

            return seen.Count > 0 ? [.. seen] : null; // the mesh is IPv4-only — an AAAA entry would break the direct-UDP forwarder
        }
        catch { return null; } // best effort: zone-only rather than a failed session start (adapter gone mid-session, registry unreadable…)
    }

    /// <summary>The adapter's statically configured DNS servers (the NameServer REG_MULTI_SZ under its registry key), or
    /// null when the value is absent — DHCP-assigned, so there is no static list to snapshot/restore.</summary>
    [SupportedOSPlatform("windows")] // every caller sits behind an OperatingSystem.IsWindows() guard the analyzer can see
    internal static IReadOnlyList<string>? ReadDnsServers(uint interfaceIndex)
    {
        using var baseKey = Registry.LocalMachine.OpenSubKey(TcpipParametersPath + @"\Interfaces") ?? throw new Exception("cannot read the TCP/IP parameters registry key");
        foreach (var guid in baseKey.GetSubKeyNames()) // each adapter is a GUID-named subkey carrying an InterfaceIdx DWORD — the ifindex→GUID mapping netsh itself relies on
        {
            using var key = baseKey.OpenSubKey(guid);
            if (key?.GetValue("InterfaceIdx") is not uint idx || idx != interfaceIndex)
            {
                continue;
            }

            // DHCP-assigned DNS leaves no NameServer value at all — that absence IS the "previous state" we must restore to.
            return key.GetValue("NameServer") as string[] is { Length: > 0 } list ? [.. list] : null;
        }
        throw new Exception($"no network adapter with interface index {(int)interfaceIndex} found in the registry (it went away mid-session?)");
    }

    // ---- install / remove --------------------------------------------------------------------------

    /// <summary>Point the default-route-owning adapter's DNS at this host's local resolver. Throws on failure — the engine
    /// logs and continues without observation, exactly like its Linux/macOS twins.</summary>
    public static void Install(int localPort, string statePath)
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

        var egress = WinNetConfig.DefaultRouteEgress() ?? throw new InvalidOperationException("no default route found on this host (offline?) — nothing to redirect system DNS through");

        // A record left by a crashed run for ANOTHER adapter means the egress changed since: restore that one first, then
        // start fresh below — otherwise its override would point at our dead port until reboot.
        var state = LoadState(statePath);
        if (state is not null && state.InterfaceIndex != egress.InterfaceIndex)
        {
            SetDnsServersQuietly(state.InterfaceIndex, state.PreviousServers ?? []);
        }

        // Trust a previous run's snapshot over the live value: after a crash (+ reboot) with our override still in place,
        // re-snapshotting would record OUR marker as "the original list" and restore could never get back out.
        IReadOnlyList<string>? previous;
        if (state is not null && state.InterfaceIndex == egress.InterfaceIndex)
        {
            previous = state.PreviousServers; // same adapter we overrode before — its record IS the original list
        }
        else
        {
            var current = ReadDnsServers(egress.InterfaceIndex);
            previous = IsOurMarker(current) ? null : current; // a stale marker with no usable record: restore falls back to DHCP-assigned (documented degradation, beats pointing DNS at our dead port forever)
        }

        SaveState(statePath, new State(egress.InterfaceIndex, previous)); // BEFORE touching anything — crash recovery's only memory of the original list; refusing without it is safer than changing system DNS blind
        SetDnsServers(egress.InterfaceIndex, [IPAddress.Loopback.ToString()]); // throws on failure (elevation hint included) — state already persisted for cleanup-routing
    }

    /// <summary>Restore the previous server list from the state file and clear it. Best effort by contract — never throws;
    /// a missing/corrupt file means nothing was installed.</summary>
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

            // Empty list when the snapshot had no static servers — hands DNS back to DHCP-assigned instead of leaving a stale static entry.
            SetDnsServersQuietly(state.InterfaceIndex, state.PreviousServers ?? []);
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

    // ---- the actual write: iphlpapi SetCurrentAddressEntries ------------------------------------------

    /// <summary>Set an adapter's DNS server list. Undocumented iphlpapi export — the same call netsh-class tools use for a
    /// per-interface DNS change: it updates runtime state AND persists it (a raw registry NameServer write would only take
    /// effect after an IP renewal, which is why we do not hand-write that value). Throws with an actionable message on failure.</summary>
    internal static void SetDnsServers(uint interfaceIndex, IReadOnlyList<string> servers)
    {
        var list = BuildAddrStringList(servers); // freed below no matter what the call returns
        try { Check(SetCurrentAddressEntries(interfaceIndex, list), "SetCurrentAddressEntries"); }
        finally { FreeAddrStringList(list); }
    }

    private static void SetDnsServersQuietly(uint interfaceIndex, IReadOnlyList<string> servers)
    {
        try { SetDnsServers(interfaceIndex, servers); } catch { /* best effort by contract */ }
    }

    /// <summary>The IP_ADDR_STRING chain as iphlpapi reads it — built byte-by-byte into unmanaged memory so the layout is
    /// deterministic and unit-testable: per entry [Next(4)][IpAddress.Address(16, ASCII NUL-padded)][Mask(16, zeroed)]
    /// [Context(4)] = 40 bytes; Next is the offset to the next entry (the stride) for all but the last (0). The Mask/Context
    /// fields are unused by this call — DNS server entries carry no mask.</summary>
    internal static IntPtr BuildAddrStringList(IReadOnlyList<string> servers)
    {
        const int EntrySize = 4 + 16 + 16 + 4; // IP_ADDR_STRING: Next + two MaxIpAddressString(16) fields + Context (iphlpapi.h)
        var ptr = Marshal.AllocHGlobal(Math.Max(servers.Count, 0) * EntrySize);
        try
        {
            for (var i = 0; i < servers.Count; i++)
            {
                var at = ptr + i * EntrySize;
                Marshal.WriteInt32(at, i + 1 < servers.Count ? EntrySize : 0); // Next: relative offset to the following entry
                WriteAsciiField(at + 4, servers[i]);                            // IpAddress.Address — "255.255.255.255" (15 chars) fits MaxIpAddressString(16) exactly
                for (var j = 20; j < EntrySize; j++)
                {
                    Marshal.WriteByte(at + j, 0); // Mask + Context: AllocHGlobal does NOT zero-fill — hand the OS deterministic zeros, not stale heap bytes
                }
            }
        }
        catch { Marshal.FreeHGlobal(ptr); throw; }
        return ptr;
    }

    /// <summary>Free the chain built by <see cref="BuildAddrStringList"/> — called after the P/Invoke returns.</summary>
    internal static void FreeAddrStringList(IntPtr list) => Marshal.FreeHGlobal(list);

    private static void WriteAsciiField(IntPtr at, string value)
    {
        var bytes = System.Text.Encoding.ASCII.GetBytes(value.Length > 15 ? value[..15] : value); // never overflow the fixed field; a longer "address" is not an address
        Marshal.Copy(bytes, 0, at, bytes.Length);
        for (var i = bytes.Length; i < 16; i++)
        {
            Marshal.WriteByte(at + i, 0); // AllocHGlobal does NOT zero-fill — NUL-pad the rest explicitly or a stale byte extends the string
        }
    }

    /// <summary>NETIO_STATUS success is ERROR_SUCCESS(0); anything else IS the Win32 error code (same convention as WinNetConfig).</summary>
    private static void Check(uint status, string what)
    {
        if (status != 0)
        {
            throw new Exception($"{what} failed: Win32 error={status}{(status == 5 ? " — run as administrator" : "")}");
        }
    }

    [DllImport("iphlpapi.dll", SetLastError = true)] private static extern uint SetCurrentAddressEntries(uint dwIndex, IntPtr pAddrStringList);
}
