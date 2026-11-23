using System.Net;
using IdNet.Core.Protocol;

namespace IdNet.Core.Mesh;

/// <summary>The exit probe's target as resolved by the façade: our overlay IP and the effective exit peer with its probe
/// destination. Null from the façade means "nothing measurable" (see <c>ResolveExitProbeTarget</c>).</summary>
internal readonly record struct ExitProbeTarget(IPAddress OurIp, Peer Peer, IPAddress PeerIp);

/// <summary>The exit-peer RTT probing cluster (plan #190): the ACTIVE twin of the control heartbeat ring — one ICMP echo per
/// _exitPingInterval to the effective exit peer, sent through the ordinary peer-send path so it rides the same live
/// carrier as user data (relay, LAN-direct lane, TCP data-link) and answered by the remote host's kernel. Purely
/// additive observation: zero wire change, sessions and liveness untouched; the reply is recognized at ingress and
/// swallowed, never handed to the stack. Nothing is probed from an exit-role/forwarding node (it IS an exit), from a
/// node without a full tunnel (no gateway target), or while no gateway advertises — those stay silent and null.
/// The MeshNode wires it with the two commands it cannot own: the target walk (gate + PickExitPeer) and the send path.</summary>
internal sealed class ExitProber
{
    private readonly MeshNodeContext _ctx;
    private readonly Func<ExitProbeTarget?> _pickTarget;                                  // the #283 walk behind the measurability gate, resolved by the façade
    private readonly Func<Peer, byte[], CancellationToken, Task> _sendIpPacket;           // the ordinary peer-send path (relay/LAN/TCP), queued like any packet

    internal ExitProber(MeshNodeContext ctx, Func<ExitProbeTarget?> pickTarget, Func<Peer, byte[], CancellationToken, Task> sendIpPacket)
    {
        _ctx = ctx; _pickTarget = pickTarget; _sendIpPacket = sendIpPacket;
        if (ctx.Opt.ExitPingInterval is { } xp) { _exitPingInterval = xp; } // test knob (plan #190) — tests force exit probes quickly; production keeps the 5 s cadence
    }

    private static readonly TimeSpan ExitPingInterval = TimeSpan.FromSeconds(5);
    private TimeSpan _exitPingInterval = ExitPingInterval; // Options.ExitPingInterval (test knob) may shrink it
    private readonly object _exitRttGate = new();          // protects the exit sample ring below
    private readonly List<double> _exitRttSamples = [];    // last 12 exit RTTs in ms, oldest first
    private DateTime? _exitRttLastAtUtc;
    private string? _exitRttNodeId;                        // the exit node the ring belongs to (null = nothing measured)
    private long _exitProbeSentTicks;                      // UtcNow ticks of the one outstanding probe; 0 = none
    private volatile string? _exitProbeTarget;             // the node id the outstanding stamp belongs to

    /// <summary>Snapshot of the RTT to the effective exit node measured by the active ICMP probes — null while nothing is
    /// measurable (idle, exit role, no advertising gateway, no full tunnel) or before the first reply. Shape mirrors
    /// <see cref="MeshNode.ControlRtt"/> plus <see cref="ExitRttSample.NodeIdHex"/> naming the measured node; a target change
    /// clears the ring, so a snapshot never mixes samples from two exits.</summary>
    internal ExitRttSample? Snapshot()
    {
        lock (_exitRttGate)
        {
            if (_exitRttSamples.Count == 0)
            {
                return null;
            }

            var mean = _exitRttSamples.Average();
            int n = _exitRttSamples.Count;
            return new(
                LastMs: _exitRttSamples[^1],
                AvgMs: n >= 2 ? mean : null,
                JitterMs: n >= 2 ? _exitRttSamples.Sum(s => Math.Abs(s - mean)) / n : null,
                AtUtc: _exitRttLastAtUtc,
                NodeIdHex: _exitRttNodeId);
        }
    }

