using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Storage;
using IdNet.Core.Crypto;
using IdNet.Core.Dns;
using IdNet.Core.Mesh;
using IdNet.Core.Net;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using System.Net;
using IdNet.Client.Platform;

namespace IdNet.Client.Tunnel;

public enum TunnelState { Idle, Connecting, Connected }

/// <summary>Everything needed to join a mesh, resolved from a profile (or a one-time config): the same inputs the
/// CLI's <c>up</c> takes. <see cref="ServerPub"/> (the server's 32-byte static public key — the control session's handshake
/// key, plan per-client-keys) is raw bytes; hex parsing/validation happens at the profile/API layer.
/// <see cref="DnsMode"/> decides where THIS client's foreign-name lookups go (plan dns-two-mode-unification: dns-forwarding
/// | system, default system — don't touch system DNS unless the user opted into DoH).
/// <see cref="ClientDnsMode.System"/> (plan client-dns-system-mode) leaves system DNS entirely alone: no pin, no redirect.
/// Every plane rides the per-client session keys (plan per-client-keys) — nothing here can turn sealing off.</summary>
public sealed record ConnectParams(
    string ProfileLabel, string Host, int TcpPort, int UdpPort, byte[] ServerPub,
    string NodeKeyHex, string NetworkId, string? DeviceName,
    bool ExitNode = false,
    IReadOnlyList<string>? LocalSubnets = null,
    string? PreferredExitNodeId = null,
    // Client DNS egress (plan dns-two-mode-unification, widened by dns-doh-failover-cache): the machine's routing-settings
    // mode and the ORDERED DoH provider list (preset names or URLs; null = never-configured, reads the default chain
    // DohProviders.DefaultProviders — an explicitly EMPTY list is a configured choice: zero providers, the session degrades
    // to system DNS, #138). Entries that are
    // garbage or whose host cannot be pre-resolved drop out of the session's live list; only an empty survivor list degrades.
    // System (plan client-dns-system-mode) = don't touch system DNS: the providers are ignored, nothing is pinned or redirected.
    // Ignored for an exit-node session (it never full-tunnels itself — decision 6).
    ClientDnsMode DnsMode = ClientDnsMode.System, IReadOnlyList<string>? DohProviders = null,
    // Plan tcp-data-transport: the data-plane transport. Tcp carries every frame over one TCP data-link to the server
    // (relay-only); against a server without data-links the node silently runs on UDP (MeshNode.ActiveTransport).
    DataTransport Transport = DataTransport.Udp,
    // Plan lan-direct #178: the LAN direct policy — on (default) advertises our LAN endpoints and lets same-subnet peers
    // dual-copy / pin a direct line; off keeps the relay-only data plane byte-identical to pre-feature builds.
    bool Direct = true,
    // Plan lan-direct #178: where to persist the outage directory cache (mesh-cache.json, next to routing.json); null disables it.
    string? DirectoryCachePath = null,
    // Plan full-tunnel-app-domain-rules: a per-app tunnel session — a platform without per-destination routing (Android) whose
    // unmatched target is this device and whose app list is non-empty: only the selected apps enter the tunnel, the rest goes
    // direct. Computed by DesktopApp at connect; the engine only words its log by it (the full-tunnel base stays).
    bool AppsOnlyVpn = false,
    // Plan macos-app-groups: an app-mode session — rule-applying, on a platform that reflects direct verdicts (IAppLocalEgress) and can
    // send app groups to "this device" (AppLocalUnsupported null), with app routes at connect. Computed by DesktopApp at connect (a
    // mid-session edit applies at the next connect); the engine re-checks the platform half (Engine.AppModeFor). Default off: old call
    // sites and every non-macOS host keep today's bases and carve-outs.
    bool AppMode = false)
{
    /// <summary>Whether this session applies the routing table (plan full-tunnel-app-domain-rules:
    /// every full-tunnel session does), never for an exit-node session (it ignores stored routing exactly as before).
    /// Gates the rule hooks handed to the MeshNode, DNS observation, the LOCAL-default base, the local-exit router and the "local" pick.</summary>
    internal bool RulesApply => !ExitNode;
}

/// <summary>The last session's platform exit-NAT outcome (#181): success, or failure with the exact reason — the fact
/// projected into <c>/api/state exitNat</c> so the Web UI (and a human) see the exit role's NAT truth, not only the log.</summary>
public sealed record ExitNatOutcome(bool Ok, string? Reason);

/// <summary>The desktop client's tunnel engine: the exact lifecycle the CLI's <c>up</c> runs (TUN create, register,
/// address the interface, full-tunnel policy routing — every connection routes all traffic through the mesh's exit
/// node — overlay-IP reassignment watch, teardown on stop), wrapped as a state machine the web UI drives.
/// Reuses IdNet.Core verbatim — no protocol code lives here.</summary>
public sealed class Engine
{
    // #641: internal (was private) so the Tunnel collaborators (DnsGate, ConnectionSupervisor, TeardownCoordinator)
    // can take it as a parameter — the per-session state they operate on. Same assembly, same namespace; the
    // accessibility widening is plumbing only (no test references Engine.Session; the public nested records below are
    // the session-facing surfaces they reference as Engine.X).
    internal sealed class Session
    {
        public required ITun Tun;
        public required MeshNode Node;
        public required CancellationTokenSource Cts;
        public required ConnectParams Params;
        public required IPAddress ServerIp; // the resolved control endpoint — the platform carves it back out of a full tunnel
        public DnsServer? Dns;    // local resolver on loopback <see cref="LocalDnsPort"/>, stopped before the node
        public Action<UpdateAnnouncement?>? UpdateHandler; // plan client-auto-update: the exact UpdateChanged delegate — unsubscribed on teardown
        public required DateTime StartedUtc;
        public IPAddress? ConfiguredIp;
        public IPAddress? ConfiguredIpv6; // spec #639: the /128 overlay IPv6 the interface currently holds — the reassignment watch reconfigures when the server hands a new one
        public bool TornDown; // TeardownAsync can be reached twice (error path + finally); only the first counts — later callers wait on TeardownCompleted (issue #241)
        public Task? TeardownCompleted; // set together with TornDown under InstallLock: the owner's completion signal, awaited by every later caller

        /// <summary>#415: the per-session install lock. EVERY pump setup step (interface address, exit-node NAT, the
        /// routing block, the DNS bring-up, the Connected publication, the overlay-IP reconfigure) and
        /// <see cref="TeardownCoordinator.TeardownAsync"/>'s single-flight entry take it — nothing else locks the session object.
        /// A teardown that lands mid-setup waits for the step in progress before it flips <see cref="TornDown"/> and
        /// removes anything; every later step then sees the flip (or the session's cancelled CTS) and skips, so no
        /// route/NAT lands after the removals and the Connected frame can never follow the Idle one. Lock order:
        /// <c>InstallLock</c> → <c>_dnsGate</c> → <c>_gate</c> (the DNS bring-up step — #619 item 2 — enqueues its
        /// blocking <c>EnsureLocalDns</c> half to the engine's dedicated DNS-gate thread and awaits it OUTSIDE the
        /// install lock; the gate thread takes <c>_dnsGate</c> itself, and the frames it fires run handlers that read
        /// <c>_gate</c>). <see cref="TeardownCoordinator.TeardownAsync"/> takes <c>InstallLock</c> while holding nothing else, and
        /// no code takes <c>InstallLock</c> while holding <c>_gate</c> or <c>_dnsGate</c>; the gate thread never takes
        /// <c>InstallLock</c> at all, so a pump awaiting a gate item cannot deadlock with a teardown.</summary>
        public readonly object InstallLock = new();
        public bool RuleHooks; // plan route-mode-selector: whether the node got the per-domain rule hooks (full-tunnel sessions only, plan full-tunnel-app-domain-rules) — read by tests via RuleHooksWired
        public bool AppMode; // plan macos-app-groups: this session runs app mode (Engine.AppModeFor at connect) — TUN base, no carve-outs, direct verdicts reflected
        public bool AppDirectInstalled; // plan macos-app-groups: InstallAppDirect succeeded — LocalEgress is wired, an overlay-IP change re-installs
        public string? ConnectTarget; // #347: the session's FROZEN exit target — the routing table's Default at connect ("local" | a node id | "block" | null = auto). Saving the Default mid-session does not move it: the saved target applies at the next connect. Null also for an exit-role session (it ignores the table).

        // Per-domain exit routing (plan exit-node-domain-rules): the session's IP→domain observation and whether this
        // session installed the system-DNS redirection.
        public IpDomainMap? Domains;
        public ResolverKind DnsKind;       // what the CURRENT local resolver is built as (hot-swap marker)
        public bool DnsRedirectInstalled;
        /// <summary>Whether the installed redirection was proven BEHAVIOURALLY (spec #312) — on macOS a fresh query sent to
        /// the OS stub must have reached this session's resolver; on every other platform the install itself is the proof.
        /// Kept apart from <see cref="DnsRedirectInstalled"/> on purpose: "the kernel stored the rule" is exactly the claim
        /// that turned out to be false on the reporting host.</summary>
        public bool DnsRedirectProven;
        /// <summary>Why this session gave up on a redirection the kernel layer reported installed (spec #312): the failing
        /// proof's own layer word, kept for the session so the degraded frame's inert reason names the layer that failed
        /// instead of only "mode system".</summary>
        public string? DnsRedirectFailure;

        // #619 item 3 — system-path proof hysteresis: consecutive proof misses inside the window. The destructive
        // RemoveRedirect + dnsmasq restart (both on the DnsGate collaborator, #641) needs this count at/above
        // DnsGate.ProofMissDestructiveCount AND the
        // direct-to-resolver signature confirming dnsmasq does not forward; a miss below that — or one the signature
        // reads as the resolver's own stall — keeps the redirect and retries the proof non-destructively. Only the
        // DNS-gate thread touches these (every write rides `_dnsGate`).
        public int DnsProofMissCount;
        public DateTime? DnsProofMissWindowStartUtc;

        /// <summary>The Windows bind-fallback selection (plan windows-exit-rules-dns-observation): the loopback address
        /// this session's redirecting resolver actually holds — plain 127.0.0.1, or a 127.0.0.5x marker alias added via
        /// netsh — and whether its socket carries SO_REUSEADDR (WinResolverBind's step 2; DnsServer must bind the same
        /// way or the real bind fails where the probe succeeded). Rebuilt resolvers reuse the selection; it is cleared
        /// whenever the redirection goes away, so a later rebuild re-runs the chain against the port's current owner.
        /// Null off-Windows (kernel redirections match on port, not address) and until the chain runs.</summary>
        public IPAddress? DnsBindAddress;
        public bool DnsBindReuse;

        /// <summary>Why this session's domain rows cannot match (plan windows-exit-rules-dns-observation): the
        /// reason the once-per-apply "routing rules inert" line quoted, stashed so <see cref="DnsStatus"/> carries the same
        /// words to the API/UI. Null while observation runs, and null whenever no rule asked for it (a zone-only resolver
        /// is then the intended state, not a fault). <see cref="DnsInertLogged"/> is the once-per-apply guard: an apply
        /// that degrades and re-runs the matrix, or retries a redirection install three times, still says it exactly once.</summary>
        public string? DnsInertReason;
        public bool DnsInertLogged;


