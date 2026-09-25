using System.Diagnostics;
using System.IO;
using System.Net;
using IdNet.Core;

namespace IdNet.Client;

public enum TunnelState { Idle, Connecting, Connected }

/// <summary>Everything needed to join a mesh, resolved from a profile (or a one-time config): the same inputs the
/// CLI's <c>up</c> takes. <see cref="Psk"/> is raw bytes; hex parsing/validation happens at the profile/API layer.
/// No DNS settings (plan server-controlled-dns): the server delivers the DNS endpoint at registration and updates
/// it over the control channel.</summary>
public sealed record ConnectParams(
    string ProfileLabel, string Host, int TcpPort, int UdpPort, byte[] Psk,
    string NodeKeyHex, string NetworkId, string? DeviceName,
    bool FullTunnel, bool Stealth, bool ExitNode = false,
    IReadOnlyList<string>? LocalSubnets = null, bool ExtendedMode = false,
    string? PreferredExitNodeId = null);

/// <summary>The desktop client's tunnel engine: the exact lifecycle the CLI's <c>up</c> runs (TUN create, register,
/// address the interface, optional full-tunnel policy routing, overlay-IP reassignment watch, teardown on stop),
/// wrapped as a state machine the web UI and tray can drive. Reuses IdNet.Core verbatim — no protocol code lives here.</summary>
public sealed class Engine
{
    private sealed class Session
    {
        public required LinuxTun Tun;
        public required MeshNode Node;
        public required CancellationTokenSource Cts;
        public required ConnectParams Params;
        public DnsServer? Dns;    // local resolver (plan server-controlled-dns): 127.0.0.1:5353, stopped before the node
        public DnsEndpoint? DnsEp; // the policy endpoint the resolver is currently configured for (hot-swap marker)
        public Action<DnsEndpoint?>? DnsPolicyHandler; // the exact DnsPolicyChanged delegate — unsubscribed on teardown
        public required DateTime StartedUtc;
        public IPAddress? ConfiguredIp;
        public bool TornDown; // TeardownAsync can be reached twice (error path + finally); only the first counts
        public int HopIndex; // position in the chain (0 = first hop)
        public ProcessWatcher? Watcher; // extended mode: per-app PID watcher
        public DnsInterceptor? Interceptor; // extended mode: DNS interceptor for domain rules
    }

    private readonly object _gate = new();
    private readonly object _dnsGate = new(); // serializes local-resolver (re)builds: pump thread vs DnsPolicyChanged hot-swaps
    private Session? _session;
    private List<Session>? _chain; // non-null when a chain connection is active

    // In-session auto-reconnect (plan auto-reconnect): the TUN device can die mid-session (fd read error, interface reset) while the node keeps "running" — this loop re-establishes the session with its captured params. Bounded by MeshNode.MaxReconnectAttempts; user Connect/Disconnect/Shutdown cancels it via _reconCts.
    private CancellationTokenSource? _reconCts; // non-null while ReconnectAsync runs (under _gate) — doubles as the idempotent "loop armed" flag
    private int _reconAttempts;                 // failures in the current sequence: reset when a session reaches Connected, and on arm for each fresh failure sequence

    /// <summary>A tunnel session's identity + start time — for the stats session record.</summary>
    public sealed record SessionInfo(DateTime StartedUtc, string Profile, string Host, string? Network, bool FullTunnel, bool Stealth);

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

    /// <summary>The active session's live traffic/loss counters (null when idle) — the stats sampler's tick source.
    /// For chain connections, aggregates traffic across all hops.</summary>
    public TrafficStats? Traffic
    {
        get
        {
            List<Session>? chain;
            Session? single;
            lock (_gate) { chain = _chain; single = _session; }
            if (chain is not null)
            {
                long tunTx = 0, tunRx = 0, tunTxP = 0, tunRxP = 0, udpTx = 0, udpRx = 0;
                long dropNp = 0, dropNe = 0, dropUr = 0, dropQo = 0, rxAf = 0, stale = 0;
                foreach (var s in chain)
                {
                    var t = s.Node.GetTrafficStats();
                    tunTx += t.TunTxBytes; tunRx += t.TunRxBytes;
                    tunTxP += t.TunTxPackets; tunRxP += t.TunRxPackets;
                    udpTx += t.UdpTxBytes; udpRx += t.UdpRxBytes;
                    dropNp += t.DropNoPeer; dropNe += t.DropNoExit;
                    dropUr += t.DropUnroutable; dropQo += t.DropQueueOverflow;
                    rxAf += t.RxAuthFailed; stale += t.StaleSessions;
                }
                return new TrafficStats(tunTx, tunRx, tunTxP, tunRxP, udpTx, udpRx, dropNp, dropNe, dropUr, dropQo, rxAf, stale);
            }
            return single is null ? null : single.Node.GetTrafficStats();
        }
    }

    public TunnelState State { get; private set; } = TunnelState.Idle;
    public string Status { get; private set; } = "idle";
    public string? ProfileLabel => _session?.Params.ProfileLabel;
    public bool FullTunnel => _session?.Params.FullTunnel ?? false;
    public bool Stealth => _session?.Params.Stealth ?? false;
    public bool ExitNode => _session?.Params.ExitNode ?? false;
    public IPAddress? OverlayIp => _session?.Node.OverlayIp;
    public string Subnet => _session?.Node.OverlaySubnet ?? "100.64.0.0/16";
    public string? ServerVersion => _session?.Node.ServerVersion;
    public string NodeIdHex => _session?.Node.NodeIdHex ?? "";

