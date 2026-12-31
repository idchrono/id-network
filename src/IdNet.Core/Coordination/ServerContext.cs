using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using IdNet.Core.Crypto;
using IdNet.Core.Protocol;

namespace IdNet.Core.Coordination;

// #641: the coordination server's shared state — the _gate-guarded registry cluster, the UDP-plane session views, the
// relay counters, the admission/replay state and the event-raise seams, moved whole out of the CoordinationServer
// façade. The MeshNodeContext pattern (IdNet.Core/Mesh): the collaborators reference only this data plus their ctor
// collaborators/seams — never each other's internals and never back to the façade that owns and wires them. Gate is
// the ONE lock instance the registry was always guarded by (the old CoordinationServer._gate, moved here whole): every
// lock (_gate) site became lock (_ctx.Gate) with the same critical sections, so the #432/#242/#329 lock discipline is
// unchanged field for field. The scan-pinned clock declarations (_firstFrameTimeout/_presenceTimeout) and the logging
// sinks stay on the façade; Touch and RaiseRegistryPresence ride here because three collaborators share them.
using Net = IdNet.Core.Coordination.CoordinationServer.Net;
using Member = IdNet.Core.Coordination.CoordinationServer.Member;
using UdpSession = IdNet.Core.Coordination.CoordinationServer.UdpSession;
using ExitTrafficCounters = IdNet.Core.Coordination.CoordinationServer.ExitTrafficCounters;

/// <summary>The coordination server's shared state, set once in the <see cref="CoordinationServer"/> ctor and read by
/// every collaborator plus the façade (#641): the registry (<see cref="Net"/> + <see cref="Gate"/>), the UDP-plane
/// session views, the relay/link counters, the admission + replay state, the clock and the event-raise seams. The
/// collaborators reference only this data plus their ctor collaborators/seams — never back to the façade.</summary>
internal sealed class ServerContext
{
    // The one hosted network: members + allocator + leases.
    internal readonly Net Net;

    // Registry state. Guarded by Gate for mutations that must be atomic w.r.t. broadcasts.
    /// <summary>The one lock instance guarding the registry cluster (the server's former <c>_gate</c>): the member
    /// table, the replay tables, the UDP-session views, the registry-presence handlers and the exit-traffic ledger are
    /// read/written under it in the exact critical sections they always were — moving the field changed the field's
    /// home, never the lock's identity or its hold sizes.</summary>
    internal readonly object Gate = new();

    internal Action<DeviceEvent>? RegistryPresence; // INetworkRegistry.PresenceChanged subscribers (explicit interface event) — the façade's add/remove writes it under Gate

    // UDP plane (plan per-client-keys): every datagram is sealed under its sender's session. The hot path finds that
    // session by the datagram's source endpoint (one AEAD open); on a miss — a new NAT mapping, a first datagram — it tries
    // the active sessions, newest first. Both views only ever hold LIVE sessions: a closed one is dropped from them.
    internal readonly ConcurrentDictionary<IPEndPoint, UdpSession> UdpByEndpoint = new();
    internal UdpSession[] ActiveUdp = [];                   // copy-on-write under Gate, newest first — the trial order
    internal readonly UdpClient Udp;                        // the shared UDP socket: the relay loop reads it, Deliver sends on it, the façade disposes it

    internal readonly KeyPair ServerKey;                    // the server's static X25519 key (server-key.json): the Noise IK responder key every control session authenticates against (plan per-client-keys)
    internal readonly Dictionary<string, Tai64NReplayFloor> LastHandshakeTs = new(); // nodeIdHex -> replay table of ACCEPTED m1 stamps (in memory, guarded by Gate): the floor (newest, advances only forward) plus the stamps accepted inside its 5-min past window — an m1 not newer is dropped silently unless its stamp lies inside that window (#269) and was never accepted before (#313). Persisted (#637) through ReplayFloor when the host wires one: loaded at construction, marked dirty per admission, flushed on a throttle
    internal readonly ReplayFloorStore? ReplayFloor; // #637: the replay table on disk (<data>/replay-floor.json) — null in tests and any host that keeps the table in memory only

    internal readonly TimeProvider Time; // (#433) the clock every elapsed-time decision reads — presence freshness (the reaper), lease age and the management plane's Online flag — on MONOTONIC timestamps; wall-clock values (the Tai64N sanity checks, the displayed LastSeenUtc) through GetUtcNow(). TimeProvider.System in production; a test swaps in a provider whose wall clock it can step — the seam #318 gave the client's control link, so a server clock step can neither mass-evict a pinging fleet nor freeze the reaper.

    internal readonly Action<string>? Diag; // optional VERBOSE sink (sniff decisions, UDP/data-link counters) — connection lifecycle lines moved to the always-on _log channel on the façade; null in most tests