        // Client DNS egress (plan dns-two-mode-unification, widened by dns-doh-failover-cache): the EFFECTIVE mode (starts
        // as the profile's, degrades to System for this session only when NO provider survives pre-resolution, the resolver
        // bind or the redirection fails) and the session's live ordered provider list — each entry a resolved endpoint with
        // its connect-time pins (recursion guard — never resolved through our own resolver), re-pinned independently per provider.
        public ClientDnsMode DnsMode;
        public List<DohProviderState>? DohProviders;
        public DnsForwarder? Forwarder;     // the current resolver's DoH forwarder (owned + disposed by s.Dns) — stats + re-pin
        public DohProviderRoutes? ProviderRoutes;
        public DirectEndpointRoutes? DirectRoutes; // plan lan-direct #178: /32 escape routes for active direct endpoints
        public bool DnsRoutingReady;        // routing is set up: the doh kind may go live (the registration seed fires earlier)

        /// <summary>The per-destination local-exit router (plan local-exit-node): owns this session's bypass/into-tunnel routes. Disposed before TeardownFullTunnel.</summary>
        public LocalExitRouter? LocalExit;

        /// <summary>What the platform needs to install or remove this session's routing.</summary>
        public TunnelRouting Routing => new(Tun.Name, ServerIp, ConfiguredIp, Params.LocalSubnets, Node.OverlayIpv6, Node.OverlaySubnetIpv6); // spec #639: the v6 halves ride the same record — null against an old server
    }

    /// <summary>What the session's loopback resolver is built as: zone-only (foreign names REFUSED) or DoH
    /// (plan dns-two-mode-unification — no plain upstreams, SERVFAIL on failure).</summary>
    internal enum ResolverKind { ZoneOnly, Doh }

    /// <summary>One entry of a session's live DoH provider list (plan dns-doh-failover-cache): the resolved endpoint
    /// and its mutable pins — connect-time pre-resolution first, then the per-provider re-pin loop. Pins mutate only
    /// under <c>_dnsGate</c>.</summary>
    internal sealed class DohProviderState(string url, string host)
    {
        public string Url { get; } = url;       // DoH: the resolved endpoint URL; plain (plan dns-forwarding #135): the entry text, e.g. "192.168.1.1:5300"
        public string Host { get; } = host;     // DoH: the provider hostname (re-pin re-resolves THIS); plain: same as Url — never resolved
        public IPAddress[] Pins = [];
        public bool IsPlain;                    // plan dns-forwarding #135: a numeric IPv4[:port] entry — pins are its own address, no hostname anywhere
        public IPEndPoint? PlainEndpoint;
    }

    private readonly EngineContext _ctx = new(); // #641: the shared mutable state (the session-swap cluster the Gate lock guards + the state/status scalars) — MeshNodeContext pattern; the collaborators reference it plus their ctor delegates, never the façade back
    private readonly DnsGate _dnsGate; // #641: the DNS plumbing collaborator — owns the _dnsGate lock, the redirect install/proof/hysteresis/probes and the DoH re-pin loop; the test seams below forward to it
    private readonly ConnectionSupervisor _supervisor; // #641: the auto-reconnect collaborator — the tunnel-death watch, the bounded re-establishment loop and its arm/disarm; the façade keeps the epochs' writers and the public surface
    private readonly TeardownCoordinator _teardown; // #641: the teardown-pair collaborator — TeardownAsync/TeardownOnExitAsync, the #241 single-flight + shutdown completion; the façade keeps the public shutdown surface and DisconnectAsync's epoch bump
    private readonly SessionPump _pump; // #641: the session-pump collaborator — PumpAsync, the #415 install steps, the failure classification and app mode's sink; the façade keeps the session build that launches it
    private readonly RouteTracePass _routeTrace; // #641: the #300 read-only pass-throughs collaborator — the live-session projections and the #347 frozen-target word; the façade forwards the public surface
    private readonly IClientPlatform _platform;

    // #619 item 2: the DNS gate's DEDICATED thread infrastructure. Stays on the façade (#641): ClientDnsModesTests
    // reflects _dnsGateThreadStarted by name to prove the gate thread's lifecycle — the #294 PlaneField rule (reflected
    // state does not move). The thread runs work items that call the DnsGate collaborator's plumbing; the queue gate
    // only serializes the hand-off, and each item takes DnsGate's _dnsGate lock itself (#415's lock order is unchanged:
    // the gate thread never takes InstallLock, so a pump awaiting an item cannot deadlock with teardown).
    private readonly object _dnsGateQueueGate = new();
    private readonly ConcurrentQueue<Action> _dnsGateQueue = new();
    private int _dnsGateThreadStarted; // 0/1 under _dnsGateQueueGate — the first item starts the thread; back to 0
                                       // when the thread ends on a requested shutdown (#619 F2), so a later item starts one again
    private bool _dnsGateStopRequested; // under _dnsGateQueueGate — set by Shutdown() (#619 F2): the thread's only
                                        // termination path, pulsed there so an idle thread wakes and ends on a drained queue

    /// <param name="platform">The OS layer (TUN, routing, system DNS redirect) — the ONLY place this engine
    /// touches the kernel, so the same lifecycle runs unchanged on every supported platform.</param>
    public Engine(IClientPlatform platform) : this(platform, LocalDnsPort) { }

    /// <summary>Test seam: constructs the engine with a constructor-owned requested resolver bind port.
    /// <paramref name="resolverBindPort"/> is 0 for an OS-assigned ephemeral port; production keeps
    /// <see cref="LocalDnsPort"/> through the public constructor.</summary>
    internal Engine(IClientPlatform platform, int resolverBindPort)
    {
        _platform = platform;
        _dnsGate = new DnsGate(platform, () => ExitRouting, FireStateChanged, resolverBindPort); // #641: the DNS plumbing collaborator — the two façade seams it cannot own (the live ExitRouting policy, the state-change signal) ride as delegates; the resolver bind port is fixed at construction
        _teardown = new TeardownCoordinator(_ctx, platform, FireStateChanged, a => SessionEnded?.Invoke(a), s => RunDnsGateStepAsync(s, () => _dnsGate.RemoveSessionDns(s)), RequestDnsGateStop, ForwardLinkLost, ForwardLinkRestored, ForwardControlLinkReconnecting, ForwardControlLinkReconnectFailed); // #641: the teardown collaborator — the state-change signal, the session-end event, the DNS-gate-thread hop, the gate-stop pulse and the four node-event forwarders ride as the seams it cannot own
        _supervisor = new ConnectionSupervisor(_ctx, FireStateChanged, (s, reason) => _teardown.TeardownAsync(s, reason), ConnectCore); // #641: the reconnect collaborator — the state-change signal, the teardown pair and the session build ride as the three seams it cannot own
        _pump = new SessionPump(_ctx, platform, _dnsGate, FireStateChanged, RunDnsGateStepAsync, _supervisor.WatchForTunnelDeath, a => ConnectFailed?.Invoke(a), (s, status, logFinal) => _teardown.TeardownAsync(s, status, logFinal), () => ExitRouting, () => SocketMarkEscapes, () => DohProviderRoutesStatePath, () => LocalExitStatePath); // #641: the pump collaborator — the state-change signal, the gate-thread hop, the death watch, the failure event, the teardown pair and the live policy/seam reads ride as the seams it cannot own
        _routeTrace = new RouteTracePass(_ctx); // #641: the read-only pass-throughs — the live session under the Gate lock is the only thing they touch
    }

    /// <summary>The OS layer this engine drives — the web/API layer reads its name and its unsupported-feature
    /// reasons to explain platform refusals in the UI.</summary>
    public IClientPlatform Platform => _platform;

    // #641: the auto-reconnect loop's owner token + budget (_ctx.ReconCts/_ctx.ReconAttempts) and the #414 stop/install
    // epochs (_ctx.StopEpoch/_ctx.SessionEpoch) live on the EngineContext — the ConnectionSupervisor collaborator owns
    // the loop's logic, the façade's ConnectCore/DisconnectAsync/Shutdown carry the epochs across the swap.

    /// <summary>A tunnel session's identity + start time — for the stats session record. <see cref="FullTunnel"/> keeps
    /// its historical meaning "not an exit node", so stats semantics never shift under existing rows.</summary>
    public sealed record SessionInfo(DateTime StartedUtc, string Profile, string Host, string? Network, bool FullTunnel);

    /// <summary>The session ended: the final status text IS the end reason
    /// ("disconnected" / "stopped" / "error: …"), plus the node's FINAL traffic counters (read while the node is
    /// still alive — the session is a fresh MeshNode, so these ARE the session totals).</summary>
    public sealed record SessionEndInfo(string Reason, TrafficStats Traffic);

    /// <summary>Raised on every state/status transition (from engine worker threads — subscribers must marshal).</summary>
    public event Action? StateChanged;

    /// <summary>Peers joining/leaving the mesh, forwarded from <see cref="MeshNode.PeerPresenceChanged"/>.</summary>
    public event Action<MeshPresence>? PresenceChanged;

    /// <summary>A session started (right after the TUN + node exist and the pump is running).</summary>
    public event Action<SessionInfo>? SessionStarted;

    /// <summary>A session ended, with the final traffic counters — fires before the node is disposed.</summary>
    public event Action<SessionEndInfo>? SessionEnded;

    /// <summary>Control-link drops/restores, forwarded from <see cref="MeshNode.LinkLost"/>/<see cref="MeshNode.LinkRestored"/>.</summary>
    public event Action<ControlLinkLost>? LinkLost;

    public event Action<ControlLinkRestored>? LinkRestored;

    /// <summary>#339: another control-link redial started while the link stayed down, carrying its attempt number — forwarded from
    /// <see cref="MeshNode.ControlLinkReconnectAttempt"/>. A session whose control link flaps still reports Connected, so this is how
    /// the host learns the link is gone and how far its redial ladder has walked.</summary>
    public event Action<int>? ControlLinkReconnecting;

    /// <summary>The attempt number of the last <see cref="ControlLinkReconnecting"/> (0 = no redial since the last registration).
    /// Written only by the node's control task or at session install/teardown (#339 F1: the number never outlives its session), the
    /// same writer set as <see cref="State"/>/<see cref="Status"/>.</summary>
    public int ControlLinkReconnectAttempt => _ctx.ControlLinkReconnectAttempt;

    /// <summary>The live session's client-artifact announcement (plan client-auto-update), forwarded from
    /// <see cref="MeshNode.UpdateChanged"/>: null when idle or the server publishes no artifacts. Subscribers must marshal.</summary>
    public event Action<UpdateAnnouncement?>? UpdateChanged;

    /// <summary>The typed outcome of a connect attempt that failed before reaching Connected — registration refused by the
    /// server, register silence past its timeout, socket/DNS errors around dial/write/read or any other unexpected engine fault.
    /// The status line already carries this exact text (it settles on "error: …") — <see cref="Fatal"/> is additive metadata for
    /// higher layers deciding whether to retry while desire stands: false = transient blip worth retrying indefinitely; true = a
    /// config/credential rejection where only fixing the profile helps.</summary>
    public sealed record ConnectFailureInfo(string Reason, bool Fatal);

    /// <summary>Raised exactly once per failed connect attempt — before the session tears down and its status line settles. Fires from
    /// engine worker threads (subscribers must marshal). In-session auto-reconnect pumps run through the same failure paths, so a
    /// re-establishment sequence emits one event per failed attempt.</summary>
    public event Action<ConnectFailureInfo>? ConnectFailed;

    /// <summary>The active session's live traffic/loss counters (null when idle) — the stats sampler's tick source.</summary>
    public TrafficStats? Traffic
    {
        get
        {
            Session? single;
            lock (_ctx.Gate) { single = _ctx.Session; }
            return single is null ? null : single.Node.GetTrafficStats();
        }
    }