    /// <summary>Folds one exit-probe round trip into the ring, attributed to the one outstanding stamp only: AEAD proved
    /// which peer answered and <see cref="IcmpProbe.IsPeerEchoReplyFrom"/> that the echo came from the probed address —
    /// a late reply (its stamp already re-armed, cleared by a link loss or retarget) is swallowed with the packet, and a
    /// backward clock or a sample that outlived ten intervals (the probe sat in the pre-handshake queue) never poisons
    /// the ring. Called on the receive path of the probed peer.</summary>
    internal void RecordReply(string nodeIdHex, IPAddress? peerIp, ReadOnlySpan<byte> ipPacket)
    {
        var sentTicks = Interlocked.Exchange(ref _exitProbeSentTicks, 0); // one probe, one answer: consume the stamp either way
        if (sentTicks == 0 || _exitProbeTarget != nodeIdHex || peerIp is null || !IcmpProbe.IsPeerEchoReplyFrom(ipPacket, peerIp))
        {
            return;
        }

        var ms = (DateTime.UtcNow.Ticks - sentTicks) / 10_000.0;
        if (ms < 0 || ms > _exitPingInterval.TotalMilliseconds * 10)
        {
            return;
        }

        lock (_exitRttGate)
        {
            _exitRttSamples.Add(ms);
            if (_exitRttSamples.Count > 12)
            {
                _exitRttSamples.RemoveAt(0); // drop-oldest, same as the heartbeat ring
            }

            _exitRttLastAtUtc = DateTime.UtcNow;
        }
    }

    /// <summary>Clears only the outstanding stamp — an exit probe's replies died with a dropped control link, and a stamp
    /// must never attribute to (or outlive) the path it measured (plan #190; the link-loss edge in <c>NoteLinkLost</c>).</summary>
    internal void ClearProbeStamp() => Volatile.Write(ref _exitProbeSentTicks, 0);

    /// <summary>Drops the exit ring and the outstanding stamp — the node simply is not measurable right now (no effective
    /// exit peer, exit role, no tunnel), and a snapshot must never outlive the path it measured.</summary>
    internal void Clear()
    {
        Volatile.Write(ref _exitProbeSentTicks, 0);
        _exitProbeTarget = null;
        lock (_exitRttGate)
        {
            if (_exitRttSamples.Count == 0 && _exitRttNodeId is null)
            {
                return; // already nothing — keep the lock-free steady state for unmeasurable nodes quiet
            }

            _exitRttSamples.Clear();
            _exitRttLastAtUtc = null;
            _exitRttNodeId = null;
        }
    }

    /// <summary>One exit-probe round: resolve the effective exit peer (the same walk <c>ActiveGatewayNodeId</c>
    /// reports), re-target the ring when the node changed (samples of two exits never mix), then echo the probe through
    /// the send path — queued while the peer's handshake is still in flight, exactly like any packet.
    /// Nothing measurable → nothing sent, ring cleared.</summary>
    internal async Task ProbeAsync(CancellationToken ct)
    {
        if (_pickTarget() is not { } target0)
        {
            Clear();
            return;
        }

        var (ourIp, peer, peerIp) = target0;
        var target = peer.NodeIdHex;
        var retargeted = false;
        lock (_exitRttGate)
        {
            if (_exitRttNodeId != target)
            {
                _exitRttSamples.Clear();
                _exitRttLastAtUtc = null;
                _exitRttNodeId = target;
                retargeted = true;
            }
        }

        _exitProbeTarget = target;
        if (retargeted)
        {
            Volatile.Write(ref _exitProbeSentTicks, 0); // a stamp of the old path must not attribute to the new one
        }

        await _sendIpPacket(peer, IcmpProbe.BuildPeerEchoRequest(ourIp, peerIp), ct).ConfigureAwait(false);
        Volatile.Write(ref _exitProbeSentTicks, DateTime.UtcNow.Ticks); // the clock starts only on a delivered send — a failed one never begins it
    }

    /// <summary>The exit probe's metronome: unlike the control heartbeat, this ping must buy its own packet, so it asks
    /// once per interval and stays silent (and clears its ring) whenever there is nothing to measure. A failing round is
    /// counted nowhere and only ever diagnosed throttled — the measurement simply tries again next tick.</summary>
    internal async Task RunAsync(CancellationToken ct)
    {
        while (true)
        {
            try { await Task.Delay(_exitPingInterval, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            try
            {
                await ProbeAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e)
            {
                _ctx.DiagThrottle.Log(Diag, "exit-probe", $"exit-probe: round failed ({e.GetType().Name}: {e.Message}) — next tick carries on");
            }
        }
    }

    private Action<string>? Diag => _ctx.Opt.Diag;
}
