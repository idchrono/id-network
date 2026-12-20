using System.Collections.Frozen;
using IdNet.Client.App;
using IdNet.Client.Tunnel;
using IdNet.Core.Net;

namespace IdNet.Client.Linux;

/// <summary>Which exit node each SNAT port-range slot stands for in one Linux app session (plan traffic-rules-app-groups step 5) —
/// the table both halves of a per-app exit node read: the scope watcher marks an app's cgroup scope with its node's slot
/// (<see cref="MarksFor"/>), the kernel SNATs the app's tunnelled TCP / UDP into that slot's source-port range
/// (<see cref="Rt.AppPortRange"/>), and the engine's flow hook reads the node back from the source port (<see cref="GatewayForPort"/>).
/// <para/>
/// Slots 1–15 go to the distinct nodes of the current routes in group order and are sticky for the session: a node keeps its slot
/// while any app group still uses it. A freed slot keeps pointing at its old node — the connections it already carries stay on that
/// node — until it is reused: a returning node takes its own freed slot back, a new node takes a never-used slot first, then the
/// oldest-freed one (whose surviving connections then follow the new node). A node past the 15th (only a hand-edited
/// <c>routing.json</c> gets there) has no slot of its own: its apps ride slot 0 — no app opinion, the domain rules and the Connection
/// page target decide — and the session says so ONCE; the slotless ids ride the snapshot as <see cref="OverflowNodes"/> (spec #370).
/// Updates are serialized under a lock; the packet path reads an immutable snapshot without locking.</summary>
public sealed class AppGatewaySlots
{
    private readonly object _gate = new();
    private readonly Action<string> _warn;
    private readonly string?[] _nodes = new string?[Rt.AppSlots]; // slot → its node: in use, or freed and not reused yet; null = never used (slot 0 never is)
    private readonly bool[] _inUse = new bool[Rt.AppSlots];
    private readonly long[] _freedAt = new long[Rt.AppSlots];      // free order: the smallest is the oldest-freed slot
    private long _frees;
    private bool _overflowWarned;
    private IReadOnlyList<string> _overflow = []; // the slotless ids of the last Publish (spec #370): republished when they change, even with no slot change
    private volatile Snapshot _snapshot = new(new string?[Rt.AppSlots], FrozenDictionary<string, int>.Empty, []);

    /// <summary>What readers see without the lock: slot → node for <see cref="GatewayForPort"/> (freed slots included — their open
    /// connections still belong to that node), node → slot for the nodes the routes use right now, and the node ids that got no
    /// slot this session (spec #370's <see cref="OverflowNodes"/> projection).</summary>
    private sealed record Snapshot(string?[] PortNodes, IReadOnlyDictionary<string, int> NodeSlots, IReadOnlyList<string> Overflow);

    /// <param name="warn">Where the one "more than 15 exit nodes" warning goes (default <see cref="AppLog.Warn"/>; test seam).</param>
    public AppGatewaySlots(Action<string>? warn = null) => _warn = warn ?? (m => AppLog.Warn(m));

    /// <summary>Re-read the routes: free the slots of nodes no app group uses any more, give every newly used node a slot (see the
    /// class summary for the order). Called by the scope watcher on every tick, before it computes the scopes' marks.</summary>
    public void Update(AppRoutes routes)
    {
        lock (_gate)
        {
            var wanted = NodesOf(routes);
            var used = new HashSet<string>(wanted, StringComparer.Ordinal);
            var changed = false;
            for (var slot = 1; slot < Rt.AppSlots; slot++)
            {
                if (_inUse[slot] && !used.Contains(_nodes[slot]!))
                {
                    _inUse[slot] = false; // freed — it keeps pointing at its node until reused
                    _freedAt[slot] = ++_frees;
                    changed = true;
                }
            }

            foreach (var node in wanted)
            {
                var own = Held(node) > 0 ? -1 : FreedSlotOf(node);
                if (own > 0)
                {
                    _inUse[own] = true; // a returning node reclaims its own slot: nothing is re-pointed
                    changed = true;
                }
            }

            List<string>? overflow = null;
            foreach (var node in wanted)
            {
                if (Held(node) > 0)
                {
                    continue; // sticky
                }

                var slot = NeverUsedSlot();
                if (slot < 0)
                {
                    slot = OldestFreedSlot();
                }

                if (slot < 0)
                {
                    (overflow ??= []).Add(node); // all 15 slots in use: slot 0
                    continue;
                }

                if (_nodes[slot] is { } previous)
                {
                    AppLog.Debug($"app groups: port slot {slot} re-pointed from exit node {previous} to {node} — connections it still carries follow");
                }

                _nodes[slot] = node;
                _inUse[slot] = true;
                changed = true;
                var (first, last) = Rt.AppPortRange(slot);
                AppLog.Debug($"app groups: exit node {node} rides port slot {slot} ({first}–{last})");
            }

            if (overflow is not null && !_overflowWarned)
            {
                _overflowWarned = true;
                _warn($"app groups use more than {Rt.AppSlots - 1} exit nodes (routing.json edited by hand?) — {string.Join(", ", overflow)} get no port slot this session: their apps follow the domain rules and the Connection page target");
            }

            IReadOnlyList<string> overflowNodes = overflow ?? [];
            if (changed || !_snapshot.Overflow.SequenceEqual(overflowNodes, StringComparer.Ordinal))
            {
                _overflow = overflowNodes; // the slotless list rides the snapshot: it must republish when overflow resolves even with no slot change
                Publish();
            }
        }
    }