    private RoutePolicy? _exitRouting;

    /// <summary>The requested loopback port this engine's local resolver binds (plan server-controlled-dns), fixed at
    /// construction. Production keeps <see cref="LocalDnsPort"/> (15353); tests request 0 so the OS assigns an ephemeral
    /// port, and read the actual bound port through <see cref="LocalResolverPort"/> / <see cref="DnsStatus"/>. #641: stored
    /// on the <see cref="DnsGate"/> collaborator; forwarded here.</summary>
    internal int ResolverBindPort => _dnsGate.ResolverBindPort;

    /// <summary>Test hook: replaces the Windows :53 bind-fallback selection (null in production, where
    /// <see cref="WinResolverBind.Select"/> runs when the adapter-DNS override goes live). An injected fake forces the
    /// same wiring — the chosen address as the resolver's <c>bind:</c> and <see cref="IClientPlatform.SetupDnsRedirect"/>'s
    /// <c>serverAddress</c> — at <see cref="ResolverBindPort"/>, so CI never touches netsh or port 53 and a scripted throw
    /// exercises the selection-failure degrade path.</summary>
    internal Func<int, WinResolverBind.Selection>? ResolverBindSelector { get => _dnsGate.ResolverBindSelector; set => _dnsGate.ResolverBindSelector = value; }

    /// <summary>Test seam for the loopback redirect self-test (spec #312): the sender that puts one fresh query on the OS
    /// stub's path — production keeps it null and sends a real datagram from an ephemeral port to
    /// <c>127.0.0.53:53</c>. Its presence also arms the proof on any host, so the suite never depends on the machine's
    /// mDNSResponder: a scripted sender aimed at the session resolver proves the wiring, one that drops the query is the
    /// inert case. See the loopback proof on the <see cref="DnsGate"/> collaborator.</summary>
    internal Func<IPEndPoint, string, CancellationToken, Task>? LoopbackProbeSender { get => _dnsGate.LoopbackProbeSender; set => _dnsGate.LoopbackProbeSender = value; }

    /// <summary>Test seam for the SYSTEM-resolver proof (spec #322, Approach §3 — the macOS form of the self-test): the
    /// sender that resolves one fresh probe name through the OS's own resolver. Production keeps it null and calls
    /// <see cref="System.Net.Dns.GetHostAddressesAsync(string, CancellationToken)"/> (mDNSResponder on macOS); a scripted sender aimed at the session
    /// resolver proves the wiring, one that drops the name is the inert case — the same posture as
    /// <see cref="LoopbackProbeSender"/>. Only consulted on a platform whose redirect IS a system-resolver override
    /// (<see cref="IClientPlatform.DnsRedirectUsesSystemResolver"/>). See the system-resolver proof on the <see cref="DnsGate"/> collaborator.</summary>
    internal Func<string, CancellationToken, Task>? SystemDnsProbeSender { get => _dnsGate.SystemDnsProbeSender; set => _dnsGate.SystemDnsProbeSender = value; }

    /// <summary>Test seam for the per-attempt cancellation timer of the system-resolver proof (spec #495): null in
    /// production arms <see cref="CancellationTokenSource.CancelAfter(TimeSpan)"/> with the attempt window; a test may
    /// suppress the timer so the explicit <c>Cancel()</c> of an abandoned lookup is isolated from the timer race. See
    /// the system-resolver proof on the <see cref="DnsGate"/> collaborator.</summary>
    internal Action<CancellationTokenSource, TimeSpan>? SystemDnsProbeAttemptTimer { get => _dnsGate.SystemDnsProbeAttemptTimer; set => _dnsGate.SystemDnsProbeAttemptTimer = value; }

    // ---- client DNS egress seams (plan dns-two-mode-unification) — production keeps the defaults; tests script them -------

    /// <summary>Pre-resolves the DoH provider host at connect time (before any TUN/routing/redirection exists). Null = plain
    /// system DNS, IPv4 only, bounded by <see cref="ProviderResolveTimeout"/>. Throws on failure.</summary>
    internal Func<string, IReadOnlyList<IPAddress>>? ProviderHostResolver { get; set; }

    /// <summary>Builds the session's DoH client (url, pinned addresses, diag). Null = the production client.</summary>
    internal Func<string, IReadOnlyList<IPAddress>, Action<string>?, DohClient>? DohClientFactory { get => _dnsGate.DohClientFactory; set => _dnsGate.DohClientFactory = value; }

    /// <summary>Whether a Direct-route DoH socket escapes the full tunnel by itself (Linux SO_MARK). False on macOS/Windows:
    /// the session then installs a host route per pinned provider IP instead (decision 7). Tests flip it to exercise both.</summary>
    internal bool SocketMarkEscapes { get; set; } = OperatingSystem.IsLinux();

    /// <summary>How often a DoH-mode session refreshes its provider pin (over DoH, through the current pin — decision 2).</summary>
    internal TimeSpan DohRepinInterval { get => _dnsGate.DohRepinInterval; set => _dnsGate.DohRepinInterval = value; }

    /// <summary>Test seam for the #619-item-3 hysteresis signature probe — forwarded to the <see cref="DnsGate"/> collaborator (see there for the contract).</summary>
    internal Func<IPEndPoint, string, CancellationToken, Task>? DirectProbeSender { get => _dnsGate.DirectProbeSender; set => _dnsGate.DirectProbeSender = value; }

    /// <summary>Where the DoH provider routes are mirrored for <c>cleanup-routing</c>. Null = the client state directory.</summary>
    internal string? DohProviderRoutesStatePath { get; set; }

    /// <summary>Test seam for the LAN direct route owner's crash-recovery file (plan lan-direct #178); null = the config dir.</summary>
    internal string? DirectRoutesStatePath { get; set; }

    /// <summary>Where the local-exit router mirrors its routes (plan local-exit-node). Null = the client state directory; tests isolate it.</summary>
    internal string? LocalExitStatePath { get; set; }

