using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using IdNet.Core.Crypto;
using IdNet.Core.Protocol;

namespace IdNet.Core.Coordination;

// #641: the data-link server's vocabulary — the member's session it binds a link to. It stays CoordinationServer-nested
// (the internal types the tests and collaborators reference are untouched); the alias keeps the moved bodies verbatim.
using UdpSession = IdNet.Core.Coordination.CoordinationServer.UdpSession;

/// <summary>A member's TCP data-link (plan tcp-data-transport): the relay side enqueues datagrams without ever
/// blocking (bounded, drop-oldest — a stalled consumer only loses its OWN oldest frames), and one writer task drains
/// the queue onto the raw socket with <see cref="DataLinkFraming"/>. Closing is idempotent and ends the writer.
/// #641: moved here verbatim from the <see cref="CoordinationServer"/> façade with the data-link plane that owns it —
/// the relay side (<see cref="UdpRelay"/>) enqueues onto it, the read loop below binds and drains it.</summary>
internal sealed class DataLink
{
    private const int QueueCapacity = 1024;

    /// <summary>Plan server-admission-hardening #213 AC 5: the queue bound that MATTERS is BYTES — a stalled consumer may
    /// otherwise pin <see cref="QueueCapacity"/> x ≤64 KiB ≈ 66 MB per member. 8 MiB is generous for a home link and ~8x
    /// below the old worst case even at max frames; the frame cap stays as the second bound.</summary>
    internal const int QueueByteBudget = 8 * 1024 * 1024;
    private readonly TcpClient _conn;
    private readonly Stream _raw;
    private readonly Channel<byte[]> _queue;
    private readonly Action _onDropped;
    private readonly CancellationTokenSource _cts = new();
    private long _queuedBytes;
    private int _closed;

    /// <summary>The session this link is bound to (plan per-client-keys): its link keys seal and open everything on the
    /// link, and closing the session closes the link.</summary>
    public UdpSession Session { get; }

    public DataLink(UdpSession session, TcpClient conn, Stream raw, Action onDropped)
    {
        Session = session;
        _conn = conn;
        _raw = raw;
        _onDropped = onDropped;
        // SingleReader=false (#213): the enqueue path also drains oldest-first when the BYTE budget bites, not only the writer.
        _queue = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(QueueCapacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = false },
            item =>
            {
                Interlocked.Add(ref _queuedBytes, -item.Length); // the channel's own overflow drop: keep the byte sum exact
                onDropped();
            });
        _ = WriterAsync();
    }

    /// <summary>Queued payload bytes right now — test/heartbeat seam for the #213 byte bound.</summary>
    internal long QueuedBytes => Interlocked.Read(ref _queuedBytes);

    /// <summary>Never blocks: a full queue drops its oldest frame — by COUNT (channel overflow) and by BYTES
    /// (plan #213 AC 5: enqueue drains oldest until the sum is back inside <see cref="QueueByteBudget"/>; the measured
    /// overshoot is at most one more frame than the budget). False only once the link is closed.</summary>
    public bool TryEnqueue(byte[] datagram)
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            return false;
        }

        Interlocked.Add(ref _queuedBytes, datagram.Length);
        if (!_queue.Writer.TryWrite(datagram))
        {
            Interlocked.Add(ref _queuedBytes, -datagram.Length); // completed queue (closed link)
            return false;
        }

        while (Interlocked.Read(ref _queuedBytes) > QueueByteBudget && _queue.Reader.TryRead(out var oldest))
        {
            Interlocked.Add(ref _queuedBytes, -oldest.Length); // a drained item never fires itemDropped — account it here
            _onDropped();
        }

        return true;
    }

    private async Task WriterAsync()
    {
        try
        {
            await foreach (var d in _queue.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                await DataLinkFraming.WriteAsync(_raw, d, _cts.Token).ConfigureAwait(false);
                Interlocked.Add(ref _queuedBytes, -d.Length); // handed to the socket: no longer pinned memory
            }
        }
        catch { /* socket gone or link closed — the read loop observes it and unbinds */ }
        finally { Close(); }
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        _queue.Writer.TryComplete();
        try { _cts.Cancel(); } catch { /* already disposed */ }
        try { _conn.Dispose(); } catch { /* already gone */ }
    }
}