    /// <summary>The local DNS resolver's loopback port (plan server-controlled-dns): the <see cref="DnsRedirect"/>
    /// nat chain points the host's udp/tcp 53 at <c>127.0.0.1:&lt;port&gt;</c> while the server's DNS policy is
    /// active. Null while no session is up or the bind failed.</summary>
    public const int LocalDnsPort = 5353;

    /// <summary>The live session's local resolver port (null when the resolver is not running) — shown in the UI.
    /// For chains the resolver rides on the last hop.</summary>
    public int? LocalResolverPort
    {
        get
        {
            List<Session>? chain;
            Session? single;
            lock (_gate) { chain = _chain; single = _session; }
            var s = chain is not null ? chain[^1] : single;
            return s?.Dns?.Port;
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

    /// <summary>The node id of the currently active exit-node gateway (null when none).</summary>
    public string? ActiveGatewayNodeId
    {
        get { var s = _session; return s?.Node.ActiveGatewayNodeId; }
    }

    /// <summary>Select a preferred exit-node at runtime without reconnecting. Pass null to clear preference (auto-pick).
    /// Returns an error message or null on success.</summary>
    public string? SelectGateway(string? nodeIdHex)
    {
        Session? s;
        lock (_gate) s = _session;
        if (s is null) return "no active session — connect first";
        if (nodeIdHex is not null && !s.Node.GetAvailableGateways().Any(g => g.NodeIdHex == nodeIdHex))
            return $"unknown gateway '{nodeIdHex}'";
        s.Node.SetPreferredGateway(nodeIdHex);
        AppLog.Add(nodeIdHex is null ? "gateway: preference cleared (auto-pick)" : $"gateway: selected exit-node {nodeIdHex}");
        FireStateChanged();
        return null;
    }

    /// <summary>The extended-mode DNS interceptor's TTL-tracked cache of resolved include-domain IPs (null when no
    /// session or the interceptor is not running) — the /api/dns-cache debug surface.</summary>
    public IReadOnlyDictionary<string, DnsCacheEntry>? ExtendedDnsCache => _session?.Interceptor?.GetCache();

    /// <summary>Start joining. Returns a human-readable error (state stays Idle) or null once the session is running
    /// (state Connecting — it flips to Connected on its own once the server hands out the overlay IP). All fallible
    /// work (DNS, keys, TUN) happens OUTSIDE the state lock; the lock only swaps the session. A user Connect supersedes an armed auto-reconnect loop.</summary>
    public string? Connect(ConnectParams p) { DisarmReconnectLoop("user connect"); return ConnectCore(p); }

    private string? ConnectCore(ConnectParams p)
    {
        IPEndPoint tcpEp, udpEp;
        try { tcpEp = NetConfig.ResolveEp(p.Host, p.TcpPort); udpEp = NetConfig.ResolveEp(p.Host, p.UdpPort); }
        catch (Exception ex) { return $"cannot reach '{p.Host}': {ex.Message}"; }

        KeyPair kp;
        try
        {
            // The per-client identity minted by the server (nodeKeyHex in the imported config).
            var priv = Convert.FromHexString(p.NodeKeyHex);
            if (priv.Length != 32) throw new FormatException("node key is not a 32-byte X25519 private key");
            kp = KeyPair.FromPrivate(priv);
        }
        catch (Exception ex) { return $"bad key material: {ex.Message} — import a fresh config from the server's web ui"; }

        LinuxTun tun;
        try { tun = new LinuxTun("idnet%d"); }
        catch (Exception ex) { return $"cannot create TUN device: {ex.Message} (run as root or grant CAP_NET_ADMIN)"; }

        try
        {
            var cts = new CancellationTokenSource();
            // No DnsServers: the server is the DNS authority (plan server-controlled-dns) — the delivered endpoint
            // is the gateway's overlay IP, already a peer in the mesh's ip→node map.
            var node = new MeshNode(kp, p.Psk, tun, new MeshNode.Options(
                tcpEp, udpEp,
                AdvertiseGateway: p.ExitNode,
                FullTunnel: p.FullTunnel, Stealth: p.Stealth,
                Diag: m => AppLog.Add($"[diag] {m}"),
                NetworkId: p.NetworkId, Name: p.DeviceName,
                PreferredGatewayNodeId: p.PreferredExitNodeId));
            // One handler instance, kept on the session: the DnsPolicyChanged event must be unsubscribed with the
            // SAME delegate (a fresh lambda would never match), and the teardown path only sees the session.
            Action<DnsEndpoint?> dnsPolicyHandler = ep => OnDnsPolicyChanged(node, ep);
            node.PeerPresenceChanged += ForwardPresence;
            node.LinkLost += ForwardLinkLost;
            node.LinkRestored += ForwardLinkRestored;
            node.DnsPolicyChanged += dnsPolicyHandler; // runtime DNS policy (registration seed + DnsPolicy frames)

            Session? session = null;
            lock (_gate)
            {
                if (_session is not null)
                {
                    node.PeerPresenceChanged -= ForwardPresence; // lost a race: tear down below
                    node.LinkLost -= ForwardLinkLost;
                    node.LinkRestored -= ForwardLinkRestored;
                    node.DnsPolicyChanged -= dnsPolicyHandler;
                }
                else
                {
                    session = new Session { Tun = tun, Node = node, Cts = cts, Params = p, StartedUtc = DateTime.UtcNow, DnsPolicyHandler = dnsPolicyHandler };
                    _session = session;
                }
            }
            if (session is null)
            {
                cts.Cancel();
                try { node.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
                tun.Dispose();
                return "already connected or connecting — disconnect first";
            }
            State = TunnelState.Connecting;
            Status = $"connecting to {p.Host} (control :{p.TcpPort}, data udp :{p.UdpPort})…";
            AppLog.Add($"connect: profile '{p.ProfileLabel}' -> {p.Host} (control :{p.TcpPort}, data udp :{p.UdpPort})" +
                (p.FullTunnel ? " · full tunnel" : "") + (p.Stealth ? " · stealth" : "") +
                (string.IsNullOrEmpty(p.NetworkId) ? "" : $" · network '{p.NetworkId}'") +
                $" as {node.NodeIdHex}");
            FireStateChanged();
            SessionStarted?.Invoke(new SessionInfo(session.StartedUtc, p.ProfileLabel, p.Host, p.NetworkId, p.FullTunnel, p.Stealth));
            _ = Task.Run(() => PumpAsync(session));
            return null;
        }
        catch (Exception ex)
        {
            try { tun.Dispose(); } catch { }
            return $"connect failed: {ex.Message}";
        }
    }

    /// <summary>Leave the mesh (graceful: cancels the session, tears down full-tunnel routing, closes TUN/node).
    /// Resolves once teardown completes; safe to call when idle. For chain connections, tears down all hops
    /// in reverse order.</summary>
    public async Task DisconnectAsync()
    {
        DisarmReconnectLoop("user disconnect"); // no reconnect loop survives an intentional disconnect — silent, no further attempts
        List<Session>? chain;
        Session? session;
        lock (_gate) { chain = _chain; session = _session; }
        if (chain is not null)
        {
            Status = "disconnecting…";
            FireStateChanged();
            await TeardownChainAsync(chain, "disconnected");
            return;
        }
        if (session is null) return;
        Status = "disconnecting…";
        FireStateChanged();
        session.Cts.Cancel();
        await TeardownAsync(session, "disconnected");
    }

    /// <summary>Hard shutdown used at process exit: tears down whatever session exists, best effort, no await storms.</summary>
    public void Shutdown()
    {
        DisarmReconnectLoop("shutdown"); // no reconnect loop may outlive the process
        List<Session>? chain;
        Session? session;
        lock (_gate) { chain = _chain; session = _session; }
        if (chain is not null)
        {
            foreach (var s in chain) s.Cts.Cancel();
            _ = Task.Run(async () => await TeardownChainAsync(chain, "stopped", logFinal: false));
            return;
        }
        if (session is null) return;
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
        lock (_gate) s = _session;
        if (s is null || !ReferenceEquals(s.Node, node)) return;
        ApplyDnsPolicy(s, endpoint);
    }

    /// <summary>Chain variant: the resolver rides on the LAST hop's session (its mesh is the egress), so the
    /// handler captures that session directly instead of resolving it through <c>_session</c>.</summary>
    private void OnChainDnsPolicyChanged(Session s, DnsEndpoint? endpoint) => ApplyDnsPolicy(s, endpoint);

    private void ApplyDnsPolicy(Session s, DnsEndpoint? endpoint)
    {
        AppLog.Add(endpoint is null
            ? "dns policy: the server no longer serves DNS for this network — system redirection off, resolver zone-only"
            : $"dns policy: the server now serves DNS at {endpoint.Ip}:{endpoint.Port} — rerouting the local resolver");
        _ = Task.Run(() => EnsureLocalDns(s, endpoint));
    }

    /// <summary>(Re)builds the session's local DNS resolver to match the DNS policy (plan server-controlled-dns):
    /// a <see cref="DnsServer"/> on 127.0.0.1:<see cref="LocalDnsPort"/> that answers <c>*.idnet</c> from the live
    /// mesh peers and forwards foreign names to the delivered endpoint (the gateway's overlay IP — mesh-routable in
    /// every mode, so the UNMARKED socket needs no special routing). A null policy keeps the resolver running
    /// zone-only (foreign names REFUSED — the existing no-upstream behavior) and takes the system redirection off.
    /// The <see cref="DnsRedirect"/> nat chain is installed only while a policy is active. Best effort — a bind
    /// failure or an iptables failure logs and continues, never taking the tunnel down. Called from the pump thread
    /// at session start and from <see cref="OnDnsPolicyChanged"/> (hot-swap); <c>_dnsGate</c> serializes them.</summary>
    private void EnsureLocalDns(Session s, DnsEndpoint? ep)
    {
        lock (_dnsGate)
        {
            if (s.Cts.IsCancellationRequested) return; // teardown is running (or done) — never build a resolver for a dead session
            if (Equals(s.DnsEp, ep) && s.Dns is not null) return; // the (re)registration repeated the policy
            s.DnsEp = ep;
            try
            {
                if (s.Dns is { } old) { try { old.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* best effort */ } s.Dns = null; }
                var directory = new MeshDeviceDirectory(() => s.Node.GetPeers(), s.Params.NetworkId);
                var dns = new DnsServer(directory, LocalDnsPort, m => AppLog.Add($"[dns] {m}"),
                    upstreams: ep is null ? [] : [new IPEndPoint(IPAddress.Parse(ep.Ip), ep.Port)],
                    forwardMode: DnsServer.ForwardMode.Direct, socketMark: 0, bind: IPAddress.Loopback);
                dns.Start();
                s.Dns = dns;
                try
                {
                    if (ep is null) DnsRedirect.Remove();
                    else DnsRedirect.Install(LocalDnsPort);
                }
                catch (Exception re)
                {
                    AppLog.Add($"system dns redirect: could not {(ep is null ? "remove" : "install")} the {DnsRedirect.Chain} chain: {re.Message} — the resolver still answers on 127.0.0.1:{dns.Port}");
                }
                AppLog.Add(ep is null
                    ? $"local dns: udp 127.0.0.1:{dns.Port} — *.idnet from the mesh only (no server DNS policy — foreign names REFUSED, system redirection off)"
                    : $"local dns: udp 127.0.0.1:{dns.Port} — *.idnet from the mesh, foreign names via the mesh to {ep.Ip}:{ep.Port} (system DNS redirected)");
            }
            catch (Exception ex)
            {
                try { if (s.Dns is { } d) d.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* best effort */ }
                s.Dns = null;
                AppLog.Add($"local dns: could not apply the DNS policy: {ex.Message} — continuing without it (the tunnel stays up)");
            }

            // Extended mode keeps its DNS interceptor in step with the policy: a late-arriving endpoint activates
            // domain rules that were skipped at connect; an updated one re-points the mesh upstream. Under _dnsGate,
            // so this cannot race the resolver rebuild above or the teardown's dispose below.
            if (s.Params.ExtendedMode && ep is not null)
            {
                try
                {
                    // s.Node.Dns IS this endpoint by now, so TryStartDnsInterceptor picks it up as mesh upstream.
                    if (s.Interceptor is null) TryStartDnsInterceptor(s, DomainRuleStore.Load().Where(r => r.Enabled).ToList());
                    else s.Interceptor.SetMeshUpstreams([new IPEndPoint(IPAddress.Parse(ep.Ip), ep.Port)]);
                }
                catch { /* best effort — the tunnel and its routing are already up */ }
            }

            FireStateChanged(); // the UI surfaces the resolver port + status
        }
    }

    /// <summary>Starts the extended-mode runtime services (best effort — a failure logs and continues, never taking
    /// the tunnel down): the per-app cgroup watcher and the DNS interceptor with its marked-:53 redirect. Rules are
    /// snapshotted from their stores at connect time; mid-session edits apply on the next connect.</summary>
    private void StartExtendedServices(Session s)
    {
        try
        {
            var appRules = AppRuleStore.Load().Where(r => r.Enabled).ToList();
            if (appRules.Count > 0 && !ProcessWatcher.CgroupsAvailable())
                AppLog.Add("extended: no cgroup v2 hierarchy on this host — per-app rules inactive");
            else if (appRules.Count > 0)
            {
                s.Watcher = new ProcessWatcher(appRules, m => AppLog.Add($"[ext] {m}"));
                s.Watcher.Start(); // throws when the cgroup leaf cannot be created (needs root)
                AppLog.Add($"extended: per-app routing ON — {appRules.Count} rule(s), matched processes move to /sys/fs/cgroup/{AppRouting.CgroupName}/apps");
            }
        }
        catch (Exception ex)
        {
            try { s.Watcher?.Dispose(); } catch { }
            s.Watcher = null;
            AppLog.Add($"extended: per-app routing unavailable: {ex.Message} — domain rules unaffected");
        }

        var domainRules = DomainRuleStore.Load().Where(r => r.Enabled).ToList();
        if (domainRules.Count > 0) TryStartDnsInterceptor(s, domainRules);
    }

    /// <summary>Starts the DNS interceptor + IDNET_EXT_DNS redirect for a session with enabled domain rules. Needs
    /// the server's DNS policy endpoint as mesh upstream; without it the rules stay inactive (a later policy update
    /// activates them via EnsureLocalDns). Best effort — on failure nothing is left half-installed.</summary>
    private void TryStartDnsInterceptor(Session s, IReadOnlyList<DomainRule> rules)
    {
        if (s.Interceptor is not null || rules.Count == 0) return; // already running / nothing to route
        var ep = s.Node.Dns;
        if (ep is null || !IPAddress.TryParse(ep.Ip, out _))
        {
            AppLog.Add("extended: no server DNS policy yet — domain rules inactive until the policy arrives or reconnect");
            return;
        }
        try
        {
            var engine = new DomainRuleEngine(rules);
            s.Interceptor = new DnsInterceptor(DnsInterceptor.DefaultPort, engine, [new IPEndPoint(IPAddress.Parse(ep.Ip), ep.Port)], SystemDns.Nameservers(), m => AppLog.Add($"[ext] {m}"));
            s.Interceptor.Start(); // throws when 127.0.0.1:1053 is taken — the redirect must not point at a dead port
            AppRouting.InstallDnsRedirect(DnsInterceptor.DefaultPort);
            AppLog.Add($"extended: per-domain routing ON — {rules.Count} rule(s), mesh DNS {ep.Ip}:{ep.Port}, marked :53 → 127.0.0.1:{DnsInterceptor.DefaultPort}");
        }
        catch (Exception ex)
        {
            try { s.Interceptor?.Dispose(); } catch { }
            s.Interceptor = null;
            AppRouting.RemoveDnsRedirect(); // never leave a redirect pointing at a dead port
            AppLog.Add($"extended: per-domain routing unavailable: {ex.Message}");
        }
    }

    private async Task PumpAsync(Session s)
    {
        var ct = s.Cts.Token;
        try
        {
            _ = Task.Run(() => s.Node.StartAsync(ct), ct);
            WatchForTunnelDeath(s, ct); // plan auto-reconnect: a pump exit that is not our own teardown re-establishes the session

            var ip = await NetConfig.WaitForOverlayIpAsync(s.Node, TimeSpan.FromSeconds(15));
            if (ct.IsCancellationRequested) return;
            if (ip is null)
            {
                await FailAsync(s, "timed out waiting for an overlay IP from the server (check the config's PSK/client id against the server's web ui — revoked or unknown clients are refused)");
                return;
            }

            NetConfig.ConfigureInterface(s.Tun.Name, ip, s.Node.OverlaySubnet);
            s.ConfiguredIp = ip;
            AppLog.Add($"mesh up: {s.Tun.Name} = {ip}/{NetConfig.Prefix(s.Node.OverlaySubnet)} (server v{s.Node.ServerVersion ?? "?"})");

            if (s.Params.ExitNode)
            {
                try
                {
                    IdNet.Core.ExitNode.SetupNat();
                    AppLog.Add($"exit-node ON: this device advertises internet exit; forwarding + MASQUERADE for {IdNet.Core.ExitNode.OverlaySpace} enabled");
                }
                catch (Exception ex)
                {
                    AppLog.Add($"exit-node: NAT/forwarding setup failed: {ex.Message} (needs root/CAP_NET_ADMIN — exit egress will not work until fixed)");
                }
            }
            var peers = s.Node.GetPeers();
            AppLog.Add(peers.Count == 0 ? "connected devices: none yet" : $"connected devices ({peers.Count}): " +
                string.Join(", ", peers.Select(x => $"{(string.IsNullOrEmpty(x.Name) ? x.NodeIdHex[..Math.Min(8, x.NodeIdHex.Length)] : x.Name)} {x.OverlayIp}")));

            if (s.Params.FullTunnel)
            {
                try
                {
                    NetConfig.SetupFullTunnel(s.Tun.Name, localSubnets: s.Params.LocalSubnets);
                    AppLog.Add(s.Node.HasGateway
                        ? "full-tunnel ON: default route via exit gateway"
                        : "full-tunnel armed, but no exit node advertised yet — internet stays down until one joins");
                    if (s.Params.LocalSubnets is { Count: > 0 } ls)
                        AppLog.Add($"local subnet bypass: {string.Join(", ", ls)}");
                }
                catch (Exception ex)
                {
                    NetConfig.TeardownFullTunnel();
                    AppLog.Add($"could not enable full tunnel: {ex.Message} (tunnel kept up in split mode)");
                }
            }

            if (s.Params.ExtendedMode)
            {
                try
                {
                    NetConfig.SetupExtendedRouting(s.Tun.Name, localSubnets: s.Params.LocalSubnets);
                    // BEFORE EnsureLocalDns on purpose: the IDNET_EXT_DNS OUTPUT jump must precede the generic
                    // system-DNS chain's so marked :53 queries reach the interceptor first.
                    StartExtendedServices(s);
                    AppLog.Add("extended mode ON: per-app and per-domain routing enabled");
                }
                catch (Exception ex)
                {
                    NetConfig.TeardownExtendedRouting(localSubnets: s.Params.LocalSubnets);
                    try { s.Watcher?.Dispose(); } catch { } s.Watcher = null;
                    try { s.Interceptor?.Dispose(); } catch { } s.Interceptor = null;
                    AppLog.Add($"could not enable extended mode: {ex.Message} (tunnel kept up without extended routing)");
                }
            }

            EnsureLocalDns(s, s.Node.Dns); // the registration already seeded the policy (null = zone-only resolver)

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
                if (cur is null || cur.Equals(s.ConfiguredIp)) continue;
                try
                {
                    NetConfig.ConfigureInterface(s.Tun.Name, cur, s.Node.OverlaySubnet);
                    s.ConfiguredIp = cur;
                    AppLog.Add($"overlay IP reassigned: {s.Tun.Name} = {cur}/{NetConfig.Prefix(s.Node.OverlaySubnet)}");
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
                await TeardownAsync(s, "disconnected", logFinal: false);
        }
    }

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
                while (!ct.IsCancellationRequested && s.Node.TunPump is null) await Task.Delay(50, ct).ConfigureAwait(false); // StartAsync assigns the pump right after registration
                var pump = s.Node.TunPump; if (pump is null || ct.IsCancellationRequested) return;
                try { await pump.ConfigureAwait(false); } catch (OperationCanceledException) { /* intentional teardown */ return; } catch { /* unexpected fault — a dead read loop means the tunnel died either way */ }
            }
            catch (OperationCanceledException) { return; } // session torn down while waiting for registration to finish

            if (!s.Cts.IsCancellationRequested && IsCurrentSession(s)) ArmReconnect("tun pump exited");
        });
    }

