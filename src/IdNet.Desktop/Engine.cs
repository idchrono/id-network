using System.Diagnostics;
using System.IO;
using System.Net;
using IdNet.Core;

namespace IdNet.Desktop;

public enum TunnelState { Idle, Connecting, Connected }

/// <summary>Everything needed to join a mesh, resolved from a profile (or a one-time config): the same inputs the
/// CLI's <c>up</c> takes. <see cref="Psk"/> is raw bytes; hex parsing/validation happens at the profile/API layer.
/// <see cref="ProxyMode"/> is the third egress mode alongside split/full-tunnel: the mesh still comes up, but NO
/// host routing is changed — instead a local SOCKS5 proxy on <see cref="ProxyPort"/> carries the marked traffic
/// through the mesh's exit node (see <see cref="Socks5Proxy"/>). No DNS settings (plan server-controlled-dns):
/// the server delivers the DNS endpoint at registration and updates it over the control channel.</summary>
public sealed record ConnectParams(
    string ProfileLabel, string Host, int TcpPort, int UdpPort, byte[] Psk,
    string NodeKeyHex, string NetworkId, string? DeviceName,
    bool FullTunnel, bool Stealth, bool ExitNode = false,
    IReadOnlyList<string>? LocalSubnets = null, bool ProxyMode = false, int ProxyPort = 1080);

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
        public Socks5Proxy? Proxy; // proxy mode: started after the overlay IP lands, stopped on teardown
        public DnsServer? Dns;    // local resolver (plan server-controlled-dns): 127.0.0.1:5353, stopped before the node
        public DnsEndpoint? DnsEp; // the policy endpoint the resolver is currently configured for (hot-swap marker)
        public Action<DnsEndpoint?>? DnsPolicyHandler; // the exact DnsPolicyChanged delegate — unsubscribed on teardown
        public required DateTime StartedUtc;
        public IPAddress? ConfiguredIp;
        public bool TornDown; // TeardownAsync can be reached twice (error path + finally); only the first counts
    }

    private readonly object _gate = new();
    private readonly object _dnsGate = new(); // serializes local-resolver (re)builds: pump thread vs DnsPolicyChanged hot-swaps
    private Session? _session;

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

    /// <summary>The active session's live traffic/loss counters (null when idle) — the stats sampler's tick source.</summary>
    public TrafficStats? Traffic
    {
        get { var s = _session; return s is null ? null : s.Node.GetTrafficStats(); }
    }

    public TunnelState State { get; private set; } = TunnelState.Idle;
    public string Status { get; private set; } = "idle";
    public string? ProfileLabel => _session?.Params.ProfileLabel;
    public bool FullTunnel => _session?.Params.FullTunnel ?? false;
    public bool ProxyMode => _session?.Params.ProxyMode ?? false;
    /// <summary>The SOCKS5 port of a live proxy-mode session (null when not in proxy mode).</summary>
    public int? ProxyPort => _session?.Params.ProxyMode == true ? _session.Params.ProxyPort : null;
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

    /// <summary>The live session's local resolver port (null when the resolver is not running) — shown in the UI.</summary>
    public int? LocalResolverPort
    {
        get { var s = _session; return s?.Dns?.Port; }
    }

    // ---- self-update state --------------------------------------------------------------
    // The offer and the verified file are ENGINE-level state, not session state: a downloaded, hash-verified
    // binary stays installable after the tunnel drops (installing it needs no mesh). The offer itself is
    // refreshed on every (re)registration by the server.

    private UpdateOffer? _updateOffer;
    private string? _updateFile;
    private string? _updateVersion;
    private string _updateStatus = "";
    private CancellationTokenSource? _downloadCts;

    public UpdateOffer? UpdateOffer => _updateOffer;
    public string? UpdateFile => _updateFile;
    public string? UpdateVersion => _updateVersion;
    public string UpdateStatus => _updateStatus;

    public IReadOnlyList<MeshPeer> Peers
    {
        get { var s = _session; return s is null ? [] : s.Node.GetPeers(); }
    }

    /// <summary>Start joining. Returns a human-readable error (state stays Idle) or null once the session is running
    /// (state Connecting — it flips to Connected on its own once the server hands out the overlay IP). All fallible
    /// work (DNS, keys, TUN) happens OUTSIDE the state lock; the lock only swaps the session.</summary>
    public string? Connect(ConnectParams p)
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
                // Proxy mode rides the exit-node data plane too: non-mesh destinations must be routed to an exit,
                // even though NO kernel default route is installed (the proxy's SO_MARK carries the traffic).
                FullTunnel: p.FullTunnel || p.ProxyMode, Stealth: p.Stealth,
                Diag: m => AppLog.Add($"[diag] {m}"),
                NetworkId: p.NetworkId, Name: p.DeviceName));
            // One handler instance, kept on the session: the DnsPolicyChanged event must be unsubscribed with the
            // SAME delegate (a fresh lambda would never match), and the teardown path only sees the session.
            Action<DnsEndpoint?> dnsPolicyHandler = ep => OnDnsPolicyChanged(node, ep);
            node.PeerPresenceChanged += ForwardPresence;
            node.UpdateAvailable += OnNodeUpdateOffer; // server offers a newer build for our platform (in-band)
            node.LinkLost += ForwardLinkLost;
            node.LinkRestored += ForwardLinkRestored;
            node.DnsPolicyChanged += dnsPolicyHandler; // runtime DNS policy (registration seed + DnsPolicy frames)

            Session? session = null;
            lock (_gate)
            {
                if (_session is not null)
                {
                    node.PeerPresenceChanged -= ForwardPresence; // lost a race: tear down below
                    node.UpdateAvailable -= OnNodeUpdateOffer;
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
                (p.ProxyMode ? $" · proxy mode (SOCKS5 :{p.ProxyPort})" : "") +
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
    /// Resolves once teardown completes; safe to call when idle.</summary>
    public async Task DisconnectAsync()
    {
        Session? session;
        lock (_gate) { session = _session; }
        if (session is null) return;
        Status = "disconnecting…";
        FireStateChanged();
        session.Cts.Cancel();
        await TeardownAsync(session, "disconnected");
    }

    /// <summary>Hard shutdown used at process exit: tears down whatever session exists, best effort, no await storms.</summary>
    public void Shutdown()
    {
        Session? session;
        lock (_gate) { session = _session; }
        if (session is null) return;
        session.Cts.Cancel();
        _ = Task.Run(async () => await TeardownAsync(session, "stopped", logFinal: false));
    }

    /// <summary>Starts downloading the offered artifact IN-BAND (UpdateRequest over the control channel — the
    /// artifact travels through the tunnel's own encrypted stream, no extra ports). The server already filtered
    /// the offer to our platform; exactly one download at a time. The verified file lands in the temp dir and
    /// stays after a disconnect — <see cref="ApplyUpdate"/> installs it whenever. Returns an error message or null.</summary>
    public string? RequestUpdateDownload()
    {
        Session? s;
        lock (_gate) { s = _session; }
        if (s is null) { SetUpdateStatus("error: connect to the mesh first"); return "connect to the mesh first"; }
        var offer = s.Node.PendingUpdate;
        if (offer is null) { SetUpdateStatus("error: the server offers no newer build"); return "the server offers no newer build"; }
        if (_downloadCts is not null) return "an update download is already in progress";

        var cts = new CancellationTokenSource();
        _downloadCts = cts;
        SetUpdateStatus("downloading 0%…");
        AppLog.Add($"update: downloading v{offer.Version} ({offer.Size / 1024 / 1024} MB, sha256 {offer.Sha256[..Math.Min(12, offer.Sha256.Length)]}…) over the control channel");
        _ = Task.Run(async () =>
        {
            int lastPct = -1; // progress arrives per chunk from the control thread — surface it only when the integer percent moves
            try
            {
                var dest = Path.Combine(Path.GetTempPath(), $"idnet-update-{offer.Version}.bin");
                var path = await s.Node.DownloadUpdateAsync(offer, dest,
                    pct => { if (pct != lastPct) { lastPct = pct; SetUpdateStatus($"downloading {pct}%…"); } }, cts.Token);
                _updateFile = path;
                _updateVersion = offer.Version;
                AppLog.Add($"update: v{offer.Version} verified (size + sha256) — saved to {path}");
                SetUpdateStatus("download complete — apply to install");
            }
            catch (OperationCanceledException) { SetUpdateStatus("download cancelled"); }
            catch (Exception ex)
            {
                AppLog.Add($"update: download failed: {ex.Message}");
                SetUpdateStatus($"error: {ex.Message}");
            }
            finally { if (ReferenceEquals(_downloadCts, cts)) _downloadCts = null; }
        });
        return null;
    }

    /// <summary>Replaces the running binary with the verified update file and restarts the process:
    /// copy to <c>&lt;binary&gt;.new</c> (same directory — same filesystem, so the rename is atomic) → rename over
    /// the live path (the running inode stays alive) → restore the exec bit → restart via systemd when a unit
    /// governs us (scripts/install-service.sh), plain re-exec otherwise. The TUN device dies with the old process;
    /// the new one starts idle (connect again after the restart). Returns an error message or null when restarting.</summary>
    public string? ApplyUpdate()
    {
        var file = _updateFile;
        if (file is null || !File.Exists(file)) { SetUpdateStatus("error: no downloaded update — download it first"); return "no downloaded update — download it first"; }
        var target = Environment.ProcessPath;
        if (target is null) { SetUpdateStatus("error: cannot resolve the running binary path"); return "cannot resolve the running binary path"; }
        try
        {
            var tmp = target + ".new";
            File.Copy(file, tmp, overwrite: true);
            File.Move(tmp, target, overwrite: true);
            File.SetUnixFileMode(target, File.GetUnixFileMode(target) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            AppLog.Add($"update: replaced {target} with v{(_updateVersion ?? "?")} — restarting");
        }
        catch (Exception ex)
        {
            AppLog.Add($"update: replace failed: {ex.Message}");
            SetUpdateStatus($"error: replace failed: {ex.Message}");
            return $"replace failed: {ex.Message}";
        }
        _ = Task.Run(() => RestartProcess(target));
        SetUpdateStatus("restarting…");
        return null;
    }

    private static void RestartProcess(string target)
    {
        try
        {
            var unit = SystemdUnit();
            if (unit is not null)
            {
                // A unit governs this process: ask systemd for a clean restart, then exit below so it can happen.
                Process.Start(new ProcessStartInfo("systemctl", $"restart {unit}") { UseShellExecute = false });
                AppLog.Add($"update: requested 'systemctl restart {unit}'");
            }
            else
            {
                var psi = new ProcessStartInfo { FileName = target, UseShellExecute = false };
                foreach (var a in Environment.GetCommandLineArgs()[1..]) psi.ArgumentList.Add(a);
                Process.Start(psi);
                AppLog.Add("update: re-exec started");
            }
        }
        catch (Exception ex) { AppLog.Add($"update: restart failed: {ex.Message} — start the client manually"); }
        Task.Delay(TimeSpan.FromMilliseconds(300)).Wait(); // head start for the new process + log flush
        Environment.Exit(0);
    }

    /// <summary>The systemd unit governing this process, parsed from /proc/self/cgroup (both the v1
    /// "…:/system.slice/idnet-desktop.service" and the v2 "0::/system.slice/…" shapes) — null when not under a unit.</summary>
    private static string? SystemdUnit()
    {
        try
        {
            foreach (var line in File.ReadLines("/proc/self/cgroup"))
            {
                var path = line.Contains('/') ? line[(line.LastIndexOf('/') + 1)..] : "";
                if (path.EndsWith(".service", StringComparison.Ordinal)) return path;
            }
        }
        catch { /* /proc not readable (non-Linux or sandboxed) — plain re-exec applies */ }
        return null;
    }

    /// <summary>Fires when the server's registration response carries an offer newer than our build stamp
    /// (MeshNode re-checks the comparison, so a server holding an OLDER build never offers).</summary>
    private void OnNodeUpdateOffer(UpdateOffer offer)
    {
        _updateOffer = offer;
        _updateVersion = offer.Version;
        AppLog.Add($"update: server offers v{offer.Version} ({offer.Size / 1024 / 1024} MB) for {MeshNode.PlatformName()}");
        SetUpdateStatus("update available");
    }

    private void SetUpdateStatus(string status)
    {
        _updateStatus = status;
        FireStateChanged(); // update state rides the same StateChanged/SSE channel as the tunnel state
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
            FireStateChanged(); // the UI surfaces the resolver port + status
        }
    }

    private async Task PumpAsync(Session s)
    {
        var ct = s.Cts.Token;
        try
        {
            _ = Task.Run(() => s.Node.StartAsync(ct), ct);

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

            if (s.Params.ProxyMode)
            {
                try
                {
                    NetConfig.SetupProxyRouting(s.Tun.Name, localSubnets: s.Params.LocalSubnets);
                    // The tunnel resolvers are the server-delivered DNS endpoint (plan server-controlled-dns);
                    // without a policy the proxy keeps its local-resolution-only behavior.
                    var dns = s.Node.Dns is { } ep
                        ? [new IPEndPoint(IPAddress.Parse(ep.Ip), ep.Port)]
                        : (IReadOnlyList<IPEndPoint>?)null;
                    var proxy = new Socks5Proxy(IPAddress.Loopback, s.Params.ProxyPort, dns, s.Params.Stealth, m => AppLog.Add($"[socks] {m}"));
                    proxy.Start(); // throws when the port is taken — the mesh stays up in split mode below
                    s.Proxy = proxy;
                    AppLog.Add(s.Node.HasGateway
                        ? $"proxy mode ON: SOCKS5 127.0.0.1:{proxy.Port} — only its traffic rides the mesh, via the exit gateway"
                        : $"proxy mode ON: SOCKS5 127.0.0.1:{proxy.Port}, but no exit node advertised yet — internet-bound proxy traffic stays down until one joins");
                    if (s.Params.LocalSubnets is { Count: > 0 } ls)
                        AppLog.Add($"local subnet bypass: {string.Join(", ", ls)}");
                }
                catch (Exception ex)
                {
                    try { s.Proxy?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* best effort */ }
                    s.Proxy = null;
                    NetConfig.TeardownProxyRouting(localSubnets: s.Params.LocalSubnets);
                    AppLog.Add($"could not enable proxy mode: {ex.Message} (tunnel kept up in split mode)");
                }
            }
            else if (s.Params.FullTunnel)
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

            EnsureLocalDns(s, s.Node.Dns); // the registration already seeded the policy (null = zone-only resolver)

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

    private async Task TeardownAsync(Session s, string finalStatus, bool logFinal = true)
    {
        if (s.TornDown) return;
        s.TornDown = true;
        bool wasProxy = s.Params.ProxyMode;
        bool wasFullTunnel = s.Params.FullTunnel;
        var localSubnets = s.Params.LocalSubnets;
        lock (_gate) if (ReferenceEquals(_session, s)) _session = null;
        // Session stats BEFORE the node dies: the counters are final and the node object is still ours.
        SessionEnded?.Invoke(new SessionEndInfo(finalStatus, s.Node.GetTrafficStats()));
        _downloadCts?.Cancel(); // the control link is going away — an in-flight download can only die with it
        try
        {
            s.Cts.Cancel();
            if (s.Proxy is { } proxy) { try { await proxy.DisposeAsync(); } catch { /* best effort */ } } // stop the proxy FIRST: its sockets are the mesh's customers
            // Synchronously, under _dnsGate: an in-flight policy hot-swap (OnDnsPolicyChanged -> EnsureLocalDns)
            // must not rebuild the resolver after teardown, and this dispose must not race its rebuild.
            lock (_dnsGate)
            {
                if (s.Dns is { } dns) { try { dns.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* best effort */ } s.Dns = null; }
            }
            DnsRedirect.Remove(); // the session is gone: the host's DNS goes back to whatever it had before (idempotent)
            if (wasProxy) NetConfig.TeardownProxyRouting(localSubnets: localSubnets);
            else if (wasFullTunnel) NetConfig.TeardownFullTunnel(localSubnets: localSubnets);
            try
            {
                s.Node.UpdateAvailable -= OnNodeUpdateOffer;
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
}
