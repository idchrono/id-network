using System.Net.Sockets;
using IdNet.Core;
using IdNet.Core.Crypto;
using IdNet.Core.Logging;
using IdNet.Core.Tun;

namespace IdNet.Core.Mesh;

/// <summary>The mesh node's shared state, written by exactly one owner and read by ≥2 collaborators (#294): the
/// collaborators reference only this data plus their ctor delegates — never each other and never back to the
/// <see cref="MeshNode"/> façade that owns and wires them. Anything else needs a new slice, not a new field.</summary>
internal sealed class MeshNodeContext
{
    internal MeshNode.Options Opt = null!;              // set once in the MeshNode ctor, before anything can read it
    internal KeyPair Keys = null!;                      // the node's static key (the web-UI-minted node key): its identity and the initiator static of every control session — set once in the ctor
    internal string NodeIdHex = "";                     // the display hex of <see cref="Keys"/>'s id — set once in the ctor
    internal ITun Tun = null!;                          // set once in the MeshNode ctor
    internal UdpClient Udp = new(System.Net.Sockets.AddressFamily.InterNetwork); // bound to an ephemeral port in the ctor
    internal TrafficCounters Stats = new();             // Traffic accounting lives in its own type (TrafficCounters) — the hot paths increment, hosts sample a snapshot.
    internal DiagThrottle DiagThrottle = new();         // repeatable failure lines: 1 per 30 s per kind, `(+N suppressed)`
    internal TimeProvider Clock = TimeProvider.System;  // spec #318: the control link's clock seam — wall time via GetUtcNow, elapsed time via GetTimestamp/GetElapsedTime; tests swap it through MeshNode.Clock before StartAsync

    // ---- Formerly-shared mutable state (MeshNode #294) keeping their exact volatile discipline ------------------
    // NOTE (#294 slice 2): the two datagram-plane fields stay on the MeshNode façade — MeshNodeConnectLeakTests
    // reflects them by name (PlaneField) to prove the #250 rollback, and the spec forbids changing test files.
    internal volatile bool Disposed;
    internal volatile int ActiveTransport;              // (int)DataTransport — Tcp once registered with Options.Transport = Tcp
    internal volatile string? DataToken;                // the latest registration's Registered.DataToken (null until registered)
}