    /// <summary>True when this session is still THE active one — a stale pump exit from an already-superseded session must not re-arm with its old params.</summary>
    private bool IsCurrentSession(Session s) { lock (_gate) return ReferenceEquals(_session, s) || (_chain is not null && _chain.Contains(s)); }

    /// <summary>Arms the bounded re-establishment loop — idempotent (two chain hops can die at once). Captures the dying session's immutable ConnectParams under _gate before any teardown; each attempt tears down what remains and reconnects from scratch.</summary>
    private void ArmReconnect(string reason)
    {
        ConnectParams? single = null; IReadOnlyList<ConnectParams>? hops = null; CancellationTokenSource cts;
        lock (_gate)
        {
            if (_reconCts is not null) return; // already armed — idempotent
            var cur = _session; var chain = _chain;
            single = cur?.Params; hops = chain is null ? null : chain.Select(x => x.Params).ToList();
            if (single is null && hops is null) { AppLog.Add($"reconnect: tunnel died ({reason}) but no active session to re-establish — not arming"); return; }
            cts = new CancellationTokenSource(); _reconCts = cts;
        }
        _reconAttempts = 0; // one budget per failure sequence (reset only by a Connected state that held, or on arm for the next sequence)
        AppLog.Add($"tunnel lost mid-session ({reason}) — auto-reconnecting (up to {MeshNode.MaxReconnectAttempts} attempts)");
        State = TunnelState.Connecting; Status = "reconnecting…"; FireStateChanged();
        _ = Task.Run(() => ReconnectAsync(cts, single, hops));
    }