/// <summary>#641: the coordination server's TCP DATA-LINK plane, extracted verbatim from the <see cref="CoordinationServer"/>
/// façade (plan tcp-data-transport): the hello validation (<see cref="AcceptDataLinkAsync"/> — the session must still be
/// current and the registration's DataToken must match, constant-time) and the accepted-link read loop
/// (<see cref="DataLinkLoopAsync"/> — bind, then read <see cref="DataLinkFraming"/> frames, open them under the session's
/// link-c2s key and relay them exactly like the UDP default branch, with the #631 per-stage drop attribution). The
/// <see cref="DataLink"/> send-queue type rides here with the plane that owns it. The façade keeps the public surface and
/// the accept loop; the control handler reaches this plane through the collaborator. It references only the
/// <see cref="ServerContext"/> (the registry under the Gate lock, the counters, the liveness stamp, the traffic tap) and
/// the <see cref="UdpRelay"/> it hands relays to — never the façade back. The anti-spoof, bind-race and #213 byte-bound
/// postures are unchanged.</summary>
internal sealed class DataLinkServer
{
    private readonly ServerContext _ctx;
    private readonly UdpRelay _relay; // the relay the link frames ride: RelayTo re-seals toward the destination, AccountExitTraffic attributes the bytes

    internal DataLinkServer(ServerContext ctx, UdpRelay relay)
    {
        _ctx = ctx;
        _relay = relay;
    }

    // ---- Data plane (TCP data-links, plan tcp-data-transport) -------------------------

    /// <summary>Validates a <see cref="DataLinkHello"/> that opened under <paramref name="session"/>'s link-c2s key: the
    /// session must still be its member's current one, and the hello must name that member and carry this registration's
    /// <see cref="Registered.DataToken"/> (constant-time) — another node's token, or an older registration's, is refused.
    /// Replies <see cref="DataLinkAccepted"/> sealed under the session's link-s2c key. Null = refused (the caller closes
    /// without writing anything).</summary>
    internal async Task<UdpSession?> AcceptDataLinkAsync(UdpSession session, DataLinkHello hello, Stream raw, string remote, CancellationToken ct)
    {
        var member = session.Member;
        var shortId = member.NodeIdHex[..Math.Min(8, member.NodeIdHex.Length)];
        byte[]? expected; bool current;
        lock (_ctx.Gate)
        {
            current = ReferenceEquals(member.Udp, session) && _ctx.Net.Members.TryGetValue(member.NodeIdHex, out var cur) && ReferenceEquals(cur, member);
            expected = member.DataToken;
        }

        byte[] provided;
        try { provided = Convert.FromHexString(hello.Token ?? ""); }
        catch (FormatException) { provided = []; }

        if (!current || expected is null || hello.NodeIdHex != member.NodeIdHex || !CryptographicOperations.FixedTimeEquals(expected, provided))
        {
            _ctx.Diag?.Invoke($"data-link: {remote} node={shortId} refused — {(!current ? "session no longer current" : "token mismatch")}");
            return null;
        }

        await raw.WriteAsync(DataLinkFraming.SealOpening(session.LinkTx, new DataLinkAccepted()), ct).ConfigureAwait(false); // before the link's writer exists: nothing else writes this socket yet
        return session;
    }

