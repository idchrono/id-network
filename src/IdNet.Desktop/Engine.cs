using System.Diagnostics;
using System.IO;
using System.Net;
using IdNet.Core;

namespace IdNet.Desktop;

public enum TunnelState { Idle, Connecting, Connected }

/// <summary>Everything needed to join a mesh, resolved from a profile (or a one-time config): the same inputs the
/// CLI's <c>up</c> takes. <see cref="Psk"/> is raw bytes; hex parsing/validation happens at the profile/API layer.</summary>
public sealed record ConnectParams(
    string ProfileLabel, string Host, int TcpPort, int UdpPort, byte[] Psk,
    string NodeKeyHex, string NetworkId, string? DeviceName,
    bool FullTunnel, bool Stealth, IReadOnlyList<string> Dns, bool ExitNode = false,
    IReadOnlyList<string>? LocalSubnets = null,
    DohOptions? Doh = null);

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
        public DnsServer? Dns;    // local resolver (plan dns-over-https): 127.0.0.1:5353, stopped before the node
        public DohClient? Doh;    // the DoH client behind the resolver (its stats feed /api/dns/stats); owned by Dns
        public required DateTime StartedUtc;
        public IPAddress? ConfiguredIp;
        public bool TornDown; // TeardownAsync can be reached twice (error path + finally); only the first counts
        public int HopIndex; // position in the chain (0 = first hop)
    }

    private readonly object _gate = new();
    private Session? _session;
    private List<Session>? _chain; // non-null when a chain connection is active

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

    /// <summary>The local DNS resolver's loopback port (plan dns-over-https) — point the host's resolver at
    /// <c>127.0.0.1:&lt;port&gt;</c> to use it. Null while no session is up or the bind failed.</summary>
    public const int LocalDnsPort = 5353;

    /// <summary>The live session's DoH error-only stats (null while idle or when DoH is off) — feeds /api/dns/stats.</summary>
    public DohStats? DohStats
    {
        get { var s = _session; return s?.Doh?.Stats; }
    }

    /// <summary>The live session's local resolver port (null when the resolver is not running) — shown in the UI.</summary>
    public int? LocalResolverPort
    {
        get { var s = _session; return s?.Dns?.Port; }
    }

    /// <summary>Every DoH failure of the live session (plan dns-over-https) — the web server pushes it over SSE
    /// as a <c>doh-error</c> event. Subscribers must marshal (it fires from the resolver's worker threads).</summary>
    public event Action<DohStats>? DohError;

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

        IPAddress[] dns;
        try { dns = p.Dns.Count > 0 ? [.. p.Dns.Select(d => IPAddress.Parse(d))] : []; }
        catch (Exception ex) { return $"bad dns address: {ex.Message}"; }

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
            var node = new MeshNode(kp, p.Psk, tun, new MeshNode.Options(
                tcpEp, udpEp,
                AdvertiseGateway: p.ExitNode,
                FullTunnel: p.FullTunnel, Stealth: p.Stealth,
                Diag: m => AppLog.Add($"[diag] {m}"),
                DnsServers: dns.Length > 0 ? dns : null,
                NetworkId: p.NetworkId, Name: p.DeviceName));
            node.PeerPresenceChanged += ForwardPresence;
            node.UpdateAvailable += OnNodeUpdateOffer; // server offers a newer build for our platform (in-band)
            node.LinkLost += ForwardLinkLost;
            node.LinkRestored += ForwardLinkRestored;

            Session? session = null;
            lock (_gate)
            {
                if (_session is not null)
                {
                    node.PeerPresenceChanged -= ForwardPresence; // lost a race: tear down below
                    node.UpdateAvailable -= OnNodeUpdateOffer;
                    node.LinkLost -= ForwardLinkLost;
                    node.LinkRestored -= ForwardLinkRestored;
                }
                else
                {
                    session = new Session { Tun = tun, Node = node, Cts = cts, Params = p, StartedUtc = DateTime.UtcNow };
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

    /// <summary>The session's local DNS resolver (plan dns-over-https): a <see cref="DnsServer"/> bound to
    /// 127.0.0.1:<see cref="LocalDnsPort"/> that answers <c>*.idnet</c> from the live mesh peers and forwards
    /// foreign names over DoH when the profile enables it (the provider's route per <see cref="DohOptions.Route"/>),
    /// with a plain-UDP fallback to the profile's resolvers. Best effort — a bind failure (the port is taken) logs
    /// and continues without it, never taking the tunnel down. The UDP fallback socket is UNMARKED on purpose: in
    /// full-tunnel mode that is how it reaches the profile's resolvers through the exit, and in split mode it is
    /// the documented leak the DoH mode exists to replace.</summary>
    private void StartLocalDns(Session s)
    {
        try
        {
            var directory = new MeshDeviceDirectory(() => s.Node.GetPeers(), s.Params.NetworkId);
            var upstreams = s.Params.Dns
                .Select(d => { try { return new IPEndPoint(IPAddress.Parse(d), 53); } catch { return null; } })
                .Where(x => x is not null)
                .Select(x => x!)
                .ToList();
            DohClient? doh = null;
            string dohRoute = "";
            if (s.Params.Doh is { Enabled: true, Url: { Length: > 0 } } cfg)
            {
                doh = new DohClient(cfg.Url, TimeSpan.FromSeconds(5), retries: 2,
                    useSocketMark: OperatingSystem.IsLinux(), m => AppLog.Add($"[doh] {m}"));
                doh.UpdateRoute(cfg.Route);
                dohRoute = cfg.Route.ToString().ToLowerInvariant();
                doh.Error += st => DohError?.Invoke(st);
            }
            var mode = doh is not null ? DnsServer.ForwardMode.Doh : DnsServer.ForwardMode.Direct;
            var dns = new DnsServer(directory, LocalDnsPort, m => AppLog.Add($"[dns] {m}"),
                upstreams: upstreams, forwardMode: mode, socketMark: 0, doh: doh, bind: IPAddress.Loopback);
            dns.Start();
            s.Dns = dns;
            s.Doh = doh;
            if (doh is not null)
                AppLog.Add($"local dns: udp 127.0.0.1:{dns.Port} — *.idnet from the mesh, foreign names via DoH {doh.Url}" +
                    $" ({dohRoute})" +
                    (upstreams.Count > 0 ? $" (UDP fallback: {string.Join(", ", s.Params.Dns)})" : " (no UDP fallback)"));
            else
                AppLog.Add($"local dns: udp 127.0.0.1:{dns.Port} — *.idnet from the mesh, foreign names via plain UDP" +
                    (upstreams.Count > 0 ? $" ({string.Join(", ", s.Params.Dns)})" : " (none configured — REFUSED)"));
        }
        catch (Exception ex)
        {
            AppLog.Add($"local dns: could not bind udp 127.0.0.1:{LocalDnsPort}: {ex.Message} — continuing without the local resolver");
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

            StartLocalDns(s);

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
        bool wasFullTunnel = s.Params.FullTunnel;
        var localSubnets = s.Params.LocalSubnets;
        lock (_gate) if (ReferenceEquals(_session, s)) _session = null;
        // Session stats BEFORE the node dies: the counters are final and the node object is still ours.
        SessionEnded?.Invoke(new SessionEndInfo(finalStatus, s.Node.GetTrafficStats()));
        _downloadCts?.Cancel(); // the control link is going away — an in-flight download can only die with it
        try
        {
            s.Cts.Cancel();
            if (s.Dns is { } dns) { try { await dns.DisposeAsync(); } catch { /* best effort */ } } // stops the DoH client too (it disposes it); before the node the directory reads
            if (wasFullTunnel) NetConfig.TeardownFullTunnel(localSubnets: localSubnets);
            try
            {
                s.Node.UpdateAvailable -= OnNodeUpdateOffer;
                s.Node.LinkLost -= ForwardLinkLost;
                s.Node.LinkRestored -= ForwardLinkRestored;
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
    /// TUN device via ProtectSocket (SO_BINDTODEVICE). Returns an error message or null when the chain is running.</summary>
    public string? ConnectChain(IReadOnlyList<ConnectParams> hops)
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

                IPAddress[] dns;
                try { dns = p.Dns.Count > 0 ? [.. p.Dns.Select(d => IPAddress.Parse(d))] : []; }
                catch (Exception ex) { CleanupSessions(sessions); return $"hop {i}: bad dns address: {ex.Message}"; }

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

                var node = new MeshNode(kp, p.Psk, tun, new MeshNode.Options(
                    tcpEp, udpEp,
                    AdvertiseGateway: p.ExitNode,
                    FullTunnel: p.FullTunnel, Stealth: p.Stealth,
                    ProtectSocket: protect,
                    Diag: m => AppLog.Add($"[diag][hop{i}] {m}"),
                    DnsServers: dns.Length > 0 ? dns : null,
                    NetworkId: p.NetworkId, Name: p.DeviceName));
                node.PeerPresenceChanged += ForwardPresence;
                node.UpdateAvailable += OnNodeUpdateOffer;
                node.LinkLost += ForwardLinkLost;
                node.LinkRestored += ForwardLinkRestored;

                var session = new Session
                {
                    Tun = tun, Node = node, Cts = cts, Params = p,
                    StartedUtc = DateTime.UtcNow, HopIndex = i
                };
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

            StartLocalDns(lastHop);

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
                if (s.Dns is { } dns) { try { await dns.DisposeAsync(); } catch { } }
                if (i == sessions.Count - 1 && s.Params.FullTunnel)
                    NetConfig.TeardownFullTunnel(localSubnets: s.Params.LocalSubnets);
                try
                {
                    s.Node.UpdateAvailable -= OnNodeUpdateOffer;
                    s.Node.LinkLost -= ForwardLinkLost;
                    s.Node.LinkRestored -= ForwardLinkRestored;
                }
                catch { }
                await s.Node.DisposeAsync();
            }
            catch (Exception e) { AppLog.Add($"chain teardown hop {i}: {e.Message}"); }
            try { s.Tun.Dispose(); } catch { }
        }

        _downloadCts?.Cancel();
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
