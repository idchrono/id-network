using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using IdNet.Core.Crypto;
using IdNet.Core.Protocol;

namespace IdNet.Core.Mesh;

/// <summary>The control-plane state machine (plan per-client-keys + client-web-ui-server-ping, #294 slice 7): the dial +
/// Noise-IK register (with the #250 plane capture/rollback), the supervisor (directory frames, heartbeat pings, dead-link
/// detection, reconnect with capped backoff), session rekey and the heartbeat RTT ring. It references only the shared
/// context plus its ctor seams (registration application, the directory frames, the data-link edges, the exit-probe stamp
/// edge and the datagram planes, which stay MeshNode fields); the LinkLost / LinkRestored events raise here under the
/// #244 SafeInvoke contract and re-fire on the MeshNode façade's public surface.</summary>
internal sealed class ControlPlaneLink(
    MeshNodeContext ctx,
    byte[] serverPub,
    string registeredName,
    Action<Registered> onRegistered,
    Func<(DatagramPlane? Udp, DatagramPlane? Link)> capturePlanes,
    Action<DatagramPlane?, DatagramPlane?> writePlanes,
    Action<SessionKeyPair, SessionKeyPair, TimeSpan> rekeyPlanes,
    Action onLinkLost,
    Action<ControlMessage> onDirectoryMessage,
    Func<CancellationToken, Task?> onDataLink,
    Action onStopDataLink)
{
    private readonly MeshNodeContext _ctx = ctx;
    private readonly byte[] _serverPub = (byte[])serverPub.Clone(); // the server's static public key (config serverPubHex): the IK responder key the control session authenticates (plan per-client-keys)
    private readonly string _registeredName = registeredName;
    private readonly Action<Registered> _onRegistered = onRegistered;
    private readonly Func<(DatagramPlane? Udp, DatagramPlane? Link)> _capturePlanes = capturePlanes;
    private readonly Action<DatagramPlane?, DatagramPlane?> _writePlanes = writePlanes;
    private readonly Action<SessionKeyPair, SessionKeyPair, TimeSpan> _rekeyPlanes = rekeyPlanes;
    private readonly Action _onLinkLost = onLinkLost; // the exit-probe stamp edge: its replies died with the link too (plan #190)
    private readonly Action<ControlMessage> _onDirectoryMessage = onDirectoryMessage;
    private readonly Func<CancellationToken, Task?> _onDataLink = onDataLink;
    private readonly Action _onStopDataLink = onStopDataLink;

    private TcpClient? _control;  // control-plane TCP connection (owned here so Dispose closes it -> server sees us leave)
    private Stream? _controlStream;                        // current control stream, swapped by the supervisor on reconnect
    private long _lastControlActivityUtcTicks = DateTime.UtcNow.Ticks; // refreshed by every received frame incl. Pong

    // The supervisor's pings are writers on _controlStream; interleaved
    // length-prefixed frames would corrupt the stream, so every write takes this gate (the server side mirrors it
    // with Member.SendGate).
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    /// <summary>The node's diagnostics sink (event-based lines only — never per-packet).</summary>
    private Action<string>? Diag => _ctx.Opt.Diag;

    private int _reconnects;                           // supervisor reconnect count for log lines
    private DateTime _linkUpAtUtc = DateTime.UtcNow;   // last (re)registration — the clock for link-uptime on drop
    private DateTime? _linkLostAtUtc;                  // pending downtime for the next LinkRestored

    /// <summary>Raised when the control link drops (the MeshNode façade forwards its public event onto this).</summary>
    internal event Action<ControlLinkLost>? LinkLost;

    /// <summary>Raised when a dropped control link re-registered (the façade forwards).</summary>
    internal event Action<ControlLinkRestored>? LinkRestored;

    /// <summary>True while a control session object is installed. The supervisor nulls it the moment a reconnect cycle
    /// begins (<c>Interlocked.Exchange</c> before the dial), so "not up" means: the link dropped or never came up.</summary>
    internal bool IsUp => Volatile.Read(ref _control) is not null;

    private void NoteLinkLost(string reason, string detail)
    {
        Volatile.Write(ref _pingSentTicks, 0); // an outstanding stamp belongs to the dying link — it must never attribute to (or outlive) a reconnect
        _onLinkLost(); // …same for an outstanding exit probe: its replies died with the link (plan #190)
        var now = DateTime.UtcNow;
        _linkLostAtUtc = now;
        SafeInvoke(() => LinkLost?.Invoke(new ControlLinkLost(now, reason, detail, now - _linkUpAtUtc, _reconnects + 1)), "LinkLost"); // #244: raised from the supervisor's link-loss paths — a throwing host handler must never take the loop with it
    }

    /// <summary>#244: the control supervisor is fire-and-forget and its host callbacks are arbitrary code — a throw escaping
    /// one of them silently kills ALL of control-plane liveness (no pings, so the server reaps us as "silent", and nothing
    /// ever reconnects) while the UI sticks at "Connected" — the FM3 class. A throwing handler costs one narrated line, never
    /// the loop; the narration goes through <see cref="SafeDiag"/> so a throwing diagnostic sink cannot become the new killer.</summary>
    private void SafeInvoke(Action hostCall, string what)
    {
        try { hostCall(); }
        catch (Exception e) { SafeDiag($"control: {what} handler threw ({e.GetType().Name}: {e.Message}) — ignored, the supervisor lives on"); }
    }

    /// <summary>Best-effort supervisor narration for <see cref="SafeInvoke"/>: the host sink itself is host code (#244),
    /// so even the line about a throwing handler is written inside a guard — this never rethrows.</summary>
    private void SafeDiag(string line)
    {
        try { Diag?.Invoke(line); }
        catch { /* the diagnostic sink itself threw — nothing left that could safely report it */ }
    }

    /// <summary>Heartbeat cadence: ping this often to refresh NAT state; if nothing arrives (not even a Pong) for
    /// DeadLinkTimeout the control channel is treated as half-open and reconnected.</summary>
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DeadLinkTimeout = TimeSpan.FromSeconds(60); // ~3 missed pings + margin

    /// <summary>Budget for one heartbeat WRITE. A stalled TCP send (buffer full, peer not ACKing, no RST arriving)
    /// would otherwise block the supervisor inside WriteAsync forever — and with it BOTH the heartbeat AND the
    /// DeadLinkTimeout check that runs after it on this same task: pings stop reaching the server (which then reaps us
    /// as "silent") while we never notice, until something hard-fails the socket. Bounding the write keeps the
    /// liveness check running no matter how wedged the send path is.</summary>
    private static readonly TimeSpan PingWriteTimeout = TimeSpan.FromSeconds(10);

    // ---- Heartbeat RTT measurement (plan client-web-ui-server-ping): purely additive observation points on the
    // ping/pong paths below — the stamp is taken after a successful heartbeat write, the Pong arm turns its age into
    // the round trip, and link loss clears the stamp so a stale timestamp can never produce a bogus sample after a
    // reconnect. Intervals, backoff and the dead-link check stay untouched.
    private long _pingSentTicks;                    // UtcNow ticks of the last successful ControlPing write; 0 = none outstanding
    private readonly object _rttGate = new();       // protects the sample ring and the last-sample state below
    private readonly List<double> _rttSamples = []; // last 12 heartbeat RTTs in ms, oldest first
    private DateTime? _rttLastAtUtc;
    private TimeSpan _pingInterval = ctx.Opt.PingInterval ?? PingInterval;  // the const above; Options.PingInterval (test knob) may shrink it (#294: seeded straight from the context)

    // ---- Session rekey (plan per-client-keys): every RekeyInterval the node runs a fresh IK handshake inside the sealed
    // control channel (rekey-init m1 / rekey-ok m2) and switches the tcp keys and its udp / link send keys; the previous
    // udp / link receive keys stay valid for RekeyGrace. No rekey-ok within RekeyTimeout = tear down + full reconnect.
    private readonly TimeSpan _rekeyInterval = ctx.Opt.RekeyInterval ?? TimeSpan.FromMinutes(5); // test knob — production keeps 5 min (#294: seeded straight from the context)
    private readonly TimeSpan _rekeyTimeout = ctx.Opt.RekeyTimeout ?? TimeSpan.FromSeconds(30); // test knob — production keeps 30 s
    private readonly TimeSpan _rekeyGrace = ctx.Opt.RekeyGrace ?? TimeSpan.FromSeconds(10); // test knob — production keeps 10 s
    private PendingRekey? _pendingRekey; // the rekey-init awaiting its rekey-ok (null when none is in flight)
    private long _rekeys;

    /// <summary>A sent rekey-init: the session it was sent on, the initiator state that completes it, and the signal the rekey
    /// loop waits on.</summary>
    private sealed record PendingRekey(ControlSession Session, ControlSession.RekeyInitiator Initiator, TaskCompletionSource Done);

    /// <summary>Test hook — rekeys completed since start.</summary>
    internal long RekeyCount => Interlocked.Read(ref _rekeys);

    /// <summary>Snapshot of the control-link RTT measured on the heartbeat pongs — null until the first sample.
    /// Thread-safe read for hosts and the UI; aggregates see the ring whole under its lock.</summary>
    internal ControlRttSample? Rtt
    {
        get
        {
            lock (_rttGate)
            {
                if (_rttSamples.Count == 0)
                {
                    return null;
                }

                var mean = _rttSamples.Average();
                int n = _rttSamples.Count;
                return new(
                    LastMs: _rttSamples[^1],
                    AvgMs: n >= 2 ? mean : null,
                    JitterMs: n >= 2 ? _rttSamples.Sum(s => Math.Abs(s - mean)) / n : null,
                    AtUtc: _rttLastAtUtc);
            }
        }
    }

    /// <summary>Folds one heartbeat round trip into the ring. Control thread only (the supervisor's Pong arm).</summary>
    private void RecordHeartbeatRtt(long sentTicks, DateTime now)
    {
        var ms = (now.Ticks - sentTicks) / 10_000.0;
        if (ms < 0)
        {
            return; // a backward system-clock step must not poison the ring with a negative sample
        }

        lock (_rttGate)
        {
            _rttSamples.Add(ms);
            if (_rttSamples.Count > 12)
            {
                _rttSamples.RemoveAt(0); // drop-oldest: the aggregates stay on the last 12 heartbeats (~3 min at the default cadence)
            }

            _rttLastAtUtc = now;
        }
    }

    /// <summary>Stops narrating and closes the live control socket (dispose — the server observes the departure).</summary>
    internal void Close() => _control?.Dispose();

    /// <summary>Our own LAN endpoint claims for registration: the bound UDP port on each live RFC1918 interface, run
    /// through the same sanitizer the server applies (canonical, deduped, capped). Null when disabled — the field is
    /// then simply absent from the wire.</summary>
    private List<string>? OwnLanAddressesForRegistration()
    {
        if (!_ctx.Opt.Direct)
        {
            return null; // direct=off: no claim, nothing for a peer to try — byte-identical to the pre-lan-direct register
        }

        var port = ((IPEndPoint)_ctx.Udp.Client.LocalEndPoint!).Port;
        var claims = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up
                    || ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && LanEndpoints.IsPrivate(ua.Address))
                    {
                        claims.Add($"{ua.Address}:{port}");
                    }
                }
            }
        }
        catch (Exception)
        {
            // A host that cannot enumerate interfaces simply declares nothing — the relay carries everything, as before.
        }

        return LanEndpoints.Sanitize(claims);
    }

    /// <summary>Opens the control channel and registers; returns once the server's assignment + snapshot arrived.
    /// Throws on failure — callers decide whether that is fatal (first connect) or retryable (reconnect).</summary>
    internal async Task ConnectAndRegisterAsync(CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew(); // one clock for the whole dial+register so failures show where time went
        Diag?.Invoke($"tcp: dialing {_ctx.Opt.ServerControlTcp}…");
        var control = new TcpClient(AddressFamily.InterNetwork); // create the socket up front so we can mark it before connect
        var (prevUdpPlane, prevLinkPlane) = _capturePlanes(); // #250: a failed attempt must leave the planes exactly as it found them — captured before anything can throw (the planes stay MeshNode fields, #294)
        try
        {
            if (_ctx.Opt.FullTunnel && OperatingSystem.IsLinux())
            {
                MeshNode.TryMark(control.Client); // route our own control traffic out the real gateway, not into the TUN
            }

            _ctx.Opt.ProtectSocket?.Invoke(control.Client);            // Android: protect BEFORE connecting — a connected socket already inside the tunnel can't be moved out
            await control.ConnectAsync(_ctx.Opt.ServerControlTcp, ct).ConfigureAwait(false);
            Diag?.Invoke($"tcp: connected to {_ctx.Opt.ServerControlTcp} in {sw.ElapsedMilliseconds} ms");
            control.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true); // OS-level backstop; app pings are what actually survive aggressive NATs

            // Plan per-client-keys: a Noise IK handshake against the server's static key. The Register rides inside m1 (the
            // handshake proves our node key, so it carries no MAC) and the Registered comes back inside m2; every later control
            // frame is sealed under the session's tcp keys.
            var register = new Register { NodeIdHex = _ctx.NodeIdHex, PubKeyHex = _ctx.Keys.Public.ToHex(), Hostname = _registeredName, Gateway = _ctx.Opt.AdvertiseGateway, LanAddresses = OwnLanAddressesForRegistration(), Transport = _ctx.Opt.Transport == DataTransport.Tcp ? "tcp" : null, ClientVersion = AppVersion.Current, Network = _ctx.Opt.NetworkId! }; // plan lan-direct #178: RFC1918 interfaces × our UDP port, sanitized — absent when direct=off; plan tcp-badge #186: "tcp" declared for the tcp transport, absent for udp — the value this node connects with (Options.Transport), peers grey their LAN badge on it
            Diag?.Invoke("tcp: session handshake (m1 carries the register), waiting for m2…");

            // A silent server (one that never answers m1, or a middlebox eating the reply) must not hang us.
            using var responseTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            responseTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            ControlSession session;
            try
            {
                (session, var reply) = await ControlSession.ConnectAsync(control.GetStream(), _ctx.Keys.Private, _serverPub, ControlFraming.Serialize(register), responseTimeout.Token).ConfigureAwait(false);
                _writePlanes(new DatagramPlane(session.LocalKeys.Udp), new DatagramPlane(session.LocalKeys.Link)); // every datagram from now on rides this session's keys (the server bound them before m2) — the planes stay MeshNode fields (#294)
                if (ControlFraming.Deserialize(reply) is not Registered reg)
                {
                    Diag?.Invoke($"tcp: unexpected m2 payload after {sw.ElapsedMilliseconds} ms (expected Registered)");
                    throw new InvalidOperationException("expected Registered response from server");
                }

                _onRegistered(reg);
                Diag?.Invoke($"tcp: registered ok in {sw.ElapsedMilliseconds} ms — ip={reg.AssignedIp} peers={reg.Peers.Count}");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("coordination server accepted the TCP connection but never answered our register");
            }
            catch (EndOfStreamException e) // the server read m1 and closed without m2: its silent refusal (unknown / revoked key, replay, wrong server key) — the explicit-rejection class
            {
                Diag?.Invoke($"tcp: server closed the connection after m1 ({sw.ElapsedMilliseconds} ms) — handshake refused");
                throw new HandshakeRejectedException(e);
            }

            _control = control; // the attempt's only success exit: ownership of the socket moves onto the link with the session (#294)
            Volatile.Write(ref _lastControlActivityUtcTicks, DateTime.UtcNow.Ticks);
            _controlStream = session;
        }
        catch (Exception)
        {
            // #250: every throw that escaped the attempt above used to strand the TcpClient — the reconnect loop re-dials
            // every ≤30 s, so a persistent failure (revoked device, rotated server key) leaked one socket per round — and
            // left the planes swapped onto the keys of a registration the caller sees as FAILED (half-swapped while the
            // old session is gone). Ownership transfers only with the tuple, so undo the plane swap to the exact
            // pre-attempt state and close the socket before rethrowing.
            _writePlanes(prevUdpPlane, prevLinkPlane);
            try { control.Dispose(); } catch { /* the failed socket may already be dead — closing is best effort */ }
            throw;
        }
    }

    /// <summary>Starts the next control read. The fault-observation continuation matters because a dead link is detected
    /// by timeout while this read is still in flight; when we abandon it, its eventual exception must not go unobserved.</summary>
    private Task<ControlMessage?> StartPendingRead(Stream stream, CancellationToken ct)
    {
        // #249's throttled skip notice for undecodable known-type frames names its sender: the control server we read from.
        Action<string>? skipDiag = Diag is null ? null : text => Diag?.Invoke($"{_ctx.Opt.ServerControlTcp}: {text}");
        var t = ControlFraming.ReadAsync(stream, ct, skipDiag);
        _ = t.ContinueWith(static f => _ = f.Exception, System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted | System.Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously);
        return t;
    }

    /// <summary>Serializes our control-channel writes (pings) — see <see cref="_sendGate"/>.</summary>
    internal async Task WriteAsync(ControlMessage msg, CancellationToken ct)
    {
        var stream = _controlStream;
        if (stream is null)
        {
            throw new InvalidOperationException("no control channel");
        }

        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try { await ControlFraming.WriteAsync(stream, msg, ct).ConfigureAwait(false); }
        finally { _sendGate.Release(); }
    }

    /// <summary>Drops the current control connection so the supervisor reconnects immediately — used when the platform
    /// reports a network change (Wi-Fi -> LTE) instead of waiting out the dead-link deadline on the old path.</summary>
    internal void ForceReconnect() { Diag?.Invoke("network change reported — dropping control socket for immediate reconnect"); try { _control?.Dispose(); } catch { /* already gone; supervisor will notice */ } }

    /// <summary>Owns the control channel for our lifetime: reads directory updates until the link dies, then reconnects
    /// with capped exponential backoff. It pings on a fixed <see cref="_pingInterval"/> cadence — independent of inbound
    /// frames, #306 — to refresh NAT state and watches for silence: a half-open TCP (blackholed by NAT) never errors on
    /// its own; only missed Pong replies reveal that it is gone.</summary>
    internal async Task RunAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            // The read phase only runs with a live channel. After a failed reconnect _controlStream is null and its
            // stream disposed — a read there would just fabricate a bogus link-loss event on every backoff round.
            if (_controlStream is { } liveStream)
            {
                Volatile.Write(ref _lastControlActivityUtcTicks, DateTime.UtcNow.Ticks);
                _linkUpAtUtc = DateTime.UtcNow; // top of the outer loop = (re)registered: the link-uptime clock starts

                // Session rekey (plan per-client-keys): a timer per live session; its failure (no rekey-ok in time) ends this read phase.
                using var rekeyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var rekeyFailed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var liveSession = liveStream as ControlSession;
                if (liveSession is not null)
                {
                    _ = Task.Run(() => RekeyLoopAsync(liveSession, rekeyFailed, rekeyCts.Token), CancellationToken.None);
                }

                // Exactly one read is ever in flight per stream: starting a second would corrupt the length-prefixed framing.
                var pendingRead = StartPendingRead(liveStream, ct);
                // #306: the heartbeat cadence is a wall clock, NOT an idle timer restarted by every received frame. The
                // server refreshes our LastSeenUtc only on INBOUND frames, so a received frame is no liveness evidence
                // toward it: gating the ping on "one interval with no inbound frame at all" let any peer flapping faster
                // than PingInterval keep us silent through its PeerJoined/PeerLeft storm — the presence reaper then
                // evicted and closed us, and the rejoin fed the next round (the lab's self-sustaining ~60 s cycle).
                var nextPingAt = DateTime.UtcNow + _pingInterval;
                while (!ct.IsCancellationRequested)
                {
                    Task? woke = null; // null: the ping deadline elapsed while we were handling the previous frame
                    var untilPing = nextPingAt - DateTime.UtcNow;
                    if (untilPing > TimeSpan.Zero)
                    {
                        woke = await Task.WhenAny(pendingRead, Task.Delay(untilPing), rekeyFailed.Task).ConfigureAwait(false);
                        if (woke == rekeyFailed.Task)
                        {
                            var why = rekeyFailed.Task.Result;
                            NoteLinkLost("rekey-timeout", why);
                            SafeDiag($"control: {why} — reconnecting with a full handshake");
                            break;
                        }
                    }

                    if (woke != pendingRead)
                    {
                        // Ping interval elapsed: heartbeat out, and check whether replies have stopped coming back.
                        nextPingAt = DateTime.UtcNow + _pingInterval; // the next tick counts from THIS ping — inbound frames must never push the cadence out again (#306)
                        bool pingFailed = false;
                        using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        pingCts.CancelAfter(PingWriteTimeout); // a stalled write must not starve the liveness check below — see PingWriteTimeout
                        try { await WriteAsync(new ControlPing(), pingCts.Token).ConfigureAwait(false); Volatile.Write(ref _pingSentTicks, DateTime.UtcNow.Ticks); } // stamp only after the write succeeded — a failed heartbeat must not start the clock
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; } // shutting down, not a link problem
                        catch (Exception e) { pingFailed = true; SafeDiag($"control: ping write failed ({e.GetType().Name}: {e.Message})"); }

                        if (pingFailed) { NoteLinkLost("link-dead", "ping write failed — the socket is gone or stalled"); SafeDiag("control: ping write failed — link is dead, reconnecting"); break; } // dead link -> reconnect below
                        if (DateTime.UtcNow.Ticks - Volatile.Read(ref _lastControlActivityUtcTicks) >= DeadLinkTimeout.Ticks) { NoteLinkLost("no-reply", $"no control reply for {(int)DeadLinkTimeout.TotalSeconds}s (half-open link)"); SafeDiag($"control: no reply for {(int)DeadLinkTimeout.TotalSeconds}s — treating as half-open, reconnecting"); break; }
                        continue; // pendingRead stays in flight across the ping
                    }

                    ControlMessage? msg;
                    try { msg = await pendingRead.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; } // shutting down, not a link problem
                    catch (Exception e) { NoteLinkLost("read-error", $"{e.GetType().Name}: {e.Message}"); SafeDiag($"control: read error — {e.GetType().Name}: {e.Message}"); break; } // link dropped -> reconnect below
                    if (msg is null) { NoteLinkLost("server-closed", "server closed the control connection (clean EOF)"); SafeDiag("control: server closed the connection (clean EOF), reconnecting"); break; }

                    Volatile.Write(ref _lastControlActivityUtcTicks, DateTime.UtcNow.Ticks);
                    try // this task is fire-and-forget: an unhandled fault here would kill ALL of control-plane liveness silently — no more pings, so the server reaps us as "silent" and nothing ever reconnects. A bad frame or a throwing handler must cost one clean reconnect, never the loop itself.
                    {
                        switch (msg)
                        {
                            case PeerJoined or PeerLeft or UpdateNotify: // directory frames: the presence upsert / removal / update-push arms live on the façade (#294)
                                _onDirectoryMessage(msg);
                                break;

                            case ControlUnknown uk:
                                if (!uk.Undecodable)
                                {
                                    Diag?.Invoke($"control: skipping unknown message type '{uk.Type}' (newer server?)"); // #249: a known type that failed to decode stays OFF this line — it is reported by the throttled skipDiag notice instead
                                }

                                break;

                            case RekeyOk rekeyOk when liveSession is not null:
                                await CompleteRekeyAsync(liveSession, rekeyOk, ct).ConfigureAwait(false);
                                break;

                            case ControlPong: // liveness clock already refreshed above — heartbeat RTT observation, purely additive
                                var pingSent = Volatile.Read(ref _pingSentTicks);
                                if (pingSent != 0)
                                {
                                    Volatile.Write(ref _pingSentTicks, 0); // one pong consumes one stamp — it must never attribute to the next heartbeat
                                    RecordHeartbeatRtt(pingSent, DateTime.UtcNow);
                                }

                                break;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; } // shutting down mid-handling — not a link problem
                    catch (Exception e) { NoteLinkLost("bad-frame", $"{e.GetType().Name}: {e.Message}"); SafeDiag($"control: frame handling failed ({e.GetType().Name}: {e.Message}) — reconnecting for a clean directory snapshot"); break; }

                    pendingRead = StartPendingRead(liveStream, ct); // next frame only after consuming this one
                }

                rekeyCts.Cancel(); // this session is over: its rekey timer stops (a reconnect starts a fresh one)
                Interlocked.Exchange(ref _pendingRekey, null);
                if (ct.IsCancellationRequested)
                {
                    return;
                }
            }

            try { await Task.Delay(backoff, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            if (_ctx.Disposed)
            {
                return; // a disposed node never re-registers: its session would displace a live incarnation of the same identity (plan per-client-keys: the newest registration owns the node's datagram keys)
            }
            backoff = TimeSpan.FromSeconds(Math.Min(30, backoff.TotalSeconds * 2)); // server may be briefly down or restarting

            var dead = Interlocked.Exchange(ref _control, null); // close the broken socket so the server observes our departure...
            try { dead?.Dispose(); } catch { /* already gone */ }
            _controlStream = null; // no live channel until the dial below lands — the read phase above must not touch it
            _onStopDataLink(); // the data-link belongs to the dead registration — re-opened with the next registration's token
            if (_ctx.Opt.OnBeforeControlReconnect is { } repair)
            {
                // #177: give the host one route-repair step BEFORE the dial — on a desktop full tunnel a post-handover
                // stale escape turns the dial itself into the FM2 self-loop, and nothing else ever repairs it while the
                // session lives. Best effort by contract: a throw only narrates, the attempt dials anyway.
                try { await repair(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; } // shutting down mid-repair
                catch (Exception e) { SafeDiag($"tcp: control-path repair before reconnect failed ({e.GetType().Name}: {e.Message}) — dialling anyway"); }
            }

            SafeDiag($"tcp: reconnect attempt #{++_reconnects} to {_ctx.Opt.ServerControlTcp}…");
            try
            {
                await ConnectAndRegisterAsync(ct).ConfigureAwait(false); // ...only after the new session is live (the link rebinds its own socket + stream on the success exit)
                Volatile.Write(ref _pingSentTicks, 0); // fresh link — a stamp that somehow survived must not attribute to it (mirrors the NoteLinkLost clear)
                backoff = TimeSpan.FromSeconds(1);
                _ = _onDataLink(ct); // tcp transport: a fresh link bound to this registration's token (no-op on udp)
                if (_linkLostAtUtc is { } lostAt) // the first loop pass is a fresh start, not a restore
                {
                    var now = DateTime.UtcNow;
                    SafeInvoke(() => LinkRestored?.Invoke(new ControlLinkRestored(now, now - lostAt)), "LinkRestored"); // #244: same contract as LinkLost — the loop is already past the reconnect, it must not die on the victory lap
                    _linkLostAtUtc = null;
                }
            }
            catch (OperationCanceledException) { return; } // shutting down mid-reconnect
            catch (Exception e) when (!ct.IsCancellationRequested) { SafeDiag($"tcp: reconnect attempt #{_reconnects} failed — {e.Message}; retrying with backoff"); /* unreachable server / dropped handshake */ }
        }
    }

    /// <summary>Rekey timer of one live control session (plan per-client-keys): every <see cref="Options.RekeyInterval"/> it
    /// sends a <see cref="RekeyInit"/> carrying a fresh IK m1 and waits for the read loop to complete it
    /// (<see cref="CompleteRekeyAsync"/>). No <see cref="RekeyOk"/> within <see cref="Options.RekeyTimeout"/> — or a failed
    /// write — completes <paramref name="failed"/> with the reason, and the supervisor tears the link down and reconnects
    /// with a full handshake. Ends when <paramref name="ct"/> (this session's lifetime) is cancelled.</summary>
    private async Task RekeyLoopAsync(ControlSession session, TaskCompletionSource<string> failed, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_rekeyInterval, ct).ConfigureAwait(false);
                var pending = new PendingRekey(session, ControlSession.BeginRekey(_ctx.Keys.Private, _serverPub), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                Volatile.Write(ref _pendingRekey, pending); // before the write: the rekey-ok may race back before WriteAsync returns
                using (var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    writeCts.CancelAfter(PingWriteTimeout); // a stalled write must not hold the timer past its own deadline
                    await _sendGate.WaitAsync(writeCts.Token).ConfigureAwait(false);
                    try { await ControlFraming.WriteAsync(session, new RekeyInit { M1 = Convert.ToBase64String(pending.Initiator.Message1) }, writeCts.Token).ConfigureAwait(false); }
                    finally { _sendGate.Release(); }
                }

                try { await pending.Done.Task.WaitAsync(_rekeyTimeout, ct).ConfigureAwait(false); }
                catch (TimeoutException)
                {
                    Interlocked.CompareExchange(ref _pendingRekey, null, pending);
                    failed.TrySetResult($"no rekey-ok within {_rekeyTimeout.TotalSeconds:0.#}s");
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { /* the session ended */ }
        catch (Exception e) { failed.TrySetResult($"rekey-init failed ({e.GetType().Name}: {e.Message})"); }
    }

    /// <summary>Completes the in-flight rekey on its <see cref="RekeyOk"/> (control read loop, between frames). The server
    /// switched its tcp send key right after that frame, so the receive key switches first; then the udp / link planes get
    /// the new keys (send switched now, the old receive keys open for <see cref="Options.RekeyGrace"/> more), then the tcp
    /// send key. The ping that follows is the first frame under the new tcp key — it tells the server we hold the new keys,
    /// which is when it switches its own udp / link send keys. Throws on an unsolicited or invalid m2 (the caller reconnects).</summary>
    private async Task CompleteRekeyAsync(ControlSession session, RekeyOk ok, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _pendingRekey, null) is not { } pending || !ReferenceEquals(pending.Session, session))
        {
            throw new InvalidDataException("rekey-ok without a rekey in flight");
        }

        var keys = pending.Initiator.Complete(Convert.FromBase64String(ok.M2)).ForInitiator();
        session.SwitchReceiveKey(keys.Tcp.Recv);
        _rekeyPlanes(keys.Udp, keys.Link, _rekeyGrace); // the planes stay MeshNode fields (#294) — both get the new keys with the grace
        await session.SwitchSendKeyAsync(keys.Tcp.Send, ct).ConfigureAwait(false);
        Interlocked.Increment(ref _rekeys);
        pending.Done.TrySetResult();
        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        writeCts.CancelAfter(PingWriteTimeout);
        await WriteAsync(new ControlPing(), writeCts.Token).ConfigureAwait(false);
        Diag?.Invoke("control: session rekeyed");
    }
}