    internal static readonly TimeSpan ProviderResolveTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The one compiled routing table (plan one-routing-table #283, was per-domain exit-node routing):
    /// shared with every session this engine starts — the TUN path reads it on every packet, so a hot reload takes
    /// effect without reconnect. A change that crosses the observation boundary also re-applies the live session's
    /// DNS plumbing (DoH resolver + system-DNS redirection) in place.</summary>
    public RoutePolicy? ExitRouting
    {
        get => Volatile.Read(ref _exitRouting);
        set
        {
            var old = Interlocked.Exchange(ref _exitRouting, value);
            if (ReferenceEquals(old, value))
            {
                return;
            }

            try { old?.Changed -= OnExitRoutingChanged; } catch { /* never subscribed */ }
            try { value?.Changed += OnExitRoutingChanged; } catch { /* the policy object is ours to trust */ }
        }
    }

    /// <summary>A live edit of the exit-node settings landed (hot reload): re-apply this session's DNS plumbing so a
    /// rules-present boundary crossing installs/removes the DoH resolver + redirection without reconnect. The ROWS keep
    /// riding the shared policy on every packet; the frozen Default (#347) does not move — a saved default applies at
    /// the next connect.</summary>
    private void OnExitRoutingChanged()
    {
        Session? s;
        lock (_ctx.Gate)
        {
            s = _ctx.Session;
        }

        if (s is null || s.TornDown)
        {
            return; // idle, or a teardown already owns this session — nothing live to re-apply on
        }

        if (!s.Params.RulesApply)
        {
            return; // an exit-node session ignores the policy — an edit has nothing to re-apply on (full tunnel re-applies, plan full-tunnel-app-domain-rules)
        }

        AppLog.Info("exit routing: settings changed mid-session — re-applying local DNS plumbing");
        _ = Task.Run(async () =>
        {
            try
            {
                // #619 item 2: the re-apply's blocking half (install/proof/teardown) runs on the dedicated
                // DNS-gate thread — this task only awaits it, then moves the rows.
                await RunDnsGateStepAsync(s, () => _dnsGate.EnsureLocalDns(s)).ConfigureAwait(false);
                if (s.LocalExit is { } le) { le.Apply(); FireStateChanged(); /* plan local-exit-node: the re-apply moves the ROWS only — the frozen Default (#347) never crosses the local boundary on a hot reload; FireStateChanged refreshes the state frame once the rows land */ }
            }
            catch (Exception e) { AppLog.Warn($"dns: could not re-apply the exit-routing plumbing: {e.Message}"); }
        });
    }

    public TunnelState State => _ctx.State; // #641: the scalars live on the EngineContext — the pump, the reconnect supervisor and the teardown coordinator write them from their own threads; the façade forwards the read
    public string Status => _ctx.Status;

    /// <summary>True while an in-session auto-reconnect loop owns re-establishment (armed by <see cref="ConnectionSupervisor"/>'s <c>ArmReconnect</c>, until its task exits) — including the brief Idle windows between attempts. Host layers with their own retry policy
    /// (the desired-state supervisor, plan startup-connect-self-heal) must stand down for this whole lifetime: acting mid-budget would fight over the same death; they may take over only once it ends (budget exhausted or a user connect/disconnect/shutdown disarmed it), which fires one more <see cref="StateChanged"/> after this flag clears.</summary>
    public bool AutoReconnectActive
    {
        get { lock (_ctx.Gate) { return _ctx.ReconCts is not null; } }
    }
    public string? ProfileLabel => _ctx.Session?.Params.ProfileLabel;
    public bool ExitNode => _ctx.Session?.Params.ExitNode ?? false;

    /// <summary>The server's approval verdict for the LIVE exit-role session's gateway claim (plan server-admission-hardening
    /// #213, migration (a)): null = no live session, no claim, or a pre-#213 server; false = registered but unapproved — the
    /// role is not effective and the doctor says so; true = approved.</summary>
    public bool? GatewayApproved => ExitNode ? _ctx.Session?.Node.GatewayApproved : null;

    /// <summary>The LAST session's platform exit-NAT outcome (#181): recorded around the <c>SetupExitNodeNat()</c> attempt at
    /// session start and cleared when the next session is created — so it keeps describing the last session across a
    /// disconnect. Null = no session has run yet, or the last one was not exit-role. Written on the pump thread, read by
    /// web/diag threads: a single-writer scalar, the same convention as <see cref="State"/>/<see cref="Status"/>.</summary>
    public ExitNatOutcome? ExitNat => _ctx.ExitNat;

    /// <summary>The LIVE session's per-app tunnel flag (plan full-tunnel-app-domain-rules, <see cref="ConnectParams.AppsOnlyVpn"/>);
    /// false while idle.</summary>
    public bool AppsOnlyVpn => _ctx.Session?.Params.AppsOnlyVpn ?? false;

    /// <summary>Whether the LIVE session runs app mode (plan macos-app-groups, <see cref="ConnectParams.AppMode"/> as
    /// <see cref="AppModeFor"/> confirmed it at connect); false while idle.</summary>
    public bool AppMode => _ctx.Session?.AppMode ?? false;

    /// <summary>Whether a session connected with <paramref name="p"/> runs app mode on <paramref name="platform"/> (plan macos-app-groups):
    /// the caller asked for it (<see cref="ConnectParams.AppMode"/> — DesktopApp checked that the app groups route an app), the session
    /// applies the rules, and the platform can reflect a direct verdict (<see cref="IAppLocalEgress"/>) and allows "this device" for app
    /// groups (<see cref="IClientPlatform.AppLocalUnsupported"/> null). Anything else is today's session.</summary>
    internal static bool AppModeFor(ConnectParams p, IClientPlatform platform) =>
        p.AppMode && p.RulesApply && platform is IAppLocalEgress && platform.AppLocalUnsupported is null;

    /// <summary>Test seam (plan macos-app-groups): whether the live session's MeshNode has a <c>LocalEgress</c> sink wired.</summary>
    internal bool LocalEgressWired => _ctx.Session?.Node.LocalEgress is not null;

    /// <summary>Test seam (plan route-mode-selector): whether the live session handed the routing table's pick hook
    /// (<c>RouteFor</c>, plan one-routing-table #283) to its MeshNode — every full-tunnel session does (plan full-tunnel-app-domain-rules).</summary>
    internal bool RuleHooksWired => _ctx.Session?.RuleHooks ?? false;

    /// <summary>The kernel-slot echo a session hands to its MeshNode (plan one-routing-table #283): the platform's
    /// <see cref="IAppFlowGateways.GatewayFor"/> — the node the KERNEL already routed a flow to, the Linux SNAT port slot —
    /// for a rule-applying session (<see cref="ConnectParams.RulesApply"/> — every full-tunnel one) on a host that routes
    /// apps in the kernel. It leads the ONE table's walk as the already-made decision. Null otherwise — exit-node sessions
    /// and hosts without kernel routing keep the plain table walk at the cost of one null check per packet.</summary>
    internal static Func<FlowKey, string?>? FlowGatewayHookFor(ConnectParams p, IClientPlatform platform) =>
        p.RulesApply && platform is IAppFlowGateways g ? g.GatewayFor : null;

    /// <summary>The one-routing-table #283 app-identity hook: the host's flow→app answer (<see cref="IAppFlowIdentities.AppFor"/>,
    /// Android / macOS) for a rule-applying session; null elsewhere. The app rides every <see cref="RouteQuery"/> and the
    /// table's own app rows decide what it does.</summary>
    internal static Func<FlowKey, string?>? FlowAppHookFor(ConnectParams p, IClientPlatform platform) =>
        p.RulesApply && platform is IAppFlowIdentities a ? a.AppFor : null;

    /// <summary>Issue #662: the one sentence naming the inert-app-rows posture — a platform whose
    /// <see cref="IClientPlatform.AppLocalUnsupported"/> is set cannot steer an app's OWN connections under the
    /// "this device" target (per-app pinning fires only inside the mesh walk, and nothing routes an app's flows into
    /// the LOCAL base), so an <c>app → node</c> row steers only what a domain or ip rule already carves into the
    /// tunnel. BOTH surfaces speak it verbatim: the session pump's connect-time Warn and GET /api/routing's
    /// <c>appRowsInertReason</c> (through <c>DesktopApp.AppRowsInertReason</c>). The platform name rides the seam
    /// (<see cref="IClientPlatform.Name"/>), so the wording stays honest if another platform adopts the same gate.</summary>
    internal static string AppRowsInertSentence(string platformName) =>
        $"under the \"this device\" target on {platformName}, an app → node row steers only traffic a domain or ip rule already routes into the tunnel — the app's own connections leave direct until app mode is verified";

    /// <summary>Issue #662: whether the compiled table carries at least one ENABLED <c>app → gateway</c> row — the
    /// rows the LOCAL base cannot steer on a platform without app mode. A disabled row is no row (the per-row switch
    /// replaced the group switches, plan one-routing-table #283); an <c>app → local</c> row is refused at save on such
    /// a platform, so gateway rows are the whole answer.</summary>
    internal static bool HasEnabledAppGatewayRow(RoutePolicy? policy) =>
        policy?.Rows.Any(r => r.Enabled && r.Kind == RouteMatchKind.App && r.Action == RouteActionKind.Gateway) == true;

    /// <summary>The data-plane transport actually in use by the live session ("udp" | "tcp", plan tcp-data-transport);
    /// null while idle. Differs from <see cref="RequestedTransport"/> exactly when TCP fell back to UDP.</summary>
    public string? ActiveTransport => _ctx.Session is not null ? (_ctx.Session.Node.ActiveTransport == DataTransport.Tcp ? "tcp" : "udp") : null;

    /// <summary>The transport the live session was asked for ("udp" | "tcp", plan tcp-data-transport) — a settings flip
    /// applies at the next connect, so this is the LIVE session's request, not RoutingSettings.Transport. Null while idle.</summary>
    public string? RequestedTransport => _ctx.Session is not null ? (_ctx.Session.Params.Transport == DataTransport.Tcp ? "tcp" : "udp") : null;
    public IPAddress? OverlayIp => _ctx.Session?.Node.OverlayIp;
    public string Subnet => _ctx.Session?.Node.OverlaySubnet ?? "100.64.0.0/16";
    /// <summary>Spec #639: the live session's /128 overlay IPv6 (null while idle or against an old v4-only server)
    /// and the joined network's UULA /48 CIDR — the dual-stack halves the web state and the Android responder read.</summary>
    public IPAddress? OverlayIpv6 => _ctx.Session?.Node.OverlayIpv6;
    public string? SubnetIpv6 => _ctx.Session?.Node.OverlaySubnetIpv6;
    /// <summary>The live session's TUN interface name — the leak guard's interface exemption is only known once a session
    /// exists, which is why the guard arms before the dial without it and refreshes at Connected (plan leak-guard-desktop).
    /// Null while idle.</summary>
    internal string? TunInterfaceName => _ctx.Session?.Tun.Name;
    /// <summary>The live session's applied carve-out set (spec #373) — every destination whose direct route AND
    /// leak-guard allow are live (grace-retained departures included: kernel state until removed). The guard's
    /// arm/refresh re-syncs the platform's carve surface from it (macOS' pf runtime table). Empty while idle or
    /// without a router.</summary>
    internal IReadOnlyList<IPAddress> AppliedCarveOuts => _ctx.Session?.LocalExit?.AppliedDirect ?? [];
    /// <summary>The live session's provider addresses in numeric form (dns-forwarding DNS egress) — the guard's exemption
    /// table needs them or DNS silently dies under the block (plan leak-guard-desktop): the pinned DoH addresses via the
    /// route table (route platforms; the socket-mark escape covers Linux dials but not the guard's block) UNIONED with the
    /// plain forwarders' own addresses (plan dns-forwarding #135 — numeric entries have no route-table footprint). Empty
    /// while idle or on gateway-served DNS.</summary>
    internal IReadOnlyList<string> DohProviderAddresses
    {
        get
        {
            var s = _ctx.Session;
            if (s is null)
            {
                return [];
            }

            var viaRoutes = s.ProviderRoutes is { } routes ? routes.Applied.Select(a => a.ToString()) : [];
            var plain = (s.DohProviders ?? []).Where(ps => ps.IsPlain).Select(ps => ps.PlainEndpoint!.Address.ToString());
            return [.. viaRoutes.Union(plain)];
        }
    }

    /// <summary>The live session's plain DNS forwarders as (numeric address, port) pairs (plan dns-forwarding #135) — the
    /// leak guard exempts each with a udp+tcp rule pair; DoH pins keep the tcp/443 exemption. Empty while idle or on
    /// gateway-served DNS.</summary>
    internal IReadOnlyList<(string Address, int Port)> PlainDnsEntries => _ctx.Session?.DohProviders is { } ps
        ? [.. ps.Where(x => x.IsPlain).Select(x => (x.PlainEndpoint!.Address.ToString(), x.PlainEndpoint.Port))]
        : [];
    public string? ServerVersion => _ctx.Session?.Node.ServerVersion;
    /// <summary>The live session's client-artifact announcement (plan client-auto-update): null when idle or the server publishes none.</summary>
    public UpdateAnnouncement? Update => _ctx.Session?.Node.Update;
    public string NodeIdHex => _ctx.Session?.Node.NodeIdHex ?? "";

    /// <summary>The device hostname the LIVE session registered under (null when idle) — the doctor's own-name projection reads it
    /// together with <see cref="NetworkId"/> to build the <c>&lt;device&gt;.&lt;network&gt;.idnet</c> FQDN its DNS check queries
    /// (plan diagnostics-doctor-page #3); same source of truth as the node's self-resolution.</summary>
    public string? RegisteredName => _ctx.Session?.Node.RegisteredName;

    /// <summary>The hosted network id the LIVE session registered into (null when idle) — the middle label of every mesh FQDN.</summary>
    public string? NetworkId => _ctx.Session?.Params.NetworkId;

    /// <summary>The local DNS resolver's loopback port (plan server-controlled-dns): the platform redirection points
    /// the host's udp/tcp 53 at <c>127.0.0.1:&lt;port&gt;</c> while a DNS policy is active. Deliberately NOT 5353 — that
    /// port is commonly taken (on macOS Chrome/mDNS bind it), which made the resolver unbindable and mesh DNS dead.</summary>
    public const int LocalDnsPort = 15353;

    /// <summary>The live session's local resolver port (null when the resolver is not running) — shown in the UI.</summary>
    public int? LocalResolverPort
    {
        get
        {
            Session? single;
            lock (_ctx.Gate) { single = _ctx.Session; }
            return single?.Dns?.Port;
        }
    }

    public IReadOnlyList<MeshPeer> Peers
    {
        get { var s = _ctx.Session; return s is null ? [] : s.Node.GetPeers(); }
    }

    /// <summary>The available exit-node gateways in the current session (empty when idle or no gateways).</summary>
    public IReadOnlyList<MeshPeer> AvailableGateways
    {
        get { var s = _ctx.Session; return s is null ? [] : s.Node.GetAvailableGateways(); }
    }

    /// <summary>The node id of the currently active exit-node gateway — or the client-side "local" sentinel when this session runs in local-default mode (plan local-exit-node): unmapped traffic then exits through this machine's own internet, so no mesh node is "active". The router's live flag is authoritative: it flips only once the kernel has actually switched modes, and a platform without per-destination routing never creates one — there the read falls back to the real gateway.</summary>
    public string? ActiveGatewayNodeId
    {
        get { var s = _ctx.Session; return s is null ? null : (s.LocalExit?.IsLocalDefault == true ? Gateway.Local : s.Node.ActiveGatewayNodeId); }
    }

    /// <summary>Live DNS-observation status for verification (plan exit-node-domain-rules): whether the local resolver is
    /// a DoH one, whether system DNS was actually redirected through it, how many answers have flowed in so far, what
    /// names were observed most recently, and whether all of that adds up to observation the routing rules can actually use
    /// (<see cref="DnsObservationStatus.ObservationActive"/>). Null when idle or no resolver runs.</summary>
    public sealed record DnsObservationStatus(
        int Port, string Mode, bool RedirectInstalled,
        long ForwardedQueries, long FailedForwards, long AnsweredLocal,
        int MappedNames, IReadOnlyList<IpDomainMap.Observation> Recent,
        int CapturedDomainCount,
        // Client DNS egress (plan dns-two-mode-unification, widened by dns-doh-failover-cache): the session's EFFECTIVE
        // mode ("dns-forwarding" | "system" — a degraded session reports system), the live ordered provider endpoints and their
        // per-provider pinned addresses (equal-length, same order), and the forwarder's aggregated error-only stats.
        string DnsMode = ClientDnsModes.System, IReadOnlyList<string>? DnsProviders = null, IReadOnlyList<IReadOnlyList<string>>? DnsPinned = null, DohStats? DoH = null,
        // Observation health (plan windows-exit-rules-dns-observation): whether resolved names are actually reaching the
        // per-domain exit rules, and — when they are not while rules want them — the very reason the one-per-apply
        // "routing rules inert" log line quoted. Both optional + defaulted, so the wire shape only ever grows.
        bool ObservationActive = false, string? ObservationInertReason = null,
        // Cache/breaker counters (plan dns-doh-failover-cache): forwarder-level hits and the per-provider forward counts
        // aligned index-for-index with DnsProviders; null outside a forwarding session (the frame only ever grows).
        long? CacheHits = null, long? StaleHits = null, IReadOnlyList<long>? ProviderForwards = null,
        // Plan #171: receive-loop faults the resolver swallowed (non-zero alongside a live session = the loop kept
        // listening through socket errors it used to die on) — the diagnostic report's first tell for a dead resolver.
        long? ReceiveErrors = null,
        // Plan #171: the address the resolver is REALLY bound to (Windows' bind-selector can pick a 127.0.0.5x marker
        // alias instead of .1) — the system-dns-path doctor check compares the platform's redirection against exactly this.
        string? BindAddress = null);

    /// <summary>The live DNS-observation status (null when idle or the resolver is not running) — feeds the 1 Hz stats
    /// frame so the UI can show "is it actually observing?" without a dedicated endpoint.</summary>
    public DnsObservationStatus? DnsStatus
    {
        get
        {
            Session? s;
            lock (_ctx.Gate)
            {
                s = _ctx.Session;
            }

            if (s is null || s.TornDown || s.Dns is not { } dns)
            {
                return null;
            }

            var c = dns.Counters;
            return new DnsObservationStatus(
                Port: dns.Port,
                Mode: s.DnsKind == ResolverKind.Doh ? "doh" : "zone-only",
                RedirectInstalled: s.DnsRedirectInstalled,
                ForwardedQueries: c.Forwarded,
                FailedForwards: c.Failed,
                AnsweredLocal: c.AnsweredLocal,
                MappedNames: s.Domains?.LiveNameCount ?? 0,
                Recent: s.Domains?.Recent ?? [],
                CapturedDomainCount: s.Domains?.CaptureCount ?? 0, // the observed-name count rides the stats frame (#353 kept the count, retired the list surface) — no list fetch needed for it
                DnsMode: s.DnsMode.ToWire(),
                DnsProviders: s.DnsMode.IsForwarding() ? (s.DohProviders ?? []).Select(ps => ps.Url).ToList() : null,
                DnsPinned: !s.DnsMode.IsForwarding() ? [] : (s.DohProviders ?? []).Select(ps => (IReadOnlyList<string>)ps.Pins.Select(ip => ip.ToString()).ToList()).ToList(),
                DoH: s.DnsKind == ResolverKind.Doh ? s.Forwarder?.Stats : null,
                // A DoH resolver behind a LIVE, PROVEN redirection IS observation; a zone-only resolver (nothing to forward to),
                // a missing redirection or one the install-time self-test never saw (spec #312 — the reporting host's anchor was
                // loaded and inert) is not. The reason is the one this apply's "routing rules inert" line quoted — null when no
                // rule asked to observe, so a deliberately zone-only session reports no fault.
                ObservationActive: s.Params.RulesApply && s.DnsKind != ResolverKind.ZoneOnly && s.DnsRedirectInstalled && s.DnsRedirectProven, // plan route-mode-selector: only a full-tunnel session's DoH resolver records (plan full-tunnel-app-domain-rules)
                ObservationInertReason: s.DnsInertReason,
                CacheHits: s.Forwarder?.CacheHits, StaleHits: s.Forwarder?.StaleHits,
                // plan dns-doh-failover-cache: cache + per-provider counters ride the same 1 Hz frame — no new endpoint
                ProviderForwards: s.Forwarder?.ProviderForwards.Select(pf => pf.Forwards).ToList(),
                ReceiveErrors: c.ReceiveErrors,
                BindAddress: (s.DnsBindAddress ?? System.Net.IPAddress.Loopback).ToString()); // plan #171 — what the redirection must point at
        }
    }

    /// <summary>#619 item 5: the hang watchdog's DNS-progress signal — the live session's resolver query counter,
    /// or 0 while no session/resolver is live (a counter that cannot move without a live resolver; a frozen counter
    /// PLUS failing thread-pool probes is the stall signature the watchdog acts on). Read from the watchdog's
    /// dedicated thread; the counter itself is an interlocked read.</summary>
    internal Func<long> DnsProgressSampler => () =>
    {
        Session? single;
        lock (_ctx.Gate) { single = _ctx.Session; }
        return single?.Dns is { } dns ? dns.Counters.Queries : 0;
    };

    /// <summary>The live control-link RTT measured on the heartbeat pongs (plan client-web-ui-server-ping): the round
    /// trip to the server as the node's heartbeat observed it — last/average/jitter in ms + when the last sample landed.
    /// All fields are optional/nullable so the wire shape only ever grows. Null when idle, torn down or before the
    /// first pong — an idle client and a session that has not heartbeated yet have nothing to show.</summary>
    public sealed record ControlRttStatus(double? LastMs, double? AvgMs, double? JitterMs, DateTime? AtUtc);

    /// <summary>The live control-link RTT (null when idle or no heartbeat has round-tripped yet) — feeds the 1 Hz
    /// stats frame so the UI can show the round trip to the server next to the connection status.</summary>
    public ControlRttStatus? ControlRtt
    {
        get
        {
            Session? s;
            lock (_ctx.Gate)
            {
                s = _ctx.Session;
            }

            if (s is null || s.TornDown)
            {
                return null;
            }

            var r = s.Node.ControlRtt;
            return r is null ? null : new ControlRttStatus(r.LastMs, r.AvgMs, r.JitterMs, r.AtUtc);
        }
    }

    /// <summary>Round-trip to the effective exit node measured by the node's active ICMP probes (plan #190) — the exit
    /// twin of <see cref="ControlRttStatus"/>: last/average/jitter in ms, when the last sample landed, and which node
    /// the ring belongs to. Every field nullable so the wire shape only ever grows.</summary>
    public sealed record ExitRttStatus(double? LastMs, double? AvgMs, double? JitterMs, DateTime? AtUtc, string? NodeId);

    /// <summary>The live exit-node RTT (plan #190) — null when idle or torn down, while the effective exit is
    /// <b>this device</b> (there is no peer to echo), and before the first probe answer lands. Feeds the 1 Hz stats
    /// frame so the UI can show the round trip to the exit node next to the round trip to the server.</summary>
    public ExitRttStatus? ExitRtt
    {
        get
        {
            Session? s;
            lock (_ctx.Gate)
            {
                s = _ctx.Session;
            }

            if (s is null || s.TornDown || s.LocalExit?.IsLocalDefault == true)
            {
                return null; // an idle client, a "local" target and a session without answers all have nothing to show
            }

            var r = s.Node.ExitRtt;
            return r is null ? null : new ExitRttStatus(r.LastMs, r.AvgMs, r.JitterMs, r.AtUtc, r.NodeIdHex);
        }
    }

    // ---- Route trace (spec #300): read-only pass-throughs to the live session (#641: the RouteTracePass collaborator owns the bodies; the façade forwards the public surface) ----

    /// <summary>Where a data packet to <paramref name="dest"/> would go, from the live session's own walk
    /// (<see cref="MeshNode.ExplainRoute"/>, no side effects). Null while idle.</summary>
    public RouteExplanation? ExplainRoute(IPAddress dest) => _routeTrace.ExplainRoute(dest);

    /// <summary>Arms the live session's one-shot flow tap (<see cref="MeshNode.ArmFlowTap"/>). Null while idle; throws
    /// <see cref="InvalidOperationException"/> while another tap is armed.</summary>
    public IFlowTap? ArmFlowTap(IPAddress dest, ushort destPort, TimeSpan ttl) => _routeTrace.ArmFlowTap(dest, destPort, ttl);

    /// <summary>An A lookup through the live session's own resolver (<see cref="DnsServer.ResolveAsync"/> — zone, forwarder,
    /// observation recorded exactly as for a browser's query). Null while idle or while no local resolver runs.</summary>
    public Task<DnsResolution?> ResolveAsync(string name, CancellationToken ct) => _routeTrace.ResolveAsync(name, ct);

    /// <summary>The names the live session's DNS observation mapped <paramref name="ip"/> to; empty while idle or unobserved.</summary>
    public IReadOnlyList<string> ObservedDomainsFor(IPAddress ip) => _routeTrace.ObservedDomainsFor(ip);

    /// <summary>#347: the LIVE session's frozen exit target — the routing table's <c>Default</c> as it stood at connect
    /// ("local" | a node id | "block" | null = auto); null while idle, or for an exit-role session that ignores the table.
    /// Saving a new Default mid-session does not move it: the saved target applies at the next connect.</summary>
    internal string? ConnectTarget => _routeTrace.ConnectTarget;

    /// <summary>The kernel-layer fact for <paramref name="dest"/> (spec #300 decision 3): why the OS sends it out this device
    /// before the tunnel sees it — inside a leading <c>local</c> ip row's CIDR (<see cref="RoutingPlan.DirectCidrs"/>, as the
    /// session carved them at connect), a <see cref="LocalExitRouter"/> per-destination bypass route, or the local default
    /// with no into-tunnel route for it — neither a /32 nor an issue #622 prefix rule carving its CIDR in — or null when the
    /// kernel hands it to the tunnel. An app-mode session installs no carve-out (direct verdicts are reflected per flow), so
    /// it always answers null; so does an idle engine.</summary>
    public string? KernelLocalReason(IPAddress dest) => _routeTrace.KernelLocalReason(dest);

    /// <summary>Start joining. Returns a human-readable error (state stays Idle) or null once the session is running
    /// (state Connecting — it flips to Connected on its own once the server hands out the overlay IP). All fallible
    /// work (DNS, keys, TUN) happens OUTSIDE the state lock; the lock only swaps the session. A user Connect supersedes an armed auto-reconnect loop.</summary>
    public string? Connect(ConnectParams p)
    {
        int epoch;
        lock (_ctx.Gate) { epoch = _ctx.StopEpoch; } // #414: captured BEFORE the disarm — a Disconnect/Shutdown landing from here on supersedes this build at the swap; a stop that landed earlier leaves this connect the later intent
        _supervisor.DisarmReconnectLoop("user connect");
        return ConnectCore(p, epoch, null); // user connect: no loop owner — only the epoch guards the swap
    }

    // #669: the façade end-state is SETTLED — ConnectCore stays on the façade; the keep-list is the accepted
    // end-state, not a pending extraction. A fifth collaborator carrying this method would need ~13 delegate seams
    // on the façade — the live ExitRouting policy read, the ProviderHostResolver and DirectRoutesStatePath test-seam
    // reads, DnsForwarderExempt, ForwardUpdateAnnouncement, the five node-event forwarders (ForwardPresence,
    // ForwardLinkLost, ForwardLinkRestored, ForwardControlLinkReconnecting, ForwardControlLinkReconnectFailed —
    // exact-delegate subscribe/unsubscribe identity around the #414 connect-race loser path below), FireStateChanged,
    // the SessionStarted event fire and the _pump.PumpAsync hook — plus the IClientPlatform ctor param and the
    // EngineContext: 15 ctor args, past the established collaborator ceiling (SessionPump 12, TeardownCoordinator 10)
    // and over the minimal-seam budget #641 set when it ruled the same extraction out (~15 seams on HIGH-base #414
    // swap code): "if the wiring grows beyond the minimal-seam budget, stop and keep the keep-list." Extraction would
    // not reach the ~800 target anyway — the golden-pinned public surface (~290), the reflection-pinned DNS-gate-thread
    // infra (~90), the nested session types (~107) and the records/events/seam wiring (~230) keep this file over — so
    // the keep-list is needed regardless. EngineDnsGate.cs (850 lines, ~6% over the ~800 soft target) is accepted
    // as-is with this decision.

    /// <param name="stopEpoch">#414: the stop epoch this build's caller captured — the swap refuses it once a Disconnect/Shutdown bumped <c>_ctx.StopEpoch</c> while the build was resolving.</param>
    /// <param name="reconnectOwner">#414: the armed loop's <c>_ctx.ReconCts</c> when this is a reconnect attempt — the swap refuses it once the loop was disarmed or replaced, so a stopped loop never installs its session.</param>
    private string? ConnectCore(ConnectParams p, int stopEpoch, CancellationTokenSource? reconnectOwner)
    {
        // Platform refusals come before anything is installed: a role this OS cannot do is a 409 with a reason, never a half-up tunnel.
        if (p.ExitNode && _platform.ExitNodeUnsupported is { } noExit)
        {
            return $"exit-node mode is not supported on {_platform.Name}: {noExit}";
        }

        IPEndPoint tcpEp, udpEp;
        try { tcpEp = NetConfig.ResolveEp(p.Host, p.TcpPort); udpEp = NetConfig.ResolveEp(p.Host, p.UdpPort); }
        catch (Exception ex) { return $"cannot reach '{p.Host}': {ex.Message}"; }

        KeyPair kp;
        try
        {
            // The per-client identity minted by the server (nodeKeyHex in the imported config).
            var priv = Convert.FromHexString(p.NodeKeyHex);
            if (priv.Length != 32)
            {
                throw new FormatException("node key is not a 32-byte X25519 private key");
            }

            kp = KeyPair.FromPrivate(priv);
        }
        catch (Exception ex) { return $"bad key material: {ex.Message} — import a fresh config from the server's web ui"; }

        // Client DNS egress (plan dns-two-mode-unification, decision 2): pin the DoH provider NOW — before the TUN, routing or any
        // system-DNS redirection exists, so plain system DNS still answers. Once the redirection is live the provider host
        // must never be resolved through it (the lookup would re-enter the resolver waiting on it). A failure degrades THIS
        // session to system DNS (names resolve as ordinary tunnel traffic), so nothing ever dead-ends. Every (re)connect
        // starts here — an auto-reconnect's teardown has already removed the redirection, so a reconnect re-pins from a
        // clean system resolver.
        // Decision 6: an exit node never full-tunnels itself — zone-only, the stored mode is ignored (no provider pin,
        // no re-pin loop, no redirection to install), so its EFFECTIVE mode is system, and the pre-resolution below never runs for it.
        var dnsMode = p.ExitNode ? ClientDnsMode.System : p.DnsMode;
        List<DohProviderState>? dohProviders = null;
        if (dnsMode.IsForwarding()) // system pins nothing
        {
            // Plan dns-doh-failover-cache: pre-resolve EVERY configured provider's host before anything else; a host
            // that fails is DROPPED from the live list (one dead provider must not sink the session), and only an empty
            // survivor list degrades this session to system DNS.
            // #138: only a never-configured (null) list reads the default chain; an explicitly empty one is what the user
            // saved — it flows into the zero-survivors degrade below, no cloudflare substitution.
            var entries = p.DohProviders ?? DohProviders.DefaultProviders;
            dohProviders = [];
            // Plan system-dns #167: the chain may carry the `system` alias — snapshot the machine's current servers
            // ONCE per connect so every expansion in the chain shares one answer (no network flapping mid-chain);
            // detection is the platform layer's (never throws, desktops cache it for a few seconds).
            IReadOnlyList<SystemDnsServer>? systemDns = null;
            if (entries.Any(e => DnsForwarderGrammar.TryParseEntry(e, out var aliasKind, out _) && aliasKind == DnsEntryKind.System))
            {
                systemDns = _platform.DetectSystemDns();
            }

            foreach (var entry in entries)
            {
                if (DnsForwarderGrammar.TryParseEntry(entry, out var aliasKind, out _) && aliasKind == DnsEntryKind.System)
                {
                    // Plan system-dns #167: the alias expands IN PLACE into plain forwarders for the detected servers —
                    // dialed by number, dedupe and re-pin skip below are the ordinary plain path; the detected list is
                    // grammar-filtered already (loopback/IPv6 never arrive here). Undetectable: the alias alone drops.
                    if (systemDns is not { Count: > 0 })
                    {
                        AppLog.Warn("dns: this machine's system DNS could not be detected — the system entry dropped from this session's provider list");
                        continue;
                    }

                    foreach (var server in systemDns)
                    {
                        // Spec #619 item 6: the detected entry carries its OWN port — the OpenWrt `system` expansion
                        // reads the operator's dnsmasq upstreams (https-dns-proxy's 127.0.0.1#5053/#5054 included) and
                        // the endpoint is built directly from address + port; hand-written plain entries still go
                        // through the grammar (its loopback rejection stays there, untouched). A non-default port joins
                        // the entry text the way a hand-written `1.2.3.4:5300` does, so two upstreams on one address
                        // (https-dns-proxy's pair) stay distinct entries.
                        var serverEp = new IPEndPoint(IPAddress.Parse(server.Address), server.Port);
                        var serverText = server.Port == DnsForwarderGrammar.DefaultPlainPort ? server.Address : $"{server.Address}:{server.Port}";
                        if (dohProviders.Any(ps => ps.IsPlain && ps.PlainEndpoint!.Equals(serverEp)))
                        {
                            continue; // duplicates collapse to the first occurrence — exactly like hand-written plain entries
                        }

                        dohProviders.Add(new DohProviderState(serverText, server.Address) { IsPlain = true, PlainEndpoint = serverEp, Pins = [serverEp.Address] });
                        AppLog.Info($"dns: {dnsMode.ToWire()} — system entry expands to plain DNS forwarder {serverText} ({server.Source}) — dialed by number, no hostname, no re-pin");
                    }

                    continue;
                }

                if (DnsForwarderGrammar.TryParseEntry(entry, out var entryKind, out var plainEp) && entryKind == DnsEntryKind.Plain)
                {
                    // A plain forwarder (plan dns-forwarding #135): dialed by number — NO hostname resolution anywhere on
                    // this path (that is the whole point), its pins are its own address, and the re-pin loop skips it.
                    if (dohProviders.Any(ps => ps.IsPlain && ps.PlainEndpoint!.Equals(plainEp)))
                    {
                        continue; // duplicates collapse to the first occurrence — the forwarder order stays meaningful
                    }

                    var plainText = entry.Trim(); // the entry's own text is its display name — the frame lists what the user configured
                    dohProviders.Add(new DohProviderState(plainText, plainText) { IsPlain = true, PlainEndpoint = plainEp, Pins = [plainEp!.Address] });
                    AppLog.Info($"dns: {dnsMode.ToWire()} — plain DNS forwarder {plainText} goes out directly (no hostname, no re-pin)");
                    continue;
                }

                var url = DohProviders.Resolve(entry);
                if (url is null)
                {
                    AppLog.Warn($"dns: {DnsForwarderGrammar.Error(entry)} — dropped from this session's provider list");
                    continue;
                }

                if (dohProviders.Any(ps => ps.Url == url))
                {
                    continue; // duplicates collapse to the first occurrence — the forwarder order stays meaningful
                }

                var host = Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.IdnHost : url;
                try
                {
                    var pins = (ProviderHostResolver ?? ResolveProviderHost)(host);
                    if (pins is not { Count: > 0 })
                    {
                        throw new Exception("no IPv4 address");
                    }

                    dohProviders.Add(new DohProviderState(url, host) { Pins = [.. pins] });
                    AppLog.Info($"dns: {dnsMode.ToWire()} — DoH provider {host} pinned to {string.Join(", ", pins)} (resolved before the tunnel exists; never re-resolved through the local resolver)");
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"dns: could not pre-resolve the DoH provider {host} ({ex.Message}) — dropped from this session's provider list");
                }
            }

            if (dohProviders.Count == 0)
            {
                AppLog.Warn($"dns: no DoH provider survived pre-resolution — this session falls back to system DNS (names resolve as ordinary tunnel traffic); reconnect to retry {dnsMode.ToWire()}");
                dnsMode = ClientDnsMode.System; dohProviders = null;
            }
        }

        // One-shot platforms (Android) need the whole session shape BEFORE the TUN exists — VpnService.Builder bakes
        // address/routes/DNS at Establish and ConfigureInterface lands too late. Default no-op on every desktop.
        // Plan degrade-system-dns-at-establish #137: the announce carries what the pre-resolution above actually
        // SETTLED on — the effective mode (System after a degrade) and the survivors WITH their connect-time pins.
        // A one-shot platform bakes exactly this and never re-resolves: one pre-resolution policy, one source of
        // survivors/pins, so a degraded session bakes no carrier and no responder pointing on anything.
        // Plan android-dns-observation #160: the session's IP→domain map is created here (not below) so the announce can
        // hand a one-shot platform its observation sink — such a platform runs its OWN resolver (Android answers the
        // phone on the tunnel fd; the engine's loopback resolver stays unpointed), and the sink records forwarded answers
        // exactly like the desktop DnsServer hook: the wish is read LIVE on every answer (decision 4 — a hot flip of the
        // rules/filter/observe flag needs no re-bake).
        var domains = new IpDomainMap();
        void RecordObservedAnswer(string name, IReadOnlyList<IPAddress> ips, int ttlSeconds)
        {
            if (p.RulesApply && ExitRouting is { ObservesDns: true }) // plan one-routing-table #283: one wish — the flag OR an enabled domain row (the policy combines them)
            {
                domains.Record(name, ips, ttlSeconds);
            }
        }

        _platform.AnnounceConnect(p with { DnsMode = dnsMode }, dohProviders?.Select(ps => new DnsForwarder.Provider(ps.Url, ps.Pins, ps.PlainEndpoint)).ToList(), RecordObservedAnswer);

        ITun tun;
        try { tun = _platform.CreateTun(); }
        catch (Exception ex) { domains.Dispose(); return $"cannot create TUN device: {ex.Message}"; }

        try
        {
            var cts = new CancellationTokenSource();

            // Per-domain exit routing (plan exit-node-domain-rules): this session's IP→domain map was created before the
            // announce (plan android-dns-observation #160 — its sink feeds it), and the pick-path closures below read
            // the SHARED policy live — hot reloads and auto-reconnects both keep working without reseeding anything. A null
            // delegate (no policy wired) leaves the pick path byte-identical to before this feature existed. The default is
            // applied through this same hook on every connect/reconnect; _preferredGatewayNodeId stays untouched so a runtime
            // UI selection remains a distinct override that clears back to rules/default.
            // Only a rule-applying session (plan full-tunnel-app-domain-rules: every full-tunnel one) hands the ONE table to
            // the node — an exit-node one keeps the plain selection pick order. Plan one-routing-table #283: ONE hook — the
            // node walks the rows with its own liveness check and its own tail; this session's IP→domain map (hot reloads and
            // reconnects read the SHARED policy live) and, where the host can name it, the flow's app ride every query, so the
            // table's own order decides an app's traffic.
            // Block rows refuse through the channel plan internet-filter #161 opened; the session's DNS egress (DoH pins +
            // plain forwarder endpoints) stays auto-exempt — a refusal must never kill its own name resolution. An exit-node
            // session (RulesApply false) wires nothing.
            var table = p.RulesApply ? ExitRouting : null;
            Func<RouteQuery, IReadOnlyList<RouteDecision>>? routeFor = table is { } tp
                ? q =>
                {
                    var rows = tp.Matches(q);
                    if (rows.Count == 0 || q.Destination is not { } dip || !DnsForwarderExempt(dip))
                    {
                        return rows; // the common packet: the rows verbatim, zero allocation
                    }

                    return [.. rows.Where(d => d.Kind != RouteActionKind.Block)]; // our own DNS egress: block rows do not speak for it
                }
            : null;
            // #347: the session's effective exit target is FROZEN at connect — the rows stay hot (one-routing-table
            // #283), but the Default slot applies at the next connect: the decision is captured once here and replayed
            // to the node's tail for the whole session.
            RouteDecision? frozenDefault = table?.DefaultAsDecision();
            string? connectTarget = null;
            Func<RouteDecision>? routeDefault = null;
            if (frozenDefault is { } fd)
            {
                connectTarget = RouteTracePass.TargetString(fd);
                routeDefault = () => fd;
            }
            // AC6: the block Default answers in the node's tail, past this closure — hand it the same exemption so a
            // Default=block session still resolves its own names (the rows above keep dropping block rows themselves).
            Func<IPAddress, bool>? routeDefaultExempt = routeDefault is not null ? DnsForwarderExempt : null;
            Func<IPAddress, IReadOnlyCollection<string>?>? domainsFor = p.RulesApply ? ip => domains.DomainsFor(ip) : null;
            var packetAppFor = FlowAppHookFor(p, _platform); // hosts naming the flow's app (Android uid, macOS owner) — the rows decide what it does
            var kernelRouteFor = FlowGatewayHookFor(p, _platform); // hosts that routed in the kernel (Linux SNAT slots) — the echo leads the walk
            Action<ReadOnlySpan<byte>>? routeRefuse = routeFor is not null
                ? pkt => EgressRefusal.ReplyTo(pkt, refusal => tun.Write(refusal))
                : null;
            // No DnsServers: the session's local resolver handles mesh names + foreign lookups per the chosen mode
            // (plan dns-two-mode-unification).
            // Plan lan-direct #178: the /32 escape routes for ACTIVE direct endpoints — the platforms without a per-socket
            // escape (macOS, Windows) must route them around the full tunnel; everywhere else the adds fail with the
            // platform's own reason and only diag. Created before the node: the callback is baked into its options.
            var directRoutes = p.Direct ? new DirectEndpointRoutes(_platform, DirectRoutesStatePath ?? ConfigPaths.File(DirectEndpointRoutes.StateFileName), m => AppLog.Debug($"lan: {m}")) : null;
            var node = new MeshNode(kp, p.ServerPub, tun, new MeshNode.Options(
                tcpEp, udpEp,
                AdvertiseGateway: p.ExitNode, // the exit role still advertises the gateway capability — only its DNS serving is gone (plan dns-two-mode-unification)
                                              // An exit-node must NOT route its own host through the mesh: packets it forwards for other members are written into this TUN and have to leave via the physical NIC (main table + NAT). Full-tunnel policy routing would capture them and loop them back into this node's own PickExitPeer.
                FullTunnel: !p.ExitNode, // every desktop connection is full tunnel — except exit-nodes, which forward instead of routing themselves.
                Diag: m => AppLog.Debug(m),
                NetworkId: p.NetworkId, Name: p.DeviceName,
                PreferredGatewayNodeId: p.PreferredExitNodeId,
                ProtectSocket: _platform.SocketProtector, // Android: VpnService.protect keeps idnet's own sockets out of its tunnel route; null everywhere else (identical to the pre-platform-hook behavior)
                RouteFor: routeFor, // the ONE ordered table (plan one-routing-table #283); null = no policy — plain pick order
                RouteDefault: routeDefault, // the policy default for the node's tail; null = auto
                RouteDefaultExempt: routeDefaultExempt, // the session's DNS egress is exempt from a block Default — the same predicate the rows closure drops block rows with
                DomainsFor: domainsFor, // this session's capture registry feeding the queries
                Transport: p.Transport, // plan tcp-data-transport: udp | tcp (falls back to udp when the server has no data-link)
                Direct: p.Direct, // plan lan-direct #178: same-subnet direct path on|off for this session
                DirectoryCachePath: p.DirectoryCachePath, // plan lan-direct #178: the outage directory cache file
                DirectEndpointsChanged: directRoutes is { } routes ? (peer, ips) => routes.SetEndpoints(peer, ips) : null, // plan lan-direct #178: active direct endpoints -> platform escape routes
                PacketAppFor: packetAppFor, // the flow's app id (Android uid / macOS owner lookups); null = no app identity on this host
                KernelRouteFor: kernelRouteFor, // Linux: the node the kernel slot already gave this flow; null elsewhere
                RouteRefuse: routeRefuse, // active refusal (TCP RST / ICMP admin-prohibited) injected into this TUN for a refused row
                OnBeforeControlReconnect: ct =>
                {
                    // #177: carve the control path out of our own routes BEFORE every re-dial — a desktop full tunnel whose
                    // server escape survived a network handover dials into its own tunnel forever (FM2); platforms with no
                    // escape to repair answer with a no-op.
                    _platform.RefreshControlEscape();
                    return Task.CompletedTask;
                }));
            // One handler instance, kept on the session: events must be unsubscribed with the
            // SAME delegate (a fresh lambda would never match), and the teardown path only sees the session.
            Action<UpdateAnnouncement?> updateHandler = a => ForwardUpdateAnnouncement(node, a); // plan client-auto-update: registration seed of the artifact announcement (null when the server publishes none)
            node.PeerPresenceChanged += ForwardPresence;
            node.LinkLost += ForwardLinkLost;
            node.LinkRestored += ForwardLinkRestored;
            node.ControlLinkReconnectAttempt += ForwardControlLinkReconnecting; // #339: the redial ladder's attempt numbers, so a flapping link reaches the UI
            node.ControlLinkReconnectFailed += ForwardControlLinkReconnectFailed; // #379: the attempt FAILURES the journal could not see — an Info line between the loss and the restore
            node.UpdateChanged += updateHandler;

            Session? session = null;
            bool superseded;
            lock (_ctx.Gate)
            {
                // #414: a stop that landed while this connect was being built (pre-resolve, TUN, node) — the epoch
                // DisconnectAsync/Shutdown bumped — or an armed loop this attempt no longer owns refuses the swap:
                // the loser path below disposes everything this attempt built, so nothing installs after the stop.
                superseded = _ctx.ShutdownStarted || stopEpoch != _ctx.StopEpoch || (reconnectOwner is not null && !ReferenceEquals(_ctx.ReconCts, reconnectOwner));
                if (superseded || _ctx.Session is not null)
                {
                    node.PeerPresenceChanged -= ForwardPresence; // lost a race: tear down below
                    node.LinkLost -= ForwardLinkLost;
                    node.LinkRestored -= ForwardLinkRestored;
                    node.ControlLinkReconnectAttempt -= ForwardControlLinkReconnecting; // #339: same exact-delegate rule as the two above
                    node.ControlLinkReconnectFailed -= ForwardControlLinkReconnectFailed; // #379: same exact-delegate rule
                    node.UpdateChanged -= updateHandler; // plan client-auto-update: same exact-delegate rule as the other handlers
                }
                else
                {
                    session = new Session { Tun = tun, Node = node, Cts = cts, Params = p, ServerIp = tcpEp.Address, StartedUtc = DateTime.UtcNow, AppMode = AppModeFor(p, _platform), ConnectTarget = connectTarget, RuleHooks = routeFor is not null, UpdateHandler = updateHandler, Domains = domains, DnsMode = dnsMode, DohProviders = dohProviders, DirectRoutes = directRoutes };
                    _ctx.Session = session;
                    _ctx.SessionEpoch = _ctx.StopEpoch; // #414 FU1: the install epoch next to the session — ArmReconnect refuses a pump death of a session a later stop orphaned (the stop that orphans it always tears it down, so this never blocks a legitimate arm)
                    _ctx.ExitNat = null; // #181: a new session supersedes the last one's exit-NAT outcome (a full-tunnel session carries none)
                }
            }
            if (session is null)
            {
                directRoutes?.Dispose(); // plan lan-direct #178: the loser of a connect race installs nothing
                cts.Cancel();
                try { node.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
                tun.Dispose();
                try { domains.Dispose(); } catch { /* best effort — the losing side of a connect race */ } // its observation map never becomes live
                return superseded ? "connect superseded — a disconnect or shutdown came first" : "already connected or connecting — disconnect first";
            }
            _ctx.ControlLinkReconnectAttempt = 0; // #339 F1: the scalar describes THIS session's link — LinkRestored never fires for a session torn down while its link is down, so a new session installs it at zero rather than inheriting the last outage's number
            _ctx.State = TunnelState.Connecting;
            _ctx.Status = $"connecting to {p.Host} (control :{p.TcpPort}, data udp :{p.UdpPort})…";
            AppLog.Info($"connect: profile '{p.ProfileLabel}' -> {p.Host} (control :{p.TcpPort}, data udp :{p.UdpPort})" +
                (!p.ExitNode ? $" · full tunnel · dns {dnsMode.ToWire()}" : "") +
                (p.Transport == DataTransport.Tcp ? " · tcp" : "") + // plan tcp-data-transport: the REQUESTED transport; "mesh up" reports the effective one once registered
                (string.IsNullOrEmpty(p.NetworkId) ? "" : $" · network '{p.NetworkId}'") +
                $" as {node.NodeIdHex}");
            FireStateChanged();
            SessionStarted?.Invoke(new SessionInfo(session.StartedUtc, p.ProfileLabel, p.Host, p.NetworkId, !p.ExitNode));
            _ = Task.Run(() => _pump.PumpAsync(session));
            return null;
        }
        catch (Exception ex)
        {
            try { tun.Dispose(); } catch { }
            return $"connect failed: {ex.Message}";
        }
    }

    /// <summary>The production provider pre-resolution: plain system DNS, IPv4 only (the mesh and its routes are IPv4 — an
    /// IPv6 provider address would bypass both the tunnel and the host routes), bounded so a dead resolver cannot stall Connect.</summary>
    private static IReadOnlyList<IPAddress> ResolveProviderHost(string host)
    {
        if (IPAddress.TryParse(host, out var literal))
        {
            return literal.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? [literal] : throw new Exception("the provider address is not IPv4");
        }

        IPAddress[] all;
        try { all = System.Net.Dns.GetHostAddressesAsync(host).WaitAsync(ProviderResolveTimeout).GetAwaiter().GetResult(); } // rethrows the real lookup error, not an AggregateException
        catch (TimeoutException) { throw new TimeoutException($"system DNS did not answer within {ProviderResolveTimeout.TotalSeconds:0}s"); }
        var v4 = all.Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork).Distinct().ToList();
        return v4.Count > 0 ? v4 : throw new Exception("no IPv4 address");
    }

