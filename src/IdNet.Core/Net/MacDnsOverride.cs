using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using IdNet.Core.Install;

namespace IdNet.Core.Net;

/// <summary>The macOS form of system-DNS redirection (spec #322): while the session resolver observes traffic, the ACTIVE
/// network service's DNS server list is pointed at this host's loopback resolver — the mechanism proven live on the
/// reporting host, where a pf <c>rdr</c> never reached mDNSResponder (it queries its own upstreams, not loopback) and
/// child pf anchors loaded under <c>com.apple/*</c> were never evaluated. The write path is SystemConfiguration through
/// the documented <c>networksetup</c> tool, kept behind an injectable exec seam: the command lines are pure data, the
/// parsers are pure functions, and the whole install/restore/reapply sequencing is provable without this machine's
/// network services.
/// <para/>
/// Only the ACTIVE service — the one behind the default route — is ever touched: a per-interface or another VPN's
/// scoped resolver is left alone, and a host with no default route (offline, utun-only) has nothing to override, which
/// is a no-op, never a throw. An interface's DNS server list has NO per-server port — apps always ask
/// &lt;server&gt;:53 — so the resolver must be bound on loopback <see cref="OverridePort"/> (the bind-fallback ladder
/// lives in <see cref="MacResolverBind"/>).
/// <para/>
/// Snapshot + restore is exact and crash-safe: the active service's previous list (the "There aren't any DNS Servers
/// set…" answer = an EMPTY list, restored as <c>Empty</c>) is persisted to a mode-0600 state file BEFORE the first
/// <c>-setdnsservers</c>; teardown and <c>cleanup-routing</c> restore every saved service BY NAME from it. A set
/// failure quiet-restores the service and rethrows the tool's own text (all-or-nothing); restore is best effort and
/// never throws. A retry — or a run after a crash — keeps an already-recorded previous list instead of re-snapshotting
/// the live value, so our own loopback address can never be recorded as "the original".
/// <para/>
/// This module produces NO <c>pf</c> command of any kind: the pf DNS redirect leaves the macOS path entirely (spec
/// #322, Approach §4). <see cref="ExecOverride"/> is the only side-effecting boundary; production dispatches to the
/// macOS tools below, and off-macOS it answers with a failure rather than spawning them.</summary>
public static class MacDnsOverride
{
    /// <summary>The only port this override can target: a network service's DNS list carries no port field, so apps
    /// always ask &lt;server&gt;:53.</summary>
    public const int OverridePort = 53;

    internal const string RouteExe = "route";
    internal const string NetworksetupExe = "networksetup";
    internal const string DscacheutilExe = "dscacheutil";
    internal const string KillallExe = "killall";

    /// <summary>The default-route read: <c>route -n</c> keeps the output numeric (no reverse lookup of the gateway, which
    /// would hang on a dead network). Its <c>interface:</c> line names the device the active service sits on.</summary>
    internal const string DefaultRouteArguments = "-n get default";

    /// <summary>The service-order read: maps the default-route device to its network service name. Note the single dash
    /// — <c>networksetup -listnetworkserviceorder</c> (not <c>--listnetworkserviceorder</c>).</summary>
    internal const string ListServiceOrderArguments = "-listnetworkserviceorder";

    /// <summary>The cache flush, as pinned data: <c>dscacheutil -flushcache</c> plus the mDNSResponder HUP. Both are
    /// BEST EFFORT — a host that lacks them (or refuses the HUP) must never fail an install or a restore; the live
    /// check converged with them, so they stay in the sequence.</summary>
    internal static readonly (string FileName, string Arguments)[] FlushCommands =
    [
        (DscacheutilExe, "-flushcache"),
        (KillallExe, "-HUP mDNSResponder"),
    ];

    /// <summary>One network service from <c>networksetup -listnetworkserviceorder</c>: its name (the identifier every
    /// get/set call keys by), the device it is bound to, and whether it is enabled (a leading <c>(*)</c> marks a disabled
    /// service — never a valid override target).</summary>
    internal sealed record ServiceEntry(string Name, string Device, bool Enabled);

