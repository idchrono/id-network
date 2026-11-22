namespace IdNet.Core.Mesh;

/// <summary>What names one IPv4 datagram across its fragments (RFC 791 reassembly key): source, destination, protocol and the IP
/// identification. Addresses are the header bytes read big-endian, like <see cref="FlowKey"/>.</summary>
internal readonly record struct FragmentKey(uint SrcIp, uint DstIp, byte Protocol, ushort Id);

/// <summary>Which exit peer the later fragments of an IPv4 datagram follow (plan traffic-rules-app-groups): only the FIRST fragment
/// carries the transport ports the flow hook reads, so when the hook sends a first fragment to its app's node the pick is remembered
/// under the datagram's <see cref="FragmentKey"/> and the fragments after it follow — otherwise they would take the unchanged pick
/// order, and a datagram split across two exits is lost. Bounded: at most <see cref="Capacity"/> datagrams, the oldest remembered one
/// evicted first, each answered for <see cref="LifetimeMs"/> (fragments of one datagram leave back to back; this only bounds a lost
/// tail). Allocation-free once built (a fixed ring + a pre-sized index); a node creates it only while a flow hook or a
/// <c>LocalEgress</c> sink is wired. The stored value is a node id or one of <see cref="MeshNode"/>'s two verdict sentinels —
/// <see cref="MeshNode.LocalGatewayId"/> (plan macos-app-groups: the first fragment left through this device, so the later ones
/// are reflected too) or <see cref="EgressRouter.RefusedVerdictId"/> (issue #286: the app row refused the first fragment, so the
/// later ones drop with it) — never confused, node ids are hex.</summary>
internal sealed class FragmentAffinity
{
    /// <summary>Datagrams remembered at most — the oldest goes first when a new one arrives.</summary>
    public const int Capacity = 1024;

    /// <summary>How long a remembered first fragment answers for its datagram, in milliseconds.</summary>
    public const long LifetimeMs = 5_000;

    private readonly object _gate = new();
    private readonly Dictionary<FragmentKey, int> _index = new(Capacity); // key → its ring slot
    private readonly Entry[] _ring = new Entry[Capacity];                 // insertion order: _next is the oldest when full
    private int _next;

    private struct Entry
    {
        public FragmentKey Key;
        public string? NodeId; // null = empty slot
        public long ExpiresAtMs;
    }

    /// <summary>Datagrams currently remembered (expired ones included until they are evicted or overwritten) — never above <see cref="Capacity"/>.</summary>
    public int Count
    {
        get { lock (_gate) { return _index.Count; } }
    }

    /// <summary>Remember what the datagram <paramref name="key"/> names does with its first fragment (a node id, or a
    /// <see cref="MeshNode"/> verdict sentinel): a key seen again (the identification wrapped) is remembered anew as the newest entry.</summary>
    public void Remember(FragmentKey key, string nodeId, long nowMs)
    {
        lock (_gate)
        {
            if (_index.Remove(key, out var stale))
            {
                _ring[stale].NodeId = null; // leaves a hole the ring skips: the key moves to the newest position below
            }

            ref var slot = ref _ring[_next];
            if (slot.NodeId is not null)
            {
                _index.Remove(slot.Key); // full: the oldest remembered datagram goes
            }

            slot = new Entry { Key = key, NodeId = nodeId, ExpiresAtMs = nowMs + LifetimeMs };
            _index[key] = _next;
            _next = (_next + 1) % Capacity;
        }
    }

    /// <summary>What a later fragment of datagram <paramref name="key"/> follows — the node its first fragment left through or a
    /// <see cref="MeshNode"/> verdict sentinel — or null (never remembered, evicted or expired).</summary>
    public string? Lookup(FragmentKey key, long nowMs)
    {
        lock (_gate)
        {
            return _index.TryGetValue(key, out var at) && _ring[at].ExpiresAtMs > nowMs ? _ring[at].NodeId : null;
        }
    }
}
