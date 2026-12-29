using System.Net.Sockets;
using System.Threading.Channels;
using IdNet.Core.Crypto;
using IdNet.Core.Protocol;

namespace IdNet.Core.Mesh;

/// <summary>One accepted data-link: the socket, its raw stream (binary <see cref="DataLinkFraming"/> after the
/// accept) and a bounded drop-oldest send queue drained by a single writer — producers (TUN pump, receive handlers,
/// keepalive sweep) never block on a slow TCP send. (#294 slice 6: moved verbatim from the MeshNode nesting.)</summary>
internal sealed class DataLinkConn
{
    private const int QueueCapacity = 1024;
    private readonly TcpClient _client;
    private readonly Channel<byte[]> _queue;
    private int _closed;
    private long _queued; // #631 gauge: frames sitting in the send queue right now — the stall/backpressure evidence the drop counters cannot give (a full queue with drops is overflow; a deep queue with none is a stalled writer / kernel backpressure)

    public Stream Raw { get; }

    /// <summary>The link plane of the session this link was opened for (plan per-client-keys): link-c2s seals what we
    /// send on it, link-s2c opens what the server relays to us over it.</summary>
    public DatagramPlane Plane { get; }

    /// <summary>#631 stage visibility: frames queued for the socket right now (best-effort gauge — decremented once
    /// per frame, by its eviction or by the writer's read).</summary>
    internal long QueuedFrames => Interlocked.Read(ref _queued);

    public DataLinkConn(TcpClient client, Stream raw, DatagramPlane plane, Action onDropped)
    {
        _client = client;
        Raw = raw;
        Plane = plane;
        _queue = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(QueueCapacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
            _ => { Interlocked.Decrement(ref _queued); onDropped(); }); // the evicted oldest frame leaves the queue — gauge first, then the drop counter
    }

    /// <summary>Never blocks: a full queue evicts its oldest frame. False once the link is closed.</summary>
    public bool TryEnqueue(byte[] datagram)
    {
        if (Volatile.Read(ref _closed) != 0 || !_queue.Writer.TryWrite(datagram))
        {
            return false;
        }

        Interlocked.Increment(ref _queued);
        return true;
    }

    /// <summary>The single writer: drains the queue onto the socket until the link closes or a write fails.</summary>
    public async Task WriterAsync()
    {
        try
        {
            await foreach (var d in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                Interlocked.Decrement(ref _queued); // the frame left the queue — what follows is the socket's business (a stalled write here is backpressure, never a drop)
                await DataLinkFraming.WriteAsync(Raw, d, CancellationToken.None).ConfigureAwait(false); // a stalled write is unblocked by Close disposing the socket
            }
        }
        catch { /* socket gone — the reader observes it too */ }
        finally { Close(); }
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        _queue.Writer.TryComplete();
        try { _client.Dispose(); } catch { /* already gone */ }
    }
}

/// <summary>The TCP data-link cluster (plan tcp-data-transport): owns the live link, its supervisor's lifetime and the
/// open/run loop — dial + hello + accepted, then read frames until the link drops, reconnecting with capped backoff
/// while the registration's token lives. Frames leave through the ctor's <c>onFrame</c> into the node's datagram
/// handling; the pump never touches sessions, the control channel or the routing table. The MeshNode façade keeps the
/// send-side enqueue (<see cref="Current"/> + <c>TryEnqueue</c>) and the <c>DataLinkUp</c> test hook.</summary>
internal sealed class DataLinkPump(MeshNodeContext ctx, Func<byte[], DataLinkConn?, Task> onFrame)
{
    private readonly MeshNodeContext _ctx = ctx;
    private readonly Func<byte[], DataLinkConn?, Task> _onFrame = onFrame; // the node's relayed-datagram handling (frames from = the server link)

    private Action<string>? Diag => _ctx.Opt.Diag;

    private volatile DataLinkConn? _link;            // the live data-link (null while down) — a volatile field; only the unbind below is a guarded Interlocked.CompareExchange
    private CancellationTokenSource? _linkCts;       // the current link supervisor's lifetime — cancelled on control loss / re-registration / dispose
    private readonly object _linkGate = new();

