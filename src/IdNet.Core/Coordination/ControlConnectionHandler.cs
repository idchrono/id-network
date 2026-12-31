using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using IdNet.Core;
using IdNet.Core.Crypto;
using IdNet.Core.Logging;
using IdNet.Core.Protocol;

namespace IdNet.Core.Coordination;

// #641: the control handler's vocabulary — the member and the UDP session a data-link hello opens under. They stay
// CoordinationServer-nested (the internal types the tests and collaborators reference are untouched); the aliases keep
// the moved bodies verbatim.
using Member = IdNet.Core.Coordination.CoordinationServer.Member;
using UdpSession = IdNet.Core.Coordination.CoordinationServer.UdpSession;

/// <summary>#641: the coordination server's TCP CONTROL-PLANE connection handler, extracted verbatim from the
/// <see cref="CoordinationServer"/> façade (plan per-client-keys): one connection's whole life — the bounded first-frame
/// read (<see cref="ReadFirstFrameAsync"/>), the data-link hello trial (<see cref="TryOpenDataLinkHello"/> →
/// <see cref="DataLinkServer.AcceptDataLinkAsync"/>), the Noise IK handshake budget, registration admission
/// (<see cref="OnRegister"/> — record check, replay floor, member (re)bind, m2), the sealed-session frame loop and the
/// in-session rekey (<see cref="OnRekeyAsync"/>, plan per-client-keys). The façade keeps the accept loop, the
/// departure orchestrator, the logging sinks and the management plane; this collaborator reaches them through ctor
/// seams — <see cref="Log"/>/<see cref="LogThrottled"/> (the façade's own sinks, same names so the bodies stay
/// verbatim), <see cref="Broadcast"/> and <see cref="RemoveMember"/> — plus the <see cref="ServerContext"/> (registry
/// under the Gate, replay tables, counters, clock, flood budget) and the <see cref="RegistryGate"/> /
/// <see cref="DataLinkServer"/> collaborators. The first-frame bound rides in as a ctor VALUE (the façade's
/// scan-pinned declaration stays there). The #213 admission postures, the #329 gate discipline and the #433 liveness
/// stamps are unchanged: every catch, counter and critical section is the one that was here before.</summary>
internal sealed class ControlConnectionHandler
{
    private readonly ServerContext _ctx;
    private readonly RegistryGate _registry; // the registry-mutations collaborator: gateway selection, member entry, UDP-session install/close, directory entry
    private readonly DataLinkServer _dataLinks; // the data-link plane: hello validation + the accepted-link read loop
    private readonly TimeSpan _firstFrameTimeout; // the façade's bound, as a value: bound ONLY the first frame (m1 or a data-link hello) — a silent client must not hold an open socket forever (incident 2026-10-20); non-positive = no bound (opt-out)

    // The façade's own members, as seams under their ORIGINAL names so every moved body stays verbatim: the
    // always-on lifecycle channel, the per-source-bounded throttled channel (#213 AC 6), the directory broadcast and
    // the departure orchestrator (the connection's finally block evicts through it).
    private readonly Action<LogLevel, string> Log;
    private readonly Action<LogLevel, string, string> LogThrottled;
    private readonly Action<ControlMessage, string?> Broadcast;
    private readonly Action<string> RemoveMember;

    internal ControlConnectionHandler(
        ServerContext ctx,
        RegistryGate registry,
        DataLinkServer dataLinks,
        TimeSpan firstFrameTimeout,
        Action<LogLevel, string> log,
        Action<LogLevel, string, string> logThrottled,
        Action<ControlMessage, string?> broadcast,
        Action<string> removeMember)
    {
        _ctx = ctx;
        _registry = registry;
        _dataLinks = dataLinks;
        _firstFrameTimeout = firstFrameTimeout;
        Log = log;
        LogThrottled = logThrottled;
        Broadcast = broadcast;
        RemoveMember = removeMember;
    }

