using System.Net;

namespace IdNet.Client.Diagnostics;

/// <summary>Everything checks may need from the running app, injected as nullable providers so the engine stays unit-testable
/// without a live client (plan diagnostics-doctor-page step 1): tests hand it nothing or lambdas over fakes, while the wiring
/// task builds one from the real DesktopApp/StatsStore/settings at run start. Providers are deliberately typed loosely — checks
/// cast to the concrete snapshot shapes they expect and report <see cref="DiagStatus.Skip"/> when a slot is absent, which also
/// keeps this class free of dependencies on the Web/App layer for the android target. Later tasks extend it additively with more
/// slots rather than reshaping these.</summary>
public sealed class DiagContext
{
    /// <summary>An empty context — every provider null; useful for tests and for checks that probe the network directly.</summary>
    public static DiagContext Empty { get; } = new();

    /// <summary>Live connection-state snapshot (the object behind <c>/api/state</c>: peers online, lastSeenUtc, overlay IP).
    /// Loosely typed on purpose; state consumers cast to the shape they read.</summary>
    public Func<object?>? StateSnapshotProvider { get; init; }

    /// <summary>Live stats counters snapshot (the object behind <c>/api/stats</c>: drop/rx/tx counters, control up/down) used by
    /// the data-plane and health heuristics, including two-sample growth comparisons.</summary>
    public Func<object?>? StatsSnapshotProvider { get; init; }

    /// <summary>The machine's routing settings object (e.g. <c>Storage/RoutingSettings</c>) exposing DnsMode/DohProvider;
    /// null when unknown — mode-gated checks then report Skip rather than guessing.</summary>
    public object? Settings { get; init; }

    /// <summary>The selected profile's server control endpoint the Server layer probes (scheme decides plain TCP vs TLS).</summary>
    public Uri? ServerEndpoint { get; init; }

    /// <summary>Handler hook for HTTP(S) probes (DoH reachability, ip-echo): the wiring hands over a handler riding the current
    /// connection so probe traffic takes exactly the path under diagnosis; null means "use a default client".</summary>
    public HttpMessageHandler? ProbeHandler { get; init; }

    /// <summary>Probe hook for a plain DNS forwarder entry (plan dns-forwarding #135): hands the entry's endpoint to a sender
    /// and asks whether a well-formed DNS answer came back. The wiring leaves it null → the check dials the endpoint itself
    /// on a throwaway UDP socket (the plain entry's address is the path under diagnosis, there is no proxy to ride);
    /// tests substitute a scripted probe.</summary>
    public Func<System.Net.IPEndPoint, CancellationToken, Task<bool>>? PlainProbeHandler { get; init; }

    /// <summary>The OS platform adapter (<c>Platform/IClientPlatform</c>, later narrowed via <c>is IClientDiagnostics</c>);
    /// null on hosts without one (tests use NoClientPlatform or leave it out → platform probes Skip).</summary>
    public object? Platform { get; init; }

    /// <summary>Live control-plane liveness for <c>control-session</c>: the wiring projects it from the engine each call
    /// (connected flag, control-link up, registration ack, last frame time, full-tunnel state); tests fabricate records directly.
    /// Null when no live client exists — the check reports Skip rather than guessing.</summary>
    public Func<DiagControlStatus?>? ControlStatusProvider { get; init; }

    /// <summary>Raw TCP (+optional TLS handshake) connect probe: host, port, tls, cancellation → round-trip latency in ms;
    /// throws with an actionable message on failure. The default connects a real dual-mode socket; tests inject a fake so the
    /// Server layer is hermetically testable and can never dial out of the suite.</summary>
    public Func<string, int, bool, CancellationToken, Task<double>>? TcpProbe { get; init; }

    /// <summary>Sleep between two stats samples for growth-rate heuristics (<c>data-plane-health</c>, later <c>peer-path</c>):
    /// null = <see cref="Task.Delay(TimeSpan, CancellationToken)"/>; tests hand over a completed task so spacing costs nothing.</summary>
    public Func<TimeSpan, CancellationToken, Task>? SampleDelay { get; init; }

    /// <summary>The mesh-directory projection for <c>mesh-dns</c>: own FQDN + overlay IP and the peers with their online flags.
    /// The wiring projects it from the live state each call; tests fabricate records directly. Null → the check reports Skip.</summary>
    public Func<DiagMeshDirectory?>? MeshDirectoryProvider { get; init; }

    /// <summary>Loopback resolver endpoint the DNS checks query over UDP: null provider (or a null result — no running
    /// resolver) falls back to <c>127.0.0.1:</c><see cref="Tunnel.Engine.LocalDnsPort"/>, while the wiring can hand over the
    /// session's actual port and tests point at an in-process codec responder on an ephemeral one.</summary>
    public Func<IPEndPoint?>? MeshResolverEndpointProvider { get; init; }

    /// <summary>DNS-egress projection for <c>doh-reachability</c> (configured vs effective mode + stored provider): the wiring
    /// reads routing.json and the live session's effective mode so degradation is visible. Null falls back to
    /// <see cref="Settings"/> when that is a <c>Storage/RoutingSettings</c> (no degradation info), else the check Skips.</summary>
    public Func<DiagDnsEgress?>? DnsEgressProvider { get; init; }

    /// <summary>Data-plane rows for <c>peer-path</c>: one per directory peer — online flag and last-seen stamp from the state
    /// projection (<c>Engine.Peers</c>). The wiring projects it each call; tests fabricate rows directly. Null → the check
    /// reports Skip.</summary>
    public Func<IReadOnlyList<DiagPeerPath>?>? PeerPathsProvider { get; init; }

    /// <summary>The gateway selection behind <c>/api/gateways</c> for <c>gateway-egress</c> (active node id + display name).
    /// Null → the check reports Skip.</summary>
    public Func<DiagGatewaySelection?>? GatewayProvider { get; init; }

    /// <summary>The leak guard's INTENT for <c>leak-guard</c> (plan leak-guard-desktop): the DesktopApp lifecycle truth (armed
    /// or not) plus the exact policy last handed to the platform — reality is judged against THIS, drifted = stale. Null
    /// provider or null result = host without a guard seam (Android, tests) → the check reports Skip.</summary>
    public Func<DiagLeakGuardWanted?>? LeakGuardProvider { get; init; }

    /// <summary>The block-row projection for <c>internet-filter</c> (plan internet-filter #161, re-homed onto the ONE table
    /// by plan one-routing-table #283): enabled block rows, whether a rule-applying session runs, the live inert-observation
    /// reason and the refusal counter. The wiring reads routing.json + the live engine + the stats store each call; null
    /// provider or null result = host without the seam → the check reports Skip rather than guessing.</summary>
    public Func<DiagBlockRulesState?>? BlockRulesProvider { get; init; }

    /// <summary>The exit-role intent for <c>exit-nat</c> (plan exit-node-role honesty #181): the PROCESS role flag
    /// (<c>DesktopApp.ExitNode</c>, stamped by ClientHost from <c>--exit-node</c>/<c>IDNET_EXIT_NODE</c> — the same truth
    /// <c>/api/state.exitNode</c> reports). The role OFF is a positive answer (Skip: NAT is not this machine's job);
    /// null = wiring without the role seam → Skip.</summary>
    public Func<DiagExitNatIntent?>? ExitNatProvider { get; init; }
}