    /// <summary>The live link the send path enqueues onto (null while down).</summary>
    internal DataLinkConn? Current => _link;

    /// <summary>Whether the TCP data-link is currently connected and accepted.</summary>
    internal bool IsUp => _link is not null;

    /// <summary>#631 stage visibility: frames sitting in the live link's send queue right now (0 while down) — the
    /// send→socket boundary's depth, the evidence between "queue overflow dropped it" and "the kernel stalled it".</summary>
    internal long LinkQueuedFrames => _link?.QueuedFrames ?? 0;

    /// <summary>Budget for dial + DataLinkHello + DataLinkAccepted on one link attempt.</summary>
    private static readonly TimeSpan DataLinkOpenTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The server closed a data-link right after our hello (stale/unknown token) — retrying with the same token
    /// is pointless; the next registration brings a fresh one.</summary>
    private sealed class DataLinkRefusedException() : Exception("the server refused the data-link hello");

    /// <summary>Tears down the current data-link (and its supervisor) and — when the tcp transport is active and the
    /// last registration carried a token — starts a fresh supervisor for it. Returns a task that completes after the
    /// new supervisor's FIRST open attempt (success or not), or null when no link is wanted. Called after every
    /// successful (re)registration. The link plane comes from the caller: the two datagram planes stay on the MeshNode
    /// façade (#294 — MeshNodeConnectLeakTests reflect them there), so the pump never owns them.</summary>
    internal Task? Restart(CancellationToken nodeCt, DatagramPlane? plane)
    {
        var token = _ctx.DataToken;
        CancellationTokenSource? old, next = null;
        lock (_linkGate)
        {
            old = _linkCts;
            _linkCts = null;
            if (!_ctx.Disposed && (DataTransport)_ctx.ActiveTransport == DataTransport.Tcp && token is not null && plane is not null)
            {
                next = CancellationTokenSource.CreateLinkedTokenSource(nodeCt);
                _linkCts = next;
            }
        }

        CancelQuietly(old);
        if (next is null)
        {
            return null;
        }

        var firstAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(() => DataLinkSupervisorAsync(token!, plane!, next, firstAttempt), CancellationToken.None);
        return firstAttempt.Task;
    }

    /// <summary>Stops the data-link supervisor and closes its link (control loss, dispose). Idempotent.</summary>
    internal void Stop()
    {
        CancellationTokenSource? old;
        lock (_linkGate)
        {
            old = _linkCts;
            _linkCts = null;
        }

        CancelQuietly(old);
    }

