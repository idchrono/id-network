using System.Net;
using System.Net.Sockets;
using IdNet.Core.Crypto;
using IdNet.Core.Logging;
using IdNet.Core.Protocol;

namespace IdNet.Core.Coordination;

// #641: the UDP relay's vocabulary — the per-member session and the registry entry it relays to. They stay
// CoordinationServer-nested (the internal types the tests and collaborators reference are untouched); the aliases keep
// the moved bodies verbatim.
using Member = IdNet.Core.Coordination.CoordinationServer.Member;
using UdpSession = IdNet.Core.Coordination.CoordinationServer.UdpSession;
using ExitTrafficCounters = IdNet.Core.Coordination.CoordinationServer.ExitTrafficCounters;

/// <summary>#641: the coordination server's UDP RELAY, extracted verbatim from the <see cref="CoordinationServer"/>
/// façade (plan per-client-keys): the datagram receive loop (<see cref="UdpLoopAsync"/> — WhoAmI answers + the relay
/// branch), the session lookup (hot mapping + the #213-budgeted trial), the relay re-seal (<see cref="RelayTo"/> →
/// <see cref="Deliver"/>, transport-aware: data-link first, then UDP), the observed-endpoint record and the per-exit
/// byte accounting (<see cref="AccountExitTraffic"/>, spec #329). The façade keeps the public surface, the accept
/// loop, the reaper and the management plane; the data-link server keeps its own loops and reaches the relay through
/// this collaborator. It references only the <see cref="ServerContext"/> (the socket, the session views, the registry
/// under the Gate lock, the counters, the flood budget, the traffic taps) and the one façade seam it cannot own (the
/// throttled always-on log) — never the façade back. The #243 loop-resilience and #213 admission postures are
/// unchanged: every catch, counter and budget gate is the one that was here before.</summary>
internal sealed class UdpRelay
{
    private readonly ServerContext _ctx;
    private readonly Action<LogLevel, string, string> _logThrottled; // the façade's LogThrottled — the always-on, per-source-bounded channel (#213 AC 6) the loop's fault lines ride

    internal UdpRelay(ServerContext ctx, Action<LogLevel, string, string> logThrottled)
    {
        _ctx = ctx;
        _logThrottled = logThrottled;
    }

    // ---- Data plane (UDP): whoami + relay -------------------------------------------