    /// <summary>Drop the live session's control socket NOW so Core's supervisor reconnects immediately — used by hosts whose
    /// network changed underneath us (Android Wi-Fi↔LTE handover) instead of waiting out the 60 s dead-link deadline. It also
    /// aborts a redial in flight and wakes a pending reconnect backoff (spec #318). No-op while idle.</summary>
    public void ForceReconnect()
    {
        var node = _ctx.Session?.Node;
        if (node is null)
        {
            return;
        }

        node.ForceReconnect();
    }

    /// <summary>Skip the reconnect backoff while the session's control link is down, so Core's supervisor redials now —
    /// used by hosts that learn a new network appeared (Android OnAvailable) during an outage. Leaves a healthy link alone,
    /// unlike <see cref="ForceReconnect"/> (spec #318). No-op while idle.</summary>
    public void WakeReconnect()
    {
        var node = _ctx.Session?.Node;
        if (node is null)
        {
            return;
        }

        node.WakeReconnect();
    }

    /// <summary>Leave the mesh (graceful: cancels the session, tears down full-tunnel routing, closes TUN/node).
    /// Resolves once teardown completes; safe to call when idle.</summary>
    public async Task DisconnectAsync()
    {
        _supervisor.DisarmReconnectLoop("user disconnect"); // no reconnect loop survives an intentional disconnect — silent, no further attempts
        Session? session;
        lock (_ctx.Gate)
        {
            _ctx.StopEpoch++; // #414: record the stop where the session swap can see it — a ConnectCore build still resolving is refused there, and so is any armed loop's next attempt
            session = _ctx.Session;
            if (session is null && _ctx.TeardownInFlight is null)
            {
                // #414: nothing owns the state for this stop — no session and no teardown in flight (an in-flight owner writes Idle itself at its end) — so settle HERE instead of leaving a stopped engine on its last frame
                _ctx.State = TunnelState.Idle;
                _ctx.Status = "disconnected";
            }
        }

        if (session is null)
        {
            FireStateChanged(); // spec #349: an explicit disconnect with no live session STILL delivers the frame — the UI follows state via SSE, and this silent return left the hero frozen on a stale state
            return;
        }

        _ctx.Status = "disconnecting…";
        FireStateChanged();
        session.Cts.Cancel();
        await _teardown.TeardownAsync(session, "disconnected");
    }