    // Per-client registration (plan SPLIT T2, revised): nodeIdHex -> the web-UI-minted record, or null
    // when the node is unknown. Wired by the host to ClientStore.FindByNodeId. Identity is the node key, proven by the
    // control session's IK handshake (plan per-client-keys): nodeId = fingerprint of the authenticated static key.
    internal readonly Func<string, ClientEntry?> ClientLookup;
    // Writes back a persisted IP assignment so it survives restarts: called only when a join's address differs from
    // the persisted one, after the member is bound and OUTSIDE the registry lock (#432); a failed write is a throttled
    // Warn and the next join retries it. Wired to ClientStore.SetAssignedIp.
    internal readonly Action<string, string>? PersistAssignedIp;
    internal readonly Action<IPEndPoint>? EndpointObserved; // every received datagram's source (plan auto-server-address)

    internal long UdpRx, UdpDropped, UdpRelayed; // data-plane visibility: is the forwarded port actually delivering?
    internal long LinkRx, LinkDropped, LinkRelayed; // the same for TCP data-links (plan tcp-data-transport); LinkDropped is the SUM of the four stage counters below (#631)
    // #631 per-stage attribution of the data-link drops: which stage of the relay path lost the frame. LinkDropped stays
    // the sum (the heartbeat's dropped= and the #213 byte-bound seam keep their meaning); the four stages name it.
    internal long LinkOpenFailed, LinkSpoofed, LinkQueueDropped, LinkRelayFailed;
    internal long Rekeys; // rekeys answered since start (tests)

    internal readonly TrafficLedger? Traffic; // plan sqlite-storage-and-server-dashboard task 07: additive per-node byte tap over ALL relayed frames (null = disabled — zero added work). Never replaces ExitTraffic below.
    internal readonly ConcurrentDictionary<string, ExitTrafficCounters> ExitTraffic = new();
    internal readonly object ExitTrafficGate = new(); // serializes the read-modify-write on a counter entry (spec #329 item 2); readers (GetExitTrafficForClient) stay lock-free

    internal readonly FloodGuard Flood;

    /// <summary>How long a member's previous udp / link receive keys keep opening datagrams after a rekey (plan
    /// per-client-keys: 10 s). Tests shorten it; set before clients connect. The façade's <c>RekeyGrace</c> seam
    /// forwards here; the rekey responder reads it live.</summary>
    internal TimeSpan RekeyGrace = TimeSpan.FromSeconds(10);

    /// <summary>Test seam: read <see cref="IdNet.Core.Protocol.RekeyInit"/> frames but never answer them (a server that "loses" rekeys). The façade's seam forwards here.</summary>
    internal bool IgnoreRekeys;

    // The façade's public events, raised through these seams so the collaborators never reach back into it: the
    // façade wires each to its own event's null-conditional invoke in its ctor — the same invoke the direct
    // `PresenceChanged?.Invoke(...)` sites always were.
    internal Action<MeshPresence>? RaisePresence;
    internal Action<RegistrationRefused>? RaiseRegistrationRefused;
    internal Action? RaiseGatewayPresence;

    internal ServerContext(
        Net net,
        KeyPair serverKey,
        TimeProvider time,
        FloodGuard flood,
        TrafficLedger? traffic,
        ReplayFloorStore? replayFloor,
        Action<string>? diag,
        UdpClient udp,
        Action<IPEndPoint>? endpointObserved,
        Func<string, ClientEntry?> clientLookup,
        Action<string, string>? persistAssignedIp)
    {
        Net = net;
        ServerKey = serverKey;
        Time = time;
        Flood = flood;
        Traffic = traffic;
        ReplayFloor = replayFloor;
        Diag = diag;
        Udp = udp;
        EndpointObserved = endpointObserved;
        ClientLookup = clientLookup;
        PersistAssignedIp = persistAssignedIp;
    }

    /// <summary>Stamps a member's liveness — the monotonic stamp the reaper and the Online flag read, and the
    /// wall-clock display stamp beside it (#433). The one place both stamps move: member creation, every inbound
    /// control frame, registration and data-link traffic. Rides the context because the control handler, the
    /// data-link loop and the registry (member creation) all stamp liveness through it.</summary>
    internal void Touch(Member m)
    {
        m.LastSeenTs = Time.GetTimestamp();
        m.LastSeenUtc = Time.GetUtcNow().UtcDateTime;
    }

    /// <summary>Raises the registry-presence event (the explicit <c>INetworkRegistry</c> subscription) outside the
    /// gate — subscribers may call back into the server. The façade's explicit-interface add/remove writes
    /// <see cref="RegistryPresence"/> under <see cref="Gate"/>; the registration and removal paths raise through
    /// here.</summary>
    internal void RaiseRegistryPresence(bool joined, Member m)
    {
        Action<DeviceEvent>? handlers;
        lock (Gate)
        {
            handlers = RegistryPresence;
        }

        handlers?.Invoke(new DeviceEvent(joined, m.NodeIdHex, m.DirectoryName.Length > 0 ? m.DirectoryName : m.Hostname ?? "", m.OverlayIp)); // outside the gate: subscribers may call back into us
    }
}
