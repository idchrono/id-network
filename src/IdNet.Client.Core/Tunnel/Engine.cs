using System.Diagnostics;
using System.IO;
using IdNet.Client;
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
/// CLI's <c>up</c> takes. <see cref="Psk"/> is raw bytes; hex parsing/validation happens at the profile/API layer.
/// The server still delivers the mesh DNS endpoint at registration (plan server-controlled-dns); <see cref="DnsMode"/> only
/// decides where THIS client's foreign-name lookups go (plan client-dns-modes). Its default here is
/// <see cref="ClientDnsMode.Gateway"/> — the pre-feature path — so callers that never choose keep today's behavior; the
/// desktop app passes the machine's routing-settings choice (Routing → DNS), whose own default is direct DoH.
/// <see cref="ClientDnsMode.System"/> (plan client-dns-system-mode) leaves system DNS entirely alone: no pin, no redirect,
/// no :53 steering.</summary>
public sealed record ConnectParams(
    string ProfileLabel, string Host, int TcpPort, int UdpPort, byte[] Psk,
    string NodeKeyHex, string NetworkId, string? DeviceName,
    bool Stealth, bool ExitNode = false,
    IReadOnlyList<string>? LocalSubnets = null,
    // Plan exit-node-lan-access: the LAN CIDRs this device can reach on its physical interfaces — advertised in Register only while
    // the exit role is active (the node gates it), so peers route per-subnet to us. Captured at connect like LocalSubnets; a settings
    // change takes effect on the next (re)connect/re-registration (v1).
    IReadOnlyList<string>? AdvertisedLanSubnets = null,
    string? PreferredExitNodeId = null,
    // Gateway DNS (plan gateway-doh-dns): the exit role serves mesh DNS on <overlay IP>:53 with DoH egress when this is
    // set AND port 53 proves bindable before registration; MeshDohUrl overrides the configured provider endpoint.
    bool ServeMeshDns = false, string? MeshDohUrl = null,
    // Client DNS egress (plan client-dns-modes): the machine's routing-settings mode and DoH provider (preset name or URL; null = Cloudflare).
    // System (plan client-dns-system-mode) = don't touch system DNS: the provider is ignored, nothing is pinned, redirected or steered.
    // Ignored for an exit-node session (it never full-tunnels itself — decision 6).
    ClientDnsMode DnsMode = ClientDnsMode.Gateway, string? DohProvider = null,
    // Plan mesh-only-mode: zero host footprint mode — joins the mesh and makes peers reachable by their overlay IPs ONLY:
    // no default route, no per-destination carve-ins, no system-DNS redirection. Stored exit-routing values (rules,
    // observation wishes, advertised subnets, DoH provider routes) are ignored, exactly like an exit-node session ignores
    // them for its own flows. The combination with ExitNode is refused at connect — nothing is installed before the refusal.
    bool MeshOnly = false,
    // Plan tcp-data-transport: the data-plane transport. Tcp carries every frame over one TCP data-link to the server
    // (relay-only); against a server without data-links the node silently runs on UDP (MeshNode.ActiveTransport).
    DataTransport Transport = DataTransport.Udp);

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
        public DnsServer? Dns;    // local resolver (plan server-controlled-dns) on loopback <see cref="LocalDnsPort"/>, stopped before the node
        public GatewayDns? GwDns;  // exit-node mesh DNS service (plan gateway-doh-dns) bound to <overlay IP>:53, stopped with the session
        public bool GwDnsEnabled;   // what registration advertised: port-53 pre-check passed for this session's params
        public DnsEndpoint? DnsEp; // the policy endpoint the resolver is currently configured for (hot-swap marker)
        public Action<DnsEndpoint?>? DnsPolicyHandler; // the exact DnsPolicyChanged delegate — unsubscribed on teardown
        public Action? SubnetRoutesHandler; // plan exit-node-lan-access: the exact AdvertisedSubnetRoutesChanged delegate — unsubscribed on teardown
        public Action<UpdateAnnouncement?>? UpdateHandler; // plan client-auto-update: the exact UpdateChanged delegate — unsubscribed on teardown
        public required DateTime StartedUtc;
        public IPAddress? ConfiguredIp;
        public bool TornDown; // TeardownAsync can be reached twice (error path + finally); only the first counts

        // Per-domain exit routing (plan exit-node-domain-rules): the session's IP→domain observation, the upstreams its
        // forwarding resolver asks when rules are active, and whether this session installed the system-DNS redirection.
        public IpDomainMap? Domains;
        /// <summary>The capture registry's disk mirror for one-shot CLI readers (plan exit-node-domain-capture): debounced ≤1 write/s while resolving, final flush at teardown.</summary>
        public DomainCaptureLog? Capture;
        public IReadOnlyList<IPEndPoint>? DnsUpstreams;
        public ResolverKind DnsKind;       // what the CURRENT local resolver is built as (hot-swap marker)
        public bool DnsRedirectInstalled;

        /// <summary>The Windows bind-fallback selection (plan windows-exit-rules-dns-observation): the loopback address
        /// this session's redirecting resolver actually holds — plain 127.0.0.1, or a 127.0.0.5x marker alias added via
        /// netsh — and whether its socket carries SO_REUSEADDR (WinResolverBind's step 2; DnsServer must bind the same
        /// way or the real bind fails where the probe succeeded). Rebuilt resolvers reuse the selection; it is cleared
        /// whenever the redirection goes away, so a later rebuild re-runs the chain against the port's current owner.
        /// Null off-Windows (kernel redirections match on port, not address) and until the chain runs.</summary>
        public IPAddress? DnsBindAddress;
        public bool DnsBindReuse;

        /// <summary>Why this session's per-domain exit rules cannot match (plan windows-exit-rules-dns-observation): the
        /// reason the once-per-apply "exit-rules inert" line quoted, stashed so <see cref="DnsStatus"/> carries the same
        /// words to the API/UI. Null while observation runs, and null whenever no rule asked for it (a zone-only resolver
        /// is then the intended state, not a fault). <see cref="DnsInertLogged"/> is the once-per-apply guard: an apply
        /// that degrades and re-runs the matrix, or retries a redirection install three times, still says it exactly once.</summary>
        public string? DnsInertReason;
        public bool DnsInertLogged;

        // Client DNS egress (plan client-dns-modes): the EFFECTIVE mode (starts as the profile's, degrades to Gateway for this
        // session only when pre-resolution, the resolver bind or the redirection fails), the provider endpoint, the provider
        // addresses pinned at connect (recursion guard — never resolved through our own resolver) and their route owner.
        public ClientDnsMode DnsMode;
        public string? DohUrl;
        public IReadOnlyList<IPAddress>? DohPins;
        public DohClient? Doh;              // the current resolver's DoH client (owned + disposed by s.Dns) — stats + re-pin
        public DohProviderRoutes? ProviderRoutes;
        public bool DnsRoutingReady;        // routing is set up and upstreams captured: the doh/forwarding kinds may go live (the registration seed fires earlier)

        /// <summary>The per-destination local-exit router (plan local-exit-node): owns this session's bypass/into-tunnel routes. Disposed before TeardownFullTunnel.</summary>
        public LocalExitRouter? LocalExit;

        /// <summary>What the platform needs to install or remove this session's routing.</summary>
        public TunnelRouting Routing => new(Tun.Name, ServerIp, ConfiguredIp, Params.LocalSubnets);
    }

    /// <summary>What the session's loopback resolver is built as: zone-only (foreign names REFUSED), forwarding to the captured
    /// plain upstreams (gateway-mode observation), or DoH (plan client-dns-modes — no plain upstreams, SERVFAIL on failure).</summary>
    internal enum ResolverKind { ZoneOnly, Forwarding, Doh }

    private readonly object _gate = new();
    private readonly object _dnsGate = new(); // serializes local-resolver (re)builds: pump thread vs DnsPolicyChanged hot-swaps
    private readonly IClientPlatform _platform;
    private Session? _session;

    /// <param name="platform">The OS layer (TUN, routing, system DNS redirect) — the ONLY place this engine
    /// touches the kernel, so the same lifecycle runs unchanged on every supported platform.</param>
    public Engine(IClientPlatform platform) => _platform = platform;

    /// <summary>The OS layer this engine drives — the web/API layer reads its name and its unsupported-feature
    /// reasons to explain platform refusals in the UI.</summary>
    public IClientPlatform Platform => _platform;

    // In-session auto-reconnect (plan auto-reconnect): the TUN device can die mid-session (fd read error, interface reset) while the node keeps "running" — this loop re-establishes the session with its captured params. Bounded by MeshNode.MaxReconnectAttempts; user Connect/Disconnect/Shutdown cancels it via _reconCts.
    private CancellationTokenSource? _reconCts; // non-null while ReconnectAsync runs (under _gate) — doubles as the idempotent "loop armed" flag
    private int _reconAttempts;                 // failures in the current sequence: reset when a session reaches Connected, and on arm for each fresh failure sequence

    /// <summary>A tunnel session's identity + start time — for the stats session record. <see cref="FullTunnel"/> keeps
    /// its historical meaning "not an exit node" (plan mesh-only-mode risk #2): a mesh-only session records
    /// FullTunnel=true AND <see cref="MeshOnly"/>=true, so stats semantics never shift under existing rows.</summary>
    public sealed record SessionInfo(DateTime StartedUtc, string Profile, string Host, string? Network, bool FullTunnel, bool Stealth, bool MeshOnly = false);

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

    /// <summary>The live session's client-artifact announcement (plan client-auto-update), forwarded from
    /// <see cref="MeshNode.UpdateChanged"/>: null when idle or the server publishes no artifacts. Subscribers must marshal.</summary>
    public event Action<UpdateAnnouncement?>? UpdateChanged;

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

    /// <summary>The per-peer access rules applied to every session this engine starts (plan mesh-inter-device-access).
    /// Set once by the host app before connecting; null = allow all. The policy OBJECT is shared with live nodes, so a
    /// rule edit mid-session takes effect on their very next packet — only replacing the object itself waits for reconnect.</summary>
    public PeerAccessPolicy? Access { get; set; }

    private ExitRoutingPolicy? _exitRouting;

    /// <summary>Where each session mirrors its capture registry for one-shot CLI readers (plan exit-node-domain-capture).
    /// Null = the client state directory default; tests point it at a temp file so the suite never touches real config.</summary>
    public string? CapturedDomainsPath { get; set; }

    /// <summary>The loopback port this engine's local resolver binds (plan server-controlled-dns). Production keeps
    /// <see cref="LocalDnsPort"/> — tests point it at a free port so the suite never collides with a running client.</summary>
    internal int DnsBindPort { get; set; } = LocalDnsPort;

    /// <summary>Test hook: replaces the Windows :53 bind-fallback selection (null in production, where
    /// <see cref="WinResolverBind.Select"/> runs when the adapter-DNS override goes live). An injected fake forces the
    /// same wiring — the chosen address as the resolver's <c>bind:</c> and <see cref="IClientPlatform.SetupDnsRedirect"/>'s
    /// <c>serverAddress</c> — at <see cref="DnsBindPort"/>, so CI never touches netsh or port 53 and a scripted throw
    /// exercises the selection-failure degrade path.</summary>
    internal Func<int, WinResolverBind.Selection>? ResolverBindSelector { get; set; }

    /// <summary>The machine-local gateway DNS settings (plan gateway-doh-dns): which DoH provider an exit-node session's
    /// mesh-DNS listener forwards to. Set by the host app before connecting; null = read from disk once (tests that never
    /// run an exit node don't touch it at all).</summary>
    public GatewayDnsSettings? GatewayDnsConfig { get; set; }

    // ---- client DNS egress seams (plan client-dns-modes) — production keeps the defaults; tests script them -------------

    /// <summary>Pre-resolves the DoH provider host at connect time (before any TUN/routing/redirection exists). Null = plain
    /// system DNS, IPv4 only, bounded by <see cref="ProviderResolveTimeout"/>. Throws on failure.</summary>
    internal Func<string, IReadOnlyList<IPAddress>>? ProviderHostResolver { get; set; }

    /// <summary>Builds the session's DoH client (url, route, pinned addresses, diag). Null = the production client.</summary>
    internal Func<string, DohRoute, IReadOnlyList<IPAddress>, Action<string>?, DohClient>? DohClientFactory { get; set; }

    /// <summary>Whether a Direct-route DoH socket escapes the full tunnel by itself (Linux SO_MARK). False on macOS/Windows:
    /// the session then installs a host route per pinned provider IP instead (decision 7). Tests flip it to exercise both.</summary>
    internal bool SocketMarkEscapes { get; set; } = OperatingSystem.IsLinux();

    /// <summary>How often a DoH-mode session refreshes its provider pin (over DoH, through the current pin — decision 2).</summary>
    internal TimeSpan DohRepinInterval { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Where the DoH provider routes are mirrored for <c>cleanup-routing</c>. Null = the client state directory.</summary>
    internal string? DohRoutesStatePath { get; set; }

    /// <summary>Where the local-exit router mirrors its routes (plan local-exit-node). Null = the client state directory; tests isolate it.</summary>
    internal string? LocalExitStatePath { get; set; }

    internal static readonly TimeSpan ProviderResolveTimeout = TimeSpan.FromSeconds(5);

    private static readonly Lazy<GatewayDnsSettings> _defaultGwConfig = new(() => new GatewayDnsSettings()); // one disk read per process, only when needed
    private GatewayDnsSettings GwConfig => GatewayDnsConfig ?? _defaultGwConfig.Value;

    /// <summary>The per-domain exit-node routing policy (plan exit-node-domain-rules): shared with every session this
    /// engine starts — the TUN path reads it on every packet, so a hot reload takes effect without reconnect. A change
    /// that crosses the "rules present" boundary also re-applies the live session's DNS plumbing (forwarding resolver +
    /// system-DNS redirection) in place.</summary>
    public ExitRoutingPolicy? ExitRouting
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
    /// rules-present boundary crossing installs/removes the forwarding resolver + redirection without reconnect. The pick
    /// path needs no help — it reads the shared policy on every packet.</summary>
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

        AppLog.Add("exit routing: settings changed mid-session — re-applying local DNS plumbing");
        _ = Task.Run(() => { try { EnsureLocalDns(s, s.Node.Dns); if (s.LocalExit is { } le) { le.Apply(); FireStateChanged(); /* plan local-exit-node: the default may have crossed the local boundary — report the new active gateway once applied */ } } catch (Exception e) { AppLog.Add($"dns: could not re-apply the exit-routing plumbing: {e.Message}"); } });
    }

    public TunnelState State { get; private set; } = TunnelState.Idle;
    public string Status { get; private set; } = "idle";
    public string? ProfileLabel => _session?.Params.ProfileLabel;
    public bool Stealth => _session?.Params.Stealth ?? false;
    public bool ExitNode => _session?.Params.ExitNode ?? false;
    /// <summary>The LIVE session's effective mode (plan mesh-only-mode) — a settings flip applies at the next connect.</summary>
    public bool MeshOnly => _session?.Params.MeshOnly ?? false;

    /// <summary>The data-plane transport actually in use by the live session ("udp" | "tcp", plan tcp-data-transport);
    /// null while idle. Differs from <see cref="RequestedTransport"/> exactly when TCP fell back to UDP.</summary>
    public string? ActiveTransport => _session is not null ? (_session.Node.ActiveTransport == DataTransport.Tcp ? "tcp" : "udp") : null;

    /// <summary>The transport the live session was asked for ("udp" | "tcp", plan tcp-data-transport) — a settings flip
    /// applies at the next connect, so this is the LIVE session's request, not RoutingSettings.Transport. Null while idle.</summary>
    public string? RequestedTransport => _session is not null ? (_session.Params.Transport == DataTransport.Tcp ? "tcp" : "udp") : null;
    public IPAddress? OverlayIp => _session?.Node.OverlayIp;
    public string Subnet => _session?.Node.OverlaySubnet ?? "100.64.0.0/16";
    public string? ServerVersion => _session?.Node.ServerVersion;
    /// <summary>The live session's client-artifact announcement (plan client-auto-update): null when idle or the server publishes none.</summary>
    public UpdateAnnouncement? Update => _session?.Node.Update;
    public string NodeIdHex => _session?.Node.NodeIdHex ?? "";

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
    /// forwarding, whether system DNS was actually redirected through it, which upstreams it asks, how many answers have
    /// flowed in so far, what names were observed most recently, and whether all of that adds up to observation the exit
    /// rules can actually use (<see cref="DnsObservationStatus.ObservationActive"/>). Null when idle or no resolver runs.</summary>
    public sealed record DnsObservationStatus(
        int Port, string Mode, bool RedirectInstalled, IReadOnlyList<string> Upstreams,
        long ForwardedQueries, long FailedForwards, long AnsweredLocal,
        int MappedNames, IReadOnlyList<IpDomainMap.Observation> Recent,
        int CapturedDomainCount,
        // Client DNS egress (plan client-dns-modes): the session's EFFECTIVE mode ("direct-doh" | "tunnel-doh" | "gateway" | "system" —
        // a degraded session reports gateway; system never degrades), the DoH provider, its pinned addresses and the provider's error-only stats.
        string DnsMode = ClientDnsModes.Gateway, string? DohProvider = null, IReadOnlyList<string>? DohPinned = null, DohStats? DoH = null,
        // Observation health (plan windows-exit-rules-dns-observation): whether resolved names are actually reaching the
        // per-domain exit rules, and — when they are not while rules want them — the very reason the one-per-apply
        // "exit-rules inert" log line quoted. Both optional + defaulted, so the wire shape only ever grows.
        bool ObservationActive = false, string? ObservationInertReason = null);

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
                Mode: s.DnsKind switch { ResolverKind.Doh => "doh", ResolverKind.Forwarding => "forwarding", _ => "zone-only" },
                RedirectInstalled: s.DnsRedirectInstalled,
                Upstreams: s.DnsKind == ResolverKind.Doh ? [s.DohUrl ?? ""] : (s.DnsUpstreams ?? []).Select(e => e.ToString()).ToList(), // a DoH resolver asks exactly one "upstream": the provider
                ForwardedQueries: c.Forwarded,
                FailedForwards: c.Failed,
                AnsweredLocal: c.AnsweredLocal,
                MappedNames: s.Domains?.LiveNameCount ?? 0,
                Recent: s.Domains?.Recent ?? [],
                CapturedDomainCount: s.Domains?.CaptureCount ?? 0, // the capture badge (plan exit-node-domain-capture) — no list fetch needed for it
                DnsMode: s.DnsMode.ToWire(),
                DohProvider: s.DnsMode.IsDoh() ? s.DohUrl : null,
                DohPinned: !s.DnsMode.IsDoh() ? [] : (s.DohPins ?? []).Select(ip => ip.ToString()).ToList(),
                DoH: s.DnsKind == ResolverKind.Doh ? s.Doh?.Stats : null,
                // A DoH or forwarding resolver behind a LIVE redirection IS observation; a zone-only resolver (nothing to
                // forward to) or a missing redirection is not. The reason is the one this apply's "exit-rules inert" line
                // quoted — null when no rule asked to observe, so a deliberately zone-only session reports no fault.
                ObservationActive: s.DnsKind != ResolverKind.ZoneOnly && s.DnsRedirectInstalled,
                ObservationInertReason: s.DnsInertReason);
        }
    }

    /// <summary>The live status of the exit node's mesh DNS service (plan gateway-doh-dns): where it listens, which DoH
    /// provider foreign names go to, and its query/error counters. Null when idle or not serving.</summary>
    public sealed record GatewayDnsStatus(
        string Endpoint, // "<overlay IP>:53" — the address full-tunnel clients steer :53 toward
        string ProviderUrl, // the DoH provider endpoint foreign names are forwarded to
        long Queries, long AnsweredLocal, long Forwarded, long Failed, // resolver counters since session start
        DohStats? DoH); // error-only provider stats (null while it has not failed)

    /// <summary>The live gateway DNS status (null when idle or the listener is not running) — feeds /api/state and the 1 Hz
    /// stats frame so the UI can show "is mesh DNS actually serving, and is its DoH path healthy?".</summary>
    public GatewayDnsStatus? GwDnsStatus
    {
        get
        {
            Session? s;
            lock (_gate)
            {
                s = _session;
            }

            if (s is null || s.TornDown || s.GwDns is not { } gw || !gw.Running)
            {
                return null;
            }

            var c = gw.Counters ?? default; // Running implies a live server — the tuple exists
            return new GatewayDnsStatus($"{gw.BindAddress}:{gw.Port}", gw.ProviderUrl, c.Queries, c.AnsweredLocal, c.Forwarded, c.Failed, gw.DoH);
        }
    }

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

    /// <summary>The active session's full captured-domain registry, most-recently-seen first (plan exit-node-domain-capture):
    /// what GET /api/domains serves. Empty when idle or nothing has resolved yet.</summary>
    public IReadOnlyList<IpDomainMap.CapturedDomain> CapturedDomains
    {
        get
        {
            Session? s;
            lock (_gate)
            {
                s = _session;
            }

            return s is null || s.TornDown ? [] : (s.Domains?.CapturedDomains() ?? []);
        }
    }

    /// <summary>Empties the active session's capture registry AND its disk mirror without reconnect (the UI/CLI Clear action):
    /// a fresh round starts immediately. No-op when idle.</summary>
    public void ClearCapturedDomains()
    {
        Session? s;
        lock (_gate)
        {
            s = _session;
        }

        if (s is null || s.TornDown)
        {
            return;
        }

        try { s.Domains?.ClearCapture(); } catch { /* already gone */ }
        try { s.Capture?.FlushNow(); } catch { /* best effort — the in-memory clear stands either way */ } // mirror the empty round to disk for CLI readers
    }

    /// <summary>Select a preferred exit-node at runtime without reconnecting. Pass null to clear preference (auto-pick).
    /// Returns an error message or null on success.</summary>
    public string? SelectGateway(string? nodeIdHex)
    {
        Session? s;
        lock (_gate)
        {
            s = _session;
        }

        if (s is null)
        {
            return "no active session — connect first";
        }

        // Plan local-exit-node: "local" is a client-side sentinel, not an advertised node — accept it without the gateway check and keep it off the server.
        var isLocal = nodeIdHex == Gateway.Local;
        if (nodeIdHex is not null && !isLocal && !s.Node.GetAvailableGateways().Any(g => g.NodeIdHex == nodeIdHex))
        {
            return $"unknown gateway '{nodeIdHex}'";
        }

        // Plan rules-override-gateway-pick: the pick is the fallback for traffic NO rule matches — matched domains follow their rule whatever is selected (MeshNode's RuleGatewaysFor + the router's per-IP routes); a real pick replaces the policy default, "local" and auto-pick leave it in charge. Either way the effective default may have flipped — re-derive per-destination routes on a worker thread so route commands never block this call.
        s.Node.SetPreferredGateway(nodeIdHex, notifyServer: !isLocal);
        AppLog.Add(isLocal ? "gateway: local exit node selected (this machine's own internet)" : nodeIdHex is null ? "gateway: preference cleared (auto-pick)" : $"gateway: selected exit-node {nodeIdHex}");
        if (s.LocalExit is { } le)
        {
            _ = Task.Run(() => { try { le.Apply(); FireStateChanged(); /* plan local-exit-node: the mode may have just flipped — push a fresh frame so the UI reports the new active gateway once the kernel has switched */ } catch (Exception e) { AppLog.Add($"local-exit: could not re-apply after the gateway change: {e.Message} — the next observation retry will pick it up"); } });
        }

        FireStateChanged();
        return null;
    }

    /// <summary>The effective exit default (plan local-exit-node): a runtime preferred gateway when set, else the persisted policy's. "local" means this machine's own internet.</summary>
    private string? EffectiveDefault(string? preferred) => preferred ?? ExitRouting?.Default;

    /// <summary>Start joining. Returns a human-readable error (state stays Idle) or null once the session is running
    /// (state Connecting — it flips to Connected on its own once the server hands out the overlay IP). All fallible
    /// work (DNS, keys, TUN) happens OUTSIDE the state lock; the lock only swaps the session. A user Connect supersedes an armed auto-reconnect loop.</summary>
    public string? Connect(ConnectParams p) { DisarmReconnectLoop("user connect"); return ConnectCore(p); }

    private string? ConnectCore(ConnectParams p)
    {
        // Plan mesh-only-mode: the impossible role combination is refused at the very top — before the platform check,
        // endpoint resolution and any TUN creation — so a refused connect leaves NOTHING installed on the host.
        if (p.MeshOnly && p.ExitNode)
        {
            return "mesh only conflicts with the exit-node role";
        }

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

        // Client DNS egress (plan client-dns-modes, decision 2): pin the DoH provider NOW — before the TUN, routing or any
        // system-DNS redirection exists, so plain system DNS still answers. Once the redirection is live the provider host
        // must never be resolved through it (the lookup would re-enter the resolver waiting on it). A failure degrades THIS
        // session to gateway-served DNS, so names keep resolving through the mesh. Every (re)connect starts here — an
        // auto-reconnect's teardown has already removed the redirection, so a reconnect re-pins from a clean system resolver.
        // Decision 6: an exit node never full-tunnels itself. Plan mesh-only-mode: a mesh-only session forces zone-only —
        // the stored mode is ignored (no provider pin, no re-pin loop, no redirection to install), so its EFFECTIVE mode is
        // gateway exactly like an exit-node session's, and the pre-resolution below never runs for it.
        var dnsMode = p.ExitNode || p.MeshOnly ? ClientDnsMode.Gateway : p.DnsMode;
        string? dohUrl = null;
        IReadOnlyList<IPAddress>? dohPins = null;
        if (dnsMode.IsDoh()) // gateway and system (plan client-dns-system-mode) pin nothing
        {
            dohUrl = DohProviders.Resolve(p.DohProvider) ?? DohProviders.DefaultUrl;
            var host = Uri.TryCreate(dohUrl, UriKind.Absolute, out var u) ? u.IdnHost : dohUrl;
            try
            {
                dohPins = (ProviderHostResolver ?? ResolveProviderHost)(host);
                if (dohPins is not { Count: > 0 })
                {
                    throw new Exception("no IPv4 address");
                }

                AppLog.Add($"dns: {dnsMode.ToWire()} — DoH provider {host} pinned to {string.Join(", ", dohPins)} (resolved before the tunnel exists; never re-resolved through the local resolver)");
            }
            catch (Exception ex)
            {
                AppLog.Add($"dns: could not pre-resolve the DoH provider {host} ({ex.Message}) — this session falls back to gateway-served DNS (system DNS rides the tunnel to a Dns-capable exit node); reconnect to retry {dnsMode.ToWire()}");
                dnsMode = ClientDnsMode.Gateway; dohUrl = null; dohPins = null;
            }
        }

        ITun tun;
        try { tun = _platform.CreateTun(); }
        catch (Exception ex) { return $"cannot create TUN device: {ex.Message}"; }

        try
        {
            var cts = new CancellationTokenSource();

            // Gateway DNS capability decision (plan gateway-doh-dns, plan decision 4): the exit role serves mesh DNS on
            // <overlay IP>:53 only when configured AND port 53 is actually bindable — a probe now decides what we ADVERTISE
            // at registration. If the real bind still fails later in PumpAsync (a race), it degrades and re-advertises without it.
            var serveMeshDns = false;
            if (p.ExitNode && p.ServeMeshDns)
            {
                try { using var probe = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Any, 53)); serveMeshDns = true; } // released here — the real bind happens after registration
                catch (Exception ex) { AppLog.Add($"gateway dns: port 53 is not bindable ({ex.Message}) — registering WITHOUT the DNS capability (clients keep legacy :53 egress through this node's NAT until it can serve)"); }
            }

            // Per-domain exit routing (plan exit-node-domain-rules): this session's IP→domain map plus a closure that reads
            // the SHARED policy live — hot reloads and auto-reconnects both keep working without reseeding anything. A null
            // delegate (no policy wired) leaves the pick path byte-identical to before this feature existed. The default is
            // applied through this same hook on every connect/reconnect; _preferredGatewayNodeId stays untouched so a runtime
            // UI selection remains a distinct override that clears back to rules/default.
            var domains = new IpDomainMap();
            // Plan exit-node-domain-capture: mirror this session's capture registry to disk for one-shot CLI readers, and start a FRESH round — the previous connect's list is cleared before anything resolves here.
            var captureLog = new DomainCaptureLog(domains, CapturedDomainsPath ?? ConfigPaths.File(CapturedDomainsFile.FileName));
            captureLog.FlushNow(); // empty file now; debounced writes follow as names resolve (≤1/s)
            Func<IPAddress?, IReadOnlyList<string>?>? candidatesFor = ExitRouting is { } exitPolicy ? ip => exitPolicy.Candidates(ip is null ? null : domains.DomainsFor(ip)) : null;
            // Plan rules-override-gateway-pick: matched rules outrank the Connection-page selection — consulted before it, per destination.
            Func<IPAddress?, IReadOnlyList<string>>? ruleGatewaysFor = ExitRouting is { } rulePolicy ? ip => ip is null ? [] : rulePolicy.MatchingRuleGateways(domains.DomainsFor(ip)) : null;
            // No DnsServers: the server is the DNS authority (plan server-controlled-dns) — the delivered endpoint
            // is the gateway's overlay IP, already a peer in the mesh's ip→node map. Full-tunnel clients' :53 packets are
            // steered to that same address by the core routing rule when the picked gateway serves it with DoH egress (plan gateway-doh-dns).
            var node = new MeshNode(kp, p.Psk, tun, new MeshNode.Options(
                tcpEp, udpEp,
                AdvertiseGateway: p.ExitNode, ServeDns: serveMeshDns, // plan gateway-doh-dns: advertise the capability only while we can actually listen on :53
                LanSubnets: p.AdvertisedLanSubnets, // plan exit-node-lan-access: advertised in Register only while AdvertiseGateway is on (the node gates it)
                                                    // An exit-node must NOT route its own host through the mesh: packets it forwards for other members are written into this TUN and have to leave via the physical NIC (main table + NAT). Full-tunnel policy routing would capture them and loop them back into this node's own PickExitPeer.
                FullTunnel: !p.ExitNode && !p.MeshOnly, Stealth: p.Stealth, // every desktop connection is full tunnel — except exit-nodes, which forward instead of routing themselves, and mesh-only (plan mesh-only-mode): the node then skips the SO_MARK loop-avoidance and the :53 gateway-DNS steering, and direct sends bypass the TUN — peers stay reachable purely through the interface's overlay-subnet route
                Diag: m => AppLog.Add($"[diag] {m}"),
                NetworkId: p.NetworkId, Name: p.DeviceName,
                PreferredGatewayNodeId: p.PreferredExitNodeId,
                Access: Access, // per-peer access rules (plan mesh-inter-device-access); null = allow all
                GatewayCandidatesFor: candidatesFor, // per-domain exit routing; null = no opinion
                RuleGatewaysFor: ruleGatewaysFor, // matched rules beat the selection; null = legacy pick order
                Transport: p.Transport, // plan tcp-data-transport: udp | tcp (falls back to udp when the server has no data-link)
                SteerDns: dnsMode != ClientDnsMode.System)); // plan client-dns-system-mode: 'system' = :53 rides the tunnel as ordinary packets, never rewritten to the exit node; exit-node and mesh-only sessions already have FullTunnel=false, so steering is off for them anyway
            // One handler instance, kept on the session: the DnsPolicyChanged event must be unsubscribed with the
            // SAME delegate (a fresh lambda would never match), and the teardown path only sees the session.
            Action<DnsEndpoint?> dnsPolicyHandler = ep => OnDnsPolicyChanged(node, ep);
            Action subnetRoutesHandler = () => OnAdvertisedSubnetsChanged(node); // plan exit-node-lan-access: the directory's advertised LANs moved — re-apply local-exit rules off the control thread
            Action<UpdateAnnouncement?> updateHandler = a => ForwardUpdateAnnouncement(node, a); // plan client-auto-update: registration seed of the artifact announcement (null when the server publishes none)
            node.PeerPresenceChanged += ForwardPresence;
            node.LinkLost += ForwardLinkLost;
            node.LinkRestored += ForwardLinkRestored;
            node.DnsPolicyChanged += dnsPolicyHandler; // runtime DNS policy (registration seed + DnsPolicy frames)
            node.AdvertisedSubnetRoutesChanged += subnetRoutesHandler;
            node.UpdateChanged += updateHandler;

            Session? session = null;
            lock (_gate)
            {
                if (_session is not null)
                {
                    node.PeerPresenceChanged -= ForwardPresence; // lost a race: tear down below
                    node.LinkLost -= ForwardLinkLost;
                    node.LinkRestored -= ForwardLinkRestored;
                    node.DnsPolicyChanged -= dnsPolicyHandler;
                    node.AdvertisedSubnetRoutesChanged -= subnetRoutesHandler;
                    node.UpdateChanged -= updateHandler; // plan client-auto-update: same exact-delegate rule as the DNS policy handler
                }
                else
                {
                    session = new Session { Tun = tun, Node = node, Cts = cts, Params = p, ServerIp = tcpEp.Address, StartedUtc = DateTime.UtcNow, DnsPolicyHandler = dnsPolicyHandler, SubnetRoutesHandler = subnetRoutesHandler, UpdateHandler = updateHandler, Domains = domains, Capture = captureLog, GwDnsEnabled = serveMeshDns, DnsMode = dnsMode, DohUrl = dohUrl, DohPins = dohPins };
                    _session = session;
                }
            }
            if (session is null)
            {
                cts.Cancel();
                try { node.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
                tun.Dispose();
                try { captureLog.Dispose(); domains.Dispose(); } catch { /* best effort — the losing side of a connect race */ } // its fresh round never becomes live: drop both, keep the file as cleared above
                return "already connected or connecting — disconnect first";
            }
            State = TunnelState.Connecting;
            Status = $"connecting to {p.Host} (control :{p.TcpPort}, data udp :{p.UdpPort})…";
            AppLog.Add($"connect: profile '{p.ProfileLabel}' -> {p.Host} (control :{p.TcpPort}, data udp :{p.UdpPort})" +
                // Plan mesh-only-mode: the mesh-only token replaces "full tunnel" AND the dns token reports the EFFECTIVE
                // resolver shape (zone-only — system DNS is never touched), not the stored mode this session ignores.
                (p.MeshOnly ? " · mesh only · dns zone-only" : !p.ExitNode ? $" · full tunnel · dns {dnsMode.ToWire()}" : "") + (p.Stealth ? " · stealth" : "") +
                (p.Transport == DataTransport.Tcp ? " · tcp" : "") + // plan tcp-data-transport: the REQUESTED transport; "mesh up" reports the effective one once registered
                (string.IsNullOrEmpty(p.NetworkId) ? "" : $" · network '{p.NetworkId}'") +
                $" as {node.NodeIdHex}");
            FireStateChanged();
            // Plan mesh-only-mode: FullTunnel keeps its historical "not an exit node" meaning (stats rows unchanged); MeshOnly rides along as its own slot.
            SessionStarted?.Invoke(new SessionInfo(session.StartedUtc, p.ProfileLabel, p.Host, p.NetworkId, !p.ExitNode, p.Stealth, p.MeshOnly));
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

    /// <summary>Leave the mesh (graceful: cancels the session, tears down full-tunnel routing, closes TUN/node).
    /// Resolves once teardown completes; safe to call when idle.</summary>
    public async Task DisconnectAsync()
    {
        DisarmReconnectLoop("user disconnect"); // no reconnect loop survives an intentional disconnect — silent, no further attempts
        Session? session;
        lock (_gate) { session = _session; }
        if (session is null)
        {
            return;
        }

        Status = "disconnecting…";
        FireStateChanged();
        session.Cts.Cancel();
        await TeardownAsync(session, "disconnected");
    }

    /// <summary>Hard shutdown used at process exit: tears down whatever session exists, best effort, no await storms.</summary>
    public void Shutdown()
    {
        DisarmReconnectLoop("shutdown"); // no reconnect loop may outlive the process
        Session? session;
        lock (_gate) { session = _session; }
        if (session is null)
        {
            return;
        }

        session.Cts.Cancel();
        _ = Task.Run(async () => await TeardownAsync(session, "stopped", logFinal: false));
    }

    private void ForwardPresence(MeshPresence p)
    {
        AppLog.Add(p.Joined ? $"[mesh] + {p.Name} joined  ({p.OverlayIp})" : $"[mesh] - {p.Name} left");
        PresenceChanged?.Invoke(p);
    }

    private void ForwardLinkLost(ControlLinkLost d)
    {
        AppLog.Add($"control link lost ({d.Reason}: {d.Detail}) after {d.LinkUptime:hh\\:mm\\:ss} — reconnecting (attempt #{d.ReconnectAttempt})");
        LinkLost?.Invoke(d);
    }

    private void ForwardLinkRestored(ControlLinkRestored d)
    {
        AppLog.Add($"control link restored after {d.Downtime.TotalSeconds:0.#}s down");
        LinkRestored?.Invoke(d);
    }

    /// <summary>A DNS policy change arrived (from the control thread): the registration seed or a
    /// <see cref="DnsPolicy"/> frame. Applies it to the live session on a worker thread (binding/disposing the
    /// resolver is not for the control thread). A no-op when the node no longer owns a session.</summary>
    private void OnDnsPolicyChanged(MeshNode node, DnsEndpoint? endpoint)
    {
        Session? s;
        lock (_gate)
        {
            s = _session;
        }

        if (s is null || !ReferenceEquals(s.Node, node))
        {
            return;
        }

        ApplyDnsPolicy(s, endpoint);
    }

    private void ApplyDnsPolicy(Session s, DnsEndpoint? endpoint)
    {
        AppLog.Add(endpoint is null
            ? "dns policy: the server no longer serves DNS for this network — system redirection off, resolver zone-only"
            : $"dns policy: the server now serves DNS at {endpoint.Ip}:{endpoint.Port} — rerouting the local resolver");
        _ = Task.Run(() => EnsureLocalDns(s, endpoint));
    }

    /// <summary>Advertised LAN subnets changed in the directory (plan exit-node-lan-access) — a gateway joined/left/was demoted or its list moved: re-apply the local-exit router on a worker thread so into-tunnel subnet rules track it. No-op when this session has no router (TUN-default-only platforms).</summary>
    private void OnAdvertisedSubnetsChanged(MeshNode node)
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

        if (s.LocalExit is not { } le)
        {
            return;
        }

        _ = Task.Run(() => { try { le.Apply(); FireStateChanged(); /* plan local-exit-node: LAN destinations may now follow a different gateway — push a fresh frame once applied */ } catch (Exception e) { AppLog.Add($"local-exit: could not re-apply after an advertised-subnet change: {e.Message} — the next observation retry will pick it up"); } });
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

        AppLog.Add(announcement is null ? "update: the server publishes no client artifacts" : $"update announcement from the server: v{announcement.Version} ({announcement.Artifacts.Count} artifact(s))");
        UpdateChanged?.Invoke(announcement);
    }

    /// <summary>(Re)builds the session's local DNS resolver and its system-DNS redirection — desired state, not steps. The
    /// matrix (plan client-dns-modes, decision 1):
    /// <list type="bullet">
    /// <item><b>direct-doh / tunnel-doh</b> (full-tunnel sessions with a pinned provider): a <see cref="DnsServer.ForwardMode.Doh"/>
    /// resolver with NO plain upstreams — a provider failure is SERVFAIL, never a plaintext fallback — and the platform
    /// redirection installed unconditionally, so :53 never enters the TUN and the gateway steering rule never fires for this
    /// client. When the exit-routing policy wishes observation, its answers also feed <c>s.Domains</c> (decision 4).</item>
    /// <item><b>gateway</b>: exactly the pre-feature behavior — zone-only (foreign names REFUSED, no kernel changes) unless
    /// observation is wished (≥1 rule or observe-only capture): then a FORWARDING resolver asks the machine's own captured
    /// upstreams through a marked socket that escapes both the full-tunnel table and the redirect, its answers feed
    /// <c>s.Domains</c>, and the platform redirection makes system DNS flow through it (plan exit-node-domain-rules).</item>
    /// <item><b>system</b> (plan client-dns-system-mode): zone-only, never redirected, observation forced off — system DNS
    /// stays byte-identical to disconnected and the MeshNode never steers :53; ≥1 exit rule is reported inert.</item>
    /// <item><b>exit node</b>: zone-only, never redirected (decision 6).</item>
    /// <item><b>mesh-only</b>: zone-only, never redirected (plan mesh-only-mode) — zero host footprint: stored rules,
    /// observation wishes and the DNS mode are all ignored, exactly like an exit node ignores them for its own flows.</item>
    /// </list>
    /// A doh-mode resolver that cannot bind, or whose redirection cannot be installed after retries, degrades THIS session to
    /// gateway mode with a log line instead of leaving system DNS pointed at nothing. Best effort throughout: any failure logs
    /// and continues, never taking the tunnel down. A FAILED redirection install is not converged state — every later call
    /// retries it (in place with a short backoff first, then on each policy change) without rebuilding an already-healthy
    /// resolver, so one transient kernel fault at session start cannot leave system DNS unredirected for the whole session.
    /// An apply that leaves ≥1 exit rule unable to match anything says so plainly — once per apply — and stashes the reason
    /// on <see cref="DnsStatus"/> (plan windows-exit-rules-dns-observation): "the rules do nothing" is never the whole story.
    /// Called from the pump thread at session start, from
    /// <see cref="OnDnsPolicyChanged"/> (hot-swap) and from <see cref="OnExitRoutingChanged"/>; <c>_dnsGate</c> serializes them.</summary>
    private void EnsureLocalDns(Session s, DnsEndpoint? ep)
    {
        lock (_dnsGate)
        {
            s.DnsInertLogged = false; // the "exit-rules inert" line is once per APPLY: a degrade re-runs the matrix below, and a redirection install retries in place
            for (var pass = 0; pass < 2; pass++) // a degrade-to-gateway re-runs the matrix once with the session's new mode
            {
                if (!EnsureLocalDnsLocked(s, ep))
                {
                    break;
                }
            }

            FireStateChanged(); // the UI surfaces the resolver port + status
        }
    }

    /// <summary>One pass of <see cref="EnsureLocalDns"/> (caller holds <c>_dnsGate</c>). True when it degraded the session to
    /// gateway mode and the matrix must be re-applied.</summary>
    private bool EnsureLocalDnsLocked(Session s, DnsEndpoint? ep)
    {
        if (s.Cts.IsCancellationRequested)
        {
            return false;
        }

        // An exit-node forwards other members' traffic out its physical NIC — it never full-tunnels itself, so domain
        // routing does not apply to its local flows and the resolver stays zone-only. A mesh-only session (plan
        // mesh-only-mode) mirrors that gating exactly: zero host footprint means system DNS stays byte-identical to
        // disconnected, so stored rules, observation wishes and the DNS mode are ALL ignored — observe/useDoh stay off,
        // the resolver is forced zone-only and wantRedirect follows from the kind. Observation follows the policy's
        // WISH (plan exit-node-domain-capture): ≥1 rule as before, OR observe-on with zero rules — which installs the same
        // plumbing while expressing no routing opinion at all (empty candidates = byte-identical pick path). The doh and
        // forwarding kinds wait for DnsRoutingReady: the registration seed arrives before routing/upstream capture exist.
        // Plan client-dns-system-mode: a 'system' session touches no DNS at all — observation is forced off (zone-only,
        // nothing redirected), while the policy's wish still feeds the inert diagnosis below.
        var wished = !s.Params.ExitNode && !s.Params.MeshOnly && ExitRouting is { WantsObservation: true };
        var systemMode = s.DnsMode == ClientDnsMode.System;
        var observe = wished && !systemMode;
        var useDoh = !s.Params.ExitNode && !s.Params.MeshOnly && s.DnsMode.IsDoh() && s.DohPins is { Count: > 0 } && s.DnsRoutingReady;
        var kind = useDoh ? ResolverKind.Doh
            : observe && s.DnsUpstreams is { Count: > 0 } ? ResolverKind.Forwarding
            : ResolverKind.ZoneOnly;
        var observeOnly = observe && ExitRouting is { RuleCount: 0 }; // capture mode: recording names, none of them steers anything yet
        var wantRedirect = kind != ResolverKind.ZoneOnly;
        // Plan windows-exit-rules-dns-observation (step 5): rules that can never match must not be silent. "Inert" = the
        // policy WISHES observation for ≥1 rule, yet this apply ends without a resolver that observes anything — zone-only
        // (no upstreams captured to forward to), a resolver that could not bind, or a redirecting resolver nothing was
        // redirected to. Observe-only capture (zero rules) is deliberately excluded: nothing there steers traffic, so a
        // zone-only resolver is the intended state rather than a fault worth warning about.
        // Gated on DnsRoutingReady exactly like the doh/forwarding kinds above: until routing is up and this machine's
        // upstreams are captured the resolver's shape is provisional, and a provisional shape must not cry "inert" — the
        // apply right after the capture (still within the same connect) is the one that decides.
        var rulesInert = wished && s.DnsRoutingReady && ExitRouting is { RuleCount: > 0 };
        // Zone-only while rules want observation means either the user chose 'system' (nothing is forwarded by design) or
        // the upstream capture came back empty (a doh session takes the Doh kind, a forwarding one needs upstreams) — the
        // bind and install failures are discovered further down.
        var inertReason = !rulesInert ? null
            : systemMode ? SystemModeInertReason
            : kind == ResolverKind.ZoneOnly ? NoUpstreamsInertReason
            : null;

        var resolverMatches = Equals(s.DnsEp, ep) && s.Dns is not null && s.DnsKind == kind;
        if (resolverMatches && !(wantRedirect && !s.DnsRedirectInstalled))
        {
            // The steady state counts as an apply too: a rule that keeps not matching keeps being explained, once per apply.
            NoteObservationInert(s, rulesInert, inertReason);
            return false; // nothing to do — except a redirection that still needs installing or retrying after an earlier failure
        }

        // Windows' system-DNS redirection is an ADAPTER DNS override — and an interface's DNS server list has no per-server port: apps always ask <server>:53. So whenever the override will be live (any doh mode, or gateway-mode observation), this resolver must sit at loopback:53 (the elevated client binds it; a busy port fails the build below — a doh session then degrades to gateway mode). Every other platform keeps LocalDnsPort. A test-set DnsBindPort wins so the suite never needs port 53.
        var overridePort = OperatingSystem.IsWindows() && wantRedirect && DnsBindPort == LocalDnsPort;
        var dnsPort = overridePort ? WinDnsOverride.OverridePort : DnsBindPort;
        // Loopback :53 is commonly squatted (ICS svchost on 0.0.0.0:53, Win11's dnscache stub on 127.0.0.53:53) — plan
        // windows-exit-rules-dns-observation: a fallback chain picks the address the resolver CAN actually hold (plain →
        // SO_REUSEADDR → 127.0.0.5x marker alias), the resolver binds exactly that, and the override below points the
        // adapters at the same address instead of assuming 127.0.0.1. A test-injected selector exercises the identical
        // wiring at DnsBindPort, so CI never touches netsh or port 53.
        var needBindSelect = wantRedirect && (ResolverBindSelector is not null || overridePort);

        try
        {
            // The resolver is rebuilt only when it does not already match the desired shape — a pending redirection retry must
            // NOT tear down and rebind an otherwise-healthy resolver just to ask iptables again.
            if (!resolverMatches)
            {
                if (s.Dns is { } old) { try { old.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* best effort */ } s.Dns = null; s.Doh = null; }
                if (needBindSelect && s.DnsBindAddress is null)
                {
                    // Runs AFTER the old resolver is disposed (its socket must not falsify the probes) and INSIDE the try:
                    // a selection failure throws into the existing failure paths below — doh ⇒ degrade to gateway,
                    // forwarding ⇒ log + continue without redirection. The selection survives on the Session: rebuilt
                    // resolvers reuse it (the alias, once added, is this session's address until teardown).
                    var selection = (ResolverBindSelector ?? WinResolverBind.Select)(dnsPort);
                    s.DnsBindAddress = selection.Address;
                    s.DnsBindReuse = selection.ReuseAddress;
                    if (selection.IsMarkerAlias)
                    {
                        AppLog.Add($"dns: loopback :{dnsPort} is held by another service — the resolver took the marker alias {selection.Address}:{dnsPort} (system DNS will point at it; teardown removes the alias)");
                    }
                }

                // The redirecting kinds bind the chain's pick; zone-only never redirects and keeps plain loopback.
                var dnsBind = kind == ResolverKind.ZoneOnly ? IPAddress.Loopback : s.DnsBindAddress ?? IPAddress.Loopback;
                // plan resolver-self-name-nxdomain: the zone also answers THIS node's own name (the peer list never contains self) — read LIVE from the session, so an overlay-IP reassignment is reflected without a rebuild and there is no answer to lie about before registration. The lambda captures only s.
                var directory = new MeshDeviceDirectory(() => s.Node.GetPeers(), () => (name: s.Node.RegisteredName, ip: s.Node.OverlayIp));
                DnsServer dns;
                DohClient? doh = null;
                if (kind == ResolverKind.Doh)
                {
                    // Plan client-dns-modes: foreign names over DoH to the pinned provider — direct-doh escapes the full tunnel (Linux:
                    // SO_MARK; macOS/Windows: the provider host routes installed at routing setup), tunnel-doh rides it (mark 0 →
                    // catch-all / split, or the into-tunnel provider routes in LOCAL-default). upstreams: [] — ForwardQueryAsync then
                    // has nothing to fall back to: a provider outage is SERVFAIL, never plaintext :53 on the WAN.
                    var route = s.DnsMode == ClientDnsMode.TunnelDoh ? DohRoute.Tunnel : DohRoute.Direct;
                    Action<string> dohDiag = m => AppLog.Add($"[dns] {m}");
                    doh = DohClientFactory is { } f ? f(s.DohUrl!, route, s.DohPins!, dohDiag)
                        : new DohClient(s.DohUrl!, TimeSpan.FromSeconds(5), retries: 1, useSocketMark: OperatingSystem.IsLinux(), dohDiag, route: route, pinnedAddresses: s.DohPins);
                    try
                    {
                        dns = new DnsServer(directory, dnsPort, m => AppLog.Add($"[dns] {m}"), upstreams: [], DnsServer.ForwardMode.Doh, doh: doh, bind: dnsBind,
                            onForwardedAnswer: (name, ips, ttl) => { if (ExitRouting is { WantsObservation: true }) { s.Domains?.Record(name, ips, ttl); } }, reuseAddress: s.DnsBindReuse); // decision 4: observation reads the live wish — no rebuild when it flips
                    }
                    catch { doh.Dispose(); throw; } // a failed bind must not leak the client (the server owns it only once constructed)
                }
                else if (kind == ResolverKind.Forwarding)
                {
                    // Marked upstream socket (Linux): escapes the full-tunnel table AND the IDNETDNS redirect (-m mark RETURN). On macOS there is no SO_MARK — the dedicated 127.0.0.2 source plays that role in the pf rule instead. Either way a foreign query never loops back into this resolver; answers feed the session's IP→domain map.
                    dns = new DnsServer(directory, dnsPort, m => AppLog.Add($"[dns] {m}"), upstreams: s.DnsUpstreams!, DnsServer.ForwardMode.Direct, socketMark: MeshNode.SocketMark, bind: dnsBind, onForwardedAnswer: (name, ips, ttl) => s.Domains?.Record(name, ips, ttl), upstreamBind: OperatingSystem.IsMacOS() ? DnsServer.UpstreamSource : null, reuseAddress: s.DnsBindReuse);
                }
                else
                {
                    dns = new DnsServer(directory, dnsPort, m => AppLog.Add($"[dns] {m}"), bind: IPAddress.Loopback);
                }

                dns.Start();
                s.Dns = dns;
                s.Doh = doh;
                s.DnsEp = ep;
                s.DnsKind = kind;
                AppLog.Add(kind switch
                {
                    ResolverKind.Doh => $"local dns: udp {dnsBind}:{dns.Port} — *.idnet from the mesh, foreign names via DoH to {s.DohUrl} ({(s.DnsMode == ClientDnsMode.TunnelDoh ? "through the mesh" : "straight out this machine's own connection")}; no plain-UDP fallback)" + (observe ? " · answers feed per-domain exit routing" : ""),
                    // Plan exit-node-domain-capture: same plumbing as rule mode, but nothing is routed by it yet — say so.
                    ResolverKind.Forwarding when observeOnly => $"local dns: udp {dnsBind}:{dns.Port} — *.idnet from the mesh, foreign names forwarded to {string.Join(", ", s.DnsUpstreams!)} (observe-only capture for rule creation — no rules active)",
                    ResolverKind.Forwarding => $"local dns: udp {dnsBind}:{dns.Port} — *.idnet from the mesh, foreign names forwarded to {string.Join(", ", s.DnsUpstreams!)} (answers feed per-domain exit routing)",
                    _ when systemMode => $"local dns: udp {dnsBind}:{dns.Port} — *.idnet from the mesh only, nothing points at it; system DNS untouched (mode system)",
                    _ => $"local dns: udp {dnsBind}:{dns.Port} — *.idnet from the mesh only (foreign names REFUSED, system DNS unchanged)",
                });
            }
        }
        catch (Exception ex)
        {
            try { if (s.Dns is { } d) { d.DisposeAsync().AsTask().GetAwaiter().GetResult(); } } catch { /* best effort */ }
            s.Dns = null; s.Doh = null;
            if (kind == ResolverKind.Doh)
            {
                RemoveRedirect(s, "dns: system DNS redirection removed (the DoH resolver is gone)");
                return DegradeToGateway(s, $"the DoH resolver could not bind {s.DnsBindAddress ?? IPAddress.Loopback}:{dnsPort} ({ex.Message})"); // always re-runs the matrix — the second pass reports the inert verdict for the state that actually ended up live
            }
            // Gateway-mode forwarding (or the Windows bind-fallback chain itself) threw: no resolver observes anything now.
            // The chain's own message names every candidate it tried, so quoting it is the whole diagnosis.
            inertReason = rulesInert ? $"the local resolver could not bind: {ex.Message}" : null;
            AppLog.Add($"local dns: could not apply the DNS policy: {ex.Message} — continuing without it (the tunnel stays up)");
        }

        // The redirection follows the resolver's actual state, in reverse on teardown. Only installed while a live
        // DoH/forwarding resolver exists to receive into; removed again when it goes away or the session ends. A failed install is
        // NOT converged: retry it here (bounded backoff — this method runs off the control path) and again on every later call, so
        // one transient kernel fault cannot leave system DNS unredirected for the whole session.
        if (wantRedirect && s.Dns is { } liveDns && !s.DnsRedirectInstalled)
        {
            // Stub upstreams (systemd-resolved / mDNSResponder at 127.0.0.53): that daemon also sends udp/53 toward real DNS — let those escape, or it loops into us forever. A doh session derives the same flag from the upstreams when it has them.
            var escapeNonLocal = s.DnsUpstreams is { Count: > 0 } ups && ups.All(u => IPAddress.IsLoopback(u.Address));
            const int maxAttempts = 3; // a kernel not ready yet (nft at boot) heals within seconds — cover that in place…
            Exception? lastError = null;
            for (var attempt = 1; attempt <= maxAttempts && !s.DnsRedirectInstalled && !s.Cts.IsCancellationRequested; attempt++)
            {
                try
                {
                    _platform.SetupDnsRedirect(liveDns.Port, escapeNonLocal, s.DnsBindAddress);
                    s.DnsRedirectInstalled = true;
                    AppLog.Add(attempt > 1 ? $"dns: system DNS redirection installed on retry (attempt {attempt}) — an earlier attempt failed" : kind == ResolverKind.Doh ? $"dns: system DNS redirected through the local DoH resolver ({s.DnsMode.ToWire()})"
                        : observeOnly ? "dns: system DNS redirected through the local resolver — capturing domains for rule creation (no rules active yet)"
                        : "dns: system DNS redirected through the local resolver — per-domain exit routing is observing");
                }
                catch (Exception ex) { lastError = ex; }

                if (s.DnsRedirectInstalled || s.Cts.IsCancellationRequested)
                {
                    break; // installed, or the session is going away — teardown owns what exists
                }

                if (attempt < maxAttempts)
                {
                    AppLog.Add($"dns: could not install system-DNS redirection (attempt {attempt} of {maxAttempts}): {lastError!.Message} — retrying in 2 s");
                    try { Task.Delay(TimeSpan.FromSeconds(2), s.Cts.Token).GetAwaiter().GetResult(); } catch (OperationCanceledException) { break; } // session torn down mid-retry — teardown owns the rest
                }
            }

            if (!s.DnsRedirectInstalled && !s.Cts.IsCancellationRequested)
            {
                if (kind == ResolverKind.Doh)
                {
                    return DegradeToGateway(s, $"system DNS could not be redirected through the local resolver after {maxAttempts} attempts ({lastError!.Message})"); // nothing points at the DoH resolver — gateway steering is the working path; reconnect retries
                }

                // The resolver forwards, but nothing was pointed at it — the rules see no answers either way.
                inertReason = rulesInert ? $"system DNS redirection could not be installed after {maxAttempts} attempts: {lastError!.Message}" : null;
                AppLog.Add($"dns: could not install system-DNS redirection after {maxAttempts} attempts: {lastError.Message} — will retry on the next policy change; only names this machine resolves through {s.DnsBindAddress ?? IPAddress.Loopback}:{liveDns.Port} are observed meanwhile");
            }
        }
        else if (!wantRedirect)
        {
            RemoveRedirect(s, "dns: system DNS redirection removed (no exit-routing rules active)");
        }

        NoteObservationInert(s, rulesInert, inertReason);
        return false;
    }

    /// <summary>The inert reason when this machine's upstream capture came back empty (plan
    /// windows-exit-rules-dns-observation): a forwarding resolver has nothing to ask, so it stays zone-only and no answer
    /// is ever observed — the incident shape behind that plan (DHCP-assigned servers no v1 capture could read).</summary>
    private const string NoUpstreamsInertReason = "no upstream DNS servers were captured, so the local resolver stays zone-only";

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
        AppLog.Add($"exit-rules inert: DNS observation not running ({why}) — per-domain rules cannot match");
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

        try { _platform.TeardownDnsRedirect(); AppLog.Add(logLine); }
        catch (Exception ex) { AppLog.Add($"dns: could not remove system-DNS redirection: {ex.Message} — cleanup-routing will retry"); }
        s.DnsRedirectInstalled = false;
        s.DnsBindAddress = null;
        s.DnsBindReuse = false;
    }

    /// <summary>Flips THIS session to gateway-served DNS (plan client-dns-modes): logs why, drops the provider routes (handing
    /// their IPs back to the local-exit router) and asks the caller to re-run the matrix. Caller holds <c>_dnsGate</c>.</summary>
    private bool DegradeToGateway(Session s, string why)
    {
        if (!s.DnsMode.IsDoh())
        {
            return false; // gateway: already there; system (plan client-dns-system-mode): nothing to degrade from
        }

        AppLog.Add($"dns: {s.DnsMode.ToWire()} unavailable — {why}; this session falls back to gateway-served DNS (system DNS rides the tunnel to a Dns-capable exit node). Reconnect to retry.");
        s.DnsMode = ClientDnsMode.Gateway;
        if (s.ProviderRoutes is { } r)
        {
            s.ProviderRoutes = null;
            try { r.Dispose(); } catch { /* best effort */ }
            try { s.LocalExit?.Apply(); } catch (Exception e) { AppLog.Add($"local-exit: re-apply after the DNS degrade failed: {e.Message}"); }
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
            if (!s.DnsMode.IsDoh())
            {
                return; // degraded — nothing pinned any more
            }

            if (s.Doh is not { } doh)
            {
                continue;              // resolver between rebuilds — try again next round
            }

            IReadOnlyList<IPAddress>? fresh;
            try { fresh = await doh.ResolveAddressesAsync(doh.Host, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (Exception e) { AppLog.Add($"dns: DoH provider re-pin failed ({e.Message}) — keeping {string.Join(", ", s.DohPins ?? [])}"); continue; }
            if (fresh is null) { AppLog.Add($"dns: DoH provider re-pin got no answer — keeping {string.Join(", ", s.DohPins ?? [])}"); continue; }
            ApplyDohPins(s, fresh);
        }
    }

    /// <summary>Installs a new provider pin: routes first (old ones out, the local-exit router releases any route of its own
    /// for the new IPs, then ours in), then the DoH client — so no new connection ever goes to an unrouted address.</summary>
    private void ApplyDohPins(Session s, IReadOnlyList<IPAddress> pins)
    {
        lock (_dnsGate)
        {
            if (s.Cts.IsCancellationRequested || !s.DnsMode.IsDoh() || pins.Count == 0)
            {
                return;
            }

            var cur = s.DohPins ?? [];
            if (cur.Count == pins.Count && cur.All(pins.Contains))
            {
                return; // unchanged — keep the warm pool
            }

            s.DohPins = [.. pins];
            if (s.ProviderRoutes is { } r)
            {
                r.SetPins(s.DohPins);
                try { s.LocalExit?.Apply(); } catch (Exception e) { AppLog.Add($"local-exit: re-apply after the DoH re-pin failed: {e.Message}"); }
                r.Apply();
            }
            s.Doh?.UpdatePinnedAddresses(s.DohPins);
            AppLog.Add($"dns: DoH provider re-pinned to {string.Join(", ", s.DohPins)}");
            FireStateChanged();
        }
    }

    /// <summary>The session log's transport token (plan tcp-data-transport), read once registered: nothing for plain udp,
    /// <c> · tcp</c> when the data-link transport is in effect, and the fallback note when tcp was asked for but the
    /// server advertised no data-link (the node then runs on udp).</summary>
    internal static string TransportToken(DataTransport requested, DataTransport active) =>
        requested != DataTransport.Tcp ? "" : active == DataTransport.Tcp ? " · tcp" : " · tcp→udp (server lacks data-link)";

    private async Task PumpAsync(Session s)
    {
        var ct = s.Cts.Token;
        try
        {
            var startTask = Task.Run(() => s.Node.StartAsync(ct), ct);
            WatchForTunnelDeath(s, ct); // plan auto-reconnect: a pump exit that is not our own teardown re-establishes the session

            // Registration can fail for many reasons (refusal, PSK mismatch, server silence, socket error): surface the REAL one —
            // previously this task's fault went unobserved and every failure looked like a generic overlay-IP timeout.
            var ipWait = NetConfig.WaitForOverlayIpAsync(() => s.Node.OverlayIp, TimeSpan.FromSeconds(15));
            if (await Task.WhenAny(startTask, ipWait) == startTask && !ct.IsCancellationRequested && startTask.IsFaulted)
            {
                var reason = FailureReason(startTask); // null when the fault was our own cancellation — a graceful stop, not an error
                if (reason is not null) { await FailAsync(s, reason); return; }
            }

            var ip = ct.IsCancellationRequested ? null : await ipWait;
            if (ct.IsCancellationRequested)
            {
                return;
            }

            if (ip is null)
            {
                await FailAsync(s, "timed out waiting for an overlay IP from the server (check the config's PSK/client id against the server's web ui — revoked or unknown clients are refused)");
                return;
            }

            _platform.ConfigureInterface(s.Tun.Name, ip, s.Node.OverlaySubnet);
            s.ConfiguredIp = ip;
            AppLog.Add($"mesh up: {s.Tun.Name} = {ip}/{NetConfig.Prefix(s.Node.OverlaySubnet)} (server v{s.Node.ServerVersion ?? "?"})" + TransportToken(s.Params.Transport, s.Node.ActiveTransport));

            if (s.Params.ExitNode)
            {
                try
                {
                    _platform.SetupExitNodeNat();
                    AppLog.Add($"exit-node ON: this device advertises internet exit; forwarding + NAT for {IdNet.Core.Net.ExitNode.OverlaySpace} enabled");
                }
                catch (Exception ex)
                {
                    AppLog.Add($"exit-node: NAT/forwarding setup failed: {ex.Message} (needs root/CAP_NET_ADMIN — exit egress will not work until fixed)");
                }

                // Gateway DNS (plan gateway-doh-dns): the registration already advertised the capability (the pre-check in
                // ConnectCore passed), so bind for real now that we have an overlay IP. A failure here is a race against the
                // probe — degrade per plan decision 4: keep serving exit egress, stop advertising DNS and re-register without it.
                if (s.GwDnsEnabled)
                {
                    try
                    {
                        // CLI --doh-url (preset name or URL) overrides the machine-local file; both resolve through one place.
                        var provider = GatewayDnsSettings.Resolve(s.Params.MeshDohUrl) ?? GwConfig.ProviderUrl;
                        // plan resolver-self-name-nxdomain: same live self-provider as the local resolver above — read from s at query time, never captured values (gw.Start(ip)/rebind already follow IP changes).
                        var gw = new GatewayDns(provider, () => s.Node.GetPeers(), m => AppLog.Add(m), self: () => (name: s.Node.RegisteredName, ip: s.Node.OverlayIp));
                        gw.Start(ip);
                        s.GwDns = gw;
                        AppLog.Add($"gateway dns ON: serving mesh DNS at {ip}:53 — *.idnet from the directory, foreign names via DoH to {gw.ProviderUrl}");
                    }
                    catch (Exception ex)
                    {
                        AppLog.Add($"gateway dns: could not bind {ip}:53 ({ex.Message}) — continuing WITHOUT mesh DNS; re-advertising the registration without the capability so clients fall back to legacy :53 egress");
                        s.GwDnsEnabled = false; // no retry within this session (the port is taken or we lack permission)
                        s.Node.SetServeDns(false);
                        s.Node.ForceReconnect(); // re-register: the directory must reflect Dns=false, not a dead listener
                    }
                }
            }
            var peers = s.Node.GetPeers();
            AppLog.Add(peers.Count == 0 ? "connected devices: none yet" : $"connected devices ({peers.Count}): " +
                string.Join(", ", peers.Select(x => $"{(string.IsNullOrEmpty(x.Name) ? x.NodeIdHex[..Math.Min(8, x.NodeIdHex.Length)] : x.Name)} {x.OverlayIp}")));

            // Plan mesh-only-mode: zero host footprint — no default route / global rule, no local-exit base, no DoH
            // provider routes and no per-destination carve-ins (LocalExitRouter is never even created). Peer reachability
            // needs none of them: ConfigureInterface's overlay-subnet route above already carries it. Teardown paths stay
            // as-is (best-effort converge over nothing). MeshOnly and ExitNode are mutually exclusive (ConnectCore
            // refuses the combination), so this branch never steals an exit node's path.
            if (s.Params.MeshOnly)
            {
                AppLog.Add($"mesh only ON: no routes beyond {s.Node.OverlaySubnet} — internet and system DNS untouched");
            }
            else if (!s.Params.ExitNode) // an exit-node forwards other members' packets out its physical NIC; a default route via this TUN would capture those forwarded packets and loop them back into the mesh (its own PickExitPeer) instead of letting NAT send them out
            {
                var wantLocalBase = EffectiveDefault(s.Params.PreferredExitNodeId) == Gateway.Local; // plan local-exit-node: effective default "local" → everything exits directly unless carved per-destination into the tunnel
                if (wantLocalBase && _platform.LocalExitUnsupported is { } noLe)
                { AppLog.Add($"local exit node not supported on {_platform.Name}: {noLe} — falling back to full tunnel"); wantLocalBase = false; } // never dead-end this host's internet because the OS lacks per-destination routing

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

                    AppLog.Add(wantLocalBase
                        ? "local exit node ON: default route stays on the physical interface — only domains routed to a mesh node enter the tunnel"
                        : s.Node.HasGateway
                            ? "full-tunnel ON: default route via exit gateway"
                            : "full-tunnel armed, but no exit node advertised yet — internet stays down until one joins");
                    if (s.Params.LocalSubnets is { Count: > 0 } ls)
                    {
                        AppLog.Add($"local subnet bypass: {string.Join(", ", ls)}");
                    }

                    // Plan client-dns-modes (decisions 5, 7): the DoH provider routes — created BEFORE the local-exit router so its
                    // exclusion set is live from its first apply. direct-doh needs host routes only where the socket cannot escape
                    // by itself (macOS/Windows); tunnel-doh needs into-tunnel routes only in LOCAL-default, which only exists where
                    // per-destination routing does. Installed here — after routing setup, before the resolver goes live.
                    if (s.DnsMode.IsDoh() && s.DohPins is { Count: > 0 } pins
                        && (s.DnsMode == ClientDnsMode.DirectDoh ? !SocketMarkEscapes : _platform.LocalExitUnsupported is null))
                    {
                        s.ProviderRoutes = new DohProviderRoutes(_platform, direct: s.DnsMode == ClientDnsMode.DirectDoh, localDefault: wantLocalBase,
                            DohRoutesStatePath ?? ConfigPaths.File(DohProviderRoutes.StateFileName), m => AppLog.Add($"dns: {m}"));
                        s.ProviderRoutes.SetPins(pins);
                    }

                    // Plan local-exit-node: the per-destination router takes over from here. It re-applies itself on every map change, policy hot-reload and gateway pick; created only where the platform can do it (the fallback above already ruled out unsupported ones).
                    if (_platform.LocalExitUnsupported is null)
                    {
                        s.LocalExit = new LocalExitRouter(_platform, () => ExitRouting, s.Domains!, () => s.Node.PreferredGatewayNodeId, m => AppLog.Add($"local-exit: {m}"), LocalExitStatePath ?? ConfigPaths.File("local-exit-routes.json"), wantLocalBase,
                            excluded: ip => s.ProviderRoutes?.Owns(ip) == true, // plan client-dns-modes: pinned provider IPs belong to the provider routes — never both owners on one route
                            advertisedSubnetsProvider: () => s.Node.AdvertisedSubnetRoutes.Select(r => r.Cidr).ToList()); // plan exit-node-lan-access: the directory's LANs, read live at every apply (the node's event re-applies when they move)
                        s.LocalExit.ModeChanged += local => s.ProviderRoutes?.SetLocalDefault(local); // tunnel-doh routes follow the base live
                    }

                    try { s.LocalExit?.Apply(); } catch (Exception e) { AppLog.Add($"local-exit: initial apply failed: {e.Message} — the next observation change retries"); } // idempotent; a failure here must not kill an otherwise-good connect
                    s.ProviderRoutes?.Apply(); // never throws — a failed add is logged and retried on the next re-pin / base switch
                }
                catch (Exception ex)
                {
                    _platform.TeardownFullTunnel(s.Routing); // converges both bases: removes the global rule and flushes table 200 / the /1s
                    AppLog.Add($"could not enable {(wantLocalBase ? "local exit node" : "full-tunnel")} routing: {ex.Message} (the tunnel stays up without it — only mesh traffic is routed)");
                }
            }

            // Per-domain exit routing (plan exit-node-domain-rules): capture this machine's own upstreams ONCE per session —
            // mid-session resolv.conf churn applies on the next reconnect. Null elsewhere / when unreadable → zone-only, as before.
            s.DnsUpstreams = SystemNameservers.Capture();
            s.DnsRoutingReady = true; // plan client-dns-modes: routing + provider routes exist — the doh resolver and its redirection may go live now

            EnsureLocalDns(s, s.Node.Dns);
            if (s.DnsMode.IsDoh()) // plan mesh-only-mode: a mesh-only session's effective mode is ALWAYS gateway (no provider pin exists), so the re-pin loop below can never start for it
            {
                _ = Task.Run(() => RepinLoopAsync(s, ct)); // decision 2: periodic provider re-pin over DoH (ends with the session or a degrade) // the registration already seeded the policy (null = zone-only resolver) — forwarding + redirection only while rules are active
            }

            _reconAttempts = 0; // plan auto-reconnect: only a session that reached Connected resets the re-establishment budget — sessions that die before this cannot mint fresh windows
            State = TunnelState.Connected;
            Status = $"connected — {ip}";
            FireStateChanged();

            // A server restart resets its IP allocation counter: on (re)register the node may get a NEW overlay IP
            // while the kernel interface still holds the old one. Watch for reassignment and reconfigure.
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { break; }
                var cur = s.Node.OverlayIp;
                if (cur is null || cur.Equals(s.ConfiguredIp))
                {
                    continue;
                }

                try
                {
                    _platform.ConfigureInterface(s.Tun.Name, cur, s.Node.OverlaySubnet);
                    s.ConfiguredIp = cur;
                    AppLog.Add($"overlay IP reassigned: {s.Tun.Name} = {cur}/{NetConfig.Prefix(s.Node.OverlaySubnet)}");

                    // Plan gateway-doh-dns: the mesh-DNS listener must follow its address — re-bind to the new overlay IP,
                    // or clients steering :53 at the old one hit a dead port until this happens.
                    if (s.GwDnsEnabled && s.GwDns is { } gw)
                    {
                        try { gw.Start(cur); AppLog.Add($"gateway dns: rebound to {cur}:53 after the overlay-IP change"); }
                        catch (Exception e2)
                        {
                            AppLog.Add($"gateway dns: could not rebind to {cur} ({e2.Message}) — mesh DNS down for this session; re-advertising without it so clients fall back to legacy :53 egress");
                            s.GwDnsEnabled = false; // no further retries within the session
                            s.Node.SetServeDns(false);
                            s.Node.ForceReconnect();
                        }
                    }

                    if (State == TunnelState.Connected) { Status = $"connected — {cur}"; FireStateChanged(); }
                }
                catch (Exception e) { AppLog.Add($"could not apply new overlay IP {cur}: {e.Message}"); }
            }

            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException) { /* graceful disconnect/shutdown */ }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                AppLog.Add($"ERROR: {ex}");
                await FailAsync(s, ex.Message);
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

    /// <summary>Registration/connect failure: tear everything down and surface the error in the status line.</summary>
    private async Task FailAsync(Session s, string message)
    {
        AppLog.Add($"connect failed: {message}");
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
                    AppLog.Add($"tun pump exited unexpectedly: {why}"); // a dead read loop means the tunnel died either way — re-establish below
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
        ConnectParams? single = null; CancellationTokenSource cts;
        lock (_gate)
        {
            if (_reconCts is not null)
            {
                return; // already armed — idempotent
            }

            var cur = _session;
            single = cur?.Params;
            if (single is null) { AppLog.Add($"reconnect: tunnel died ({reason}) but no active session to re-establish — not arming"); return; }
            cts = new CancellationTokenSource(); _reconCts = cts;
        }
        _reconAttempts = 0; // one budget per failure sequence (reset only by a Connected state that held, or on arm for the next sequence)
        AppLog.Add($"tunnel lost mid-session ({reason}) — auto-reconnecting (up to {MeshNode.MaxReconnectAttempts} attempts)");
        State = TunnelState.Connecting; Status = "reconnecting…"; FireStateChanged();
        _ = Task.Run(() => ReconnectAsync(cts, single));
    }

    /// <summary>The bounded re-establishment loop: tear down what remains of the dead session (stats end reason "tunnel lost" keeps stats.json honest), reconnect with the captured params, and wait for it to actually reach Connected — Connect() returns as soon as the pump exists, so a registration failure only surfaces 15 s later inside PumpAsync. Exhaustion → Idle + visible error; cancellation (user intent) → silent exit.</summary>
    private async Task ReconnectAsync(CancellationTokenSource cts, ConnectParams single)
    {
        var ct = cts.Token;
        try
        {
            while (!ct.IsCancellationRequested && _reconAttempts < MeshNode.MaxReconnectAttempts)
            {
                await TeardownCurrentAsync("tunnel lost").ConfigureAwait(false); // clean slate (no-op when already down — a failed attempt's own FailAsync tears it down)

                State = TunnelState.Connecting;
                Status = $"reconnecting… (attempt {_reconAttempts + 1}/{MeshNode.MaxReconnectAttempts})";
                FireStateChanged();

                string? err = ConnectCore(single);
                if (err is not null) { AppLog.Add($"reconnect attempt {_reconAttempts + 1} failed: {err}"); _reconAttempts++; }
                else if (!await AwaitSessionSettledAsync(ct).ConfigureAwait(false)) { AppLog.Add($"reconnect attempt {_reconAttempts + 1} did not reach a connected session (registration failure or teardown)"); _reconAttempts++; }
                else if (CurrentTunDead()) { AppLog.Add($"reconnect attempt {_reconAttempts + 1} reached Connected but its TUN pump is already dead — retrying"); _reconAttempts++; }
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
            lock (_gate)
            {
                if (ReferenceEquals(_reconCts, cts))
                {
                    _reconCts = null;
                }
            } // a superseding user connect already took the slot out from under us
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
        AppLog.Add($"auto-reconnect loop stopped ({why})");
        try { cts.Cancel(); } catch (ObjectDisposedException) { /* already gone */ }
    }

    private async Task TeardownAsync(Session s, string finalStatus, bool logFinal = true)
    {
        if (s.TornDown)
        {
            return;
        }

        s.TornDown = true;
        var routing = s.Routing; // captured before the session fields are cleared — the platform needs the server/overlay IPs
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
            // Synchronously, under _dnsGate: an in-flight policy hot-swap (OnDnsPolicyChanged / OnExitRoutingChanged ->
            // EnsureLocalDns) must not rebuild the resolver or reinstall the redirection after teardown — and both removals
            // happen here so they cannot race a re-apply. The cancellation above is what makes a racing EnsureLocalDns bail out.
            lock (_dnsGate)
            {
                if (s.Dns is { } dns) { try { dns.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* best effort */ } s.Dns = null; }
                s.Doh = null; // disposed with its DnsServer above
                if (s.DnsRedirectInstalled)
                {
                    try { _platform.TeardownDnsRedirect(); AppLog.Add("dns: system DNS redirection removed"); }
                    catch { /* best effort — cleanup-routing retries on the next start */ }
                    s.DnsRedirectInstalled = false;
                    s.DnsBindAddress = null;
                    s.DnsBindReuse = false;
                }
                if (s.ProviderRoutes is { } pr) { s.ProviderRoutes = null; try { pr.Dispose(); } catch { /* best effort — cleanup-routing reads its state file */ } } // plan client-dns-modes: provider routes go with the resolver, before the global routing flush
            }
            try { s.LocalExit?.Dispose(); s.LocalExit = null; } catch { /* already gone */ } // per-destination routes go BEFORE the global rule/table flush (plan local-exit-node) — and it unsubscribes from the map first, so a racing Record cannot re-apply mid-teardown
            if (s.GwDns is { } gwDns)
            {
                try { await gwDns.DisposeAsync(); s.GwDns = null; } catch { /* already gone */ } // plan gateway-doh-dns: release :53 before the node (and its directory view) goes away
            }

            try { s.Capture?.FlushNow(); } catch { /* best effort */ } // plan exit-node-domain-capture: final snapshot of this round for CLI readers BEFORE the registry goes away…
            try { s.Capture?.Dispose(); s.Capture = null; } catch { /* already gone */ }  // …then stop mirroring (unsubscribes from the map)
            try { s.Domains?.Dispose(); } catch { /* already gone */ } // per-session IP→domain map (plan exit-node-domain-rules)
            _platform.TeardownFullTunnel(routing); // idempotent + best-effort on the platform side — removes whatever global rule this session's mode installed
            try
            {
                s.Node.LinkLost -= ForwardLinkLost;
                s.Node.LinkRestored -= ForwardLinkRestored;
                if (s.DnsPolicyHandler is { } h)
                {
                    s.Node.DnsPolicyChanged -= h;
                }

                if (s.SubnetRoutesHandler is { } sh)
                {
                    s.Node.AdvertisedSubnetRoutesChanged -= sh; // plan exit-node-lan-access: same exact-delegate rule as the DNS policy handler
                }

                if (s.UpdateHandler is { } uh)
                {
                    s.Node.UpdateChanged -= uh; // plan client-auto-update: same exact-delegate rule as the DNS policy handler
                }
            }
            catch { /* never subscribed */ }
            await s.Node.DisposeAsync();
        }
        catch (Exception e) { AppLog.Add($"teardown: {e.Message}"); }
        try { s.Tun.Dispose(); } catch { /* best effort */ }

        State = TunnelState.Idle;
        Status = finalStatus;
        if (logFinal)
        {
            AppLog.Add(finalStatus);
        }

        FireStateChanged();
        await Task.CompletedTask;
    }

    private void FireStateChanged() => StateChanged?.Invoke();
}