    /// <summary>Runs an accepted data-link: binds it to the member and its session (replacing and closing any previous link),
    /// then reads <see cref="DataLinkFraming"/> frames off the RAW socket, opens them under the session's link-c2s key and
    /// relays them exactly like the UDP default branch. Frames that do not open, and frames whose srcId is not the bound node
    /// (anti-spoof), are dropped; WhoAmI is meaningless here and ignored.</summary>
    internal async Task DataLinkLoopAsync(UdpSession session, TcpClient client, string remote, CancellationToken ct)
    {
        var member = session.Member;
        var raw = client.GetStream();
        var link = new DataLink(session, client, raw, () => { Interlocked.Increment(ref _ctx.LinkQueueDropped); Interlocked.Increment(ref _ctx.LinkDropped); }); // #631: a send-queue eviction is its own stage; the sum keeps dropped= whole
        DataLink? old = null; bool bound = false;
        lock (_ctx.Gate)
        {
            if (_ctx.Net.Members.TryGetValue(member.NodeIdHex, out var cur) && ReferenceEquals(cur, member) && ReferenceEquals(member.Udp, session))
            {
                bound = true;
                old = member.DataLink;
                member.DataLink = link;
                member.ObservedUdp = null; // a tcp node is reached over its link — never report a stale UDP endpoint for it
            }
        }
        old?.Close();
        if (!bound)
        {
            link.Close(); // removed or re-registered between hello and bind
            return;
        }

        _ctx.Diag?.Invoke($"data-link: {remote} bound to node={member.NodeIdHex[..Math.Min(8, member.NodeIdHex.Length)]}{(old is not null ? " (replaced previous link)" : "")}");
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await DataLinkFraming.ReadAsync(raw, ct).ConfigureAwait(false);
                if (frame is null)
                {
                    break; // clean EOF
                }

                _ctx.Touch(member); // link traffic proves liveness like control frames do (#433)
                if (!session.TryOpenLink(frame, out var env)) // the bound session's link key — no trial on a link
                {
                    Interlocked.Increment(ref _ctx.LinkOpenFailed); // #631: a stale rekey generation, a replay or a closed session — the server's receive/drain stage
                    Interlocked.Increment(ref _ctx.LinkDropped);
                    continue;
                }

                Interlocked.Increment(ref _ctx.LinkRx);
                if (Identity.Display(env.SrcId) != member.NodeIdHex)
                {
                    Interlocked.Increment(ref _ctx.LinkSpoofed); // #631: anti-spoof — a link speaks only for its bound node
                    Interlocked.Increment(ref _ctx.LinkDropped);
                    continue;
                }

                if (env.Type == UdpType.WhoAmI || env.DstId.Length != 16)
                {
                    continue; // no UDP endpoint to report over a TCP link
                }

                if (_relay.RelayTo(env.DstId, Wire.Encode(env.Type, env.SrcId, env.DstId, env.Body.Span)))
                {
                    Interlocked.Increment(ref _ctx.LinkRelayed);
                    _relay.AccountExitTraffic(env.SrcId, env.DstId, frame.Length);
                    _ctx.Traffic?.Tap(env.SrcId, env.DstId, frame.Length); // task 07 additive ledger tap — same attribution as the UDP path; allocation-free, after RelayTo, never spanning it
                }
                else
                {
                    Interlocked.Increment(ref _ctx.LinkRelayFailed); // #631: no route / session closed / the destination's own link down at relay time
                    Interlocked.Increment(ref _ctx.LinkDropped);
                } // counted, not logged per frame — the minute `dropped=` heartbeat shows it
            }
        }
        catch (InvalidDataException e) { _ctx.Diag?.Invoke($"data-link: {remote} protocol error — {e.Message}"); }
        catch (IOException) { /* reset, or closed by a replacement link / member removal */ }
        catch (ObjectDisposedException) { /* closed out-of-band */ }
        catch (OperationCanceledException) { /* server shutting down */ }
        finally
        {
            lock (_ctx.Gate)
            {
                if (ReferenceEquals(member.DataLink, link))
                {
                    member.DataLink = null; // only the CURRENT link unbinds — a replacement keeps its binding
                }
            }
            link.Close();
        }
    }
}