    /// <summary>One TCP connection on the control port. Its first frame — bounded by the first-frame timeout — decides:
    /// a <see cref="DataLinkHello"/> sealed under a live session's link-c2s key turns it into a data-link bound to that session;
    /// anything else must be the m1 of a Noise IK
    /// session handshake (plan per-client-keys) carrying the <see cref="Register"/>. Every failure before an admitted
    /// m1 — EOF, timeout, a bad length, garbage, plain JSON, the wrong server key — and every refused m1 (unknown or
    /// revoked key, replay, foreign network) closes the socket at once without writing a byte; only the server's own log
    /// says why. After m2 every frame in both directions rides the sealed session.</summary>
    internal async Task HandleControlAsync(TcpClient client, CancellationToken ct)
    {
        string? nodeIdHex = null;
        Member? self = null; // bound after a successful Register; carries the send gate + liveness clock for this connection
        string? dataLinkNode = null; // set once this connection became a data-link (for the close diag)
        ControlSession? session = null;
        var remoteEp = client.Client.RemoteEndPoint as IPEndPoint;
        var remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
        var remoteKey = remoteEp?.Address.ToString() ?? remote; // port-free per-source key for the #213 log throttle
        LogThrottled(LogLevel.Info, $"c|{remoteKey}", $"tcp: connection from {remote}"); // always-on lifecycle line — NOT _ctx.Diag: it must survive with debug lines filtered out (incident 2026-10-20 left no forensic trail); #213 AC 6: per-source volume is bounded, suppressed lines fold into the next one of the source
        try
        {
            var raw = client.GetStream();
            byte[]? first;
            using (var frameCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                if (_firstFrameTimeout > TimeSpan.Zero)
                {
                    frameCts.CancelAfter(_firstFrameTimeout); // bound ONLY the first frame (m1 or a data-link hello) — a silent client must not hold an open socket forever (incident 2026-10-20); non-positive = no-bound opt-out
                }

                try
                {
                    first = await ReadFirstFrameAsync(raw, frameCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && frameCts.IsCancellationRequested) // the bound fired — not a server shutdown: report and close instead of dying in the silent OCE swallow below. A parent cancellation makes BOTH tokens fire, so ct is checked first to keep shutdowns quiet as before
                {
                    LogThrottled(LogLevel.Info, $"t|{remoteKey}", $"tcp: {remote} no first frame within {_firstFrameTimeout.TotalSeconds:0}s — closing"); // unauthenticated volume bounded per source (#213 AC 6)
                    return; // finally disposes the socket + logs the (never registered) close line
                }
            }

            if (first is null)
            {
                LogThrottled(LogLevel.Info, $"m|{remoteKey}", $"tcp: {remote} closed or sent a malformed first frame — closing silently"); // unauthenticated volume bounded per source (#213 AC 6)
                return;
            }

            if (TryOpenDataLinkHello(first) is { } opened) // plan tcp-data-transport: this connection becomes a data-link (never mixed with a control session)
            {
                var bound = await _dataLinks.AcceptDataLinkAsync(opened.Session, opened.Hello, raw, remote, ct).ConfigureAwait(false);
                if (bound is null)
                {
                    return; // refused — finally closes the socket
                }

                dataLinkNode = bound.Member.NodeIdHex;
                await _dataLinks.DataLinkLoopAsync(bound, client, remote, ct).ConfigureAwait(false);
                return;
            }

            // Plan server-admission-hardening #213 AC 2: the IK handshake budget, taken BEFORE the expensive work — an
            // over-budget m1 is refused with a close, no Elligator decode, no X25519, no AEAD. The accept gate (per-source
            // ~5 connections/s) caps SETUP; this caps the DH work itself, so pipelining m1s onto kept-open sockets gains nothing.
            if (!_ctx.Flood.TryAdmitHandshake(remoteEp?.Address))
            {
                LogThrottled(LogLevel.Info, $"b|{remoteKey}", $"tcp: {remote} handshake attempts over budget — closing before the IK work");
                return; // finally closes the socket without a byte written
            }

            ControlSession.Incoming incoming;
            try { incoming = ControlSession.Accept(raw, first, _ctx.ServerKey.Private); }
            catch (Exception e) when (e is CryptographicFailure or ArgumentException or InvalidDataException) // wrong server key, garbage, plain JSON — nothing authenticated
            {
                LogThrottled(LogLevel.Info, $"h|{remoteKey}", $"tcp: {remote} handshake failed ({e.Message}) — closing silently"); // unauthenticated volume bounded per source (#213 AC 6)
                return;
            }

            var admitted = await OnRegister(incoming, client, remote, ct).ConfigureAwait(false);
            if (admitted is null)
            {
                return; // refused silently (OnRegister logged why); finally closes the socket
            }

            (self, session) = admitted.Value;
            nodeIdHex = self.NodeIdHex;
            // #249's throttled skip notice for undecodable known-type frames names its sender: this connection's remote.
            Action<string>? skipDiag = _ctx.Diag is null ? null : text => _ctx.Diag?.Invoke($"{remote}: {text}");
            while (!ct.IsCancellationRequested)
            {
                var msg = await ControlFraming.ReadAsync(session, ct, skipDiag).ConfigureAwait(false);
                if (msg is null)
                {
                    break; // peer closed
                }

                _ctx.Touch(self); // any frame — including pings — proves the member is alive (#433: Touch stamps the monotonic liveness stamp the reaper reads)

                switch (msg)
                {
                    case ControlPing: // heartbeat reply keeps the node's own liveness clock fresh too
                        await SendOnGateAsync(self, session, new ControlPong(), ct).ConfigureAwait(false);
                        break;

                    case SelectGateway sg:
                        _registry.OnSelectGateway(self, sg);
                        break;

                    case RekeyInit rekey: // plan per-client-keys: a fresh IK handshake inside the session, every 5 minutes
                        if (!await OnRekeyAsync(self, session, rekey, remote, ct).ConfigureAwait(false))
                        {
                            return; // refused (logged): close — the client reconnects with a full handshake
                        }

                        break;

                    case DataLinkHello: // a data-link is its own connection, opened BEFORE any session — never mixed into a control session
                        _ctx.Diag?.Invoke($"data-link: {remote} sent a hello inside its control session — closing");
                        return;


                    case ControlUnknown uk: // a newer client build sending a message type this server predates: skip, never fatal
                        if (!uk.Undecodable)
                        {
                            _ctx.Diag?.Invoke($"{remote}: skipping unknown control message type '{uk.Type}' (newer client?)"); // #249: a known type that failed to decode stays OFF this line — it is reported by the throttled skipDiag notice instead
                        }

                        break;
                }
            }
        }
        catch (IOException e) { _ctx.Diag?.Invoke($"tcp: {remote} reset — {e.Message}"); } // connection reset mid-session
        catch (InvalidDataException e) { _ctx.Diag?.Invoke($"tcp: {remote} bad session frame — {e.Message}"); } // tag / sequence / length failure on the sealed session: the stream is unusable
        catch (ObjectDisposedException) { /* torn down out-of-band by a presence reap, eviction or shutdown; the finally block cleans up */ }
        catch (OperationCanceledException) { /* server shutting down while this read was pending */ }
        catch (Exception e) { Log(LogLevel.Warn, $"tcp: {remote} handler faulted ({e.GetType().Name}: {e.Message}) — closing"); return; } // last-resort net AFTER the specific catches: an unexpected exception must never kill a connection task silently again (incident 2026-10-20)
        finally
        {
            // Only evict if this connection is still the member's live one: a reconnecting node rebinds ControlConn to its
            // new socket first, and a presence-reaped member was already removed — neither should be double-counted as gone.
            bool mine = false;
            lock (_ctx.Gate)
            {
                mine = nodeIdHex is not null && _ctx.Net.Members.TryGetValue(nodeIdHex, out var cur) && ReferenceEquals(cur, self) && self!.ControlConn == client;
            }

            if (mine)
            {
                RemoveMember(nodeIdHex!);
            }

            var closeLine = $"tcp: {remote} closed{(dataLinkNode is not null ? $" (data-link node={dataLinkNode[..Math.Min(8, dataLinkNode.Length)]})" : nodeIdHex is null ? " (never registered)" : $" node={nodeIdHex[..Math.Min(8, nodeIdHex.Length)]}")}"; // always-on lifecycle line — the suffixes carry WHY this connection ended
            if (nodeIdHex is null && dataLinkNode is null)
            {
                LogThrottled(LogLevel.Info, $"x|{remoteKey}", closeLine); // unauthenticated volume is bounded per source (#213 AC 6) — authenticated closes keep their per-connection node line intact
            }
            else
            {
                Log(LogLevel.Info, closeLine);
            }

            session?.Dispose();
            client.Dispose();
        }
    }

    /// <summary>Reads the connection's first <c>[4-byte BE len][body]</c> frame: null on EOF or a length outside
    /// 1..<see cref="NoiseIK.MaxMessageLength"/> (the largest m1; a sealed data-link hello is far smaller) — the length is
    /// checked before the body is read, so garbage cannot make us buffer more than that.</summary>
    private static async Task<byte[]?> ReadFirstFrameAsync(Stream raw, CancellationToken ct)
    {
        var header = new byte[4];
        if (!await ReadFullAsync(raw, header, ct).ConfigureAwait(false))
        {
            return null;
        }

        var len = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header);
        if (len is <= 0 or > NoiseIK.MaxMessageLength)
        {
            return null;
        }

        var body = new byte[len];
        return await ReadFullAsync(raw, body, ct).ConfigureAwait(false) ? body : null;
    }

