using IdNet.Client.Tunnel;
using IdNet.Core.Mesh;

namespace IdNet.Client.App;

/// <summary>Android 10+'s answer to "which exit node is this flow's app pinned to" (plan traffic-rules-app-groups step 6.4) — the
/// <see cref="IAppFlowGateways"/> behind <c>AndroidPlatform</c>, kept pure so it is tested off-device: the platform injects the two
/// system lookups (<c>ConnectivityManager.getConnectionOwnerUid</c>: a flow's owner uid; <c>PackageManager.getPackagesForUid</c>: that
/// uid's packages) and a live reader of the session's <see cref="AppRoutes"/>.
/// <para/>
/// A NEW flow is resolved once: the routes are read live; when no tunnel app's group names a node nothing is asked (the answer is null
/// whoever owns the flow); otherwise owner uid → its packages → the FIRST of them that is a tunnel app → its group's node. A group that
/// names no node (<c>""</c>), a "this device" app (it never enters the VPN anyway), an app in no group, an unknown owner, a uid without
/// packages and a failed lookup all answer null — no opinion: the flow takes the usual exit pick. Never <c>"local"</c>.
/// <para/>
/// The answer, null included, is cached per flow — protocol + source port + destination + destination port (the source address is
/// always this session's VPN address) — so a flow costs one lookup, and a routes change reaches NEW flows only: open connections keep
/// their node. A flow is forgotten after <see cref="UdpIdleMs"/> (UDP) / <see cref="TcpIdleMs"/> (TCP) without a packet; at most
/// <see cref="MaxFlows"/> are kept — inserting into a full cache first drops every expired flow, then, when every flow is still live,
/// the least recently seen one (it is resolved anew on its next packet). A uid's packages are trusted for <see cref="UidTtlMs"/> (uids
/// are reused after an uninstall); that cache is bounded by the device's uids. Any exception from the lookups answers null and is
/// logged at most once per <see cref="WarnIntervalMs"/>. Thread-safe; the packet path's cache hit is one lock and one dictionary
/// lookup, and the lookups themselves run outside the lock.</summary>
public sealed class AppFlowGatewayResolver : IAppFlowGateways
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

    /// <summary>How long a uid's package list is trusted (10 min), in milliseconds.</summary>
    public const long UidTtlMs = 10 * 60_000;

    /// <summary>The minimum spacing of two "lookup failed" warnings (1 min), in milliseconds.</summary>
    public const long WarnIntervalMs = 60_000;

    private readonly object _gate = new();
    private readonly Func<FlowKey, int?> _ownerUid;
    private readonly Func<int, IReadOnlyList<string>> _packagesForUid;
    private readonly Func<AppRoutes> _routes;
    private readonly Func<long> _nowMs;
    private readonly Action<string> _warn;
    private readonly Dictionary<FlowCacheKey, FlowEntry> _flows = [];
    private readonly Dictionary<int, UidEntry> _uids = [];
    private long? _lastWarnMs;       // null until the first warning
    private int _suppressedWarnings; // failures since the last warning, reported with the next one

    /// <summary>What names a flow in the cache: its 5-tuple without the source address (always this session's VPN address).</summary>
    private readonly record struct FlowCacheKey(byte Protocol, int SrcPort, uint DstIp, int DstPort);

    /// <summary>One cached answer: the node (null = no opinion) and when the flow last sent a packet.</summary>
    private sealed class FlowEntry(string? node, long lastSeenMs)
    {
        public string? Node = node;
        public long LastSeenMs = lastSeenMs;
    }

    /// <summary>A uid's packages as the system listed them, and when.</summary>
    private readonly record struct UidEntry(IReadOnlyList<string> Packages, long FetchedMs);

    /// <param name="ownerUid">The uid owning the flow's socket, or null when the system knows none (<c>Process.INVALID_UID</c>).</param>
    /// <param name="packagesForUid">The packages sharing a uid (empty when none).</param>
    /// <param name="routes">A FRESH read of the live session's app routes (<c>DesktopApp.SessionAppRoutes()</c>), called on every miss.</param>
    /// <param name="nowMs">Monotonic clock in milliseconds (default <see cref="Environment.TickCount64"/>; test seam).</param>
    /// <param name="warn">Where the rate-limited "lookup failed" warning goes (default <see cref="AppLog.Warn"/>; test seam).</param>
    public AppFlowGatewayResolver(Func<FlowKey, int?> ownerUid, Func<int, IReadOnlyList<string>> packagesForUid, Func<AppRoutes> routes,
        Func<long>? nowMs = null, Action<string>? warn = null)
    {
        _ownerUid = ownerUid;
        _packagesForUid = packagesForUid;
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
    public string? GatewayFor(FlowKey flow)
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
                return hit.Node;
            }
        }

        var node = Resolve(flow, now); // outside the lock: binder calls on Android
        lock (_gate)
        {
            Remember(key, node, now);
        }

        return node;
    }

    /// <summary>A cache miss: the live routes; then — only when some tunnel app's group names a node — owner uid → its packages → the
    /// first of them that is a tunnel app → its node. Never throws: a failing lookup answers null and warns (rate-limited).</summary>
    private string? Resolve(FlowKey flow, long now)
    {
        try
        {
            var routes = _routes();
            if (!AnyNode(routes))
            {
                return null; // null whoever owns the flow — ask the system nothing
            }

            if (_ownerUid(flow) is not { } uid)
            {
                return null; // the system knows no owner
            }

            foreach (var package in PackagesOf(uid, now))
            {
                if (routes.TunnelApps.TryGetValue(package, out var gateway))
                {
                    return NodeOf(gateway); // the FIRST tunnel app of a (shared) uid decides — "" = no node chosen
                }
            }

            return null; // none of the uid's packages is a tunnel app ("this device" apps included)
        }
        catch (Exception ex)
        {
            Warn(ex, now);
            return null;
        }
    }

    /// <summary>The packages of <paramref name="uid"/>: cached for <see cref="UidTtlMs"/>, otherwise listed by the system anew (outside
    /// the lock). A failing listing is not cached.</summary>
    private IReadOnlyList<string> PackagesOf(int uid, long now)
    {
        lock (_gate)
        {
            if (_uids.TryGetValue(uid, out var cached) && now - cached.FetchedMs < UidTtlMs)
            {
                return cached.Packages;
            }
        }

        var packages = _packagesForUid(uid);
        lock (_gate)
        {
            _uids[uid] = new UidEntry(packages, now);
        }

        return packages;
    }

    /// <summary>Caches <paramref name="node"/> for <paramref name="key"/> (caller holds the lock). A known key — an expired flow resolved
    /// anew, or two callers that missed at once — is refreshed in place; a new key in a full cache makes room first (<see cref="Sweep"/>).</summary>
    private void Remember(FlowCacheKey key, string? node, long now)
    {
        if (_flows.TryGetValue(key, out var known))
        {
            known.Node = node;
            known.LastSeenMs = now;
            return;
        }

        if (_flows.Count >= MaxFlows)
        {
            Sweep(now);
        }

        _flows.Add(key, new FlowEntry(node, now));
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

    /// <summary>True when some tunnel app's group names a node.</summary>
    private static bool AnyNode(AppRoutes routes)
    {
        foreach (var gateway in routes.TunnelApps.Values)
        {
            if (NodeOf(gateway) is not null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A tunnel app's gateway as a node id: null for "" (no node chosen) and for <c>local</c> (never a node).</summary>
    private static string? NodeOf(string gateway)
    {
        var node = gateway.Trim();
        return node.Length == 0 || node == Gateway.Local ? null : node;
    }

    private static long IdleMs(byte protocol) => protocol == IpProtoTcp ? TcpIdleMs : UdpIdleMs;
}