    /// <summary>The crash-recovery memory of an active override: one snapshot per service it has overridden. Strings
    /// only — the same on-disk discipline as the Windows twin's state file.</summary>
    internal sealed record State([property: JsonPropertyName("services")] List<ServiceSnapshot> Services);

    /// <summary>One service's entry in the state file: the service NAME (restore survives device renames and needs no
    /// interface bookkeeping) and its previous server list — an EMPTY list is "no DNS servers set", restored as
    /// <c>Empty</c> (never as an empty static list, which the tool does not accept).</summary>
    internal sealed record ServiceSnapshot(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("previous")] List<string> Previous);

    /// <summary>One external-tool call's answer: the process exit code + its combined output (the failure text the
    /// actionable error is composed from).</summary>
    internal readonly record struct ExecResult(int ExitCode, string Output);

    /// <summary>Test hook: replaces the external-tool run (null in production, where the child process below runs).
    /// Fakes record invocations and script results, so install/restore/reapply tests never touch a real network service,
    /// the real route table, or port 53.</summary>
    internal static Func<string, string, ExecResult>? ExecOverride;

    // ---- pure / testable off-macOS ----------------------------------------------------------------

    /// <summary>The device behind the default route, read from <c>route -n get default</c>'s <c>interface:</c> line.
    /// Null when the output has no such line (no default route: an offline host or a utun-only table) — the caller then
    /// finds no service and the override is a no-op.</summary>
    internal static string? ParseDefaultRouteInterface(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("interface:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var device = line["interface:".Length..].Trim();
            return device.Length > 0 ? device : null;
        }

        return null;
    }

    /// <summary><c>networksetup -listnetworkserviceorder</c> as entries, in the tool's order: a <c>(1) Wi-Fi</c> line opens
    /// a service (a <c>(*)</c> line opens a DISABLED one), and the following <c>(Hardware Port: …, Device: en0)</c> line
    /// binds it to its device. Entries without a hardware line (malformed output) are dropped — a service with no device
    /// can never be matched to the default route anyway.</summary>
    internal static IReadOnlyList<ServiceEntry> ParseServiceOrder(string? output)
    {
        var entries = new List<ServiceEntry>();
        if (string.IsNullOrWhiteSpace(output))
        {
            return entries;
        }

        string? name = null;
        var enabled = false;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("(*)", StringComparison.Ordinal))
            {
                name = line[3..].Trim();
                enabled = false;
                continue;
            }

            if (!line.StartsWith('('))
            {
                continue; // the "An asterisk (*) denotes…" header, blank tails — nothing to read
            }

            var close = line.IndexOf(')');
            if (close > 1 && int.TryParse(line[1..close], out _))
            {
                name = line[(close + 1)..].Trim();
                enabled = true;
                continue;
            }

            if (name is not null && line.StartsWith("(Hardware Port:", StringComparison.OrdinalIgnoreCase))
            {
                var body = line[1..]; // drop "(", keep the trailing ")" out of the split below
                var separator = body.LastIndexOf(", Device:", StringComparison.OrdinalIgnoreCase);
                if (separator > 0)
                {
                    var device = body[(separator + ", Device:".Length)..].Trim().TrimEnd(')').Trim();
                    if (device.Length > 0)
                    {
                        entries.Add(new ServiceEntry(name, device, enabled));
                    }
                }

                name = null; // consumed — a stray second hardware line never re-binds the same name
            }
        }

        return entries;
    }

    /// <summary>The ENABLED service bound to <paramref name="device"/>, in the tool's order — the service the active
    /// default route belongs to. Null when no enabled service uses that device (offline, a utun tunnel, or a stale
    /// route): nothing to override. A disabled duplicate of the same device is never selected — the system resolver does
    /// not use it.</summary>
    internal static string? SelectServiceForDevice(IReadOnlyList<ServiceEntry> entries, string? device)
    {
        if (string.IsNullOrWhiteSpace(device))
        {
            return null;
        }

        foreach (var entry in entries)
        {
            if (entry.Enabled && string.Equals(entry.Device, device, StringComparison.OrdinalIgnoreCase))
            {
                return entry.Name;
            }
        }

        return null;
    }

    /// <summary>Parse <c>networksetup -getdnsservers</c>'s answer. True + an EMPTY list for "There aren't any DNS Servers
    /// set on &lt;service&gt;." and for a blank answer (both mean "no static servers": restore is <c>Empty</c>); true +
    /// the servers in order for an IP list; false for anything else (a "not a recognized network service" sentence, a
    /// localized answer this parser does not know) — the caller then fails LOUDLY instead of recording a garbage or
    /// silently-empty "original" list, which a later restore would write back.</summary>
    internal static bool TryParseDnsServers(string? output, out IReadOnlyList<string> servers)
    {
        servers = [];
        if (string.IsNullOrWhiteSpace(output))
        {
            return true;
        }

        var text = output.Trim();
        if (text.Contains("There aren't any DNS Servers", StringComparison.OrdinalIgnoreCase))
        {
            return true; // the tool's "nothing static is configured" answer
        }

        var parsed = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (!IPAddress.TryParse(line, out _))
            {
                servers = [];
                return false; // not a server list — never mistake a tool sentence for "the original servers"
            }

            parsed.Add(line);
        }

        servers = parsed;
        return true;
    }

    /// <summary>Whether a live server list IS our own stale marker — a single address from the bind ladder
    /// (<see cref="MacResolverBind"/>'s 127.0.0.1..127.0.0.9) with no state record to trust: a crash plus a lost state
    /// file leaves exactly this shape, and snapshotting it would make "restore" point DNS at this host's dead resolver
    /// forever. Such a list is recorded as EMPTY (restore = <c>Empty</c>, i.e. automatic DNS) instead.</summary>
    internal static bool IsOurMarker(IReadOnlyList<string>? servers)
    {
        if (servers is not { Count: 1 } || !IPAddress.TryParse(servers[0], out var address))
        {
            return false;
        }

        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 && bytes[0] == 127 && bytes[1] == 0 && bytes[2] == 0 && bytes[3] is >= 1 and <= 9;
    }

    /// <summary>The JSON shape of the state file: <c>{"services":[{"name":"Wi-Fi","previous":["1.1.1.1"]}]}</c> — pinned
    /// property names (the file outlives the process and is read by <c>cleanup-routing</c>).</summary>
    internal static string SerializeState(State state) => JsonSerializer.Serialize(state);

    /// <summary>Load + validate the state file; null when absent or corrupt (a torn write means "nothing to restore" —
    /// the caller deletes it either way, like the Windows twin). A record without a service list, a service without a
    /// name, or one without a previous list is unusable too: restoring "an unknown original" is worse than none.</summary>
    internal static State? LoadState(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var state = JsonSerializer.Deserialize<State>(File.ReadAllText(path));
            return state?.Services is { } services && services.All(s => s is { Name: { Length: > 0 } name, Previous: not null } && !string.IsNullOrWhiteSpace(name))
                ? state
                : null;
        }
        catch { return null; }
    }

    // ---- live reads (macOS only; no elevation needed — route and networksetup read the public configuration) -------

    /// <summary>The active network service: the default-route device (<c>route -n get default</c>) mapped to its enabled
    /// service (<c>networksetup -listnetworkserviceorder</c>). Null when the host has no default route or no service
    /// matching that device (offline, utun-only) — the caller treats that as "nothing to override". A non-zero route read
    /// IS "no default route" (route answers exit 1 when the route is absent); a failed service-order READ throws, since
    /// that is a broken tool, not a missing network, and must not be mistaken for a silent no-op.</summary>
    public static string? ActiveService()
    {
        var route = Exec(RouteExe, DefaultRouteArguments);
        if (route.ExitCode != 0)
        {
            return null; // no default route — nothing can be overridden
        }

        var device = ParseDefaultRouteInterface(route.Output);
        if (device is null)
        {
            return null;
        }

        var order = Exec(NetworksetupExe, ListServiceOrderArguments);
        if (order.ExitCode != 0)
        {
            throw new Exception($"reading the network service order failed: {NetworksetupExe} {ListServiceOrderArguments} exit={order.ExitCode}{Detail(order.Output)}");
        }

        return SelectServiceForDevice(ParseServiceOrder(order.Output), device);
    }

    /// <summary>The service's current DNS server list, as the state file records it: the tool's server list, or EMPTY for
    /// "There aren't any DNS Servers set…". Throws with the tool's own text when it cannot answer — the caller must never
    /// persist a guessed "original".</summary>
    internal static IReadOnlyList<string> GetDnsServers(string service)
    {
        var result = Exec(NetworksetupExe, GetDnsArguments(service));
        if (result.ExitCode != 0)
        {
            throw new Exception($"reading the DNS servers of network service {service} failed: {NetworksetupExe} {GetDnsArguments(service)} exit={result.ExitCode}{Detail(result.Output)}");
        }

        if (!TryParseDnsServers(result.Output, out var servers))
        {
            throw new Exception($"network service {service} answered with something that is not a DNS server list: {FirstLine(result.Output)}");
        }

        return servers;
    }

    // ---- install / reapply / remove -----------------------------------------------------------------

    /// <summary>Point the ACTIVE network service's DNS at this host's resolver — <paramref name="target"/>, plain
    /// 127.0.0.1 by default (the bind ladder passes the loopback address it actually holds). The service's previous list
    /// is snapshotted and persisted (mode 0600, atomic rename) BEFORE the first <c>-setdnsservers</c>; an existing record
    /// for that service WINS over a live re-read (a retry — or a crash — must never record our own loopback address as
    /// "the original"), and records for the other already-overridden services are kept so teardown can still restore
    /// them. No active service = nothing to override (no-op). A set failure quiet-restores the service, keeps the state
    /// file (the recovery memory) and rethrows the tool's error; success flushes the resolver cache best-effort.</summary>
    public static void Install(int localPort, string statePath, IPAddress? target = null)
    {
        // A service's DNS list carries no port field: apps always ask <server>:53. Anything else means the resolver is
        // not where this override points.
        if (localPort != OverridePort)
        {
            throw new Exception($"the macOS network-service DNS override can only target port {OverridePort} — a service's DNS server list has no per-server port, so apps always ask <server>:53; got {localPort}");
        }

        var service = ActiveService();
        if (service is null)
        {
            return; // offline / utun-only host: nothing to override, and nothing to restore
        }

        var marker = target ?? IPAddress.Loopback;

        var services = LoadState(statePath)?.Services.ToList() ?? [];
        var recorded = services.FirstOrDefault(s => s.Name == service);
        IReadOnlyList<string> previous;
        if (recorded is null)
        {
            var live = GetDnsServers(service); // throws its actionable error BEFORE anything below writes
            previous = IsOurMarker(live) ? [] : live; // a stale marker with no record: restore to automatic DNS, never to our dead resolver
            services.Add(new ServiceSnapshot(service, [.. previous]));
        }
        else
        {
            previous = recorded.Previous; // the recorded original list — the live value is our own marker by now
        }

        SaveState(statePath, new State(services)); // BEFORE touching anything — crash recovery's only memory of the original lists

        try
        {
            SetDnsServers(service, [marker.ToString()]);
        }
        catch
        {
            SetDnsServersQuietly(service, previous); // a non-zero answer is not a promise that nothing changed: put the original back
            throw;                                   // the state file deliberately stays — a failed rollback must leave cleanup-routing its recovery memory
        }

        FlushCache();
    }

    /// <summary>Re-apply the override after a network change: the CURRENT active service is the target. Already saved →
    /// only the bound address is written again. New → its previous list is snapshotted and persisted (together with every
    /// still-recorded service, so a crash mid-reapply loses no recovery memory), the address is set, then the services
    /// that are no longer active are restored BY NAME; the state file finally lists exactly the services currently
    /// overridden. No active service at all → every saved service is restored and the state file is deleted (nothing is
    /// overridden). Returns whether anything was applied to the target address. A set failure restores the service and
    /// rethrows the tool's text.</summary>
    public static bool Reapply(string statePath, IPAddress target)
    {
        var existing = LoadState(statePath);
        var service = ActiveService();

        if (service is null)
        {
            if (existing is { Services.Count: > 0 } saved)
            {
                foreach (var savedService in saved.Services)
                {
                    SetDnsServersQuietly(savedService.Name, savedService.Previous); // offline: nobody routes through us — hand every service its own servers back
                }

                FlushCache();
            }

            DeleteStateFile(statePath); // nothing is overridden any more — a record pointing at nothing is worse than none
            return false;
        }

        if (existing?.Services.FirstOrDefault(s => s.Name == service) is not null)
        {
            SetDnsServers(service, [target.ToString()]); // the same service, a new network behind it: re-assert the address
            FlushCache();
            return true; // the state file already lists exactly the overridden services
        }

        var live = GetDnsServers(service); // before any write: the original list of the newly active service
        var snapshot = new ServiceSnapshot(service, IsOurMarker(live) ? [] : [.. live]);
        var others = existing?.Services.Where(s => s.Name != service).ToList() ?? [];

        SaveState(statePath, new State([.. others, snapshot])); // every record still in flight survives a crash here

        try
        {
            SetDnsServers(service, [target.ToString()]);
        }
        catch
        {
            SetDnsServersQuietly(service, snapshot.Previous);
            throw;
        }

        foreach (var other in others)
        {
            SetDnsServersQuietly(other.Name, other.Previous); // the services we no longer override get their own servers back
        }

        SaveState(statePath, new State([snapshot])); // the file ends up listing exactly what is currently overridden
        FlushCache();
        return true;
    }

    /// <summary>Restore EVERY saved service to its previous list BY NAME (an empty list → the tool's <c>Empty</c>),
    /// flush the cache, and delete the state file. Best effort by contract — never throws: a missing, corrupt or empty
    /// file means nothing was installed (and the file is deleted either way, so no record points at a dead resolver).</summary>
    public static void Remove(string statePath)
    {
        try
        {
            var state = LoadState(statePath);
            if (state is { Services.Count: > 0 } saved)
            {
                foreach (var snapshot in saved.Services)
                {
                    SetDnsServersQuietly(snapshot.Name, snapshot.Previous);
                }

                FlushCache();
            }
        }
        catch { /* best effort by contract */ }
        finally { DeleteStateFile(statePath); }
    }

    private static void SaveState(string path, State state)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory); // ConfigPaths does not create it on purpose; first write owns it
            }

            var tmp = path + ".tmp";
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                // 0600 from the moment the file exists: the snapshot names the host's resolver configuration and is the
                // crash-recovery memory — no other user has business reading (or pre-creating) it.
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var stream = new FileStream(tmp, options))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(SerializeState(state));
            }

            File.Move(tmp, path, overwrite: true); // atomic rename on POSIX — a crash never leaves half a file (the mode rides along)
        }
        catch (Exception ex)
        {
            throw new Exception($"could not persist the DNS-override state ({ex.Message}) — refusing to change system DNS without crash-recovery memory");
        }
    }

    private static void DeleteStateFile(string path)
    {
        try { if (File.Exists(path)) { File.Delete(path); } } catch { /* best effort */ }
    }

    // ---- the write: documented external tools behind the exec seam ---------------------------------

    /// <summary>The <c>networksetup -getdnsservers</c> command line. The service name is quoted: names carry spaces
    /// ("USB 10/100/1000 LAN"), and the tokenizer strips the boundary quotes — the name arrives as one argument.</summary>
    internal static string GetDnsArguments(string service) => $"-getdnsservers {Quote(service)}";

    /// <summary>The <c>networksetup -setdnsservers</c> command line: the WHOLE list in one call (never a half-written
    /// list), and an EMPTY list becomes the tool's own <c>Empty</c> keyword — an empty static list is not an accepted
    /// value, and <c>Empty</c> is what hands the service back to automatic (DHCP) DNS.</summary>
    internal static string SetDnsArguments(string service, IReadOnlyList<string> servers) =>
        servers.Count > 0
            ? $"-setdnsservers {Quote(service)} {string.Join(' ', servers)}"
            : $"-setdnsservers {Quote(service)} Empty";

    /// <summary>Write one service's DNS list: a non-zero answer throws with the tool's own first output line (the
    /// actionable diagnosis). Nothing here is fatal to the process — the caller decides.</summary>
    internal static void SetDnsServers(string service, IReadOnlyList<string>? servers)
    {
        var arguments = SetDnsArguments(service, servers ?? []);
        var result = Exec(NetworksetupExe, arguments);
        if (result.ExitCode != 0)
        {
            throw new Exception($"setting the DNS servers of network service {service} failed: {NetworksetupExe} {arguments} exit={result.ExitCode}{Detail(result.Output)}");
        }
    }

    private static void SetDnsServersQuietly(string service, IReadOnlyList<string>? servers)
    {
        try { SetDnsServers(service, servers); } catch { /* best effort by contract */ }
    }

    /// <summary>Flush the resolver cache (and HUP mDNSResponder) after a DNS change — both best effort: a host without
    /// the tools, or one that refuses the HUP, must never fail the install or the restore.</summary>
    internal static void FlushCache()
    {
        foreach (var (fileName, arguments) in FlushCommands)
        {
            try { Exec(fileName, arguments); } catch { /* best effort by contract */ }
        }
    }

    /// <summary>Quote a service name for the composed line: the names come from <c>networksetup</c> itself (spaces and
    /// punctuation, never a double quote), and the runner's tokenizer strips the boundary quotes — so the name reaches the
    /// tool as ONE argument.</summary>
    private static string Quote(string service) => $"\"{service}\"";

    /// <summary>Run one external-tool call. Seam-dispatched: production starts the child process below; tests inject
    /// <see cref="ExecOverride"/> — no test ever runs <c>networksetup</c>, <c>route</c>, <c>dscacheutil</c> or
    /// <c>killall</c>.</summary>
    internal static ExecResult Exec(string fileName, string arguments) => (ExecOverride ?? RealExec)(fileName, arguments);

    private static ExecResult RealExec(string fileName, string arguments)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return new ExecResult(-1, "the macOS network-service tools are macOS-only"); // defensive: production callers are macOS-gated, tests inject the seam
        }

        try
        {
            // #245: through the shared runner — bounded wait with a tree kill on expiry, concurrent stdout/stderr drain.
            var result = Runner.Run(fileName, SplitCommandLine(arguments), ProcessRunner.DefaultTimeout);
            return new ExecResult(result.ExitCode, (result.StandardOutput + result.StandardError).Trim());
        }
        catch (Exception ex)
        {
            throw new Exception($"could not run {fileName} ({ex.Message}) — the network-service DNS override needs the documented macOS tools");
        }
    }

    private static readonly ProcessRunner Runner = new();

    /// <summary>Split a composed command line the way the runner's ArgumentList wants it — the one shared tokenizer
    /// (quotes group, boundary quotes stripped), so the quoted service name survives as one argument.</summary>
    internal static IReadOnlyList<string> SplitCommandLine(string arguments) => ProcessRunner.SplitArguments(arguments);

    /// <summary>The first non-empty line of tool output, truncated so a composed error stays readable.</summary>
    internal static string FirstLine(string output)
    {
        var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        return line.Length > 200 ? line[..200] : line;
    }

    private static string Detail(string output) => FirstLine(output) is { Length: > 0 } line ? $" — {line}" : "";
}