    /// <summary>The node ids that got no port slot in this session, in group order (only a hand-edited <c>routing.json</c> gets
    /// there) — empty while every node holds a slot. Spec #370's runtime projection: <c>LinuxPlatform.AppFlowSlotOverflow</c> →
    /// <c>GET /api/state.appSlotOverflow</c> → the Traffic page's overflow banner and row markers.</summary>
    public IReadOnlyList<string> OverflowNodes => _snapshot.Overflow;

    /// <summary>The slot <paramref name="nodeId"/> holds right now (1–15), or 0 when it has none (unused, or past the 15th node).</summary>
    public int SlotOf(string nodeId) => _snapshot.NodeSlots.TryGetValue(nodeId, out var slot) ? slot : 0;

    /// <summary>The node a tunnelled source port stands for: a port inside slot k ≥ 1's range (<see cref="Rt.AppPortRange"/>) whose slot
    /// was ever given a node → that node (a freed, not yet reused slot still answers its old node); range 0, a never-used slot or a
    /// port outside 1024–65535 → null. Lock-free.</summary>
    public string? GatewayForPort(int port)
    {
        var slot = Rt.AppPortSlot(port);
        return slot > 0 ? _snapshot.PortNodes[slot] : null;
    }

    /// <summary>The mark of every app the routes name: a tunnel app with a node → its node's slot mark (<see cref="Rt.AppTunnelMark"/>,
    /// slot 0 for a node without a slot), a tunnel app whose group names no node (<c>""</c>) → slot 0's mark, a "this device" app →
    /// <see cref="Rt.AppLocalMark"/>. Keyed by each app id both as given and without a trailing <c>.desktop</c> (first entry wins) —
    /// read with <see cref="Lookup"/>, the same tolerance as <see cref="AppScopeName.IsAllowed(string, IEnumerable{string})"/>. Reads the
    /// slots as they are: <see cref="Update"/> with the same routes first.</summary>
    public IReadOnlyDictionary<string, int> MarksFor(AppRoutes routes)
    {
        var marks = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (app, gateway) in routes.TunnelApps)
        {
            var node = gateway.Trim();
            Add(app, Rt.AppTunnelMark(node.Length == 0 || node == Gateway.Local ? 0 : SlotOf(node)));
        }

        foreach (var app in routes.LocalApps)
        {
            Add(app, Rt.AppLocalMark);
        }

        return marks;

        void Add(string raw, int mark)
        {
            var id = raw.Trim();
            if (id.Length > 0)
            {
                marks.TryAdd(id, mark);
                marks.TryAdd(AppScopeName.StripDesktop(id), mark);
            }
        }
    }

    /// <summary>The mark of one app (a scope's desktop-id) under <paramref name="routes"/> — see <see cref="MarksFor"/>; null when no
    /// app group names it.</summary>
    public int? MarkFor(string appId, AppRoutes routes) => Lookup(appId, MarksFor(routes));

    /// <summary>A desktop-id's mark in a <see cref="MarksFor"/> map: as given, then without a trailing <c>.desktop</c>.</summary>
    public static int? Lookup(string desktopId, IReadOnlyDictionary<string, int> marks) =>
        marks.TryGetValue(desktopId, out var mark) || marks.TryGetValue(AppScopeName.StripDesktop(desktopId), out mark) ? mark : null;

    /// <summary>The distinct node ids the routes' tunnel apps use, in group order (blank = no node chosen, never a slot).</summary>
    private static List<string> NodesOf(AppRoutes routes)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var nodes = new List<string>();
        foreach (var gateway in routes.TunnelApps.Values)
        {
            var node = gateway.Trim();
            if (node.Length > 0 && node != Gateway.Local && seen.Add(node))
            {
                nodes.Add(node);
            }
        }

        return nodes;
    }

    private int Held(string node)
    {
        for (var slot = 1; slot < Rt.AppSlots; slot++)
        {
            if (_inUse[slot] && _nodes[slot] == node)
            {
                return slot;
            }
        }

        return -1;
    }

    private int FreedSlotOf(string node)
    {
        for (var slot = 1; slot < Rt.AppSlots; slot++)
        {
            if (!_inUse[slot] && _nodes[slot] == node)
            {
                return slot;
            }
        }

        return -1;
    }

    private int NeverUsedSlot()
    {
        for (var slot = 1; slot < Rt.AppSlots; slot++)
        {
            if (_nodes[slot] is null)
            {
                return slot;
            }
        }

        return -1;
    }

    private int OldestFreedSlot()
    {
        var oldest = -1;
        for (var slot = 1; slot < Rt.AppSlots; slot++)
        {
            if (!_inUse[slot] && _nodes[slot] is not null && (oldest < 0 || _freedAt[slot] < _freedAt[oldest]))
            {
                oldest = slot;
            }
        }

        return oldest;
    }

    private void Publish()
    {
        var ports = new string?[Rt.AppSlots];
        var held = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var slot = 1; slot < Rt.AppSlots; slot++)
        {
            ports[slot] = _nodes[slot];
            if (_inUse[slot])
            {
                held[_nodes[slot]!] = slot;
            }
        }

        _snapshot = new Snapshot(ports, held, _overflow); // one volatile swap: readers see the old table or the new one, whole
    }
}
