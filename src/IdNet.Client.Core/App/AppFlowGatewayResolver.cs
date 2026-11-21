using IdNet.Client.Tunnel;
using IdNet.Core.Mesh;

namespace IdNet.Client.App;

/// <summary>The answer to "which app is this flow" for hosts that identify an app per flow, on the packet that
/// already reached the TUN (plan traffic-rules-app-groups step 6.4; generalised to an OWNER KEY by plan macos-app-groups; the app is the
/// ANSWER since plan one-routing-table #283 — the ONE TABLE's app rows decide what that app does) — the
/// <see cref="IAppFlowIdentities"/> behind <c>AndroidPlatform</c> (10+) and <c>MacPlatform</c>, kept pure so it is tested
/// off-device: the platform injects the two system lookups and a live reader of the session's <see cref="AppRoutes"/>. The owner key is
/// whatever the host's socket-owner lookup yields: on Android a uid (<c>ConnectivityManager.getConnectionOwnerUid</c>, its app ids via
/// <c>PackageManager.getPackagesForUid</c>); on macOS a pid (the kernel's PCB list, its app id via <c>proc_pidpath</c> → bundle id or
/// executable path).
/// <para/>
/// A NEW flow is resolved once: the table is read live; when no enabled app row names an app nothing is asked (the answer is null
/// whoever owns the flow); otherwise owner key → its app ids → the FIRST of them that a row names — gateway, <c>local</c> and
/// <c>block</c> rows all name their app, a refused app still needs an identity for its own row to answer it. An app no row names,
/// an unknown owner, an owner without app ids and a failed lookup all answer null — no opinion: the packet takes the
/// destination-only walk. The resolver never interprets the row: naming the app is the whole answer, the ONE table decides
/// what that app's traffic does.
/// <para/>
/// The answer, null included, is cached per flow — protocol + source port + destination + destination port (the source address is
/// always this session's tunnel address) — so a flow costs one lookup, and a routes change reaches NEW flows only: open connections keep
/// their node. A flow is forgotten after <see cref="UdpIdleMs"/> (UDP) / <see cref="TcpIdleMs"/> (TCP) without a packet; at most
/// <see cref="MaxFlows"/> are kept — inserting into a full cache first drops every expired flow, then, when every flow is still live,
/// the least recently seen one (it is resolved anew on its next packet). An owner's app ids are trusted for the owner TTL — a
/// constructor parameter, default <see cref="DefaultOwnerTtlMs"/> (Android uids are reused after an uninstall; macOS passes a shorter
/// TTL because pids are reused far sooner); that cache is bounded by the host's owners. Any exception from the lookups answers null and is
/// logged at most once per <see cref="WarnIntervalMs"/>. Thread-safe; the packet path's cache hit is one lock and one dictionary
/// lookup, and the lookups themselves run outside the lock.</summary>
public sealed class AppFlowGatewayResolver : IAppFlowIdentities
{
    /// <summary>The IP protocol number of TCP (<c>IPPROTO_TCP</c>) — one of the two the owner lookup takes.</summary>
    public const byte IpProtoTcp = 6;

    /// <summary>The IP protocol number of UDP (<c>IPPROTO_UDP</c>) — one of the two the owner lookup takes.</summary>
    public const byte IpProtoUdp = 17;

    /// <summary>Flows remembered at most.</summary>
    public const int MaxFlows = 8192;

    /// <summary>A UDP flow is forgotten after this long without a packet (2 min), in milliseconds.</summary>
    public const long UdpIdleMs = 2 * 60_000;

    /// <summary>A TCP flow is forgotten after this long without a packet (30 min), in milliseconds.</summary>
    public const long TcpIdleMs = 30 * 60_000;

    /// <summary>How long an owner's app ids are trusted unless the constructor says otherwise (10 min — Android's uid → packages; plan
    /// macos-app-groups), in milliseconds.</summary>
    public const long DefaultOwnerTtlMs = 10 * 60_000;

