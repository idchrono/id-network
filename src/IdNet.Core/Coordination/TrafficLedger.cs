using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace IdNet.Core.Coordination;

/// <summary>Additive per-node byte ledger over EVERY frame the coordination server relays
/// (plan sqlite-storage-and-server-dashboard task 07). Fed from both relay paths right next to the existing
/// <c>AccountExitTraffic</c> call sites (<see cref="UdpRelay"/> UDP loop + <see cref="DataLinkServer"/> data-link loop), so its exit
/// subset reconciles with the Devices column while its totals additionally cover plain peer-to-peer relay. The
/// existing <c>ExitTraffic</c> accounting stays untouched — this is a parallel tap, not a replacement.<para/>
/// Hot-path contract (<see cref="Tap"/>, runs once per successfully relayed frame): zero allocations and no locks —
/// only Interlocked/volatile operations. To keep that promise it does NOT read the member table: membership and the
/// gateway flag ride as volatile mirrors updated synchronously (under the very same gate that mutates the table) via
/// <see cref="SetMember"/> on registration/departure — cold path only. Counters live in a
/// <see cref="ConcurrentDictionary{TKey,TValue}"/> keyed by the first 8 bytes of the node id (big-endian u64, read
/// allocation-free from the parsed envelope; two distinct 16-byte ids sharing an 8-byte prefix is cryptographically
/// irrelevant for one mesh), each entry holding Interlocked-updated long fields. The full identity needed for the
/// external nodeIdHex key space is captured once per node (raw bytes at first tap / canonical hex at registration).<para/>
/// Consistency model of <see cref="TakeDelta"/>: every counter field is exchanged to zero atomically but the four
/// exchanges are independent — a frame tapped mid-snapshot may split its contribution across consecutive deltas of
/// different fields of the SAME node. No byte is ever lost or double-counted (each add lands exactly once, each
/// exchange reads exactly what was added), so cumulative totals over the store's UPSERT accumulation are exact and
/// monotonic; only the tick boundary between tx/rx/exit_* can be off by one concurrent frame. Entries are never
/// removed (bounded by distinct node ids seen since boot) so idle ticks return the empty dictionary without touching
/// the map structure.</summary>
public sealed class TrafficLedger
{
    /// <summary>Pending bytes for one node since the previous <see cref="TakeDelta"/>.</summary>
    public readonly record struct Delta(long Tx, long Rx, long ExitTx, long ExitRx);

    private static readonly IReadOnlyDictionary<string, Delta> EmptyDeltas = new Dictionary<string, Delta>();

    // Cached factories for ConcurrentDictionary.GetOrAdd(TKey, Func<TKey,TArg,TValue>, TArg): passing these static
    // delegates lets the dictionary hit its cached-default-factory fast path — no delegate/closure allocation per call.
    private static readonly Func<ulong, byte[], NodeCounters> CreateFromTap = static (_, id) => new NodeCounters(id);
    private static readonly Func<ulong, string, NodeCounters> CreateFromMembership = static (_, hex) => new NodeCounters(null) { HexHint = hex };

    private readonly ConcurrentDictionary<ulong, NodeCounters> _counters = new();

    private sealed class NodeCounters(byte[]? rawId)
    {
        /// <summary>The 16-byte node id as first seen on the tap path (null when membership maintenance created the
        /// entry before any frame). Wire fixes ids at exactly 16 bytes; kept by reference, never copied.</summary>
        public readonly byte[]? RawId = rawId;

        /// <summary>Canonical lowercase nodeIdHex from registration — preferred identity rendering once known.</summary>
        public string? HexHint;

        /// <summary>Volatile mirror of "present in the member table" (0/1). Drives the exit subset exactly like
        /// AccountExitTraffic's both-endpoints-known early return.</summary>
        public int Known;

        /// <summary>Volatile mirror of Member.IsGateway (0/1).</summary>
        public int Gateway;

        // Byte counters — Interlocked.Add / Interlocked.Exchange only.
        public long Tx;     // every relayed frame this node sent through the server
        public long Rx;     // every relayed frame delivered to this node
        public long ExitTx; // subset: frames sent while the destination is a gateway (client → internet-exit direction)
        public long ExitRx; // subset: frames received while the source is a gateway (internet-exit → client direction)

        public string Identity() => HexHint ?? Convert.ToHexString(RawId!).ToLowerInvariant();
    }

