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
    private sealed class Session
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
        /// <see cref="Engine.TeardownAsync"/>'s single-flight entry take it — nothing else locks the session object.
        /// A teardown that lands mid-setup waits for the step in progress before it flips <see cref="TornDown"/> and
        /// removes anything; every later step then sees the flip (or the session's cancelled CTS) and skips, so no
        /// route/NAT lands after the removals and the Connected frame can never follow the Idle one. Lock order:
        /// <c>InstallLock</c> → <c>_dnsGate</c> → <c>_gate</c> (the DNS bring-up step — #619 item 2 — enqueues its
        /// blocking <c>EnsureLocalDns</c> half to the engine's dedicated DNS-gate thread and awaits it OUTSIDE the
        /// install lock; the gate thread takes <c>_dnsGate</c> itself, and the frames it fires run handlers that read
        /// <c>_gate</c>). <see cref="Engine.TeardownAsync"/> takes <c>InstallLock</c> while holding nothing else, and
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
        // RemoveRedirect + dnsmasq restart needs this count at/above Engine.ProofMissDestructiveCount AND the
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

    private readonly object _gate = new();
    private readonly object _dnsGate = new(); // serializes local-resolver (re)builds: pump thread vs OnExitRoutingChanged re-applies

    // #619 item 2: the DNS gate's DEDICATED thread. Every blocking redirect install/proof/teardown item is queued
    // here and runs on this one background thread — never on a pool thread: the install path sleeps/polls/waits for
    // seconds (proof budgets, 2 s retry delays, synchronous uci + dnsmasq restart on OpenWrt), and a process-wide
    // thread-pool starvation must neither stall the resolver's own plumbing nor be fed by it. The queue gate only
    // serializes the hand-off; each work item takes `_dnsGate` itself exactly as before (#415's lock order is
    // unchanged — the gate thread never takes InstallLock, so a pump awaiting an item cannot deadlock with teardown).
    private readonly object _dnsGateQueueGate = new();
    private readonly ConcurrentQueue<Action> _dnsGateQueue = new();
    private int _dnsGateThreadStarted; // 0/1 under _dnsGateQueueGate — the first item starts the thread; back to 0
                                       // when the thread ends on a requested shutdown (#619 F2), so a later item starts one again
    private bool _dnsGateStopRequested; // under _dnsGateQueueGate — set by Shutdown() (#619 F2): the thread's only
                                        // termination path, pulsed there so an idle thread wakes and ends on a drained queue
    private readonly IClientPlatform _platform;
    private Session? _session;

    /// <param name="platform">The OS layer (TUN, routing, system DNS redirect) — the ONLY place this engine
    /// touches the kernel, so the same lifecycle runs unchanged on every supported platform.</param>
    public Engine(IClientPlatform platform) : this(platform, LocalDnsPort) { }

    /// <summary>Test seam: constructs the engine with a constructor-owned requested resolver bind port.
    /// <paramref name="resolverBindPort"/> is 0 for an OS-assigned ephemeral port; production keeps
    /// <see cref="LocalDnsPort"/> through the public constructor.</summary>
    internal Engine(IClientPlatform platform, int resolverBindPort)
    {
        _platform = platform;
        ResolverBindPort = resolverBindPort;
    }

    /// <summary>The OS layer this engine drives — the web/API layer reads its name and its unsupported-feature
    /// reasons to explain platform refusals in the UI.</summary>
    public IClientPlatform Platform => _platform;

    // In-session auto-reconnect (plan auto-reconnect): the TUN device can die mid-session (fd read error, interface reset) while the node keeps "running" — this loop re-establishes the session with its captured params. Bounded by MeshNode.MaxReconnectAttempts; user Connect/Disconnect/Shutdown cancels it via _reconCts.
    private CancellationTokenSource? _reconCts; // non-null while ReconnectAsync runs (under _gate) — doubles as the idempotent "loop armed" flag
    private int _reconAttempts;                 // failures in the current sequence: reset when a session reaches Connected, and on arm for each fresh failure sequence

    // #414: the stop epoch — bumped by every DisconnectAsync/Shutdown() under _gate, before they read _session. Every ConnectCore carries the epoch its caller captured (Connect before its disarm, ArmReconnect together with _reconCts) and the swap refuses a stale one, so a stop that lands while a session is being built (DoH pre-resolve, TUN, node) or while the loop is tearing down/dialing can never install one — and nothing installs after Shutdown().
    private int _stopEpoch; // under _gate

    // #414 (fixer FU1): the _stopEpoch value the CURRENT _session was installed under — written at the swap, next to _session. A pump death landing between DisconnectAsync's disarm and its teardown clearing _session would otherwise arm a loop carrying the POST-stop epoch (ArmReconnect captures whatever _stopEpoch says at arm time) and the attempt installs a session after the stop — the #414 failure mode in that millisecond-wide window. The install epoch makes the orphan visible: ArmReconnect refuses when it differs from _stopEpoch, and every stop tears the session down, so after a bump the current session IS orphaned and the refusal never blocks a legitimate arm.
    private int _sessionEpoch; // under _gate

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
    public int ControlLinkReconnectAttempt { get; private set; }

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
            lock (_gate) { single = _session; }
            return single is null ? null : single.Node.GetTrafficStats();
        }
    }

    private RoutePolicy? _exitRouting;

    /// <summary>The requested loopback port this engine's local resolver binds (plan server-controlled-dns), fixed at
    /// construction. Production keeps <see cref="LocalDnsPort"/> (15353); tests request 0 so the OS assigns an ephemeral
    /// port, and read the actual bound port through <see cref="LocalResolverPort"/> / <see cref="DnsStatus"/>.</summary>
    internal int ResolverBindPort { get; }

    /// <summary>Test hook: replaces the Windows :53 bind-fallback selection (null in production, where
    /// <see cref="WinResolverBind.Select"/> runs when the adapter-DNS override goes live). An injected fake forces the
    /// same wiring — the chosen address as the resolver's <c>bind:</c> and <see cref="IClientPlatform.SetupDnsRedirect"/>'s
    /// <c>serverAddress</c> — at <see cref="ResolverBindPort"/>, so CI never touches netsh or port 53 and a scripted throw
    /// exercises the selection-failure degrade path.</summary>
    internal Func<int, WinResolverBind.Selection>? ResolverBindSelector { get; set; }

    /// <summary>Test seam for the loopback redirect self-test (spec #312): the sender that puts one fresh query on the OS
    /// stub's path — production keeps it null and sends a real datagram from an ephemeral port to
    /// <c>127.0.0.53:53</c>. Its presence also arms the proof on any host, so the suite never depends on the machine's
    /// mDNSResponder: a scripted sender aimed at the session resolver proves the wiring, one that drops the query is the
    /// inert case. See <see cref="ProveLoopbackRedirect"/>.</summary>
    internal Func<IPEndPoint, string, CancellationToken, Task>? LoopbackProbeSender { get; set; }

    /// <summary>Test seam for the SYSTEM-resolver proof (spec #322, Approach §3 — the macOS form of the self-test): the
    /// sender that resolves one fresh probe name through the OS's own resolver. Production keeps it null and calls
    /// <see cref="System.Net.Dns.GetHostAddressesAsync(string, CancellationToken)"/> (mDNSResponder on macOS); a scripted sender aimed at the session
    /// resolver proves the wiring, one that drops the name is the inert case — the same posture as
    /// <see cref="LoopbackProbeSender"/>. Only consulted on a platform whose redirect IS a system-resolver override
    /// (<see cref="IClientPlatform.DnsRedirectUsesSystemResolver"/>). See <see cref="ProveSystemDnsRedirect"/>.</summary>
    internal Func<string, CancellationToken, Task>? SystemDnsProbeSender { get; set; }

    /// <summary>Test seam for the per-attempt cancellation timer of the system-resolver proof (spec #495): null in
    /// production arms <see cref="CancellationTokenSource.CancelAfter(TimeSpan)"/> with the attempt window; a test may
    /// suppress the timer so the explicit <c>Cancel()</c> of an abandoned lookup is isolated from the timer race. See
    /// <see cref="ProveSystemDnsRedirect"/>.</summary>
    internal Action<CancellationTokenSource, TimeSpan>? SystemDnsProbeAttemptTimer { get; set; }

    // ---- client DNS egress seams (plan dns-two-mode-unification) — production keeps the defaults; tests script them -------

    /// <summary>Pre-resolves the DoH provider host at connect time (before any TUN/routing/redirection exists). Null = plain
    /// system DNS, IPv4 only, bounded by <see cref="ProviderResolveTimeout"/>. Throws on failure.</summary>
    internal Func<string, IReadOnlyList<IPAddress>>? ProviderHostResolver { get; set; }

    /// <summary>Builds the session's DoH client (url, pinned addresses, diag). Null = the production client.</summary>
    internal Func<string, IReadOnlyList<IPAddress>, Action<string>?, DohClient>? DohClientFactory { get; set; }

    /// <summary>Whether a Direct-route DoH socket escapes the full tunnel by itself (Linux SO_MARK). False on macOS/Windows:
    /// the session then installs a host route per pinned provider IP instead (decision 7). Tests flip it to exercise both.</summary>
    internal bool SocketMarkEscapes { get; set; } = OperatingSystem.IsLinux();

    /// <summary>How often a DoH-mode session refreshes its provider pin (over DoH, through the current pin — decision 2).</summary>
    internal TimeSpan DohRepinInterval { get; set; } = TimeSpan.FromMinutes(30);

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
        lock (_gate)
        {
            s = _session;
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
                await RunDnsGateStepAsync(s, () => EnsureLocalDns(s)).ConfigureAwait(false);
                if (s.LocalExit is { } le) { le.Apply(); FireStateChanged(); /* plan local-exit-node: the re-apply moves the ROWS only — the frozen Default (#347) never crosses the local boundary on a hot reload; FireStateChanged refreshes the state frame once the rows land */ }
            }
            catch (Exception e) { AppLog.Warn($"dns: could not re-apply the exit-routing plumbing: {e.Message}"); }
        });
    }

    public TunnelState State { get; private set; } = TunnelState.Idle;
    public string Status { get; private set; } = "idle";

    /// <summary>True while an in-session auto-reconnect loop owns re-establishment (armed by <see cref="ArmReconnect"/>, until its task exits) — including the brief Idle windows between attempts. Host layers with their own retry policy
    /// (the desired-state supervisor, plan startup-connect-self-heal) must stand down for this whole lifetime: acting mid-budget would fight over the same death; they may take over only once it ends (budget exhausted or a user connect/disconnect/shutdown disarmed it), which fires one more <see cref="StateChanged"/> after this flag clears.</summary>
    public bool AutoReconnectActive
    {
        get { lock (_gate) { return _reconCts is not null; } }
    }
    public string? ProfileLabel => _session?.Params.ProfileLabel;
    public bool ExitNode => _session?.Params.ExitNode ?? false;

    /// <summary>The server's approval verdict for the LIVE exit-role session's gateway claim (plan server-admission-hardening
    /// #213, migration (a)): null = no live session, no claim, or a pre-#213 server; false = registered but unapproved — the
    /// role is not effective and the doctor says so; true = approved.</summary>
    public bool? GatewayApproved => ExitNode ? _session?.Node.GatewayApproved : null;

    /// <summary>The LAST session's platform exit-NAT outcome (#181): recorded around the <c>SetupExitNodeNat()</c> attempt at
    /// session start and cleared when the next session is created — so it keeps describing the last session across a
    /// disconnect. Null = no session has run yet, or the last one was not exit-role. Written on the pump thread, read by
    /// web/diag threads: a single-writer scalar, the same convention as <see cref="State"/>/<see cref="Status"/>.</summary>
    public ExitNatOutcome? ExitNat { get; private set; }

    /// <summary>The LIVE session's per-app tunnel flag (plan full-tunnel-app-domain-rules, <see cref="ConnectParams.AppsOnlyVpn"/>);
    /// false while idle.</summary>
    public bool AppsOnlyVpn => _session?.Params.AppsOnlyVpn ?? false;

    /// <summary>Whether the LIVE session runs app mode (plan macos-app-groups, <see cref="ConnectParams.AppMode"/> as
    /// <see cref="AppModeFor"/> confirmed it at connect); false while idle.</summary>
    public bool AppMode => _session?.AppMode ?? false;

    /// <summary>Whether a session connected with <paramref name="p"/> runs app mode on <paramref name="platform"/> (plan macos-app-groups):
    /// the caller asked for it (<see cref="ConnectParams.AppMode"/> — DesktopApp checked that the app groups route an app), the session
    /// applies the rules, and the platform can reflect a direct verdict (<see cref="IAppLocalEgress"/>) and allows "this device" for app
    /// groups (<see cref="IClientPlatform.AppLocalUnsupported"/> null). Anything else is today's session.</summary>
    internal static bool AppModeFor(ConnectParams p, IClientPlatform platform) =>
        p.AppMode && p.RulesApply && platform is IAppLocalEgress && platform.AppLocalUnsupported is null;

    /// <summary>Test seam (plan macos-app-groups): whether the live session's MeshNode has a <c>LocalEgress</c> sink wired.</summary>
    internal bool LocalEgressWired => _session?.Node.LocalEgress is not null;

    /// <summary>Test seam (plan route-mode-selector): whether the live session handed the routing table's pick hook
    /// (<c>RouteFor</c>, plan one-routing-table #283) to its MeshNode — every full-tunnel session does (plan full-tunnel-app-domain-rules).</summary>
    internal bool RuleHooksWired => _session?.RuleHooks ?? false;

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

    /// <summary>The data-plane transport actually in use by the live session ("udp" | "tcp", plan tcp-data-transport);
    /// null while idle. Differs from <see cref="RequestedTransport"/> exactly when TCP fell back to UDP.</summary>
    public string? ActiveTransport => _session is not null ? (_session.Node.ActiveTransport == DataTransport.Tcp ? "tcp" : "udp") : null;

    /// <summary>The transport the live session was asked for ("udp" | "tcp", plan tcp-data-transport) — a settings flip
    /// applies at the next connect, so this is the LIVE session's request, not RoutingSettings.Transport. Null while idle.</summary>
    public string? RequestedTransport => _session is not null ? (_session.Params.Transport == DataTransport.Tcp ? "tcp" : "udp") : null;
    public IPAddress? OverlayIp => _session?.Node.OverlayIp;
    public string Subnet => _session?.Node.OverlaySubnet ?? "100.64.0.0/16";
    /// <summary>Spec #639: the live session's /128 overlay IPv6 (null while idle or against an old v4-only server)
    /// and the joined network's UULA /48 CIDR — the dual-stack halves the web state and the Android responder read.</summary>
    public IPAddress? OverlayIpv6 => _session?.Node.OverlayIpv6;
    public string? SubnetIpv6 => _session?.Node.OverlaySubnetIpv6;
    /// <summary>The live session's TUN interface name — the leak guard's interface exemption is only known once a session
    /// exists, which is why the guard arms before the dial without it and refreshes at Connected (plan leak-guard-desktop).
    /// Null while idle.</summary>
    internal string? TunInterfaceName => _session?.Tun.Name;
    /// <summary>The live session's applied carve-out set (spec #373) — every destination whose direct route AND
    /// leak-guard allow are live (grace-retained departures included: kernel state until removed). The guard's
    /// arm/refresh re-syncs the platform's carve surface from it (macOS' pf runtime table). Empty while idle or
    /// without a router.</summary>
    internal IReadOnlyList<IPAddress> AppliedCarveOuts => _session?.LocalExit?.AppliedDirect ?? [];
    /// <summary>The live session's provider addresses in numeric form (dns-forwarding DNS egress) — the guard's exemption
    /// table needs them or DNS silently dies under the block (plan leak-guard-desktop): the pinned DoH addresses via the
    /// route table (route platforms; the socket-mark escape covers Linux dials but not the guard's block) UNIONED with the
    /// plain forwarders' own addresses (plan dns-forwarding #135 — numeric entries have no route-table footprint). Empty
    /// while idle or on gateway-served DNS.</summary>
    internal IReadOnlyList<string> DohProviderAddresses
    {
        get
        {
            var s = _session;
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
    internal IReadOnlyList<(string Address, int Port)> PlainDnsEntries => _session?.DohProviders is { } ps
        ? [.. ps.Where(x => x.IsPlain).Select(x => (x.PlainEndpoint!.Address.ToString(), x.PlainEndpoint.Port))]
        : [];
    public string? ServerVersion => _session?.Node.ServerVersion;
    /// <summary>The live session's client-artifact announcement (plan client-auto-update): null when idle or the server publishes none.</summary>
    public UpdateAnnouncement? Update => _session?.Node.Update;
    public string NodeIdHex => _session?.Node.NodeIdHex ?? "";

    /// <summary>The device hostname the LIVE session registered under (null when idle) — the doctor's own-name projection reads it
    /// together with <see cref="NetworkId"/> to build the <c>&lt;device&gt;.&lt;network&gt;.idnet</c> FQDN its DNS check queries
    /// (plan diagnostics-doctor-page #3); same source of truth as the node's self-resolution.</summary>
    public string? RegisteredName => _session?.Node.RegisteredName;

    /// <summary>The hosted network id the LIVE session registered into (null when idle) — the middle label of every mesh FQDN.</summary>
    public string? NetworkId => _session?.Params.NetworkId;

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
            lock (_gate) { single = _session; }
            return single?.Dns?.Port;
        }
    }

    public IReadOnlyList<MeshPeer> Peers
    {
        get { var s = _session; return s is null ? [] : s.Node.GetPeers(); }
    }

    /// <summary>The available exit-node gateways in the current session (empty when idle or no gateways).</summary>
    public IReadOnlyList<MeshPeer> AvailableGateways
    {
        get { var s = _session; return s is null ? [] : s.Node.GetAvailableGateways(); }
    }

    /// <summary>The node id of the currently active exit-node gateway — or the client-side "local" sentinel when this session runs in local-default mode (plan local-exit-node): unmapped traffic then exits through this machine's own internet, so no mesh node is "active". The router's live flag is authoritative: it flips only once the kernel has actually switched modes, and a platform without per-destination routing never creates one — there the read falls back to the real gateway.</summary>
    public string? ActiveGatewayNodeId
    {
        get { var s = _session; return s is null ? null : (s.LocalExit?.IsLocalDefault == true ? Gateway.Local : s.Node.ActiveGatewayNodeId); }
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
            lock (_gate)
            {
                s = _session;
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
        lock (_gate) { single = _session; }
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
            lock (_gate)
            {
                s = _session;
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
            lock (_gate)
            {
                s = _session;
            }

            if (s is null || s.TornDown || s.LocalExit?.IsLocalDefault == true)
            {
                return null; // an idle client, a "local" target and a session without answers all have nothing to show
            }

            var r = s.Node.ExitRtt;
            return r is null ? null : new ExitRttStatus(r.LastMs, r.AvgMs, r.JitterMs, r.AtUtc, r.NodeIdHex);
        }
    }

    // ---- Route trace (spec #300): read-only pass-throughs to the live session ----------------------------------------

    /// <summary>The live, not-torn-down session, or null.</summary>
    private Session? LiveSession()
    {
        Session? s;
        lock (_gate)
        {
            s = _session;
        }

        return s is null || s.TornDown ? null : s;
    }

    /// <summary>Where a data packet to <paramref name="dest"/> would go, from the live session's own walk
    /// (<see cref="MeshNode.ExplainRoute"/>, no side effects). Null while idle.</summary>
    public RouteExplanation? ExplainRoute(IPAddress dest) => LiveSession()?.Node.ExplainRoute(dest);

    /// <summary>Arms the live session's one-shot flow tap (<see cref="MeshNode.ArmFlowTap"/>). Null while idle; throws
    /// <see cref="InvalidOperationException"/> while another tap is armed.</summary>
    public IFlowTap? ArmFlowTap(IPAddress dest, ushort destPort, TimeSpan ttl) => LiveSession()?.Node.ArmFlowTap(dest, destPort, ttl);

    /// <summary>An A lookup through the live session's own resolver (<see cref="DnsServer.ResolveAsync"/> — zone, forwarder,
    /// observation recorded exactly as for a browser's query). Null while idle or while no local resolver runs.</summary>
    public async Task<DnsResolution?> ResolveAsync(string name, CancellationToken ct)
    {
        var dns = LiveSession()?.Dns;
        return dns is null ? null : await dns.ResolveAsync(name, ct).ConfigureAwait(false);
    }

    /// <summary>The names the live session's DNS observation mapped <paramref name="ip"/> to; empty while idle or unobserved.</summary>
    public IReadOnlyList<string> ObservedDomainsFor(IPAddress ip) => LiveSession()?.Domains?.DomainsFor(ip) ?? [];

    /// <summary>#347: the LIVE session's frozen exit target — the routing table's <c>Default</c> as it stood at connect
    /// ("local" | a node id | "block" | null = auto); null while idle, or for an exit-role session that ignores the table.
    /// Saving a new Default mid-session does not move it: the saved target applies at the next connect.</summary>
    internal string? ConnectTarget => LiveSession()?.ConnectTarget;

    /// <summary>The kernel-layer fact for <paramref name="dest"/> (spec #300 decision 3): why the OS sends it out this device
    /// before the tunnel sees it — inside a leading <c>local</c> ip row's CIDR (<see cref="RoutingPlan.DirectCidrs"/>, as the
    /// session carved them at connect), a <see cref="LocalExitRouter"/> per-destination bypass route, or the local default
    /// with no into-tunnel route for it — neither a /32 nor an issue #622 prefix rule carving its CIDR in — or null when the
    /// kernel hands it to the tunnel. An app-mode session installs no carve-out (direct verdicts are reflected per flow), so
    /// it always answers null; so does an idle engine.</summary>
    public string? KernelLocalReason(IPAddress dest)
    {
        var s = LiveSession();
        if (s is null || s.AppMode || s.Params.ExitNode || dest.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return null;
        }

        var b = dest.GetAddressBytes();
        var ip = ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        foreach (var cidr in s.Params.LocalSubnets ?? [])
        {
            if (Ipv4Cidr.TryParse(cidr, out var parsed) && Ipv4Cidr.Contains(parsed, ip))
            {
                return $"inside {parsed.Cidr} — a leading local row, carved out of the tunnel by the OS";
            }
        }

        if (s.LocalExit is { } le)
        {
            if (le.HasDirectRoute(dest))
            {
                return "a per-destination bypass route sends it out this device";
            }

            if (le.IsLocalDefault && !le.HasTunnelRoute(dest) && !le.HasTunnelPrefixRoute(dest))
            {
                return "the local default — no route carves it into the tunnel";
            }
        }

        return null;
    }

    /// <summary>#347: the frozen connect target's word for one decision — the inverse of the table's own
    /// <see cref="RoutePolicy.DefaultAsDecision"/> projection: auto → null (the ordinary tail), local → the
    /// <see cref="Gateway.Local"/> sentinel, block → the table's own "block" word, a gateway decision → its node id.</summary>
    internal static string? TargetString(RouteDecision d) => d.Kind switch
    {
        RouteActionKind.Auto => null,
        RouteActionKind.Local => Gateway.Local,
        RouteActionKind.Block => "block", // RoutePolicy.DefaultDecision's word for the sentinel default
        _ => d.NodeId,
    };

    /// <summary>The effective exit default (plan local-exit-node): a runtime preferred gateway when set, else the persisted policy's. "local" means this machine's own internet.
    /// Plan full-tunnel-app-domain-rules: one rule for every routed session — a missing default means auto (the first available node).
    /// #347: read at CONNECT only — the answer is frozen into <see cref="Session.ConnectTarget"/> for the session's lifetime.</summary>
    private string? EffectiveDefault(string? preferred) => preferred ?? ExitRouting?.Default;

    /// <summary>Start joining. Returns a human-readable error (state stays Idle) or null once the session is running
    /// (state Connecting — it flips to Connected on its own once the server hands out the overlay IP). All fallible
    /// work (DNS, keys, TUN) happens OUTSIDE the state lock; the lock only swaps the session. A user Connect supersedes an armed auto-reconnect loop.</summary>
    public string? Connect(ConnectParams p)
    {
        int epoch;
        lock (_gate) { epoch = _stopEpoch; } // #414: captured BEFORE the disarm — a Disconnect/Shutdown landing from here on supersedes this build at the swap; a stop that landed earlier leaves this connect the later intent
        DisarmReconnectLoop("user connect");
        return ConnectCore(p, epoch, null); // user connect: no loop owner — only the epoch guards the swap
    }

    /// <param name="stopEpoch">#414: the stop epoch this build's caller captured — the swap refuses it once a Disconnect/Shutdown bumped <c>_stopEpoch</c> while the build was resolving.</param>
    /// <param name="reconnectOwner">#414: the armed loop's <c>_reconCts</c> when this is a reconnect attempt — the swap refuses it once the loop was disarmed or replaced, so a stopped loop never installs its session.</param>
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
                connectTarget = TargetString(fd);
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
            lock (_gate)
            {
                // #414: a stop that landed while this connect was being built (pre-resolve, TUN, node) — the epoch
                // DisconnectAsync/Shutdown bumped — or an armed loop this attempt no longer owns refuses the swap:
                // the loser path below disposes everything this attempt built, so nothing installs after the stop.
                superseded = _shutdownStarted || stopEpoch != _stopEpoch || (reconnectOwner is not null && !ReferenceEquals(_reconCts, reconnectOwner));
                if (superseded || _session is not null)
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
                    _session = session;
                    _sessionEpoch = _stopEpoch; // #414 FU1: the install epoch next to the session — ArmReconnect refuses a pump death of a session a later stop orphaned (the stop that orphans it always tears it down, so this never blocks a legitimate arm)
                    ExitNat = null; // #181: a new session supersedes the last one's exit-NAT outcome (a full-tunnel session carries none)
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
            ControlLinkReconnectAttempt = 0; // #339 F1: the scalar describes THIS session's link — LinkRestored never fires for a session torn down while its link is down, so a new session installs it at zero rather than inheriting the last outage's number
            State = TunnelState.Connecting;
            Status = $"connecting to {p.Host} (control :{p.TcpPort}, data udp :{p.UdpPort})…";
            AppLog.Info($"connect: profile '{p.ProfileLabel}' -> {p.Host} (control :{p.TcpPort}, data udp :{p.UdpPort})" +
                (!p.ExitNode ? $" · full tunnel · dns {dnsMode.ToWire()}" : "") +
                (p.Transport == DataTransport.Tcp ? " · tcp" : "") + // plan tcp-data-transport: the REQUESTED transport; "mesh up" reports the effective one once registered
                (string.IsNullOrEmpty(p.NetworkId) ? "" : $" · network '{p.NetworkId}'") +
                $" as {node.NodeIdHex}");
            FireStateChanged();
            SessionStarted?.Invoke(new SessionInfo(session.StartedUtc, p.ProfileLabel, p.Host, p.NetworkId, !p.ExitNode));
            _ = Task.Run(() => PumpAsync(session));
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
        var node = _session?.Node;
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
        var node = _session?.Node;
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
        DisarmReconnectLoop("user disconnect"); // no reconnect loop survives an intentional disconnect — silent, no further attempts
        Session? session;
        lock (_gate)
        {
            _stopEpoch++; // #414: record the stop where the session swap can see it — a ConnectCore build still resolving is refused there, and so is any armed loop's next attempt
            session = _session;
            if (session is null && _teardownInFlight is null)
            {
                // #414: nothing owns the state for this stop — no session and no teardown in flight (an in-flight owner writes Idle itself at its end) — so settle HERE instead of leaving a stopped engine on its last frame
                State = TunnelState.Idle;
                Status = "disconnected";
            }
        }

        if (session is null)
        {
            FireStateChanged(); // spec #349: an explicit disconnect with no live session STILL delivers the frame — the UI follows state via SSE, and this silent return left the hero frozen on a stale state
            return;
        }

        Status = "disconnecting…";
        FireStateChanged();
        session.Cts.Cancel();
        await TeardownAsync(session, "disconnected");
    }

    // Issue #241: the exit teardown's observable completion. ClientHost waits on it (bounded by a grace window)
    // BEFORE it final-flushes stats, disposes the app and detaches the log store — the route/DNS/leak-guard removal
    // happens inside TeardownAsync, and the old fire-and-forget raced the process exit, leaving the host
    // half-configured (stale DNS redirect, half-deleted rules, surviving Windows block).
    private readonly TaskCompletionSource _shutdownCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _shutdownStarted; // under _gate — Shutdown() starts the exit teardown at most once
    private TaskCompletionSource? _teardownInFlight; // under _gate — the single-flight owner's teardown signal while it runs, so a shutdown that finds no session still rides the teardown already in flight (issue #241)

    /// <summary>Completes when the teardown started by <see cref="Shutdown"/> finishes — already completed when the
    /// shutdown found neither a live session nor a teardown already in flight. Never faults: a best-effort teardown
    /// that failed is still finished. Stays incomplete until <see cref="Shutdown"/> is called.</summary>
    public Task ShutdownCompleted => _shutdownCompleted.Task;

    /// <summary>Blocks up to <paramref name="cap"/> for <see cref="ShutdownCompleted"/> and returns
    /// <see langword="false"/> when the cap elapses — the caller proceeds either way: a wedged teardown must
    /// never hang shutdown (issue #241). The signal is only ever completed successfully, so the wait never throws.</summary>
    public bool WaitForShutdownCompletion(TimeSpan cap) => _shutdownCompleted.Task.Wait(cap);

    /// <summary>Hard shutdown used at process exit: tears down whatever session exists, best effort, no await storms.
    /// The completion of that teardown is observable through <see cref="ShutdownCompleted"/>.</summary>
    public void Shutdown()
    {
        DisarmReconnectLoop("shutdown"); // no reconnect loop may outlive the process
        Session? session;
        lock (_gate)
        {
            if (_shutdownStarted)
            {
                return; // idempotent: the first call owns the teardown AND the completion signal — never a second teardown task
            }

            _stopEpoch++; // #414: record the stop — a ConnectCore build still resolving (or the loop's own attempt) is refused at the swap, so nothing installs after the process exit
            _shutdownStarted = true;
            // #619 F2: the DNS-gate thread's termination path — shutdown IS the engine's end of life, so the thread
            // must end with it instead of blocking on the queue gate forever. The flag rides the queue's own gate
            // (the thread reads it there); the pulse wakes an idle thread, which ends on the first drained-queue
            // pass — and an item enqueued after the signal (the exit teardown's own DNS steps race it) starts the
            // thread again through EnqueueDnsGateWork, runs it, and ends the same way: no item is ever dropped, and
            // the thread never outlives the engine. Lock order: this adds _gate → _dnsGateQueueGate only — nothing
            // takes _gate, _dnsGate or InstallLock while holding the queue gate, so the #415 order is not inverted.
            lock (_dnsGateQueueGate)
            {
                _dnsGateStopRequested = true;
                Monitor.Pulse(_dnsGateQueueGate);
            }

            session = _session;
            if (session is null)
            {
                if (_teardownInFlight is { } owner)
                {
                    // No session, but its teardown may still run: the owner clears _session BEFORE the kernel
                    // removals, so a stop racing a Disconnect finds the session gone while the route/DNS removal is
                    // mid-list — completing here would exit out from under it (issue #241). Ride the owner instead.
                    owner.Task.ContinueWith(static (_, s) => ((TaskCompletionSource)s!).TrySetResult(), _shutdownCompleted, TaskScheduler.Default);
                }
                else
                {
                    _shutdownCompleted.SetResult(); // nothing to tear down and nothing in flight — the signal is completed right here
                }

                return;
            }
        }

        session.Cts.Cancel();
        _ = Task.Run(() => TeardownOnExitAsync(session));
    }

    /// <summary>Runs the captured exit teardown and completes the completion signal whatever happens to the
    /// best-effort work (issue #241) — the waiters above must never hang on it.</summary>
    private async Task TeardownOnExitAsync(Session s)
    {
        try
        {
            await TeardownAsync(s, "stopped", logFinal: false);
        }
        finally
        {
            _shutdownCompleted.TrySetResult();
        }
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
        ControlLinkReconnectAttempt = 0; // #339: the ladder is history — a fresh outage starts numbering at 1 again
        LinkRestored?.Invoke(d);
    }

    /// <summary>#339: MeshNode's redial-attempt announcement — the scalar is stamped before the event so a host reading the property
    /// from its own thread never sees an attempt number the frame it is rendering cannot carry.</summary>
    private void ForwardControlLinkReconnecting(int attempt)
    {
        ControlLinkReconnectAttempt = attempt;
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
        lock (_gate)
        {
            s = _session;
        }

        if (s is null || !ReferenceEquals(s.Node, node))
        {
            return; // the node no longer owns a session — same guard as the DNS policy handler
        }

        AppLog.Info(announcement is null ? "update: the server publishes no client artifacts" : $"update announcement from the server: v{announcement.Version} ({announcement.Artifacts.Count} artifact(s))");
        UpdateChanged?.Invoke(announcement);
    }

    /// <summary>(Re)builds the session's local DNS resolver and its system-DNS redirection — desired state, not steps. The
    /// matrix (plan dns-two-mode-unification):
    /// <list type="bullet">
    /// <item><b>dns-forwarding</b> (full-tunnel sessions with a pinned provider): a <see cref="DnsServer.ForwardMode.Doh"/>
    /// resolver with NO plain upstreams — a provider failure is SERVFAIL, never a plaintext fallback — and the platform
    /// redirection installed unconditionally, so :53 never enters the TUN. When the exit-routing policy wishes observation,
    /// its answers also feed <c>s.Domains</c> (decision 4).</item>
    /// <item><b>system</b> (plan client-dns-system-mode): zone-only, never redirected, observation forced off — system DNS
    /// stays byte-identical to disconnected and the MeshNode never steers :53; ≥1 exit rule is reported inert. Also the
    /// effective mode of an exit-node session.</item>
    /// </list>
    /// A doh-mode resolver that cannot bind, or whose redirection cannot be installed after retries, degrades THIS session to
    /// system with a log line instead of leaving system DNS pointed at nothing. Best effort throughout: any failure logs
    /// and continues, never taking the tunnel down. A FAILED redirection install is not converged state — every later call
    /// retries it (in place with a short backoff first, then on each later apply) without rebuilding an already-healthy
    /// resolver, so one transient kernel fault at session start cannot leave system DNS unredirected for the whole session.
    /// An apply that leaves ≥1 exit rule unable to match anything says so plainly — once per apply — and stashes the reason
    /// on <see cref="DnsStatus"/> (plan windows-exit-rules-dns-observation): "the rules do nothing" is never the whole story.
    /// Called from the pump thread at session start and from <see cref="OnExitRoutingChanged"/>; <c>_dnsGate</c> serializes them.</summary>
    private void EnsureLocalDns(Session s)
    {
        lock (_dnsGate)
        {
            s.DnsInertLogged = false; // the "routing rules inert" line is once per APPLY: a degrade re-runs the matrix below, and a redirection install retries in place
            for (var pass = 0; pass < 2; pass++) // a degrade-to-system re-runs the matrix once with the session's new mode
            {
                if (!EnsureLocalDnsLocked(s))
                {
                    break;
                }
            }

            FireStateChanged(); // the UI surfaces the resolver port + status
        }
    }

    /// <summary>#619 item 2: runs ONE DNS-gate work item on the engine's dedicated DNS-gate thread and completes
    /// when it has run; false when the session was torn down by the time the item ran — the pump's contract with
    /// <see cref="RunInstallStep"/>, so a teardown landing mid-step still ends the pump with <c>return</c>. The work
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

    /// <summary>One pass of <see cref="EnsureLocalDns"/> (caller holds <c>_dnsGate</c>). True when it degraded the session to
    /// system mode and the matrix must be re-applied.</summary>
    private bool EnsureLocalDnsLocked(Session s)
    {
        if (s.Cts.IsCancellationRequested)
        {
            return false;
        }

        // An exit-node forwards other members' traffic out its physical NIC — it never full-tunnels itself, so domain
        // routing does not apply to its local flows and the resolver stays zone-only: stored rules, observation wishes
        // and the DNS mode are ALL ignored — observe/useDoh stay off, the resolver is forced zone-only and
        // wantRedirect follows from the kind. Observation follows the routing wish (#353 retired the observe-only
        // flag): an enabled domain row is the wish — empty candidates = byte-identical pick path. The doh
        // kind waits for DnsRoutingReady: nothing is redirected before routing exists.
        // Plan client-dns-system-mode: a 'system' session touches no DNS at all — observation is forced off (zone-only,
        // nothing redirected), while the routing wish still feeds the inert diagnosis below.
        // Observation (and with it the inert diagnosis) belongs to rule-applying
        // sessions only — plan full-tunnel-app-domain-rules: every full-tunnel session; RulesApply excludes the exit-node one.
        var wished = s.Params.RulesApply && ExitRouting is { ObservesDns: true }; // decision 11: an enabled domain row (#353 retired the flag)
        var systemMode = s.DnsMode == ClientDnsMode.System;
        var observe = wished && !systemMode;
        var useDoh = s.Params.RulesApply && s.DnsMode.IsForwarding() && s.DohProviders is { Count: > 0 } && s.DnsRoutingReady;
        var kind = useDoh ? ResolverKind.Doh : ResolverKind.ZoneOnly;
        var wantRedirect = kind != ResolverKind.ZoneOnly;
        // Plan windows-exit-rules-dns-observation (step 5): rules that can never match must not be silent. "Inert" = the
        // policy WISHES observation for ≥1 rule, yet this apply ends without a resolver that observes anything — zone-only
        // ('system', or a session whose doh resolver could not be built), a resolver that could not bind, or a redirecting
        // resolver nothing was redirected to.
        // Gated on DnsRoutingReady exactly like the doh kind above: until routing is up the resolver's shape is
        // provisional, and a provisional shape must not cry "inert" — the apply right after routing exists (still within
        // the same connect) is the one that decides.
        var rulesInert = wished && s.DnsRoutingReady && (ExitRouting?.Plan().HasDomainRows ?? false); // plan one-routing-table #283: domain rows are what DNS observation steers
        // Zone-only while rules want observation means either the user chose 'system' (nothing is forwarded by design), the
        // doh session degraded (the bind and install failures are discovered further down) or a redirection the install-time
        // self-test never saw was given up on — then the session carries that proof's own layer word (spec #312), so the
        // frame names the layer that failed instead of the bare mode.
        var inertReason = !rulesInert ? null
            : systemMode ? (s.DnsRedirectFailure is { } failed ? $"the system DNS redirection is not proven: {failed}" : SystemModeInertReason)
            : null;

        var resolverMatches = s.Dns is not null && s.DnsKind == kind;
        var redirectProven = s.DnsRedirectInstalled && s.DnsRedirectProven;
        if (resolverMatches && !(wantRedirect && !redirectProven))
        {
            // The steady state counts as an apply too: a rule that keeps not matching keeps being explained, once per apply.
            NoteObservationInert(s, rulesInert, inertReason);
            return false; // nothing to do — except a redirection that still needs installing or retrying after an earlier failure
        }

        // A system-DNS override — an interface/service DNS list has no per-server port: apps always ask <server>:53 — puts
        // the redirecting resolver on loopback:53. Windows does it through its adapters (plan
        // windows-exit-rules-dns-observation), macOS through the ACTIVE network service (spec #322); a busy :53 moves the
        // resolver down the platform's alias ladder, and an exhausted ladder fails the build below (a doh session then
        // degrades to system). Every other platform keeps LocalDnsPort. A test-requested ResolverBindPort wins so the
        // suite never binds :53 (0 means the OS assigns an ephemeral port).
        var systemResolverOverride = wantRedirect && _platform.DnsRedirectUsesSystemResolver; // #322: the platform points the OS resolver at us
        var overridePort = wantRedirect && ResolverBindPort == LocalDnsPort && (OperatingSystem.IsWindows() || systemResolverOverride);
        var dnsPort = overridePort
            ? (OperatingSystem.IsWindows() ? WinDnsOverride.OverridePort : MacDnsOverride.OverridePort)
            : ResolverBindPort;
        // Loopback :53 is commonly squatted (ICS svchost on 0.0.0.0:53, Win11's dnscache stub on 127.0.0.53:53, and on
        // macOS mDNSResponder owns 127.0.0.53) — plan windows-exit-rules-dns-observation + spec #322: a fallback chain
        // picks the address the resolver CAN actually hold, the resolver binds exactly that, and the override below points
        // the system at the same address instead of assuming 127.0.0.1. A test-injected selector exercises the identical
        // wiring at ResolverBindPort, so CI never touches netsh, port 53 or a real network service.
        var needBindSelect = wantRedirect && (ResolverBindSelector is not null || overridePort || systemResolverOverride);

        try
        {
            // The resolver is rebuilt only when it does not already match the desired shape — a pending redirection retry must
            // NOT tear down and rebind an otherwise-healthy resolver just to ask iptables again.
            if (!resolverMatches)
            {
                if (s.Dns is { } old) { try { old.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* best effort */ } s.Dns = null; s.Forwarder = null; }
                if (needBindSelect && s.DnsBindAddress is null)
                {
                    // Runs AFTER the old resolver is disposed (its socket must not falsify the probes) and INSIDE the try:
                    // a selection failure throws into the existing failure path below — doh ⇒ degrade to system. The
                    // selection survives on the Session: rebuilt resolvers reuse it (the alias, once added, is this
                    // session's address until teardown). macOS walks its own ladder (#322: no alias is created — 127/8 all
                    // reaches lo0 — so the pick is plain loopback or 127.0.0.2..9).
                    Func<int, WinResolverBind.Selection> selectBind = ResolverBindSelector
                        ?? (systemResolverOverride ? MacResolverBind.Select : WinResolverBind.Select);
                    var selection = selectBind(dnsPort);
                    s.DnsBindAddress = selection.Address;
                    s.DnsBindReuse = selection.ReuseAddress;
                    if (selection.IsMarkerAlias)
                    {
                        AppLog.Info($"dns: loopback :{dnsPort} is held by another service — the resolver took the marker alias {selection.Address}:{dnsPort} (system DNS will point at it; teardown removes the alias)");
                    }
                    else if (!selection.Address.Equals(IPAddress.Loopback))
                    {
                        AppLog.Info($"dns: loopback :{dnsPort} is held by another service — the resolver took {selection.Address}:{dnsPort} (the system DNS override will point at it)");
                    }
                }

                // The redirecting kind binds the chain's pick; zone-only never redirects and keeps plain loopback.
                var dnsBind = kind == ResolverKind.ZoneOnly ? IPAddress.Loopback : s.DnsBindAddress ?? IPAddress.Loopback;
                // plan resolver-self-name-nxdomain: the zone also answers THIS node's own name (the peer list never contains self) — read LIVE from the session, so an overlay-IP reassignment is reflected without a rebuild and there is no answer to lie about before registration. The lambda captures only s. Spec #639: the self seam also carries the node's /128 overlay IPv6 (the AAAA half of its own name).
                var directory = new MeshDeviceDirectory(() => s.Node.GetPeers(), () => (s.Node.RegisteredName, s.Node.OverlayIp, s.Node.OverlayIpv6));
                DnsServer dns;
                DnsForwarder? forwarder = null;
                if (kind == ResolverKind.Doh)
                {
                    // Plan dns-two-mode-unification + dns-doh-failover-cache: foreign names through the shared
                    // forwarder (cache + breaker; one provider this task, an ordered list from 05) — dns-forwarding escapes the
                    // full tunnel (Linux: SO_MARK; macOS/Windows: the provider host routes installed at routing setup).
                    // ForwardQueryAsync has nothing to fall back to: a whole-list failure is SERVFAIL, never plaintext :53 on the WAN.
                    Action<string> dohDiag = m => AppLog.Debug($"[dns] {m}");
                    forwarder = new DnsForwarder(
                        s.DohProviders!.Select(ps => new DnsForwarder.Provider(ps.Url, ps.Pins, ps.PlainEndpoint)).ToList(), dohDiag,
                        DohClientFactory is { } f ? (p, d) => p.Endpoint is { } ep
                            ? new PlainDnsClient(ep, TimeSpan.FromSeconds(5), retries: 1, useSocketMark: OperatingSystem.IsLinux(), d) // plain slot (plan dns-forwarding #135) — task 08 builds these states
                            : f(p.Entry, p.Pins ?? [], d)
                            : null);
                    try
                    {
                        dns = new DnsServer(directory, dnsPort, m => AppLog.Debug($"[dns] {m}"), DnsServer.ForwardMode.Doh, forwarder: forwarder, bind: dnsBind,
                            onForwardedAnswer: (name, ips, ttl) => { if (s.Params.RulesApply && ExitRouting is { ObservesDns: true }) { s.Domains?.Record(name, ips, ttl); } }, reuseAddress: s.DnsBindReuse); // decision 4: observation reads the live wish — no rebuild when it flips. Plan internet-filter #161 follow-up (#160 task 03): the wish is the COMBINED one — the resolver is armed for the filter's domain list too, and its answers must be recorded even with zero exit rules
                    }
                    catch { forwarder.Dispose(); throw; } // a failed bind must not leak the forwarder (the server owns it only once constructed)
                }
                else
                {
                    dns = new DnsServer(directory, dnsPort, m => AppLog.Debug($"[dns] {m}"), bind: IPAddress.Loopback);
                }

                dns.Start();
                s.Dns = dns;
                s.Forwarder = forwarder;
                s.DnsKind = kind;
                AppLog.Info(kind switch
                {
                    ResolverKind.Doh => $"local dns: udp {dnsBind}:{dns.Port} — *.idnet from the mesh, foreign names via DoH through {string.Join(", ", (s.DohProviders ?? []).Select(ps => ps.Host))} in order (straight out this machine's own connection; no plain-UDP fallback)" + (observe ? " · answers feed per-domain exit routing" : ""),
                    _ when systemMode => $"local dns: udp {dnsBind}:{dns.Port} — *.idnet from the mesh only, nothing points at it; system DNS untouched (mode system)",
                    _ => $"local dns: udp {dnsBind}:{dns.Port} — *.idnet from the mesh only (foreign names REFUSED, system DNS unchanged)",
                });
            }
        }
        catch (Exception ex)
        {
            try { if (s.Dns is { } d) { d.DisposeAsync().AsTask().GetAwaiter().GetResult(); } } catch { /* best effort */ }
            s.Dns = null; s.Forwarder = null;
            if (kind == ResolverKind.Doh)
            {
                RemoveRedirect(s, "dns: system DNS redirection removed (the DoH resolver is gone)");
                return DegradeToSystem(s, $"the DoH resolver could not bind {s.DnsBindAddress ?? IPAddress.Loopback}:{dnsPort} ({ex.Message})"); // always re-runs the matrix — the second pass reports the inert verdict for the state that actually ended up live
            }

            // The Windows bind-fallback chain itself threw on a session that is not a doh session: no resolver observes anything now.
            // The chain's own message names every candidate it tried, so quoting it is the whole diagnosis.
            inertReason = rulesInert ? $"the local resolver could not bind: {ex.Message}" : null;
            AppLog.Error($"local dns: could not apply the local DNS plumbing: {ex.Message} — continuing without it (the tunnel stays up)");
        }

        // The redirection follows the resolver's actual state, in reverse on teardown. Only installed while a live
        // DoH resolver exists to receive into; removed again when it goes away or the session ends. A failed install is
        // NOT converged: retry it here (bounded backoff — this method runs off the control path) and again on every later call, so
        // one transient kernel fault cannot leave system DNS unredirected for the whole session.
        if (wantRedirect && s.Dns is { } liveDns && !redirectProven)
        {
            const int maxAttempts = 3; // a kernel not ready yet (nft at boot) heals within seconds — cover that in place…
            Exception? lastError = null;
            var systemProofMissed = false; // #322: the system resolver did not reach us — a verdict, not a transient fault
            var redirectBrokenConfirmed = false; // #619 item 3: the miss count is at the threshold AND the direct probe confirmed dnsmasq does not forward — the only miss verdict that tears down
            for (var attempt = 1; attempt <= maxAttempts && !(s.DnsRedirectInstalled && s.DnsRedirectProven) && !s.Cts.IsCancellationRequested; attempt++)
            {
                try
                {
                    if (!s.DnsRedirectInstalled)
                    {
                        // #619 item 3: a proof miss retries the PROOF, not the install — reinstalling restarts dnsmasq
                        // (the destructive part the hysteresis exists to bound), so an already-installed redirection is
                        // only re-proved on the next attempt.
                        if (s.DohProviders?.Any(ps => ps.IsPlain) == true)
                        {
                            _platform.SetupDnsRedirectWithPlainEscape(liveDns.Port, s.DnsBindAddress); // mixed list (plan dns-forwarding #135): the plain-forwarder source-port escape (a pf rdr concern); macOS has no rdr left (#322) and takes the same service override
                        }
                        else
                        {
                            _platform.SetupDnsRedirect(liveDns.Port, s.DnsBindAddress);
                        }

                        s.DnsRedirectInstalled = true; // the platform took the change — whether anything REACHES the resolver is what the proof below decides (spec #312 / #322)
                    }

                    ProveRedirect(s, liveDns); // throws with the failing layer's own word when the resolver never counts a fresh query
                    ResetProofMisses(s); // #619 item 3: the resolver counted the probe — the consecutive-miss run ends
                    AppLog.Info(attempt > 1 ? $"dns: system DNS redirection installed on retry (attempt {attempt}) — an earlier attempt failed" : $"dns: system DNS redirected through the local DoH resolver ({s.DnsMode.ToWire()})");
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    systemProofMissed = s.DnsRedirectInstalled && _platform.DnsRedirectUsesSystemResolver; // installed, yet the OS resolver answered elsewhere
                }

                if ((s.DnsRedirectInstalled && s.DnsRedirectProven) || s.Cts.IsCancellationRequested)
                {
                    break; // installed and proven, or the session is going away
                }

                if (systemProofMissed)
                {
                    // #619 item 3 — proof hysteresis: the resolver may simply be stalled (the pool-starvation case
                    // this spec hardens against), and tearing the redirection down in that state buys 1–3 s of dead
                    // LAN DNS (the dnsmasq restart) plus an amplifying re-install/re-prove loop. The destructive
                    // teardown needs BOTH: the consecutive-miss count at/above the threshold AND the
                    // direct-to-resolver signature showing dnsmasq does not forward. Anything else retries the proof
                    // non-destructively (the next attempt re-proves without reinstalling); when the attempts run out
                    // the redirection stays up — the tail below must not degrade on a mere miss.
                    var misses = NoteProofMiss(s);
                    if (misses >= ProofMissDestructiveCount && RedirectBrokenSignature(s, liveDns))
                    {
                        redirectBrokenConfirmed = true;
                        break; // a confirmed-broken redirection — the destructive path below takes it from here
                    }
                }

                if (attempt < maxAttempts)
                {
                    AppLog.Warn($"dns: could not install system-DNS redirection (attempt {attempt} of {maxAttempts}): {lastError!.Message} — retrying in 2 s");
                    try { Task.Delay(TimeSpan.FromSeconds(2), s.Cts.Token).GetAwaiter().GetResult(); } catch (OperationCanceledException) { break; } // session torn down mid-retry — teardown owns the rest
                }
            }

            if (!(s.DnsRedirectInstalled && s.DnsRedirectProven) && !s.Cts.IsCancellationRequested)
            {
                if (kind == ResolverKind.Doh)
                {
                    if (redirectBrokenConfirmed)
                    {
                        // Spec #322, Approach §3 + #619 item 3: N consecutive misses AND the direct-to-resolver probe
                        // shows dnsmasq is not forwarding — the redirection is genuinely broken, so hand the service
                        // its previous servers back AT ONCE (the install's own reverse) and degrade the session with
                        // the layer word, exactly like a kernel redirection that was never translated.
                        var detail = lastError?.Message ?? "the system resolver did not reach the bound resolver";
                        RemoveRedirect(s, "dns: system DNS redirection removed (system DNS does not reach the session resolver)");
                        s.DnsRedirectFailure = $"{SystemDnsProofLayerWord} ({detail})"; // survives into the degraded frame's inert reason
                        return DegradeToSystem(s, $"{SystemDnsProofLayerWord} ({detail})");
                    }

                    if (systemProofMissed)
                    {
                        // #619 item 3: the hysteresis is not satisfied — the redirection stays up (LAN DNS keeps
                        // flowing through the resolver), the session keeps its mode, and the proof retries on the
                        // next apply (reconnect / routing change). The resolver-stalled case belongs to the hang
                        // watchdog, not to a teardown.
                        AppLog.Warn($"dns: system DNS proof still missing after {maxAttempts} attempts ({lastError?.Message}) — keeping the redirection installed and retrying the proof on the next apply (a miss alone is not a verdict; no teardown)");
                        return false;
                    }

                    s.DnsRedirectFailure = lastError!.Message; // the failing layer's own word survives into the degraded frame (spec #312 AC2) — a rule that was not proven is not observation
                    return DegradeToSystem(s, $"system DNS could not be redirected through the local resolver after {maxAttempts} attempts ({lastError.Message})"); // nothing points at the DoH resolver — system DNS is the working path; reconnect retries
                }
            }
        }
        else if (!wantRedirect)
        {
            RemoveRedirect(s, "dns: system DNS redirection removed (dns-forwarding is not active)");
        }

        NoteObservationInert(s, rulesInert, inertReason);
        return false;
    }

    /// <summary>The inert reason for a session in <see cref="ClientDnsMode.System"/> (plan client-dns-system-mode): the user
    /// chose to leave system DNS alone, so no answer is ever observed and per-domain rules cannot match.</summary>
    private const string SystemModeInertReason = "DNS mode 'system' — this machine's lookups are not forwarded or observed";

    /// <summary>Records one apply's observation-inert verdict (plan windows-exit-rules-dns-observation, step 5): stashes the
    /// reason for <see cref="DnsStatus"/> and says it plainly in the log — at most once per apply, so a three-attempt
    /// redirection retry or a degrade-and-re-run matrix never turns one fault into a wall of identical lines. A null reason
    /// (observation live, or no rule asked for it) clears the stash. Caller holds <c>_dnsGate</c>.</summary>
    private static void NoteObservationInert(Session s, bool rulesWantObservation, string? reason)
    {
        s.DnsInertReason = rulesWantObservation ? reason : null;
        if (s.DnsInertReason is not { } why || s.DnsInertLogged)
        {
            return;
        }

        s.DnsInertLogged = true;
        AppLog.Warn($"routing rules inert: DNS observation not running ({why}) — per-domain rows cannot match");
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

    /// <summary>Removes the session's system-DNS redirection when installed (caller holds <c>_dnsGate</c>; best effort).
    /// Also clears the Windows bind-fallback selection so a later rebuild re-runs the chain against the port's current
    /// owner (a killed run may have left the alias assigned; the next install either reuses it or picks another).</summary>
    private void RemoveRedirect(Session s, string logLine)
    {
        if (!s.DnsRedirectInstalled)
        {
            return;
        }

        try { _platform.TeardownDnsRedirect(); AppLog.Info(logLine); }
        catch (Exception ex) { AppLog.Warn($"dns: could not remove system-DNS redirection: {ex.Message} — cleanup-routing will retry"); }
        s.DnsRedirectInstalled = false;
        s.DnsRedirectProven = false;
        s.DnsBindAddress = null;
        s.DnsBindReuse = false;
        ResetProofMisses(s); // #619 item 3: the redirection is gone — the consecutive-miss run ends with it
    }

    /// <summary>The loopback stub macOS points ordinary lookups at (spec #312): the pf <c>rdr</c> must TRANSLATE a query
    /// arriving here into the session resolver — a rule that is merely loaded proves nothing, which is the whole issue.</summary>
    private static readonly IPEndPoint LoopbackStubEndpoint = new(IPAddress.Parse("127.0.0.53"), 53);

    /// <summary>How long the self-test waits for the session resolver to COUNT the fresh query (spec #312, Approach §1.4:
    /// ~1 s).</summary>
    private static readonly TimeSpan LoopbackProbeBudget = TimeSpan.FromSeconds(1);

    /// <summary>Whether this install must be proved by a live loopback query (spec #312). Only macOS redirects through the
    /// loopback pf anchor, and only its real adapter is a <see cref="IClientDiagnostics"/> host that still cannot read its
    /// own redirect mapping (<see cref="IClientDiagnostics.DnsRedirectProbe"/> answers null there — pf's maps are not
    /// readable), so the behavioural proof is the only evidence macOS can have. Windows reads its adapter lists, Linux its
    /// nft chain and Android answers on the tunnel fd — those keep their own proofs (the install itself). The sender seam
    /// arms the proof on any host, so no test double has to pass for macOS and the suite never dials the host's stub.
    /// <para/>Spec #322: the real macOS host no longer takes this path at all — its redirect is a system-resolver override
    /// (<see cref="ProveSystemDnsRedirect"/>), and <see cref="IClientPlatform.DnsRedirectUsesSystemResolver"/> decides first.</summary>
    private bool ProvesLoopbackRedirect => LoopbackProbeSender is not null || (OperatingSystem.IsMacOS() && _platform is IClientDiagnostics && !_platform.DnsRedirectUsesSystemResolver);

    /// <summary>The layer word a failed system-path proof is recorded with (spec #322, Approach §3): quoted verbatim on the
    /// degraded frame and in the log, so the reader knows it is the OS→resolver hop that is missing — not the install.</summary>
    private const string SystemDnsProofLayerWord = "system DNS does not reach the session resolver";

    // ---- #619 item 3: system-path proof hysteresis ----------------------------------------------------------

    /// <summary>Consecutive system-path proof misses that, together with the direct-to-resolver signature, authorize
    /// the destructive RemoveRedirect + dnsmasq restart. Below this a miss retries the proof non-destructively — the
    /// amplifying loop (miss → tear down → dnsmasq restart → dead LAN DNS → re-prove → miss) is what this bounds.</summary>
    internal const int ProofMissDestructiveCount = 3;

    /// <summary>The window consecutive proof misses accumulate in: a miss more than this far from the window's first
    /// miss starts a new one (the count resets to 1).</summary>
    internal static readonly TimeSpan ProofMissWindow = TimeSpan.FromSeconds(60);

    /// <summary>Records one system-path proof miss — consecutive misses accumulate inside <see cref="ProofMissWindow"/>
    /// (a wider gap resets the count to 1) — and returns the count after this miss. Only the DNS-gate thread touches
    /// the session's miss state (every write rides <c>_dnsGate</c>).</summary>
    private static int NoteProofMiss(Session s)
    {
        var now = DateTime.UtcNow;
        if (s.DnsProofMissWindowStartUtc is not { } start || now - start > ProofMissWindow)
        {
            s.DnsProofMissWindowStartUtc = now;
            s.DnsProofMissCount = 1;
        }
        else
        {
            s.DnsProofMissCount++;
        }

        return s.DnsProofMissCount;
    }

    /// <summary>Clears the miss hysteresis — a proof that reached the resolver, or a redirection that went away, ends
    /// the consecutive-miss run. Caller holds <c>_dnsGate</c>.</summary>
    private static void ResetProofMisses(Session s)
    {
        s.DnsProofMissCount = 0;
        s.DnsProofMissWindowStartUtc = null;
    }

    /// <summary>How long the signature probe waits for the resolver to count the fresh query (#619 item 3: short —
    /// the query goes straight to the resolver's own bind, with no OS resolver and no dnsmasq in the path).</summary>
    private static readonly TimeSpan DirectProbeBudget = TimeSpan.FromSeconds(1);

    /// <summary>Test seam for the hysteresis signature probe (#619 item 3): the sender that puts one fresh query
    /// STRAIGHT on the session resolver's own bind — production keeps it null and sends a real datagram (the same
    /// posture as <see cref="LoopbackProbeSender"/>); a scripted sender that counts nothing is the "resolver
    /// stalled" case the signature must read as false. See <see cref="RedirectBrokenSignature"/>.</summary>
    internal Func<IPEndPoint, string, CancellationToken, Task>? DirectProbeSender { get; set; }

    /// <summary>#619 item 3's failure signature: is dnsmasq (the OS path) failing to forward WHILE the resolver
    /// itself is fine? One fresh <c>idnet-probe-&lt;16 hex&gt;.idnet</c> query goes STRAIGHT to the session resolver's
    /// own bind — bypassing dnsmasq and the OS resolver entirely; when the resolver counts it within
    /// <see cref="DirectProbeBudget"/>, the resolver is alive and the proof miss is the redirection's fault — the
    /// destructive RemoveRedirect + dnsmasq restart is authorized (once the miss count is at/above
    /// <see cref="ProofMissDestructiveCount"/>). When the resolver does not count it either, the resolver ITSELF is
    /// stalled — tearing the redirection down would not help (the hang watchdog owns that case), so the signature is
    /// false and the proof retries non-destructively. Caller holds <c>_dnsGate</c> — the DNS-gate thread, where the
    /// blocking poll below is the intended posture (it never runs on a pool thread).</summary>
    private bool RedirectBrokenSignature(Session s, DnsServer liveDns)
    {
        var before = liveDns.Counters.Queries;
        var name = $"idnet-probe-{Guid.NewGuid().ToString("N")[..16]}.idnet";
        try
        {
            var endpoint = new IPEndPoint(s.DnsBindAddress ?? IPAddress.Loopback, liveDns.Port);
            (DirectProbeSender ?? SendDirectProbeAsync)(endpoint, name, s.Cts.Token).GetAwaiter().GetResult(); // the DNS-gate thread — blocking here is the point
            var deadline = DateTime.UtcNow + DirectProbeBudget;
            while (liveDns.Counters.Queries == before)
            {
                s.Cts.Token.ThrowIfCancellationRequested();
                if (DateTime.UtcNow >= deadline)
                {
                    return false; // the resolver did not count it either — its own stall, not the redirection's fault
                }

                Thread.Sleep(25); // the DNS-gate thread, not the pool — the same posture as the system proof's poll
            }

            return true; // the resolver answered the direct probe: dnsmasq (or the OS path) is what is not forwarding
        }
        catch (Exception e)
        {
            AppLog.Debug($"dns: proof-hysteresis signature probe failed ({e.Message}) — reading it as the resolver's own stall (no teardown)");
            return false;
        }
    }

    /// <summary>The production sender of <see cref="RedirectBrokenSignature"/>: one A-query datagram from a fresh
    /// ephemeral UDP port straight to the resolver's own bind. Nothing is awaited — the resolver's counter is the
    /// evidence, and the resolver may answer this socket or stay silent.</summary>
    private static async Task SendDirectProbeAsync(IPEndPoint resolver, string name, CancellationToken ct)
    {
        using var udp = new System.Net.Sockets.UdpClient(resolver.AddressFamily);
        var id = (ushort)Random.Shared.Next(1, ushort.MaxValue);
        await udp.SendAsync(DnsWire.BuildQuery(id, name, DnsWire.TypeA), resolver, ct).ConfigureAwait(false);
    }

    /// <summary>How long the system-path self-test waits for the session resolver to COUNT the fresh query (spec #322,
    /// Approach §3: bounded and short — the query has to leave the OS cache and reach us, which takes milliseconds).</summary>
    private static readonly TimeSpan SystemDnsProbeBudget = TimeSpan.FromSeconds(2);

    /// <summary>How long one fresh probe query gets before the next one is issued (spec #495: a transient restart window
    /// after the platform re-applies its resolver list must not fail the whole proof).</summary>
    private static readonly TimeSpan SystemDnsProbeAttemptWindow = TimeSpan.FromMilliseconds(250);

    /// <summary>Proves the install the way THIS platform's redirect actually works: a system-resolver override is proven by
    /// a query through the OS's own resolver (spec #322), every kernel redirection by #312's loopback-stub dial (or by the
    /// install itself where the platform can read its own state back). Caller holds <c>_dnsGate</c>.</summary>
    private void ProveRedirect(Session s, DnsServer liveDns)
    {
        if (_platform.DnsRedirectUsesSystemResolver)
        {
            ProveSystemDnsRedirect(s, liveDns);
            return;
        }

        ProveLoopbackRedirect(s, liveDns);
    }

    /// <summary>Proves a system-resolver override THROUGH the system resolver (spec #322, Approach §3 — the macOS form,
    /// replacing #312's loopback dial there): fresh <c>idnet-probe-&lt;16 hex&gt;.idnet</c> queries (spec #495: inside the
    /// resolver's own zone, which every forwarding resolver must forward, rather than <c>.invalid</c>, which OpenWrt's
    /// stock dnsmasq answers locally without forwarding) resolved by the OS's own resolver (<see cref="System.Net.Dns"/>,
    /// never this process's socket) must raise <see cref="DnsServer.Counters.Queries"/> within
    /// <see cref="SystemDnsProbeBudget"/>. Each fresh name gets a <see cref="SystemDnsProbeAttemptWindow"/> before the next
    /// one is issued, so a transient restart window cannot fail the proof. A counter, not a successful answer: NXDOMAIN,
    /// REFUSED and a forwarded answer all count. A miss throws with <see cref="SystemDnsProofLayerWord"/>, which the
    /// caller restores the previous servers and degrades on. Sets <see cref="Session.DnsRedirectProven"/> on success.
    /// Caller holds <c>_dnsGate</c>.</summary>
    private void ProveSystemDnsRedirect(Session s, DnsServer liveDns)
    {
        var before = liveDns.Counters.Queries;
        var deadline = DateTime.UtcNow + SystemDnsProbeBudget;
        var name = "";
        try
        {
            while (true)
            {
                s.Cts.Token.ThrowIfCancellationRequested(); // the session is going away — do not hold the gate for the rest of the budget
                var now = DateTime.UtcNow;
                if (now > deadline)
                {
                    throw new TimeoutException($"the session resolver never counted the query within {SystemDnsProbeBudget.TotalSeconds:0.#} s");
                }

                name = $"idnet-probe-{Guid.NewGuid().ToString("N")[..16]}.idnet"; // fresh every attempt: no cache may answer for us
                var attemptWindow = deadline - now < SystemDnsProbeAttemptWindow ? deadline - now : SystemDnsProbeAttemptWindow;
                var attemptDeadline = now + attemptWindow;
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(s.Cts.Token);
                if (SystemDnsProbeAttemptTimer is { } armAttemptTimer)
                {
                    armAttemptTimer(attemptCts, attemptWindow);
                }
                else
                {
                    attemptCts.CancelAfter(attemptWindow);
                }
                // Bounded twice: the OS lookup itself (a wedged resolver must not park the gate past the attempt window)
                // and the counter poll below. A failing lookup is not a failure of the proof — the resolver's counter is the evidence.
                Task? lookup = null;
                try { lookup = (SystemDnsProbeSender ?? SendSystemProbeAsync)(name, attemptCts.Token); }
                catch (OperationCanceledException) when (s.Cts.IsCancellationRequested) { throw; }
                catch { /* the counter decides; the next fresh name covers a transient failure */ }
                if (lookup is not null)
                {
                    // A lookup the attempt window abandons must not surface an unobserved fault later.
                    _ = lookup.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    var completed = false;
                    try { completed = lookup.Wait(attemptWindow); }
                    catch (AggregateException) { completed = true; /* NXDOMAIN / refused / no resolver — the counter decides */ }
                    catch (OperationCanceledException) { completed = true; /* the per-attempt or session window closed */ }
                    if (!completed)
                    {
                        attemptCts.Cancel(); // disposal alone removes the timer without signalling the abandoned lookup
                    }
                }

                while (liveDns.Counters.Queries == before)
                {
                    s.Cts.Token.ThrowIfCancellationRequested();
                    if (DateTime.UtcNow >= attemptDeadline)
                    {
                        break; // this fresh name was not counted — try another one within the budget
                    }

                    Thread.Sleep(25); // the DNS gate's thread, not the control plane — the install already blocks here
                }

                if (liveDns.Counters.Queries != before)
                {
                    break; // the session resolver counted the probe
                }
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{SystemDnsProofLayerWord} — a fresh {name} resolved through the system resolver did not reach {liveDns.Port}'s resolver ({ex.Message})", ex);
        }

        s.DnsRedirectProven = true;
    }

    /// <summary>The production sender of <see cref="ProveSystemDnsRedirect"/>: the OS resolver, not this process's socket —
    /// <see cref="System.Net.Dns.GetHostAddressesAsync(string, CancellationToken)"/> is what mDNSResponder answers on macOS. Any answer or failure is
    /// irrelevant: a REFUSED/NXDOMAIN reply still proves the query arrived, and the resolver's counter is the proof.</summary>
    private static async Task SendSystemProbeAsync(string name, CancellationToken ct)
    {
        try { await System.Net.Dns.GetHostAddressesAsync(name, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; } // the per-attempt window or the session closing cancelled the lookup — the caller re-issues a fresh probe and its guard owns the session token
        catch { /* the counter decides; a resolution failure is not a wiring failure */ }
    }

    /// <summary>Proves the installed redirection behaviourally (spec #312, Approach §1.4): one UDP query for a fresh
    /// <c>idnet-probe-&lt;16 hex&gt;.invalid</c> name leaves an ephemeral source port for the OS stub
    /// (<c>127.0.0.53:53</c>) and the session resolver must COUNT it within <see cref="LoopbackProbeBudget"/> — a counter,
    /// not a successful forward (an NXDOMAIN answer or a forwarded one both count). A miss throws with the
    /// <c>loopback redirect inert (self-test not seen)</c> word, which the caller degrades on exactly like a failed install.
    /// Sets <see cref="Session.DnsRedirectProven"/> on success; platforms that prove their redirect another way get it
    /// immediately. Caller holds <c>_dnsGate</c>.</summary>
    private void ProveLoopbackRedirect(Session s, DnsServer liveDns)
    {
        if (!ProvesLoopbackRedirect)
        {
            s.DnsRedirectProven = true; // an install this platform can read back itself (Linux nft / Windows adapters) is its own proof
            return;
        }

        var before = liveDns.Counters.Queries;
        var name = $"idnet-probe-{Guid.NewGuid().ToString("N")[..16]}.invalid"; // fresh per attempt: a cached answer must not answer for us
        try
        {
            (LoopbackProbeSender ?? SendLoopbackProbeAsync)(LoopbackStubEndpoint, name, s.Cts.Token).GetAwaiter().GetResult();
            var deadline = DateTime.UtcNow + LoopbackProbeBudget;
            while (liveDns.Counters.Queries == before)
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException($"the session resolver never counted the query within {LoopbackProbeBudget.TotalSeconds:0.#} s");
                }

                Thread.Sleep(25); // the DNS gate's thread, not the control plane — the install retries already block here
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"loopback redirect inert (self-test not seen) — a fresh query to {LoopbackStubEndpoint} did not reach the session resolver ({ex.Message})", ex);
        }

        s.DnsRedirectProven = true;
    }

    /// <summary>The production sender of <see cref="ProveLoopbackRedirect"/>: one A-query datagram from a fresh ephemeral UDP
    /// port (a sticky source port can be answered from a cache). Nothing is awaited — the proof is the resolver's counter,
    /// and the stub may answer this socket or stay silent.</summary>
    private static async Task SendLoopbackProbeAsync(IPEndPoint stub, string name, CancellationToken ct)
    {
        using var udp = new System.Net.Sockets.UdpClient(stub.AddressFamily);
        var id = (ushort)Random.Shared.Next(1, ushort.MaxValue);
        await udp.SendAsync(DnsWire.BuildQuery(id, name, DnsWire.TypeA), stub, ct).ConfigureAwait(false);
    }

    /// <summary>Flips THIS session to system DNS (plan dns-two-mode-unification): logs why, drops the provider routes (handing
    /// their IPs back to the local-exit router) and asks the caller to re-run the matrix. Caller holds <c>_dnsGate</c>.</summary>
    private bool DegradeToSystem(Session s, string why)
    {
        if (!s.DnsMode.IsForwarding())
        {
            return false; // system: nothing to degrade from
        }

        AppLog.Warn($"dns: {s.DnsMode.ToWire()} unavailable — {why}; this session falls back to system DNS (names resolve as ordinary tunnel traffic, nothing is redirected). Reconnect to retry.");
        s.DnsMode = ClientDnsMode.System;
        if (s.ProviderRoutes is { } r)
        {
            s.ProviderRoutes = null;
            try { r.Dispose(); } catch { /* best effort */ }
            try { s.LocalExit?.Apply(); } catch (Exception e) { AppLog.Warn($"local-exit: re-apply after the DNS degrade failed: {e.Message}"); }
        }
        return true;
    }

    /// <summary>Provider pin refresh for a doh-mode session (plan client-dns-modes, decision 2): every
    /// <see cref="DohRepinInterval"/>, re-resolve the provider's own hostname OVER DoH through the current pin — platform-neutral,
    /// no escaping UDP socket, never through system DNS (which points at us). A failure keeps the last good pin.</summary>
    private async Task RepinLoopAsync(Session s, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(DohRepinInterval, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            if (!s.DnsMode.IsForwarding())
            {
                return; // degraded — nothing pinned any more
            }

            if (s.DohProviders is not { Count: > 0 } providers || s.Forwarder is not { } fwd)
            {
                continue;              // resolver between rebuilds — try again next round
            }

            // Re-pin every provider INDEPENDENTLY (plan dns-doh-failover-cache): a provider whose host is dead keeps
            // its last good pins while the others move on. Each host is re-resolved OVER DoH — first through its own
            // provider (never through system DNS, which points at us), and only when that dial is dead through
            // another provider's working one.
            foreach (var ps in providers.ToArray())
            {
                if (ps.IsPlain)
                {
                    continue; // plan dns-forwarding #135: a plain entry's pin IS its endpoint — there is no host to re-resolve and nothing to re-dial
                }

                IReadOnlyList<IPAddress>? fresh = null;
                var own = fwd.ProviderClient(ps.Url);
                if (own is not null)
                {
                    try { fresh = await own.ResolveAddressesAsync(ps.Host, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                    catch (Exception e) { AppLog.Warn($"dns: DoH provider {ps.Host} re-pin through itself failed ({e.Message}) — trying the other providers"); }
                }

                if (fresh is null)
                {
                    foreach (var other in providers)
                    {
                        if (other == ps || fwd.ProviderClient(other.Url) is not { } client)
                        {
                            continue;
                        }

                        try { fresh = await client.ResolveAddressesAsync(ps.Host, ct).ConfigureAwait(false); }
                        catch (OperationCanceledException) { return; }
                        catch (Exception) { fresh = null; }
                        if (fresh is not null)
                        {
                            AppLog.Info($"dns: re-pinned {ps.Host} through provider {other.Host} (its own dial was dead)");
                            break;
                        }
                    }
                }

                if (fresh is null) { AppLog.Warn($"dns: DoH provider re-pin got no answer for {ps.Host} — keeping {string.Join(", ", ps.Pins)}"); continue; }
                ApplyDohPins(s, ps, fresh);
            }
        }
    }

    /// <summary>Installs a new pin for ONE provider: routes first (old ones out, the local-exit router releases any
    /// route of its own for the new IPs, then ours in), then the provider's client — so no new connection ever goes to
    /// an unrouted address. The route set is the union over all providers (07 moves to per-provider owners).</summary>
    private void ApplyDohPins(Session s, DohProviderState ps, IReadOnlyList<IPAddress> pins)
    {
        lock (_dnsGate)
        {
            if (s.Cts.IsCancellationRequested || !s.DnsMode.IsForwarding() || pins.Count == 0)
            {
                return;
            }

            var cur = ps.Pins;
            if (cur.Length == pins.Count && cur.All(pins.Contains))
            {
                return; // unchanged — keep the warm pool
            }

            ps.Pins = [.. pins];
            if (s.ProviderRoutes is { } r)
            {
                r.SetPins([.. (s.DohProviders ?? []).Select(p2 => (p2.Url, (IReadOnlyList<IPAddress>)p2.Pins))]);
                try { s.LocalExit?.Apply(); } catch (Exception e) { AppLog.Warn($"local-exit: re-apply after the DoH re-pin failed: {e.Message}"); }
                r.Apply();
            }
            s.Forwarder?.UpdatePinnedAddresses(ps.Url, ps.Pins);
            AppLog.Info($"dns: DoH provider {ps.Host} re-pinned to {string.Join(", ", ps.Pins)}");
            FireStateChanged();
        }
    }

    /// <summary>The session log's transport token (plan tcp-data-transport), read once registered: nothing for plain udp,
    /// <c> · tcp</c> when the data-link transport is in effect, and the fallback note when tcp was asked for but the
    /// server advertised no data-link (the node then runs on udp).</summary>
    internal static string TransportToken(DataTransport requested, DataTransport active) =>
        requested != DataTransport.Tcp ? "" : active == DataTransport.Tcp ? " · tcp" : " · tcp→udp (server lacks data-link)";

    /// <summary>#415: runs ONE pump setup step under the session's <see cref="Session.InstallLock"/> — the same lock
    /// <see cref="TeardownAsync"/>'s single-flight entry takes. The step runs only while the session is not torn down
    /// and not cancelled: a teardown that lands mid-setup waits for the step in progress (it holds the lock), and every
    /// later step sees the flip here and is skipped — so nothing installs after the removals and the Connected frame
    /// can never follow the Idle one. False = the session was torn down before this step could run: the pump ends with
    /// <c>return</c> and its finally rides the owner's teardown.</summary>
    private static bool RunInstallStep(Session s, Action step)
    {
        lock (s.InstallLock)
        {
            if (s.TornDown || s.Cts.IsCancellationRequested)
            {
                return false;
            }

            step();
            return true;
        }
    }

    /// <summary>Issue #662: the one sentence naming the inert-app-rows posture — a platform whose
    /// <see cref="IClientPlatform.AppLocalUnsupported"/> is set cannot steer an app's OWN connections under the
    /// "this device" target (per-app pinning fires only inside the mesh walk, and nothing routes an app's flows into
    /// the LOCAL base), so an <c>app → node</c> row steers only what a domain or ip rule already carves into the
    /// tunnel. BOTH surfaces speak it verbatim: this engine's connect-time Warn and GET /api/routing's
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

    private async Task PumpAsync(Session s)
    {
        var ct = s.Cts.Token;
        try
        {
            var startTask = Task.Run(() => s.Node.StartAsync(ct), ct);
            WatchForTunnelDeath(s, ct); // plan auto-reconnect: a pump exit that is not our own teardown re-establishes the session

            // Registration can fail for many reasons (dropped handshake, server silence, socket error): surface the REAL one —
            // previously this task's fault went unobserved and every failure looked like a generic overlay-IP timeout.
            var ipWait = NetConfig.WaitForOverlayIpAsync(() => s.Node.OverlayIp, TimeSpan.FromSeconds(15));
            if (await Task.WhenAny(startTask, ipWait) == startTask && !ct.IsCancellationRequested && startTask.IsFaulted)
            {
                var reason = FailureReason(startTask); // null when the fault was our own cancellation — a graceful stop, not an error
                if (reason is not null) { await FailConnectAsync(s, RootCause(startTask), reason); return; }
            }

            var ip = ct.IsCancellationRequested ? null : await ipWait;
            if (ct.IsCancellationRequested)
            {
                return;
            }

            if (ip is null)
            {
                // Registration still hanging at the deadline — same family as register silence: no exception exists to classify, so it is transient by definition.
                await FailConnectAsync(s, null, "timed out waiting for an overlay IP from the server (check the client against the server's web ui — revoked or unknown clients are refused)");
                return;
            }

            // #415: every step below runs under the session's install lock (see RunInstallStep) — a teardown that
            // lands mid-setup waits for the step in progress, and every later step sees the torn-down session and
            // skips: nothing installs after the removals, and Connected is published as one of the steps.
            if (!RunInstallStep(s, () =>
            {
                _platform.ConfigureInterface(s.Tun.Name, ip, s.Node.OverlaySubnet, s.Node.OverlayIpv6, s.Node.OverlaySubnetIpv6); // spec #639: the v6 address + /48 route ride the same step (null against an old server)
                s.ConfiguredIp = ip;
                s.ConfiguredIpv6 = s.Node.OverlayIpv6;
            }))
            {
                return;
            }

            AppLog.Info($"mesh up: {s.Tun.Name} = {ip}/{NetConfig.Prefix(s.Node.OverlaySubnet)} (server v{s.Node.ServerVersion ?? "?"})" + TransportToken(s.Params.Transport, s.Node.ActiveTransport));

            if (!RunInstallStep(s, () =>
            {
                if (s.Params.ExitNode)
                {
                    try
                    {
                        _platform.SetupExitNodeNat();
                        ExitNat = new ExitNatOutcome(true, null); // #181: /api/state exitNat — the NAT truth beside the role, not log-only
                        AppLog.Info($"exit-node ON: this device advertises internet exit; forwarding + NAT for {IdNet.Core.Net.ExitNode.OverlaySpace} enabled");
                    }
                    catch (Exception ex)
                    {
                        ExitNat = new ExitNatOutcome(false, ex.Message); // #181: degraded NAT stays visible (banner/doctor) while the session keeps its role
                        AppLog.Error($"exit-node: NAT/forwarding setup failed: {ex.Message} (needs root/CAP_NET_ADMIN — exit egress will not work until fixed)");
                    }
                }
            }))
            {
                return;
            }

            var peers = s.Node.GetPeers();
            AppLog.Info(peers.Count == 0 ? "connected devices: none yet" : $"connected devices ({peers.Count}): " +
                string.Join(", ", peers.Select(x => $"{(string.IsNullOrEmpty(x.Name) ? x.NodeIdHex[..Math.Min(8, x.NodeIdHex.Length)] : x.Name)} {x.OverlayIp}")));

            if (!RunInstallStep(s, () =>
            {
                if (!s.Params.ExitNode) // an exit-node forwards other members' packets out its physical NIC; a default route via this TUN would capture those forwarded packets and loop them back into the mesh (its own PickExitPeer) instead of letting NAT send them out
                {
                    // Plan local-exit-node: effective default "local" → everything exits directly unless carved per-destination into the tunnel.
                    // Plan full-tunnel-app-domain-rules: every full-tunnel session may run LOCAL-default — only when the unmatched target
                    // is explicitly this device (a missing default is auto = TUN-default).
                    // #347: read off the FROZEN target the session was created with (the same snapshot the node's tail and the router
                    // replay) — never the live policy default, which a save landing in the connect-establishment window could move.
                    var wantLocalBase = s.Params.RulesApply && s.ConnectTarget == Gateway.Local;
                    var localTarget = wantLocalBase; // plan macos-app-groups: the effective default at connect, for app mode's router
                    if (s.AppMode)
                    {
                        wantLocalBase = false; // plan macos-app-groups: app mode always runs the TUN base — direct verdicts are reflected per flow
                    }
                    else if (wantLocalBase && _platform.LocalExitUnsupported is { } noLe)
                    {
                        // Never dead-end this host's internet because the OS lacks per-destination routing: the full-tunnel base stays.
                        // A per-app tunnel session (Android) honours "this device" by restricting the tunnel to the selected apps instead.
                        if (s.Params.AppsOnlyVpn)
                        {
                            AppLog.Info("local exit: unmatched traffic of non-selected apps goes direct (per-app tunnel)");
                        }
                        else
                        {
                            AppLog.Warn($"local exit node not supported on {_platform.Name}: {noLe} — falling back to full tunnel");
                        }

                        wantLocalBase = false;
                    }

                    try
                    {
                        if (wantLocalBase)
                        {
                            _platform.SetupLocalExitBase(s.Routing);
                        }
                        else
                        {
                            _platform.SetupFullTunnel(s.Routing);
                        }

                        AppLog.Info(s.AppMode
                            ? "full-tunnel ON (app mode): default route via the tunnel — direct verdicts leave through this device per flow"
                            : wantLocalBase
                            ? "local exit node ON: default route stays on the physical interface — only domains routed to a mesh node enter the tunnel"
                            : s.Node.HasGateway
                                ? "full-tunnel ON: default route via exit gateway"
                                : "full-tunnel armed, but no exit node advertised yet — internet stays down until one joins");
                        if (s.Params.LocalSubnets is { Count: > 0 } ls)
                        {
                            AppLog.Info($"local subnet bypass: {string.Join(", ", ls)}");
                        }

                        // Issue #662: the LOCAL base on a platform without app mode — the apps' OWN connections never
                        // reach the tunnel (per-app pinning fires only inside the mesh walk, and nothing routes an app's
                        // flows into this base), so an enabled `app → gateway` row steers nothing of the app's traffic.
                        // ONE Warn naming the posture at the session start — the same sentence GET /api/routing answers
                        // as `appRowsInertReason`. No line under any other posture: app mode, a node target, the
                        // unsupported fallback above or no enabled app rows at all.
                        if (wantLocalBase && _platform.AppLocalUnsupported is not null && HasEnabledAppGatewayRow(ExitRouting))
                        {
                            AppLog.Warn(AppRowsInertSentence(_platform.Name));
                        }

                        // Plan dns-two-mode-unification (decision 7): the DoH provider routes — created BEFORE the local-exit
                        // router so its exclusion set is live from its first apply. Dns-forwarding needs host routes only where the
                        // socket cannot escape by itself (macOS/Windows); Linux needs none (SO_MARK). Installed here — after
                        // routing setup, before the resolver goes live.
                        if (s.DnsMode == ClientDnsMode.DnsForwarding && s.DohProviders is { Count: > 0 } provs && !SocketMarkEscapes)
                        {
                            // One route owner covering EVERY provider host for now (07 turns this into per-provider
                            // instances; the leak-guard union already sees the same set).
                            s.ProviderRoutes = new DohProviderRoutes(_platform,
                                DohProviderRoutesStatePath ?? ConfigPaths.File(DohProviderRoutes.StateFileName), m => AppLog.Debug($"dns: {m}"));
                            s.ProviderRoutes.SetPins([.. provs.Select(ps => (ps.Url, (IReadOnlyList<IPAddress>)ps.Pins))]);
                        }

                        // Plan local-exit-node: the per-destination router takes over from here. It re-applies itself on every map change and policy hot-reload (the rows stay hot; the default slot is frozen at connect — #347); created only where the platform can do it (the fallback above already ruled out unsupported ones).
                        // Plan route-mode-selector: and only for a rule-applying session (plan full-tunnel-app-domain-rules: every full-tunnel one).
                        if (s.Params.RulesApply && _platform.LocalExitUnsupported is null)
                        {
                            s.LocalExit = new LocalExitRouter(_platform, () => ExitRouting, s.Domains!, () => s.Node.PreferredGatewayNodeId, m => AppLog.Debug($"local-exit: {m}"), LocalExitStatePath ?? ConfigPaths.File("local-exit-routes.json"), s.AppMode ? localTarget : wantLocalBase,
                                excluded: ip => s.ProviderRoutes?.Owns(ip) == true, // plan client-dns-modes: pinned provider IPs belong to the provider routes — never both owners on one route
                                missingDefault: null, // plan full-tunnel-app-domain-rules: a missing default is auto (TUN-default) — the same reading wantLocalBase used above
                                noCarveOuts: s.AppMode, // plan macos-app-groups: app mode tracks the effective default only — the node decides per flow
                                connectDefault: s.ConnectTarget); // #347: the frozen default slot — a hot reload moves the rows, never this
                        }

                        if (s.AppMode)
                        {
                            InstallAppDirect(s);
                        }

                        try { s.LocalExit?.Apply(); } catch (Exception e) { AppLog.Warn($"local-exit: initial apply failed: {e.Message} — the next observation change retries"); } // idempotent; a failure here must not kill an otherwise-good connect
                        s.ProviderRoutes?.Apply(); // never throws — a failed add is logged and retried on the next re-pin / base switch
                        s.DirectRoutes?.Apply(); // plan lan-direct #178: the tunnel route exists now — retry adds that were refused before setup (never throws)
                    }
                    catch (Exception ex)
                    {
                        _platform.TeardownFullTunnel(s.Routing); // converges both bases: removes the global rule and flushes table 200 / the /1s
                        // Plan service-start-cleanup-drain #148: this is the guard-armed / no-tunnel-default posture (the leak guard was
                        // armed at the connect press and stands by design) — the line must name the actionable remedy, not just the fact.
                        AppLog.Error($"could not enable {(wantLocalBase ? "local exit node" : "full-tunnel")} routing: {ex.Message} (the tunnel stays up without it — only mesh traffic is routed; routing debris a killed run left may be why — drain it with the client's cleanup-routing command and reconnect)");
                    }
                }
            }))
            {
                return;
            }

            // #415 (d) as #619 item 2 reshaped it: the DNS bring-up is still one gated step, but it no longer takes
            // _dnsGate inside the install lock — the step runs on the dedicated DNS-gate thread, where EnsureLocalDns
            // takes _dnsGate itself (the work manages its own acquisition exactly as before) and the pump's give-up
            // test is RunDnsGateStepAsync's post-run check that the session is neither torn down nor cancelled.
            // #619 item 2: the blocking install/proof half runs on the dedicated DNS-gate thread (RunDnsGateStepAsync
            // awaits it) — the pump holds no lock and occupies no pool thread while it runs.
            if (!RunInstallStep(s, () => { s.DnsRoutingReady = true; })) // plan client-dns-modes: routing + provider routes exist — the doh resolver and its redirection may go live now
            {
                return;
            }

            if (!await RunDnsGateStepAsync(s, () =>
            {
                EnsureLocalDns(s);
                if (s.DnsMode.IsForwarding()) // an exit-node session's effective mode is ALWAYS system (no provider pin exists), so the re-pin loop below can never start for it
                {
                    _ = Task.Run(() => RepinLoopAsync(s, ct)); // decision 2: periodic provider re-pin over DoH (ends with the session or a degrade)
                }
            }))
            {
                return;
            }

            // #415 (e): the Connected publication is one of the gated steps — a torn-down session never publishes
            // Connected; the frame itself fires AFTER the lock is released, so its handlers never run under the
            // install lock and the Connected frame can never follow the teardown's Idle one.
            if (!RunInstallStep(s, () =>
            {
                _reconAttempts = 0; // plan auto-reconnect: only a session that reached Connected resets the re-establishment budget — sessions that die before this cannot mint fresh windows
                State = TunnelState.Connected;
                Status = $"connected — {ip}";
            }))
            {
                return;
            }

            FireStateChanged();

            // A server restart resets its IP allocation counter: on (re)register the node may get a NEW overlay IP
            // while the kernel interface still holds the old one. Watch for reassignment and reconfigure. Spec #639:
            // the /128 overlay IPv6 is watched beside it — a restart re-sequences both, and the interface must follow.
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { break; }
                var cur = s.Node.OverlayIp;
                var cur6 = s.Node.OverlayIpv6;
                if (cur is null || (cur.Equals(s.ConfiguredIp) && Equals(cur6, s.ConfiguredIpv6)))
                {
                    continue;
                }

                try
                {
                    // #415 (f): the reconfigure is one of the gated steps — a teardown that lands here waits for the
                    // step in progress, and a step that finds the session torn down ends the pump (its finally then
                    // rides the owner's teardown).
                    if (!RunInstallStep(s, () =>
                    {
                        _platform.ConfigureInterface(s.Tun.Name, cur, s.Node.OverlaySubnet, cur6, s.Node.OverlaySubnetIpv6);
                        s.ConfiguredIp = cur;
                        s.ConfiguredIpv6 = cur6;
                        if (s.AppDirectInstalled && _platform is IAppLocalEgress ale)
                        {
                            try { ale.InstallAppDirect(s.Routing); } // plan macos-app-groups: the reflection block matches the overlay source — follow the new one
                            catch (Exception e)
                            {
                                s.Node.LocalEgress = null;
                                s.AppDirectInstalled = false;
                                ale.RemoveAppDirect();
                                AppLog.Error($"app mode: could not re-install the direct-traffic reflection for {cur}: {e.Message} — direct verdicts now go through the tunnel");
                            }
                        }
                    }))
                    {
                        return;
                    }

                    AppLog.Info($"overlay IP reassigned: {s.Tun.Name} = {cur}/{NetConfig.Prefix(s.Node.OverlaySubnet)}");

                    if (State == TunnelState.Connected) { Status = $"connected — {cur}"; FireStateChanged(); }
                }
                catch (Exception e) { AppLog.Warn($"could not apply new overlay IP {cur}: {e.Message}"); }
            }

            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException) { /* graceful disconnect/shutdown */ }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                AppLog.Error($"{ex}");
                await FailConnectAsync(s, ex, ex.Message); // same classification as the registration-fault path — no silent failure route left in Engine
                return;
            }
        }
        finally
        {
            if (ct.IsCancellationRequested)
            {
                await TeardownAsync(s, "disconnected", logFinal: false);
            }
        }
    }

    /// <summary>The real registration/connect failure from a faulted StartAsync task — its root exception's message, so the
    /// status line says WHY (rejection reason, server silence, socket error) instead of a generic timeout. Null when every inner
    /// exception was our own cancellation.</summary>
    private static string? FailureReason(Task startTask) =>
        startTask.Exception?.Flatten().InnerExceptions.FirstOrDefault(e => e is not OperationCanceledException)?.Message;

    /// <summary>The root exception of a faulted StartAsync task — the first inner that is not our own cancellation, mirroring
    /// <see cref="FailureReason"/> which keeps only its message. Null when every inner was a cancellation.</summary>
    private static Exception? RootCause(Task startTask) =>
        startTask.Exception?.Flatten().InnerExceptions.FirstOrDefault(e => e is not OperationCanceledException);

    /// <summary>Fires the typed connect-failure outcome and then runs today's FailAsync unchanged — status line wording stays
    /// byte-identical; classification rides along as additive metadata only.</summary>
    private async Task FailConnectAsync(Session s, Exception? rootCause, string reasonText)
    {
        ConnectFailed?.Invoke(new ConnectFailureInfo(reasonText, IsFatalConnectFailure(rootCause)));
        await FailAsync(s, reasonText);
    }

    /// <summary>The one fatal class: the server refused our handshake (<see cref="HandshakeRejectedException"/> — it closed right
    /// after m1: unknown/revoked client or an outdated server key in the config). Nothing about the network can change that until the
    /// config is replaced. Everything else is a transient blip worth retrying while desire stands: register silence (TimeoutException),
    /// socket/DNS errors around dial/write/read (SocketException / IOException / resolve failures) and any other unexpected fault.</summary>
    private static bool IsFatalConnectFailure(Exception? e) => e is HandshakeRejectedException;

    /// <summary>Registration/connect failure: tear everything down and surface the error in the status line.</summary>
    private async Task FailAsync(Session s, string message)
    {
        AppLog.Error($"connect failed: {message}");
        s.Cts.Cancel();
        await TeardownAsync(s, $"error: {message}");
    }

    // ---- in-session auto-reconnect (plan auto-reconnect) ----------------------------------------------

    /// <summary>Watches a session's TUN pump for an exit that is NOT our own cancellation — the tunnel-died signal. StartAsync assigns Node.TunPump only after registration completes, so poll briefly until it exists; if registration fails first this watch simply exits with the session's teardown.</summary>
    private void WatchForTunnelDeath(Session s, CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested && s.Node.TunPump is null)
                {
                    await Task.Delay(50, ct).ConfigureAwait(false); // StartAsync assigns the pump right after registration
                }

                var pump = s.Node.TunPump; if (pump is null || ct.IsCancellationRequested)
                {
                    return;
                }

                try { await pump.ConfigureAwait(false); }
                catch (OperationCanceledException) { /* intentional teardown */ return; }
                catch (Exception e) // an unlogged fault here is undiagnosable: "tun pump exited" must say WHY the read loop died
                {
                    var why = e.InnerException is { } i ? $"{e.GetType().Name}: {e.Message} — inner: {i.GetType().Name}: {i.Message}" : $"{e.GetType().Name}: {e.Message}";
                    AppLog.Warn($"tun pump exited unexpectedly: {why}"); // a dead read loop means the tunnel died either way — re-establish below
                }
            }
            catch (OperationCanceledException) { return; } // session torn down while waiting for registration to finish

            if (!s.Cts.IsCancellationRequested && IsCurrentSession(s))
            {
                ArmReconnect("tun pump exited");
            }
        });
    }

    /// <summary>True when this session is still THE active one — a stale pump exit from an already-superseded session must not re-arm with its old params.</summary>
    private bool IsCurrentSession(Session s)
    {
        lock (_gate)
        {
            return ReferenceEquals(_session, s);
        }
    }

    /// <summary>Arms the bounded re-establishment loop. Captures the dying session's immutable ConnectParams under _gate before any teardown; each attempt tears down what remains and reconnects from scratch.</summary>
    private void ArmReconnect(string reason)
    {
        ConnectParams? single = null; CancellationTokenSource cts; int epoch;
        lock (_gate)
        {
            if (_reconCts is not null)
            {
                return; // already armed — idempotent
            }

            var cur = _session;
            single = cur?.Params;
            if (single is null) { AppLog.Warn($"reconnect: tunnel died ({reason}) but no active session to re-establish — not arming"); return; }
            if (_sessionEpoch != _stopEpoch) { AppLog.Warn($"reconnect: tunnel died ({reason}) but a stop landed since this session was installed — not arming"); return; } // #414 FU1: that stop orphaned this session — arming here would carry the post-stop epoch and the attempt would install a session after it (the residual revival path: a pump death between DisconnectAsync's disarm and its teardown clearing _session)
            cts = new CancellationTokenSource(); _reconCts = cts;
            epoch = _stopEpoch; // #414: captured together with the owner token — the swap refuses the attempt once a stop landed since the arm
        }
        _reconAttempts = 0; // one budget per failure sequence (reset only by a Connected state that held, or on arm for the next sequence)
        AppLog.Warn($"tunnel lost mid-session ({reason}) — auto-reconnecting (up to {MeshNode.MaxReconnectAttempts} attempts)");
        State = TunnelState.Connecting; Status = "reconnecting…"; FireStateChanged();
        _ = Task.Run(() => ReconnectAsync(cts, single, epoch));
    }

    /// <summary>The bounded re-establishment loop: tear down what remains of the dead session (stats end reason "tunnel lost" keeps stats.json honest), reconnect with the captured params, and wait for it to actually reach Connected — Connect() returns as soon as the pump exists, so a registration failure only surfaces 15 s later inside PumpAsync. Exhaustion → Idle + visible error; cancellation (user intent) → silent exit, and a stopped engine settles to Idle.</summary>
    private async Task ReconnectAsync(CancellationTokenSource cts, ConnectParams single, int stopEpoch)
    {
        var ct = cts.Token;
        try
        {
            while (!ct.IsCancellationRequested && _reconAttempts < MeshNode.MaxReconnectAttempts)
            {
                await TeardownCurrentAsync("tunnel lost").ConfigureAwait(false); // clean slate (no-op when already down — a failed attempt's own FailAsync tears it down)
                if (ct.IsCancellationRequested) { return; } // #414: a stop landed while the teardown ran — build nothing; the finally settles the stopped engine

                State = TunnelState.Connecting;
                Status = $"reconnecting… (attempt {_reconAttempts + 1}/{MeshNode.MaxReconnectAttempts})";
                FireStateChanged();

                string? err = ConnectCore(single, stopEpoch, cts); // #414: the swap refuses this attempt once a stop superseded the epoch or disarmed/replaced the loop
                if (err is not null) { AppLog.Warn($"reconnect attempt {_reconAttempts + 1} failed: {err}"); _reconAttempts++; }
                else if (!await AwaitSessionSettledAsync(ct).ConfigureAwait(false)) { AppLog.Warn($"reconnect attempt {_reconAttempts + 1} did not reach a connected session (registration failure or teardown)"); _reconAttempts++; }
                else if (CurrentTunDead()) { AppLog.Warn($"reconnect attempt {_reconAttempts + 1} reached Connected but its TUN pump is already dead — retrying"); _reconAttempts++; }
                else
                {
                    return; // live and Connected with a living data plane — its own pump watch re-arms on the next death, budget already reset there
                }

                if (ct.IsCancellationRequested)
                {
                    return;   // user Stop/Connect landed mid-attempt: no further attempts, silent exit
                }

                try { await Task.Delay(MeshNode.ReconnectBackoff(_reconAttempts), ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            }

            if (ct.IsCancellationRequested)
            {
                return; // user intent — silent exit
            }

            State = TunnelState.Idle;
            Status = $"error: reconnect failed after {MeshNode.MaxReconnectAttempts} attempts — press Connect";
            FireStateChanged();
        }
        finally
        {
            bool ownedIt; bool settleIdle = false;
            lock (_gate)
            {
                ownedIt = ReferenceEquals(_reconCts, cts);
                if (ownedIt)
                {
                    _reconCts = null;
                }
                else if (ct.IsCancellationRequested && _session is null && _teardownInFlight is null)
                {
                    // #414: the loop ended by a stop (disarmed by Disconnect/Shutdown/a user connect) and nothing else
                    // owns the state now — settle Idle HERE, whether or not it still owned the slot: a stopped loop must
                    // never leave the UI on "reconnecting… (attempt n/10)".
                    State = TunnelState.Idle;
                    Status = "disconnected";
                    settleIdle = true;
                }
            }

            if (ownedIt || settleIdle)
            {
                FireStateChanged(); // plan startup-connect-self-heal: loop end is itself news for host layers — on budget exhaustion they take over HERE. The earlier Idle transition fired while AutoReconnectActive was still set, so their wake-up stood down then and must be woken again now that it has cleared; a superseded exit fires nothing new — except the #414 settle above, which is exactly the news a stopped engine needs
            }
        }
    }

    /// <summary>Waits for a freshly started session to either reach Connected or die. Connect() returns as soon as the pump task exists — registration failures surface 15 s later inside PumpAsync, so an auto-reconnect attempt cannot be judged by its return value alone.</summary>
    private async Task<bool> AwaitSessionSettledAsync(CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(40); // > the pump's 15 s overlay-IP wait + margin for interface setup
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (State == TunnelState.Connected)
            {
                return true;   // live session — its own pump watch re-arms on the next death
            }

            bool gone = false; lock (_gate)
            {
                gone = _session is null;  // teardown ran before Connected: registration failure, or a user disconnect racing us (which also cancels ct)
            }

            if (gone || State == TunnelState.Idle)
            {
                return false;
            }

            try { await Task.Delay(250, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return false; }
        }
        return State == TunnelState.Connected; // timeout: judge by current state — a session stuck in Connecting past the deadline is not one we can count on
    }

    /// <summary>True when the live session's TUN pump has already faulted. Closes the arm race where a pump death lands while this loop is mid-attempt and ArmReconnect swallows it, leaving "Connected" with a dead data plane.</summary>
    private bool CurrentTunDead()
    {
        Session? s; lock (_gate)
        {
            s = _session;
        }

        return State == TunnelState.Connected && (s?.Node.TunPump is null || s.Node.TunPump.IsCompleted);
    }

    /// <summary>Tears down whatever session is currently active, with an end reason that keeps stats.json honest (plan auto-reconnect risk note). No-op when idle.</summary>
    private async Task TeardownCurrentAsync(string reason)
    {
        Session? session;
        lock (_gate) { session = _session; }
        if (session is not null && !session.TornDown)
        {
            await TeardownAsync(session, reason).ConfigureAwait(false);
        }
    }

    /// <summary>Cancels an armed reconnect loop. Called on user Connect/Disconnect and Shutdown — no reconnect loop survives intentional teardown.</summary>
    private void DisarmReconnectLoop(string why)
    {
        CancellationTokenSource? cts; lock (_gate) { if (_reconCts is null) { return; } cts = _reconCts; _reconCts = null; }
        AppLog.Info($"auto-reconnect loop stopped ({why})");
        try { cts.Cancel(); } catch (ObjectDisposedException) { /* already gone */ }
    }

    /// <summary>App mode's direct-traffic sink (plan macos-app-groups, re-designed by issue #19): once the TUN base is up, the
    /// platform starts its userspace termination machinery (macOS: the <c>MacLocalRelay</c> over its raw-BPF WAN egress — no pf
    /// rule is installed any more — and its flow resolver starts answering <c>local</c>) and only then is
    /// <see cref="IAppLocalEgress.Reflect"/> wired as the node's <see cref="MeshNode.LocalEgress"/>, because a direct verdict
    /// handed to a session without the running relay has no egress and is dropped. A failure never takes the session down: it is
    /// logged, the half-installed plumbing is removed, and the sink stays unwired, so local verdicts fall through to the
    /// tunnel's pick.</summary>
    private void InstallAppDirect(Session s)
    {
        var egress = (IAppLocalEgress)_platform; // AppModeFor checked it
        try
        {
            egress.InstallAppDirect(s.Routing);
        }
        catch (Exception ex)
        {
            egress.RemoveAppDirect(); // best effort by contract: switch the resolver back, drop any half-installed block
            AppLog.Error($"app mode: could not install the direct-traffic reflection: {ex.Message} (the session stays up — direct verdicts go through the tunnel until the next connect)");
            return;
        }

        s.Node.LocalEgress = egress.Reflect;
        s.AppDirectInstalled = true;
        var target = EffectiveDefault(s.Node.PreferredGatewayNodeId) switch
        {
            null => "auto",
            Gateway.Local => "this device",
            _ => "node",
        };
        AppLog.Info($"app mode: direct traffic is reflected through pf (target {target})");
    }

    private async Task TeardownAsync(Session s, string finalStatus, bool logFinal = true)
    {
        // Issue #241: single-flight teardown. The first caller OWNS the kernel work (TornDown keeps its meaning
        // for the many "is this session still live" checks); every later caller waits for the owner to FINISH
        // instead of returning at once — Shutdown()'s captured teardown can lose that race to the pump's finally
        // (Cts.Cancel wakes it), and the shutdown completion signal is only honest if it rides the owner.
        // #415: the flip happens under the session's install lock — the same lock every pump setup step takes —
        // so a teardown that lands mid-setup waits for the step in progress before it removes anything, and every
        // later step sees the flip (or the cancelled CTS) and skips. Nothing else locks the session object.
        Task? inFlight = null;
        TaskCompletionSource? ownerSignal = null;
        lock (s.InstallLock)
        {
            if (s.TornDown)
            {
                inFlight = s.TeardownCompleted!; // set with TornDown under this lock — an owner always exists
            }
            else
            {
                s.TornDown = true;
                ownerSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                s.TeardownCompleted = ownerSignal.Task;
            }
        }

        if (ownerSignal is not null)
        {
            lock (_gate)
            {
                _teardownInFlight = ownerSignal; // published under _gate BEFORE _session is cleared below: a Shutdown() that finds no session always finds the running teardown instead (issue #241)
            }
        }

        if (inFlight is not null)
        {
            await inFlight.ConfigureAwait(false);
            return;
        }

        var routing = s.Routing; // captured before the session fields are cleared — the platform needs the server/overlay IPs
        try
        {
            lock (_gate)
            {
                if (ReferenceEquals(_session, s))
                {
                    _session = null;
                }
            }
            // Session stats BEFORE the node dies: the counters are final and the node object is still ours.
            SessionEnded?.Invoke(new SessionEndInfo(finalStatus, s.Node.GetTrafficStats()));
            try
            {
                s.Cts.Cancel();
                // #619 item 2: the removal runs on the engine's dedicated DNS-gate thread and is AWAITED, not blocked
                // on — TeardownDnsRedirect is a synchronous platform call (uci + a dnsmasq restart on OpenWrt: seconds)
                // and must not occupy this thread. An in-flight re-apply (OnExitRoutingChanged -> EnsureLocalDns) must
                // not rebuild the resolver or reinstall the redirection after teardown — and both removals happen here
                // so they cannot race a re-apply (the gate thread runs queued items in order, after any re-apply that
                // was queued first). The cancellation above is what makes a racing EnsureLocalDns bail out.
                await RunDnsGateStepAsync(s, () =>
                {
                    lock (_dnsGate)
                    {
                        if (s.Dns is { } dns) { try { dns.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* best effort */ } s.Dns = null; }
                        s.Forwarder = null; // disposed with its DnsServer above
                        if (s.DnsRedirectInstalled)
                        {
                            try { _platform.TeardownDnsRedirect(); AppLog.Info("dns: system DNS redirection removed"); }
                            catch { /* best effort — cleanup-routing retries on the next start */ }
                            s.DnsRedirectInstalled = false;
                            s.DnsRedirectProven = false;
                            s.DnsBindAddress = null;
                            s.DnsBindReuse = false;
                        }
                        if (s.DirectRoutes is { } dr2) { s.DirectRoutes = null; try { dr2.Dispose(); } catch { /* best effort — cleanup-routing reads its state file */ } } // plan lan-direct #178: direct escape routes go with the session
                        if (s.ProviderRoutes is { } pr) { s.ProviderRoutes = null; try { pr.Dispose(); } catch { /* best effort — cleanup-routing reads its state file */ } } // plan client-dns-modes: provider routes go with the resolver, before the global routing flush
                    }
                }).ConfigureAwait(false);
                if (s.AppMode && _platform is IAppLocalEgress appEgress)
                {
                    s.Node.LocalEgress = null; // plan macos-app-groups: stop reflecting before the block goes
                    s.AppDirectInstalled = false;
                    try { appEgress.RemoveAppDirect(); } catch { /* best effort by contract — cleanup-routing covers a leftover */ }
                }

                try { s.LocalExit?.Dispose(); s.LocalExit = null; } catch { /* already gone */ } // per-destination routes go BEFORE the global rule/table flush (plan local-exit-node) — and it unsubscribes from the map first, so a racing Record cannot re-apply mid-teardown

                try { s.Domains?.Dispose(); } catch { /* already gone */ } // per-session IP→domain map (plan exit-node-domain-rules)
                _platform.TeardownFullTunnel(routing); // idempotent + best-effort on the platform side — removes whatever global rule this session's mode installed
                if (s.Params.ExitNode)
                {
                    _platform.TeardownExitNodeNat(); // #247: the exit role's NAT leaves with the session — best-effort + idempotent by contract, and a role-on re-converges through SetupExitNodeNat
                }
                try
                {
                    s.Node.LinkLost -= ForwardLinkLost;
                    s.Node.LinkRestored -= ForwardLinkRestored;
                    s.Node.ControlLinkReconnectAttempt -= ForwardControlLinkReconnecting; // #339: method group — equal delegates, unsubscribes cleanly
                    s.Node.ControlLinkReconnectFailed -= ForwardControlLinkReconnectFailed; // #379: method group — equal delegates, unsubscribes cleanly
                    if (s.UpdateHandler is { } uh)
                    {
                        s.Node.UpdateChanged -= uh; // plan client-auto-update: same exact-delegate rule as the DNS policy handler
                    }
                }
                catch { /* never subscribed */ }
                ControlLinkReconnectAttempt = 0; // #339 F1: a session dying with its link down never raises LinkRestored — the attempt number goes with the session, not just with a restore
                await s.Node.DisposeAsync();
            }
            catch (Exception e) { AppLog.Warn($"teardown: {e.Message}"); }
            try { s.Tun.Dispose(); } catch { /* best effort */ }

            State = TunnelState.Idle;
            Status = finalStatus;
            if (logFinal)
            {
                AppLog.Info(finalStatus);
            }

            FireStateChanged();
            await Task.CompletedTask;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_teardownInFlight, ownerSignal))
                {
                    _teardownInFlight = null; // the owner is done (or completing) — nothing left for a later shutdown to ride
                }
            }

            ownerSignal!.TrySetResult(); // the owner ALWAYS completes — late callers (and the shutdown signal) must never hang on it
        }
    }

    private void FireStateChanged() => StateChanged?.Invoke();
}