    /// <summary>The minimum spacing of two "lookup failed" warnings (1 min), in milliseconds.</summary>
    public const long WarnIntervalMs = 60_000;

    private readonly object _gate = new();
    private readonly Func<FlowKey, int?> _ownerOf;
    private readonly Func<int, IReadOnlyList<string>> _appsOf;
    private readonly long _ownerTtlMs;
    private readonly Func<AppRoutes> _routes;
    private readonly Func<long> _nowMs;
    private readonly Action<string> _warn;
    private readonly Dictionary<FlowCacheKey, FlowEntry> _flows = [];
    private readonly Dictionary<int, OwnerEntry> _owners = [];
    private long? _lastWarnMs;       // null until the first warning
    private int _suppressedWarnings; // failures since the last warning, reported with the next one

    /// <summary>What names a flow in the cache: its 5-tuple without the source address (always this session's tunnel address).</summary>
    private readonly record struct FlowCacheKey(byte Protocol, int SrcPort, uint DstIp, int DstPort);

    /// <summary>One cached answer: the app id (null = no opinion) and when the flow last sent a packet.</summary>
    private sealed class FlowEntry(string? app, long lastSeenMs)
    {
        public string? App = app;
        public long LastSeenMs = lastSeenMs;
    }

    /// <summary>An owner's app ids as the system listed them, and when.</summary>
    private readonly record struct OwnerEntry(IReadOnlyList<string> Apps, long FetchedMs);

    /// <param name="ownerOf">The owner key of the flow's socket (Android: its uid; macOS: its pid), or null when the system knows none
    /// (<c>Process.INVALID_UID</c>, no matching socket).</param>
    /// <param name="appsOf">An owner's app ids (Android: the packages sharing the uid; macOS: the pid's bundle id or executable path) —
    /// empty when none.</param>
    /// <param name="routes">A FRESH read of the live session's app routes (<c>DesktopApp.SessionAppRoutes()</c>), called on every miss.</param>
    /// <param name="nowMs">Monotonic clock in milliseconds (default <see cref="Environment.TickCount64"/>; test seam).</param>
    /// <param name="warn">Where the rate-limited "lookup failed" warning goes (default <see cref="AppLog.Warn"/>; test seam).</param>
    /// <param name="ownerTtlMs">How long an owner's app ids are trusted, in milliseconds (default <see cref="DefaultOwnerTtlMs"/>; plan
    /// macos-app-groups: macOS passes 30 s because pids are reused).</param>
    public AppFlowGatewayResolver(Func<FlowKey, int?> ownerOf, Func<int, IReadOnlyList<string>> appsOf, Func<AppRoutes> routes,
        Func<long>? nowMs = null, Action<string>? warn = null, long ownerTtlMs = DefaultOwnerTtlMs)
    {
        _ownerOf = ownerOf;
        _appsOf = appsOf;
        _ownerTtlMs = ownerTtlMs;
        _routes = routes;
        _nowMs = nowMs ?? (() => Environment.TickCount64);
        _warn = warn ?? (m => AppLog.Warn(m));
    }

    /// <summary>Flows cached right now (expired ones included until an insert into a full cache sweeps them) — never above
    /// <see cref="MaxFlows"/>. Test seam.</summary>
    internal int FlowCount
    {
        get { lock (_gate) { return _flows.Count; } }
    }

    /// <inheritdoc />
    public string? AppFor(FlowKey flow)
    {
        if (flow.Protocol is not (IpProtoTcp or IpProtoUdp))
        {
            return null; // the owner lookup takes TCP / UDP only (IpV4.TryFlow yields nothing else)
        }

        var key = new FlowCacheKey(flow.Protocol, flow.SrcPort, flow.DstIp, flow.DstPort);
        var now = _nowMs();
        lock (_gate)
        {
            if (_flows.TryGetValue(key, out var hit) && now - hit.LastSeenMs < IdleMs(flow.Protocol))
            {
                hit.LastSeenMs = now;
                return hit.App;
            }
        }

        var app = Resolve(flow, now); // outside the lock: binder calls on Android, sysctl / proc_pidpath on macOS
        lock (_gate)
        {
            Remember(key, app, now);
        }

        return app;
    }