    private static void CancelQuietly(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); } catch (ObjectDisposedException) { /* its supervisor already ended */ }
    }

    /// <summary>Owns one registration's data-link: opens it, runs it until it drops, and reconnects with capped backoff
    /// (1→2→4…30 s) using the same token and link plane. A refusal ends the supervisor — the next registration starts a new one.</summary>
    private async Task DataLinkSupervisorAsync(string token, DatagramPlane plane, CancellationTokenSource cts, TaskCompletionSource firstAttempt)
    {
        var ct = cts.Token;
        var backoff = TimeSpan.FromSeconds(1);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                DataLinkConn? link = null;
                string? failure = null;
                try { link = await OpenDataLinkAsync(token, plane, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (DataLinkRefusedException) { Diag?.Invoke("transport: data-link refused by the server — waiting for the next registration"); return; }
                catch (Exception e) { failure = $"{e.GetType().Name}: {e.Message}"; }

                if (link is not null)
                {
                    _link = link;
                    firstAttempt.TrySetResult();
                    Diag?.Invoke($"transport: tcp data-link up to {_ctx.Opt.ServerControlTcp}");
                    backoff = TimeSpan.FromSeconds(1);
                    var reason = await RunDataLinkAsync(link, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested)
                    {
                        Diag?.Invoke("transport: tcp data-link closed");
                        return;
                    }

                    Diag?.Invoke($"transport: tcp data-link down ({reason}) — reconnecting in {(int)backoff.TotalSeconds}s");
                }
                else
                {
                    firstAttempt.TrySetResult();
                    Diag?.Invoke($"transport: tcp data-link failed ({failure}) — retrying in {(int)backoff.TotalSeconds}s");
                }

                try { await Task.Delay(backoff, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                backoff = TimeSpan.FromSeconds(Math.Min(30, backoff.TotalSeconds * 2));
            }
        }
        finally
        {
            firstAttempt.TrySetResult();
            cts.Dispose();
        }
    }

    /// <summary>Dials the server's control port with a fresh socket (marked/protected like the control socket), sends
    /// <see cref="DataLinkHello"/> sealed under the session's link-c2s key (<see cref="DataLinkFraming.SealOpening"/>) and
    /// waits for <see cref="DataLinkAccepted"/> sealed under link-s2c. Throws <see cref="DataLinkRefusedException"/> when the
    /// server closes instead (or answers anything that does not open under our link key).</summary>
    private async Task<DataLinkConn> OpenDataLinkAsync(string token, DatagramPlane plane, CancellationToken ct)
    {
        var client = new TcpClient(AddressFamily.InterNetwork); // created up front so it can be marked/protected before connect
        try
        {
            if (_ctx.Opt.FullTunnel && OperatingSystem.IsLinux())
            {
                MeshNode.TryMark(client.Client); // route the data-link out the real gateway, not into the TUN
            }

            _ctx.Opt.ProtectSocket?.Invoke(client.Client); // Android: protect BEFORE connecting
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(DataLinkOpenTimeout);
            try
            {
                await client.ConnectAsync(_ctx.Opt.ServerControlTcp, timeout.Token).ConfigureAwait(false);
                client.NoDelay = true; // small frames (handshakes, keepalives, interactive traffic) must not wait for Nagle
                client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                var raw = client.GetStream();
                await raw.WriteAsync(DataLinkFraming.SealOpening(plane.Tx, new DataLinkHello { NodeIdHex = _ctx.NodeIdHex, Token = token }), timeout.Token).ConfigureAwait(false);
                if (await DataLinkFraming.ReadOpeningAsync(raw, timeout.Token).ConfigureAwait(false) is not { } reply
                    || DataLinkFraming.OpenOpening(plane.Rx, reply) is not DataLinkAccepted)
                {
                    throw new DataLinkRefusedException();
                }

                return new DataLinkConn(client, raw, plane, _ctx.Stats.DropDataLinkQueue); // #631: a send-queue eviction is its own drop stage — the down-link counter stays about the link state
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"no data-link answer within {(int)DataLinkOpenTimeout.TotalSeconds}s");
            }
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>Runs an accepted link until it drops or <paramref name="ct"/> fires: the writer drains the send queue,
    /// this method reads frames and dispatches them as relayed datagrams (from = ServerUdp). Returns the drop reason.</summary>
    private async Task<string> RunDataLinkAsync(DataLinkConn link, CancellationToken ct)
    {
        var writer = link.WriterAsync();
        var reason = "closed";
        try
        {
            using var stop = ct.Register(link.Close);
            while (true)
            {
                var frame = await DataLinkFraming.ReadAsync(link.Raw, ct).ConfigureAwait(false);
                if (frame is null)
                {
                    reason = "server closed the link";
                    break;
                }

                try { await _onFrame(frame, link).ConfigureAwait(false); }
                catch (CryptographicFailure) { /* forged handshake/data -> drop */ }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (ObjectDisposedException) when (ct.IsCancellationRequested) { break; }
                catch (Exception e) { _ctx.DiagThrottle.Log(Diag, "link-receive-handler", $"tcp: data-link receive handler faulted ({e.GetType().Name}: {e.Message}) — frame dropped, link continues"); }
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { reason = $"{e.GetType().Name}: {e.Message}"; }
        catch (Exception) { /* cancelled: torn down on purpose */ }
        finally
        {
            Interlocked.CompareExchange(ref _link, null, link); // only the CURRENT link unbinds
            link.Close();
        }

        await writer.ConfigureAwait(false); // never throws — it ends once Close completed the queue
        return reason;
    }
}