    private static async Task<bool> ReadFullAsync(Stream s, byte[] dst, CancellationToken ct)
    {
        for (var off = 0; off < dst.Length;)
        {
            var n = await s.ReadAsync(dst.AsMemory(off), ct).ConfigureAwait(false);
            if (n == 0)
            {
                return false;
            }

            off += n;
        }

        return true;
    }

    /// <summary>The first frame as a <see cref="DataLinkHello"/> sealed under a live session's link-c2s key
    /// (<see cref="DataLinkFraming.SealOpening"/>), with the session that opened it; null when no session opens it or it is
    /// not a hello. The token is inside the seal, so the session cannot be looked up by it: the frame is tried over the
    /// ACTIVE sessions, newest first (like a UDP miss) — an m1 or garbage opens under none of them and goes on to the
    /// handshake, and a replayed hello fails its session's replay window the same way.</summary>
    internal (UdpSession Session, DataLinkHello Hello)? TryOpenDataLinkHello(byte[] first)
    {
        foreach (var candidate in Volatile.Read(ref _ctx.ActiveUdp))
        {
            if (!candidate.IsClosed && DataLinkFraming.OpenOpening(candidate.LinkRx, first) is { } msg)
            {
                return msg is DataLinkHello hello ? (candidate, hello) : null; // sealed by this session's client — but only a hello opens a link
            }
        }

        return null;
    }