    /// <summary>A cache miss: the live table rows; then — only when some row names an app — owner key → its app ids → the first of
    /// them that a row names (gateway rows first, as today). Never throws: a failing lookup answers null and warns (rate-limited).</summary>
    private string? Resolve(FlowKey flow, long now)
    {
        try
        {
            var routes = _routes();
            if (routes.Named.Count == 0)
            {
                return null; // no app row anywhere — ask the system nothing
            }

            if (_ownerOf(flow) is not { } owner)
            {
                return null; // the system knows no owner
            }

            foreach (var app in AppsOf(owner, now))
            {
                if (routes.Named.Contains(app))
                {
                    return app; // the FIRST row-named app of an owner (an Android shared uid) decides — what it DOES is the table's
                }
            }

            return null; // none of the owner's app ids is named by a row
        }
        catch (Exception ex)
        {
            Warn(ex, now);
            return null;
        }
    }

    /// <summary>The app ids of <paramref name="owner"/>: cached for the owner TTL, otherwise listed by the system anew (outside the
    /// lock). A failing listing is not cached.</summary>
    private IReadOnlyList<string> AppsOf(int owner, long now)
    {
        lock (_gate)
        {
            if (_owners.TryGetValue(owner, out var cached) && now - cached.FetchedMs < _ownerTtlMs)
            {
                return cached.Apps;
            }
        }

        var apps = _appsOf(owner);
        lock (_gate)
        {
            _owners[owner] = new OwnerEntry(apps, now);
        }

        return apps;
    }

    /// <summary>Caches <paramref name="app"/> for <paramref name="key"/> (caller holds the lock). A known key — an expired flow resolved
    /// anew, or two callers that missed at once — is refreshed in place; a new key in a full cache makes room first (<see cref="Sweep"/>).</summary>
    private void Remember(FlowCacheKey key, string? app, long now)
    {
        if (_flows.TryGetValue(key, out var known))
        {
            known.App = app;
            known.LastSeenMs = now;
            return;
        }

        if (_flows.Count >= MaxFlows)
        {
            Sweep(now);
        }

        _flows.Add(key, new FlowEntry(app, now));
    }

    /// <summary>Makes room in a full flow cache (caller holds the lock): drops every expired flow, then — when every flow is still live —
    /// the least recently seen one. Removing entries while enumerating a Dictionary is supported since .NET Core 3.0.</summary>
    private void Sweep(long now)
    {
        var oldest = default(FlowCacheKey);
        var oldestSeenMs = long.MaxValue;
        foreach (var (key, entry) in _flows)
        {
            if (now - entry.LastSeenMs >= IdleMs(key.Protocol))
            {
                _flows.Remove(key);
            }
            else if (entry.LastSeenMs < oldestSeenMs)
            {
                oldest = key;
                oldestSeenMs = entry.LastSeenMs;
            }
        }

        if (_flows.Count >= MaxFlows)
        {
            _flows.Remove(oldest); // every flow is live: the least recently seen goes and is resolved anew on its next packet
        }
    }

    /// <summary>Logs a failed lookup at most once per <see cref="WarnIntervalMs"/>, counting the ones in between.</summary>
    private void Warn(Exception ex, long now)
    {
        int suppressed;
        lock (_gate)
        {
            if (_lastWarnMs is { } last && now - last < WarnIntervalMs)
            {
                _suppressedWarnings++;
                return;
            }

            _lastWarnMs = now;
            suppressed = _suppressedWarnings;
            _suppressedWarnings = 0;
        }

        var more = suppressed > 0 ? $" (+{suppressed} suppressed)" : "";
        _warn($"app groups: could not tell which app owns a flow ({ex.GetType().Name}: {ex.Message}) — such flows take the usual exit pick{more}");
    }

    private static long IdleMs(byte protocol) => protocol == IpProtoTcp ? TcpIdleMs : UdpIdleMs;
}