    /// <summary>Count one successfully relayed frame of <paramref name="bytes"/> total datagram length travelling
    /// src→dst. Allocation-free: prefix-key lookup + Interlocked/volatile only, no locks, no member-table read — safe
    /// inside the per-frame loops next to RelayTo. Attribution mirrors AccountExitTraffic by construction: totals tx on
    /// the sender, rx on the receiver; exit_tx on the sending side when the destination is a known gateway and
    /// exit_rx on the receiving side when the source is one — each attributed to the CLIENT end exactly as the pair
    /// keys {clientId}:{exitId} report it via GetExitTrafficForClient, and only when BOTH ends are known members.</summary>
    public void Tap(byte[] srcId, byte[] dstId, int bytes)
    {
        if (srcId.Length < 8 || dstId.Length < 8)
        {
            return; // never for parsed frames (Wire fixes ids at 16 bytes); guards the prefix key
        }

        var s = _counters.GetOrAdd(KeyOf(srcId), CreateFromTap, srcId);
        var d = _counters.GetOrAdd(KeyOf(dstId), CreateFromTap, dstId);

        Interlocked.Add(ref s.Tx, bytes);
        Interlocked.Add(ref d.Rx, bytes);

        if (Volatile.Read(ref s.Known) != 0 && Volatile.Read(ref d.Known) != 0)
        {
            if (Volatile.Read(ref d.Gateway) != 0)
            {
                Interlocked.Add(ref s.ExitTx, bytes);
            }

            if (Volatile.Read(ref s.Gateway) != 0)
            {
                Interlocked.Add(ref d.ExitRx, bytes);
            }
        }
    }

    /// <summary>Cold-path membership mirror: call synchronously wherever the member table gains/updates a record
    /// (present=true carries the advertised gateway flag) or removes one (present=false). Sits under the same gate as
    /// the table mutation so classification can never diverge from what AccountExitTraffic would see. Counters of a
    /// departed node survive for the pending TakeDelta; they age out only with the process.</summary>
    public void SetMember(string nodeIdHex, bool present, bool gateway)
    {
        byte[] raw;
        try
        {
            raw = Convert.FromHexString(nodeIdHex);
        }
        catch (FormatException)
        {
            return; // not a hex node id — stay unknown: exit subset conservatively off, totals still tap by prefix
        }

        if (raw.Length < 8)
        {
            return;
        }

        var c = _counters.GetOrAdd(KeyOf(raw), CreateFromMembership, nodeIdHex);
        c.HexHint = nodeIdHex; // canonical form wins over the tap-rendered bytes
        if (present)
        {
            Volatile.Write(ref c.Gateway, gateway ? 1 : 0);
            Volatile.Write(ref c.Known, 1); // last: a frame observing Known also observes the fresh gateway flag
        }
        else
        {
            Volatile.Write(ref c.Known, 0);
            Volatile.Write(ref c.Gateway, 0); // first: never advertise gateway-ness to new taps after departure without presence
        }
    }

    /// <summary>Snapshot-and-zero every pending delta, keyed by lowercase nodeIdHex. Nodes with no traffic since the
    /// previous call are absent — an idle ledger answers the empty dictionary. See the class summary for the exact
    /// per-field consistency guarantee.</summary>
    public IReadOnlyDictionary<string, Delta> TakeDelta()
    {
        Dictionary<string, Delta>? result = null;
        foreach (var kvp in _counters)
        {
            var c = kvp.Value;
            var tx = Interlocked.Exchange(ref c.Tx, 0);
            var rx = Interlocked.Exchange(ref c.Rx, 0);
            var exitTx = Interlocked.Exchange(ref c.ExitTx, 0);
            var exitRx = Interlocked.Exchange(ref c.ExitRx, 0);
            if ((tx | rx | exitTx | exitRx) == 0L)
            {
                continue; // nothing pending — skip even rendering the identity
            }

            (result ??= new Dictionary<string, Delta>(StringComparer.Ordinal))[c.Identity()] = new Delta(tx, rx, exitTx, exitRx);
        }

        return result ?? EmptyDeltas;
    }

    /// <summary>Hand bytes back after a persist failure so the next <see cref="TakeDelta"/> retries them instead of
    /// silently dropping billed traffic (cold path; Interlocked keeps it safe against concurrent taps).</summary>
    public void Restore(string nodeIdHex, Delta delta)
    {
        byte[] raw;
        try
        {
            raw = Convert.FromHexString(nodeIdHex);
        }
        catch (FormatException)
        {
            return; // unaddressable identity: nothing to restore (same rule as SetMember)
        }

        if (raw.Length < 8)
        {
            return;
        }

        var c = _counters.GetOrAdd(KeyOf(raw), CreateFromMembership, nodeIdHex);
        Interlocked.Add(ref c.Tx, delta.Tx);
        Interlocked.Add(ref c.Rx, delta.Rx);
        Interlocked.Add(ref c.ExitTx, delta.ExitTx);
        Interlocked.Add(ref c.ExitRx, delta.ExitRx);
    }

    private static ulong KeyOf(ReadOnlySpan<byte> id) => BinaryPrimitives.ReadUInt64BigEndian(id[..8]);
}