    /// <summary>Admission after an authenticated m1: the Register must name the handshake's own key and the hosted
    /// network, the record must exist, be unrevoked and hold that key, and the m1's TAI64N stamp must be newer than the last
    /// accepted one for this node (replay). Any refusal aborts the handshake — the socket closes without a byte written —
    /// and is logged with its reason. On acceptance the member (re)binds to this connection, an older live connection of
    /// the node is closed, and m2 carries the <see cref="Registered"/>. Null = refused.</summary>
    private async Task<(Member Member, ControlSession Session)?> OnRegister(ControlSession.Incoming incoming, TcpClient client, string remote, CancellationToken ct)
    {
        var pub = incoming.RemoteStaticPub;
        var keyNodeId = Identity.Display(Identity.Fingerprint(pub));
        var keyHex = pub.ToHex();
        var reg = ControlFraming.Deserialize(incoming.Payload) as Register;

        // The per-client record test, evaluated TWICE: once before the gate and once inside it. An identity can stop
        // being current in between — a join-link re-issue (#197) rotates the node key, a revoke flips the record — and
        // the superseded handshake must then be refused exactly like an unknown key instead of binding a member the
        // other identity would have to share an address with.
        string? RecordRefusal() =>
            _ctx.ClientLookup(keyNodeId) is not { } rec
                ? "unknown client key — add it via the web ui"
                : rec.Revoked
                    ? $"client revoked ({rec.ClientId})"
                    : !string.Equals(rec.PubKeyHex, keyHex, StringComparison.OrdinalIgnoreCase)
                        ? $"key mismatch for client {rec.ClientId}"
                        : null;

        string? refuse;
        if (reg is null)
        {
            refuse = "m1 payload is not a register frame";
        }
        else if (!string.Equals(reg.NodeIdHex, keyNodeId, StringComparison.Ordinal) || !string.Equals(reg.PubKeyHex, keyHex, StringComparison.Ordinal))
        {
            refuse = "register names another identity than the handshake key";
        }
        else if (reg.Network != NetworkInfo.DefaultNetworkId)
        {
            refuse = $"single-network server — network '{reg.Network}' is not hosted";
        }
        else
        {
            refuse = RecordRefusal();
        }

        bool recordApproved = false; // the record's gateway approval, captured in the validation lock below (#213)
        if (refuse is null)
        {
            lock (_ctx.Gate) // check-and-advance in one step: two copies of one m1 racing each other cannot both pass
            {
                if ((refuse = RecordRefusal()) is not null)
                {
                    // The identity was rotated or revoked while this handshake was in flight — nothing binds.
                }
                else if (!Tai64N.IsSane(incoming.Timestamp, _ctx.Time.GetUtcNow().UtcDateTime))
                {
                    refuse = "handshake timestamp too far in the future (client clock more than 5 min ahead)"; // #212: refusing keeps the floor honest — a future stamp must never lock the node out of every later handshake; #433: the wall value rides the server's TimeProvider so the seam owns every clock read in this file
                }
                else if (_ctx.LastHandshakeTs.TryGetValue(keyNodeId, out var floor) && !floor.TryAdmit(incoming.Timestamp, Tai64N.MaxFutureSkew))
                {
                    refuse = "replayed or stale handshake (timestamp not newer than the last accepted one)";
                }
                else
                {
                    if (floor is null)
                    {
                        _ctx.LastHandshakeTs[keyNodeId] = new Tai64NReplayFloor(incoming.Timestamp); // the node's first accepted stamp; TryAdmit advanced an existing table (#269: the floor never rewinds; #313: an accepted stamp is never admitted again)
                    }

                    _ctx.ReplayFloor?.MarkDirty(keyNodeId); // #637: the admission owes the next flush a write — the disk is never touched on the handshake path

                    recordApproved = _ctx.ClientLookup(keyNodeId)!.ApprovedGateway; // #213: read the approval in the SAME lock that just validated the record
                }
            }
        }


        if (refuse is not null)
        {
            var refused = new RegistrationRefused(RefusedAddr(client), keyNodeId, reg?.Hostname ?? "", refuse, reg?.Network ?? ""); // read the address BEFORE the abort disposes the socket
            incoming.Abort(); // closes without writing a byte — the client learns nothing about why
            Log(LogLevel.Info, $"tcp: {remote} node={keyNodeId[..8]} refused silently — {refuse}");
            _ctx.RaiseRegistrationRefused?.Invoke(refused);
            return null;
        }

        var net = _ctx.Net;
        List<PeerEntry> snapshot;
        string assignedIp, displayName, dataToken; string? assignedIpv6; bool isNewMember, wasGateway, gated, persist; Member member; TcpClient? replaced;
        persist = false; // a reused member keeps its address — only a fresh AddMemberLocked can ask for a write-back (#432)
        lock (_ctx.Gate)
        {
            isNewMember = !net.Members.ContainsKey(reg!.NodeIdHex);
            member = net.Members.TryGetValue(reg.NodeIdHex, out var existing) && existing != null
                ? existing : _registry.AddMemberLocked(net, reg, out persist);
            if (!string.IsNullOrEmpty(reg.Hostname))
            {
                member.Hostname = reg.Hostname; // refresh display name on (re)register
            }

            if (isNewMember)
            {
                member.DirectoryName = RegistryGate.AssignDirectoryNameLocked(net, member); // first appearance decides the DNS name; stable thereafter
            }

            wasGateway = member.IsGateway;                                              // the effective role may change with the claim AND the approval
            member.GatewayClaimed = reg.Gateway;                                        // verbatim claim (spec AC 7: never trusted alone)
            member.ApprovedGateway = recordApproved;                                    // plan server-admission-hardening #213: effective role = claim && approval
            _ctx.Traffic?.SetMember(reg.NodeIdHex, present: true, gateway: member.IsGateway); // task 07 mirror: registration is the ONLY place members appear / flip their gateway flag — synchronous under this gate so exit classification can never diverge from what AccountExitTraffic sees on the table
            member.LanAddresses = LanEndpoints.Sanitize(reg.LanAddresses);              // plan lan-direct #178: self-declared LAN endpoints, sanitized (RFC1918 only, cap 8) but with NO gateway gate — every member may declare; absent = pre-lan-direct client
            member.Transport = reg.Transport;                                           // plan tcp-badge #186: store the declared transport verbatim (no sanitizing — a non-"tcp" value can only ever mean "not tcp" downstream); re-registration updates it when the member switches transports
            member.ClientVersion = reg.ClientVersion; // newest build wins across reconnects
            member.DataToken = RandomNumberGenerator.GetBytes(32); // plan tcp-data-transport: fresh per registration — a previous registration's token no longer opens links
            replaced = member.ControlConn is { } old && old != client ? old : null; // an older live connection of this node: its session is superseded
            member.ControlConn = client;   // (re)bind the live control connection
            _ctx.Touch(member); // the registration IS liveness evidence: a reused member (the #242 race winner) must not carry its pre-rebind stale stamp into the next sweep, or the just-won session would be reaped again one tick later (#433: Touch stamps both liveness stamps)
            member.ControlStream = null;   // bound to the new session below, while we hold the send gate
            member.Session = null;
            _registry.CloseUdpSessionLocked(member); // the superseded session's datagram keys stop opening anything right now
            gated = member.SendGate.Wait(0); // take the gate from INSIDE the lock: a broadcast issued after this point queues behind m2 and then rides the new session (a fresh member's gate is always free)
            assignedIp = member.OverlayIp;
            assignedIpv6 = member.OverlayIpv6; // spec #639: the /128 allocated (or lease-reused) alongside the v4 address
            displayName = member.Hostname;
            dataToken = Convert.ToHexString(member.DataToken).ToLowerInvariant();

            snapshot = net.Members.Values.Where(m => m.NodeIdHex != reg.NodeIdHex).Select(_registry.ToEntry).ToList();
        }

        // #432: the write-back of a changed address runs OUTSIDE the registry lock, after the member is fully bound:
        // a slow or failing disk must not stall the relay (every frame takes _gate) nor half-register the join. A
        // failed write stays a throttled Warn — the address is already leased in memory and the next join retries it.
        if (persist)
        {
            try
            {
                _ctx.PersistAssignedIp?.Invoke(reg.NodeIdHex, assignedIp);
            }
            catch (Exception e)
            {
                LogThrottled(LogLevel.Warn, "persist|assigned-ip", $"registration: node={reg.NodeIdHex[..Math.Min(8, reg.NodeIdHex.Length)]} overlay IP {assignedIp} not persisted ({e.GetType().Name}: {e.Message}) — kept in memory, retried at the next join");
            }
        }

        try { replaced?.Dispose(); } catch { /* already gone */ } // its handler sees EOF; it no longer owns the member, so it removes nothing

        ControlSession session;
        try
        {
            if (!gated) // gate acquired INSIDE the try (spec #329 item 1): a cancelled WaitAsync must leave the finally with nothing to release
            {
                await member.SendGate.WaitAsync(ct).ConfigureAwait(false); // an in-flight write to the replaced connection — it fails fast now that the socket is closed
                gated = true;
            }

            var registered = new Registered { AssignedIp = assignedIp, AssignedIpv6 = assignedIpv6, Peers = snapshot, ServerVersion = AppVersion.Current, Subnet = net.Subnet.Cidr, SubnetIpv6 = net.V6.Cidr, DataToken = dataToken, GatewayApproved = reg.Gateway ? member.IsGateway : null }; // plan #213: echo the claim -> effective-role verdict exactly when the client claimed the gateway (null omits the field); spec #461: Update / UpdateSignPublicHex are receive-only — this server never stamps them; spec #639: AssignedIpv6 / SubnetIpv6 ride beside their v4 fields (additive — an old client ignores them)
            session = await incoming.CompleteAsync(ControlFraming.Serialize(registered), established: s =>
            {
                lock (_ctx.Gate)
                {
                    if (member.ControlConn == client) // not superseded by an even newer registration meanwhile
                    {
                        member.Session = s;
                        member.ControlStream = s; // all server->client writes go through it (we still hold the send gate, so nothing overtakes m2)
                        _registry.InstallUdpSessionLocked(member, s); // BEFORE m2 is written: the client's first WhoAmI may land the instant it reads m2
                    }
                }
            }, ct).ConfigureAwait(false); // m2
        }
        finally
        {
            if (gated) // release ONLY a gate we actually hold — never one a cancelled WaitAsync left free (spec #329 item 1)
            {
                member.SendGate.Release();
            }
        }

        if (reg.Gateway && !recordApproved)
        {
            Log(LogLevel.Warn, $"tcp: {remote} node={reg.NodeIdHex[..Math.Min(8, reg.NodeIdHex.Length)]} gateway claim without approval — role stays plain member until approved in the web ui"); // migration (a)'s operator-visible signal (#213)
        }

        // Tell everyone else about the newcomer.
        Broadcast(new PeerJoined { Peer = _registry.ToEntry(member) }, reg.NodeIdHex);
        if (isNewMember)
        {
            var version = member.ClientVersion ?? "";
            _ctx.RaisePresence?.Invoke(new MeshPresence(reg.NodeIdHex, displayName, assignedIp, true, version, NetworkInfo.DefaultNetworkId)); // genuine join only, not reconnects
            _ctx.RaiseRegistryPresence(true, member);
        }
        if (reg.Gateway || wasGateway)
        {
            _ctx.RaiseGatewayPresence?.Invoke(); // gateway lifecycle extension point (no in-repo subscriber since dns-two-mode-unification)
        }

        return (member, session);
    }