    // Issue #241: the exit teardown's observable completion lives on the TeardownCoordinator (#641) — ClientHost
    // waits on it (bounded by a grace window) BEFORE it final-flushes stats, disposes the app and detaches the log
    // store; the façade forwards the two public readers below.

    /// <summary>Completes when the teardown started by <see cref="Shutdown"/> finishes — already completed when the
    /// shutdown found neither a live session nor a teardown already in flight. Never faults: a best-effort teardown
    /// that failed is still finished. Stays incomplete until <see cref="Shutdown"/> is called.</summary>
    public Task ShutdownCompleted => _teardown.ShutdownCompleted;

    /// <summary>Blocks up to <paramref name="cap"/> for <see cref="ShutdownCompleted"/> and returns
    /// <see langword="false"/> when the cap elapses — the caller proceeds either way: a wedged teardown must
    /// never hang shutdown (issue #241). The signal is only ever completed successfully, so the wait never throws.</summary>
    public bool WaitForShutdownCompletion(TimeSpan cap) => _teardown.WaitForShutdownCompletion(cap);

    /// <summary>Hard shutdown used at process exit: tears down whatever session exists, best effort, no await storms.
    /// The completion of that teardown is observable through <see cref="ShutdownCompleted"/>.</summary>
    public void Shutdown()
    {
        _supervisor.DisarmReconnectLoop("shutdown"); // no reconnect loop may outlive the process
        _teardown.Shutdown(); // the #241 single-flight exit teardown + the completion signal — the coordinator owns the whole path
    }