    internal async Task UdpLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await _ctx.Udp.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException e) when (!ct.IsCancellationRequested)
            {
                // Spec #243: a transient socket fault (an interface flap, ICMP backpressure) used to end ALL UDP handling —
                // the WhoAmI answers and the relay for every member. Log it, back off briefly so a persistent error can't
                // spin, go on (the MeshNode.UdpReceiveLoopAsync pattern).
                _logThrottled(LogLevel.Warn, "loop|udp-receive", $"udp: receive failed ({e.SocketErrorCode}: {e.Message}) — loop continues");
                try { await Task.Delay(100, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                continue;
            }

            string? senderIdHex = null; // set once the datagram opened a session — names the fault in the body catch below
            try // spec #243: the whole post-receive body — the host's endpointObserved callback, the WhoAmI send and the relay's synchronous Udp.Send can each throw; one bad datagram must never end the loop
            {
                if (FindUdpSession(r.Buffer, r.RemoteEndPoint) is not { } found) { Interlocked.Increment(ref _ctx.UdpDropped); continue; } // no live session opens it: a replay, stale/foreign keys or noise — dropped silently, never answered
                var (sender, env) = found;
                senderIdHex = sender.Member.NodeIdHex;
                Interlocked.Increment(ref _ctx.UdpRx);
                if (!env.SrcId.AsSpan().SequenceEqual(sender.NodeId))
                {
                    Interlocked.Increment(ref _ctx.UdpDropped); // anti-spoof: a session speaks only for its own node
                    continue;
                }

                _ctx.EndpointObserved?.Invoke(r.RemoteEndPoint); // plan auto-server-address: the source is the client's dial-able endpoint — only an AUTHENTICATED one (#212: an unauthenticated garbage datagram must not pin the WAN address)

                switch (env.Type)
                {
                    case UdpType.WhoAmI:
                        RecordObserved(sender, r.RemoteEndPoint);
                        await _ctx.Udp.SendAsync(sender.Tx.Seal(Wire.Encode(UdpType.WhoAmIResp, Array.Empty<byte>(), env.SrcId, Wire.EncodeEndpoint(r.RemoteEndPoint))), r.RemoteEndPoint).ConfigureAwait(false);
                        break;

                    default: // relay any peer-directed frame to its destination, re-sealed under the destination's session (membership check below)
                        if (env.DstId.Length == 16)
                        {
                            RecordObserved(sender, r.RemoteEndPoint); // relaying also reveals the sender's address
                            if (RelayTo(env.DstId, Wire.Encode(env.Type, env.SrcId, env.DstId, env.Body.Span)))
                            {
                                Interlocked.Increment(ref _ctx.UdpRelayed);
                                AccountExitTraffic(env.SrcId, env.DstId, r.Buffer.Length); // the sender's sealed datagram as received — the same bytes as before the session plane
                                _ctx.Traffic?.Tap(env.SrcId, env.DstId, r.Buffer.Length); // task 07 additive ledger tap — allocation-free (Interlocked/volatile only), runs AFTER RelayTo like the adjacent accounting call, never spanning it
                            }
                            else { Interlocked.Increment(ref _ctx.UdpDropped); } // counted, not logged per frame — the minute `dropped=` heartbeat shows it
                        }

                        break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; } // teardown in flight — end the loop cleanly
            catch (ObjectDisposedException) { break; } // the socket was disposed — the receive above exits the same way next iteration
            catch (Exception e)
            {
                // Body faults stay visible through this log line — the UdpDropped-adjacent visibility (spec #243); the drop counters stay as they are.
                // The line claims no drop outcome: a fault after a SUCCESSFUL RelayTo (AccountExitTraffic / the traffic tap) did not drop that frame.
                _logThrottled(LogLevel.Warn, senderIdHex is null ? "loop|udp-body" : $"loop|udp-body|{senderIdHex[..Math.Min(8, senderIdHex.Length)]}", $"udp: datagram handler faulted ({e.GetType().Name}: {e.Message}) — loop continues");
            }
        }
    }

    /// <summary>The live session a received datagram is sealed under, with its opened envelope; null when none opens it.
    /// Hot path: the session last seen at this source endpoint (one AEAD open). Miss (new NAT mapping, first datagram, a
    /// roamed client): trial over the ACTIVE sessions only, newest first, and a hit re-points the endpoint at its session.
    /// A replay fails its session's window here exactly like a wrong key fails the tag.</summary>
    private (UdpSession Session, Wire.Parsed Env)? FindUdpSession(byte[] datagram, IPEndPoint from)
    {
        _ctx.UdpByEndpoint.TryGetValue(from, out var hot);
        if (hot is not null && hot.TryOpen(datagram, out var env))
        {
            return (hot, env); // the honest data path: one free open on the hot mapping — no bucket consulted (plan #213)
        }

        // Plan server-admission-hardening #213 AC 4 (miss path only): an unmapped source forces up to one AEAD open per active
        // session, and a flooder rotates the source port every packet — so the budget is keyed per SOURCE ADDRESS and taken
        // BEFORE the trial loop. Over budget: drop the datagram, never answer, count it guarded.
        if (!_ctx.Flood.TryAdmitUdpTrial(from.Address))
        {
            return null;
        }

        foreach (var candidate in Volatile.Read(ref _ctx.ActiveUdp))
        {
            if (!ReferenceEquals(candidate, hot) && candidate.TryOpen(datagram, out env))
            {
                _ctx.UdpByEndpoint[from] = candidate;
                if (candidate.IsClosed)
                {
                    _ctx.UdpByEndpoint.TryRemove(new KeyValuePair<IPEndPoint, UdpSession>(from, candidate)); // closed while we mapped it: a removed session's lookups must miss
                }

                return (candidate, env);
            }
        }

        return null;
    }

    /// <summary>Relay one envelope to its destination member, re-sealed under the destination's session. Frames for
    /// non-members (or members without a live session or a reachable transport) are dropped, not forwarded: the envelope
    /// names only node ids, so enforcement has to happen here from the membership table. The end-to-end peer payload
    /// inside the envelope is untouched — the server cannot read it.</summary>
    internal bool RelayTo(byte[] dstId, byte[] envelope)
    {
        Member? target;
        lock (_ctx.Gate)
        {
            _ctx.Net.Members.TryGetValue(Identity.Display(dstId), out target);
        }

        return target is not null && Deliver(target, envelope); // unknown destination -> drop
    }

    /// <summary>Transport-aware delivery (plan tcp-data-transport): hands the envelope to the member's data-link when one is
    /// bound, sealed under its session's link-s2c key (next seq — plan per-client-keys; enqueue never blocks), else sends it
    /// as UDP to its observed endpoint sealed under the session's udp-s2c key, else drops.</summary>
    private bool Deliver(Member target, byte[] envelope)
    {
        if (target.DataLink is { } link && !link.Session.IsClosed && link.TryEnqueue(link.Session.LinkTx.Seal(envelope)))
        {
            return true;
        }

        if (target.Udp is not { } session || target.ObservedUdp is not { } ep)
        {
            return false; // no live session (between registrations / removed) or no known transport -> drop
        }

        _ctx.Udp.Send(session.Tx.Seal(envelope), ep);
        return true;
    }

    internal void AccountExitTraffic(byte[] srcId, byte[] dstId, int bytes) // spec #329 item 2: also the seam the concurrent-accounting test drives directly; production calls it from both relay paths
    {
        Member? src, dst;
        lock (_ctx.Gate)
        {
            _ctx.Net.Members.TryGetValue(Identity.Display(srcId), out src);
            _ctx.Net.Members.TryGetValue(Identity.Display(dstId), out dst);
        }
        if (src is null || dst is null)
        {
            return;
        }

        lock (_ctx.ExitTrafficGate) // GetOrAdd + re-write is a read-modify-write: concurrent relays toward the SAME exit key (the UDP loop vs a member's data-link loop) must not interleave it and lose counts (spec #329 item 2)
        {
            if (dst.IsGateway)
            {
                var key = $"{src.NodeIdHex}:{dst.NodeIdHex}";
                var t = _ctx.ExitTraffic.GetOrAdd(key, _ => new ExitTrafficCounters(0, 0));
                _ctx.ExitTraffic[key] = t with { TxBytes = t.TxBytes + bytes };
            }

            if (src.IsGateway)
            {
                var key = $"{dst.NodeIdHex}:{src.NodeIdHex}";
                var t = _ctx.ExitTraffic.GetOrAdd(key, _ => new ExitTrafficCounters(0, 0));
                _ctx.ExitTraffic[key] = t with { RxBytes = t.RxBytes + bytes };
            }
        }
    }

    /// <summary>Record a node's observed public UDP endpoint — where the relay delivers frames addressed to it (and what the
    /// dashboard shows). Only an authenticated datagram of the node's CURRENT session moves it (anti-spoof: no other node can
    /// redirect its traffic). Peers never learn it: the data plane is relay-only, so nothing is re-broadcast.</summary>
    private void RecordObserved(UdpSession sender, IPEndPoint ep)
    {
        lock (_ctx.Gate)
        {
            if (ReferenceEquals(sender.Member.Udp, sender))
            {
                sender.Member.ObservedUdp = ep;
            }
        }
    }
}