    /// <summary>The bounded re-establishment loop: tear down what remains of the dead session (stats end reason "tunnel lost" keeps stats.json honest), reconnect with the captured params, and wait for it to actually reach Connected — Connect() returns as soon as the pump exists, so a registration failure only surfaces 15 s later inside PumpAsync. Exhaustion → Idle + visible error; cancellation (user intent) → silent exit.</summary>
    private async Task ReconnectAsync(CancellationTokenSource cts, ConnectParams? single, IReadOnlyList<ConnectParams>? hops)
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

                string? err = hops is not null ? ConnectChainCore(hops) : ConnectCore(single!);
                if (err is not null) { AppLog.Add($"reconnect attempt {_reconAttempts + 1} failed: {err}"); _reconAttempts++; }
                else if (!await AwaitSessionSettledAsync(ct).ConfigureAwait(false)) { AppLog.Add($"reconnect attempt {_reconAttempts + 1} did not reach a connected session (registration failure or teardown)"); _reconAttempts++; }
                else return; // live and Connected — its own pump watch re-arms on the next death, budget already reset there

                if (ct.IsCancellationRequested) return;   // user Stop/Connect landed mid-attempt: no further attempts, silent exit
                try { await Task.Delay(MeshNode.ReconnectBackoff(_reconAttempts), ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            }

            if (ct.IsCancellationRequested) return; // user intent — silent exit
            State = TunnelState.Idle;
            Status = $"error: reconnect failed after {MeshNode.MaxReconnectAttempts} attempts — press Connect";
            FireStateChanged();
        }
        finally
        {
            lock (_gate) { if (ReferenceEquals(_reconCts, cts)) _reconCts = null; } // a superseding user connect already took the slot out from under us
        }
    }

    /// <summary>Waits for a freshly started session to either reach Connected or die. Connect() returns as soon as the pump task exists — registration failures surface 15 s later inside PumpAsync, so an auto-reconnect attempt cannot be judged by its return value alone.</summary>
    private async Task<bool> AwaitSessionSettledAsync(CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(40); // > the pump's 15 s overlay-IP wait + margin for interface setup
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (State == TunnelState.Connected) return true;   // live session — its own pump watch re-arms on the next death
            bool gone = false; lock (_gate) gone = _session is null && _chain is null;  // teardown ran before Connected: registration failure, or a user disconnect racing us (which also cancels ct)
            if (gone || State == TunnelState.Idle) return false;
            try { await Task.Delay(250, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return false; }
        }
        return State == TunnelState.Connected; // timeout: judge by current state — a session stuck in Connecting past the deadline is not one we can count on
    }

    /// <summary>Tears down whatever session/chain is currently active, with an end reason that keeps stats.json honest (plan auto-reconnect risk note). No-op when idle.</summary>
    private async Task TeardownCurrentAsync(string reason)
    {
        List<Session>? chain; Session? session;
        lock (_gate) { chain = _chain; session = _session; }
        if (chain is not null) await TeardownChainAsync(chain, reason).ConfigureAwait(false);
        else if (session is not null && !session.TornDown) await TeardownAsync(session, reason).ConfigureAwait(false);
    }

    /// <summary>Cancels an armed reconnect loop. Called on user Connect/Disconnect and Shutdown — no reconnect loop survives intentional teardown.</summary>
    private void DisarmReconnectLoop(string why)
    {
        CancellationTokenSource? cts; lock (_gate) { if (_reconCts is null) return; cts = _reconCts; _reconCts = null; }
        AppLog.Add($"auto-reconnect loop stopped ({why})");
        try { cts.Cancel(); } catch (ObjectDisposedException) { /* already gone */ }
    }

    private async Task TeardownAsync(Session s, string finalStatus, bool logFinal = true)
    {
        if (s.TornDown) return;
        s.TornDown = true;
        bool wasFullTunnel = s.Params.FullTunnel;
        bool wasExtended = s.Params.ExtendedMode;
        var localSubnets = s.Params.LocalSubnets;
        lock (_gate) if (ReferenceEquals(_session, s)) _session = null;
        // Session stats BEFORE the node dies: the counters are final and the node object is still ours.
        SessionEnded?.Invoke(new SessionEndInfo(finalStatus, s.Node.GetTrafficStats()));
        try
        {
            s.Cts.Cancel();
            s.Watcher?.Dispose();
            s.Watcher = null;
            s.Interceptor?.Dispose();
            s.Interceptor = null;
            // Synchronously, under _dnsGate: an in-flight policy hot-swap (OnDnsPolicyChanged -> EnsureLocalDns)
            // must not rebuild the resolver after teardown, and this dispose must not race its rebuild.
            lock (_dnsGate)
            {
                if (s.Dns is { } dns) { try { dns.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* best effort */ } s.Dns = null; }
            }
            DnsRedirect.Remove(); // the session is gone: the host's DNS goes back to whatever it had before (idempotent)
            if (wasFullTunnel) NetConfig.TeardownFullTunnel(localSubnets: localSubnets);
            if (wasExtended) NetConfig.TeardownExtendedRouting(localSubnets: localSubnets);
            try
            {
                s.Node.LinkLost -= ForwardLinkLost;
                s.Node.LinkRestored -= ForwardLinkRestored;
                if (s.DnsPolicyHandler is { } h) s.Node.DnsPolicyChanged -= h;
            }
            catch { /* never subscribed */ }
            await s.Node.DisposeAsync();
        }
        catch (Exception e) { AppLog.Add($"teardown: {e.Message}"); }
        try { s.Tun.Dispose(); } catch { /* best effort */ }

        State = TunnelState.Idle;
        Status = finalStatus;
        if (logFinal) AppLog.Add(finalStatus);
        FireStateChanged();
        await Task.CompletedTask;
    }

    private void FireStateChanged() => StateChanged?.Invoke();

    /// <summary>Connect a chain of hops sequentially: each hop's MeshNode sockets are bound to the previous hop's
    /// TUN device via ProtectSocket (SO_BINDTODEVICE). Returns an error message or null when the chain is running. A user Connect supersedes an armed auto-reconnect loop.</summary>
    public string? ConnectChain(IReadOnlyList<ConnectParams> hops) { DisarmReconnectLoop("user connect"); return ConnectChainCore(hops); }

    private string? ConnectChainCore(IReadOnlyList<ConnectParams> hops)
    {
        if (hops.Count < 2) return "chain requires at least 2 hops";
        lock (_gate)
        {
            if (_session is not null || _chain is not null)
                return "already connected or connecting — disconnect first";
        }

        var sessions = new List<Session>();
        try
        {
            for (int i = 0; i < hops.Count; i++)
            {
                var p = hops[i];
                IPEndPoint tcpEp, udpEp;
                try { tcpEp = NetConfig.ResolveEp(p.Host, p.TcpPort); udpEp = NetConfig.ResolveEp(p.Host, p.UdpPort); }
                catch (Exception ex) { CleanupSessions(sessions); return $"hop {i}: cannot reach '{p.Host}': {ex.Message}"; }

                KeyPair kp;
                try
                {
                    var priv = Convert.FromHexString(p.NodeKeyHex);
                    if (priv.Length != 32) throw new FormatException("node key is not a 32-byte X25519 private key");
                    kp = KeyPair.FromPrivate(priv);
                }
                catch (Exception ex) { CleanupSessions(sessions); return $"hop {i}: bad key material: {ex.Message}"; }

                LinuxTun tun;
                try { tun = new LinuxTun("idnet%d"); }
                catch (Exception ex) { CleanupSessions(sessions); return $"hop {i}: cannot create TUN device: {ex.Message}"; }

                var cts = new CancellationTokenSource();
                string? prevTunName = i > 0 ? sessions[i - 1].Tun.Name : null;
                Func<System.Net.Sockets.Socket, bool>? protect = prevTunName is not null
                    ? sock => SocketMarking.TryBindToDevice(sock, prevTunName, m => AppLog.Add($"[chain] {m}"))
                    : null;

                // No DnsServers: the server is the DNS authority (plan server-controlled-dns).
                var node = new MeshNode(kp, p.Psk, tun, new MeshNode.Options(
                    tcpEp, udpEp,
                    AdvertiseGateway: p.ExitNode,
                    FullTunnel: p.FullTunnel, Stealth: p.Stealth,
                    ProtectSocket: protect,
                    Diag: m => AppLog.Add($"[diag][hop{i}] {m}"),
                    NetworkId: p.NetworkId, Name: p.DeviceName));
                node.PeerPresenceChanged += ForwardPresence;
                node.LinkLost += ForwardLinkLost;
                node.LinkRestored += ForwardLinkRestored;

                var session = new Session
                {
                    Tun = tun, Node = node, Cts = cts, Params = p,
                    StartedUtc = DateTime.UtcNow, HopIndex = i
                };
                if (i == hops.Count - 1)
                {
                    // The local resolver + system DNS redirect ride on the last hop only (its mesh is the egress).
                    session.DnsPolicyHandler = ep => OnChainDnsPolicyChanged(session, ep);
                    node.DnsPolicyChanged += session.DnsPolicyHandler;
                }
                sessions.Add(session);
            }

            lock (_gate)
            {
                if (_session is not null || _chain is not null)
                {
                    CleanupSessions(sessions);
                    return "already connected or connecting — disconnect first";
                }
                _chain = sessions;
            }

            State = TunnelState.Connecting;
            Status = $"connecting chain ({hops.Count} hops)…";
            AppLog.Add($"chain connect: {hops.Count} hops starting");
            FireStateChanged();

            foreach (var s in sessions)
                SessionStarted?.Invoke(new SessionInfo(s.StartedUtc, s.Params.ProfileLabel, s.Params.Host, s.Params.NetworkId, s.Params.FullTunnel, s.Params.Stealth));

            _ = Task.Run(() => PumpChainAsync(sessions));
            return null;
        }
        catch (Exception ex)
        {
            CleanupSessions(sessions);
            return $"chain connect failed: {ex.Message}";
        }
    }

    private static void CleanupSessions(List<Session> sessions)
    {
        foreach (var s in sessions)
        {
            try { s.Cts.Cancel(); } catch { }
            try { s.Node.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
            try { s.Tun.Dispose(); } catch { }
        }
    }

    private async Task PumpChainAsync(List<Session> sessions)
    {
        var ct = sessions[0].Cts.Token;
        try
        {
            for (int i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                Status = $"connecting chain: hop {i + 1}/{sessions.Count} ({s.Params.ProfileLabel})…";
                FireStateChanged();

                _ = Task.Run(() => s.Node.StartAsync(ct), ct);
                WatchForTunnelDeath(s, ct); // plan auto-reconnect: death of ANY hop's pump re-establishes the whole chain

                var ip = await NetConfig.WaitForOverlayIpAsync(s.Node, TimeSpan.FromSeconds(15));
                if (ct.IsCancellationRequested) return;
                if (ip is null)
                {
                    await FailChainAsync(sessions, $"hop {i}: timed out waiting for overlay IP");
                    return;
                }

                int mtu = ComputeChainMtu(i);
                NetConfig.ConfigureInterface(s.Tun.Name, ip, s.Node.OverlaySubnet, mtu);
                s.ConfiguredIp = ip;
                AppLog.Add($"chain hop {i}: {s.Tun.Name} = {ip}/{NetConfig.Prefix(s.Node.OverlaySubnet)} (mtu {mtu})");
            }

            var lastHop = sessions[^1];
            if (lastHop.Params.FullTunnel)
            {
                try
                {
                    NetConfig.SetupFullTunnel(lastHop.Tun.Name, localSubnets: lastHop.Params.LocalSubnets);
                    AppLog.Add("chain full-tunnel ON: default route via last hop's exit gateway");
                }
                catch (Exception ex)
                {
                    NetConfig.TeardownFullTunnel();
                    AppLog.Add($"chain: could not enable full tunnel: {ex.Message} (chain kept up in split mode)");
                }
            }

            EnsureLocalDns(lastHop, lastHop.Node.Dns); // the registration already seeded the policy (null = zone-only resolver)

            _reconAttempts = 0; // plan auto-reconnect: only a chain that reached Connected resets the re-establishment budget
            State = TunnelState.Connected;
            Status = $"chain connected ({sessions.Count} hops) — {lastHop.ConfiguredIp}";
            FireStateChanged();

            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException) { /* graceful disconnect/shutdown */ }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                AppLog.Add($"chain ERROR: {ex}");
                await FailChainAsync(sessions, ex.Message);
                return;
            }
        }
        finally
        {
            if (ct.IsCancellationRequested)
                await TeardownChainAsync(sessions, "disconnected", logFinal: false);
        }
    }

    private async Task FailChainAsync(List<Session> sessions, string message)
    {
        AppLog.Add($"chain connect failed: {message}");
        foreach (var s in sessions) s.Cts.Cancel();
        await TeardownChainAsync(sessions, $"error: {message}");
    }

    private async Task TeardownChainAsync(List<Session> sessions, string finalStatus, bool logFinal = true)
    {
        lock (_gate) { if (ReferenceEquals(_chain, sessions)) _chain = null; }

        for (int i = sessions.Count - 1; i >= 0; i--)
        {
            var s = sessions[i];
            if (s.TornDown) continue;
            s.TornDown = true;
            SessionEnded?.Invoke(new SessionEndInfo(finalStatus, s.Node.GetTrafficStats()));
            try
            {
                s.Cts.Cancel();
                // Synchronously, under _dnsGate: an in-flight policy hot-swap must not rebuild the resolver
                // after teardown, and this dispose must not race its rebuild.
                lock (_dnsGate)
                {
                    if (s.Dns is { } dns) { try { dns.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { } s.Dns = null; }
                }
                if (i == sessions.Count - 1 && s.Params.FullTunnel)
                    NetConfig.TeardownFullTunnel(localSubnets: s.Params.LocalSubnets);
                try
                {
                    s.Node.LinkLost -= ForwardLinkLost;
                    s.Node.LinkRestored -= ForwardLinkRestored;
                    if (s.DnsPolicyHandler is { } h) s.Node.DnsPolicyChanged -= h;
                }
                catch { }
                await s.Node.DisposeAsync();
            }
            catch (Exception e) { AppLog.Add($"chain teardown hop {i}: {e.Message}"); }
            try { s.Tun.Dispose(); } catch { }
        }
        DnsRedirect.Remove(); // the chain is gone: the host's DNS goes back to whatever it had before (idempotent)

        State = TunnelState.Idle;
        Status = finalStatus;
        if (logFinal) AppLog.Add(finalStatus);
        FireStateChanged();
    }

    private static int ComputeChainMtu(int hopIndex)
    {
        const int baseMtu = 1400;
        const int overheadPerHop = 60;
        const int minMtu = 1280;
        return Math.Max(minMtu, baseMtu - (hopIndex * overheadPerHop));
    }
}