    private void ForwardPresence(MeshPresence p)
    {
        AppLog.Info(p.Joined ? $"[mesh] + {p.Name} joined  ({p.OverlayIp})" : $"[mesh] - {p.Name} left");
        PresenceChanged?.Invoke(p);
    }

    private void ForwardLinkLost(ControlLinkLost d)
    {
        AppLog.Warn($"control link lost ({d.Reason}: {d.Detail}) after {d.LinkUptime:hh\\:mm\\:ss} — reconnecting (attempt #{d.ReconnectAttempt})");
        LinkLost?.Invoke(d);
    }

    private void ForwardLinkRestored(ControlLinkRestored d)
    {
        AppLog.Info($"control link restored after {d.Downtime.TotalSeconds:0.#}s down");
        _ctx.ControlLinkReconnectAttempt = 0; // #339: the ladder is history — a fresh outage starts numbering at 1 again
        LinkRestored?.Invoke(d);
    }

    /// <summary>#339: MeshNode's redial-attempt announcement — the scalar is stamped before the event so a host reading the property
    /// from its own thread never sees an attempt number the frame it is rendering cannot carry.</summary>
    private void ForwardControlLinkReconnecting(int attempt)
    {
        _ctx.ControlLinkReconnectAttempt = attempt;
        ControlLinkReconnecting?.Invoke(attempt);
    }