    /// <summary>Answers a <see cref="RekeyInit"/> (plan per-client-keys "Rekey"). The m1 must authenticate under the server
    /// key, prove the session's OWN node key (a rekey cannot switch identity) and carry a TAI64N stamp newer than the last one
    /// accepted for that node (the same table as the connection handshake, so a rekey m1 cannot be replayed either), and the
    /// session must still be the member's current one; otherwise false (logged) and the caller closes the connection.
    /// Key switch, in this order — nothing is lost in either direction:
    /// <list type="number">
    /// <item>the new udp / link receive keys are installed BEFORE <see cref="RekeyOk"/> goes out (the client switches its
    /// send keys the moment it reads it); the old ones keep opening for <see cref="ServerContext.RekeyGrace"/>;</item>
    /// <item>the new tcp receive key is armed: frames keep opening under the old key until the client's first frame under
    /// the new one;</item>
    /// <item><see cref="RekeyOk"/> is written under the old tcp send key and the send key switched in the same gate hold
    /// (no other frame can slip between them);</item>
    /// <item>the udp / link SEND keys switch when the armed tcp key first opens a frame — the client only seals under the
    /// new keys after reading <see cref="RekeyOk"/>, so it already holds the new receive keys by then (it pings right after
    /// switching).</item>
    /// </list></summary>
    private async Task<bool> OnRekeyAsync(Member member, ControlSession session, RekeyInit init, string remote, CancellationToken ct)
    {
        if (_ctx.IgnoreRekeys)
        {
            return true; // test seam: swallow it — the client must give up and reconnect
        }

        var shortId = member.NodeIdHex[..Math.Min(8, member.NodeIdHex.Length)];
        // Plan server-admission-hardening #213 AC 3: the per-session rekey budget, taken BEFORE the expensive work (a fresh IK
        // responder pass + three new AEAD instances). A member rekeys on a 5-min cadence; the budget is generous (2/min default)
        // so only genuine spam trips it. Over budget → refuse WITHOUT tearing the session down: the server keeps the session on
        // the current keys (return true, no frame written), unlike the integrity refusals below which close the connection. The
        // client is not left there: a MeshNode that hears no rekey-ok within RekeyTimeout (30 s) fails with rekey-timeout and
        // its supervisor reconnects with a full handshake (spec #318).
        if (!_ctx.Flood.TryAdmitRekey(member.NodeIdHex))
        {
            LogThrottled(LogLevel.Info, $"k|{member.NodeIdHex}", $"tcp: {remote} node={shortId} rekey attempts over budget — ignored, session kept on current keys");
            return true; // the server keeps the session and sends no rekey-ok; a MeshNode client gives up after RekeyTimeout (rekey-timeout) and reconnects with a full handshake
        }

        ControlSession.RekeyResponder? responder = null;
        string? refuse = null;
        try { responder = ControlSession.AcceptRekey(Convert.FromBase64String(init.M1), _ctx.ServerKey.Private); }
        catch (Exception e) when (e is FormatException or CryptographicFailure or ArgumentException) { refuse = $"rekey m1 invalid ({e.Message})"; }

        if (responder is not null && !responder.RemoteStaticPub.AsSpan().SequenceEqual(session.RemoteStaticPub))
        {
            refuse = "rekey proves another static key than the session's node";
        }

        UdpSession? udp = null;
        if (refuse is null)
        {
            lock (_ctx.Gate) // check-and-advance in one step, shared with the connection handshake's replay table
            {
                if (!ReferenceEquals(member.Session, session) || member.Udp is not { } current)
                {
                    refuse = "session superseded";
                }
                else if (!Tai64N.IsSane(responder!.Timestamp, _ctx.Time.GetUtcNow().UtcDateTime))
                {
                    refuse = "rekey timestamp too far in the future (client clock more than 5 min ahead)"; // #212: same bound as the connection handshake; nothing is installed and the floor never advances (#433: the wall value rides the server's TimeProvider)
                }
                else if (_ctx.LastHandshakeTs.TryGetValue(member.NodeIdHex, out var floor) && !floor.TryAdmit(responder!.Timestamp, Tai64N.MaxFutureSkew))
                {
                    refuse = "replayed or stale rekey (timestamp not newer than the last accepted one)";
                }
                else
                {
                    if (floor is null)
                    {
                        _ctx.LastHandshakeTs[member.NodeIdHex] = new Tai64NReplayFloor(responder!.Timestamp); // the node's first accepted stamp; TryAdmit advanced an existing table (#269: the floor never rewinds; #313: an accepted stamp is never admitted again)
                    }

                    _ctx.ReplayFloor?.MarkDirty(member.NodeIdHex); // #637: the rekey admission owes the next flush a write, exactly like the handshake's

                    udp = current;
                }
            }
        }

        if (refuse is not null)
        {
            Log(LogLevel.Info, $"tcp: {remote} node={shortId} rekey refused — {refuse}; closing");
            return false;
        }

        var (m2, keys) = responder!.Complete();
        var mine = keys.ForResponder();
        udp!.Udp.InstallReceiveKey(mine.Udp.Recv, _ctx.RekeyGrace);
        udp.Link.InstallReceiveKey(mine.Link.Recv, _ctx.RekeyGrace);
        session.ArmReceiveKey(mine.Tcp.Recv, switched: () =>
        {
            udp.Udp.SwitchSendKey(mine.Udp.Send);
            udp.Link.SwitchSendKey(mine.Link.Send);
        });

        bool gateHeld = false;
        try
        {
            await member.SendGate.WaitAsync(ct).ConfigureAwait(false); // spec #329 item 1: acquire INSIDE the try…
            gateHeld = true; // …and record it, so the finally releases only a gate this call actually acquired
            await session.WriteThenSwitchSendKeyAsync(ControlFraming.Frame(new RekeyOk { M2 = Convert.ToBase64String(m2) }), mine.Tcp.Send, ct).ConfigureAwait(false);
        }
        finally
        {
            if (gateHeld) // a cancelled WaitAsync must surface as itself, never as a SemaphoreFullException from a stray Release
            {
                member.SendGate.Release();
            }
        }

        Interlocked.Increment(ref _ctx.Rekeys);
        _ctx.Diag?.Invoke($"tcp: {remote} node={shortId} session rekeyed");
        return true;
    }

    /// <summary>Writes one control frame to a member's stream under the member's send gate — broadcasts, registration
    /// replies and pongs run on different threads and would otherwise interleave length-prefixed JSON.</summary>
    private static async Task SendOnGateAsync(Member m, Stream stream, ControlMessage msg, CancellationToken ct)
    {
        bool gateHeld = false;
        try
        {
            await m.SendGate.WaitAsync(ct).ConfigureAwait(false); // spec #329 item 1: acquire inside the try and record the hold…
            gateHeld = true;
            await ControlFraming.WriteAsync(stream, msg, ct).ConfigureAwait(false);
        }
        finally
        {
            if (gateHeld) // …so a cancelled WaitAsync never releases a gate it never took
            {
                m.SendGate.Release();
            }
        }
    }

    private static string RefusedAddr(TcpClient c) => c.Client.RemoteEndPoint is IPEndPoint ep ? $"{ep.Address}:{ep.Port}" : "unknown";
}