    /// <summary>#379: MeshNode's redial-failure announcement — the journal's missing line. The attempt failure used to
    /// live only in the debug-level diag ("tcp: reconnect attempt #N failed — …"), so at the info level the journal read
    /// "control link lost" … silence … "control link restored", with the failures invisible — the #379 incident's shape.
    /// Now each failed attempt lands at Info with its reason and the wait armed for the next one, completing the
    /// Warn → Info → Info sandwich a journal-only reader needs. No UI scalar: the card already carries the attempt
    /// number via <see cref="ForwardControlLinkReconnecting"/>; the journal is this line's consumer.</summary>
    private void ForwardControlLinkReconnectFailed(int attempt, string reason, TimeSpan nextBackoff)
    {
        AppLog.Info($"control reconnect attempt #{attempt} failed — {reason}; retrying in {nextBackoff.TotalSeconds:0.#}s");
    }

    /// <summary>The registration's artifact announcement changed on this node (plan client-auto-update): forward it to the host app. No-op when the node no longer owns a session.</summary>
    private void ForwardUpdateAnnouncement(MeshNode node, UpdateAnnouncement? announcement)
    {
        Session? s;
        lock (_ctx.Gate)
        {
            s = _ctx.Session;
        }

        if (s is null || !ReferenceEquals(s.Node, node))
        {
            return; // the node no longer owns a session — same guard as the DNS policy handler
        }

        AppLog.Info(announcement is null ? "update: the server publishes no client artifacts" : $"update announcement from the server: v{announcement.Version} ({announcement.Artifacts.Count} artifact(s))");
        UpdateChanged?.Invoke(announcement);
    }

    /// <summary>#619 item 2: runs ONE DNS-gate work item on the engine's dedicated DNS-gate thread and completes
    /// when it has run; false when the session was torn down by the time the item ran — the pump's contract with
    /// <see cref="SessionPump"/>'s <c>RunInstallStep</c>, so a teardown landing mid-step still ends the pump with <c>return</c>. The work
    /// manages its own <c>_dnsGate</c> acquisition exactly as it did before; what changed is WHO runs it: the
    /// install/proof/teardown may block for seconds (uci, dnsmasq restart, proof polls) and must never occupy a pool
    /// thread — the caller awaits this instead of blocking one.</summary>
    private async Task<bool> RunDnsGateStepAsync(Session s, Action step)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EnqueueDnsGateWork(() =>
        {
            try { step(); }
            finally { done.TrySetResult(); }
        });
        await done.Task.ConfigureAwait(false);
        lock (s.InstallLock)
        {
            return !s.TornDown && !s.Cts.IsCancellationRequested;
        }
    }

    /// <summary>#619 item 2: hands one work item to the DNS-gate thread, starting it on the first item (an idle
    /// engine never spawns one). The thread blocks on the queue gate between items — no pool thread, no timer — and
    /// ends only on a requested shutdown (#619 F2); an item enqueued after that signal restarts the thread (the
    /// started flag is 0 again), runs the item, and ends once the queue drains again.</summary>
    private void EnqueueDnsGateWork(Action work)
    {
        lock (_dnsGateQueueGate)
        {
            _dnsGateQueue.Enqueue(work);
            if (Interlocked.Exchange(ref _dnsGateThreadStarted, 1) == 0)
            {
                new Thread(DnsGateThreadLoop) { IsBackground = true, Name = "idnet-dns-gate" }.Start();
            }
            else
            {
                Monitor.Pulse(_dnsGateQueueGate);
            }
        }
    }

    /// <summary>The DNS-gate thread's body: dequeue one item at a time and run it. An item's fault is logged and
    /// swallowed — a throwing item must never end this thread (a dead gate would stall every later DNS-gate path,
    /// teardown included). The thread's ONLY end is a requested shutdown (#619 F2): <see cref="Shutdown"/> sets the
    /// stop flag and pulses this gate, and the thread ends on the first drained-queue pass afterwards — never while
    /// the engine is live, and never with an item left behind (a drained queue is the exit condition). An item
    /// enqueued after the signal restarts the thread through <see cref="EnqueueDnsGateWork"/> (the started flag is
    /// back to 0), runs it, and ends the same way.</summary>
    private void DnsGateThreadLoop()
    {
        while (true)
        {
            Action? work = null;
            lock (_dnsGateQueueGate)
            {
                while (true)
                {
                    if (_dnsGateQueue.TryDequeue(out var next))
                    {
                        work = next;
                        break;
                    }

                    if (_dnsGateStopRequested)
                    {
                        // #619 F2: shutdown requested and the queue drained — end instead of waiting forever. The
                        // started flag goes back to 0 under this same lock hold, so an item enqueued after the signal
                        // (a teardown step racing the exit) starts a thread of its own instead of finding a dead gate.
                        Interlocked.Exchange(ref _dnsGateThreadStarted, 0);
                        return;
                    }

                    Monitor.Wait(_dnsGateQueueGate);
                }
            }

            try { work(); }
            catch (Exception e) { AppLog.Warn($"dns: DNS-gate work failed: {e.Message}"); }
        }
    }

    /// <summary>#619 F2: the DNS-gate thread's termination signal — sets the stop flag and pulses the queue gate so an
    /// idle thread wakes and ends on the first drained-queue pass. The TeardownCoordinator's exit-shutdown path calls
    /// this INSIDE its <c>_ctx.Gate</c> hold, exactly where the pulse sat inside <c>lock (_gate)</c> before #641: the
    /// lock order (Gate → the queue gate) is unchanged, and an item enqueued after the signal restarts the thread
    /// through <see cref="EnqueueDnsGateWork"/> (the started flag is back to 0).</summary>
    private void RequestDnsGateStop()
    {
        lock (_dnsGateQueueGate)
        {
            _dnsGateStopRequested = true;
            Monitor.Pulse(_dnsGateQueueGate);
        }
    }


    /// <summary>Auto-exemption for block rows (channel of plan internet-filter #161): the session's own DNS egress — the
    /// pinned DoH addresses via the route table UNIONED with the plain forwarder endpoints (<see cref="DohProviderAddresses"/>,
    /// read live so re-pins follow) — is never refused, whatever the list says: a whitelist that killed the machine's own
    /// name resolution would isolate it harder than the list ever intended.</summary>
    private bool DnsForwarderExempt(IPAddress ip)
    {
        var addrs = DohProviderAddresses; // empty while idle or on gateway-served DNS — the common no-op
        if (addrs.Count == 0)
        {
            return false;
        }

        var s = ip.ToString();
        for (var i = 0; i < addrs.Count; i++)
        {
            if (addrs[i] == s)
            {
                return true;
            }
        }

        return false;
    }

    private void FireStateChanged() => StateChanged?.Invoke();
}
