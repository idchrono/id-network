using System.Net;
using IdNet.Core;

namespace IdNet.Mac;

public enum TunnelState { Idle, Connecting, Connected }

/// <summary>Everything needed to join a mesh, resolved from a profile (or a one-time config): the same inputs the
/// CLI's <c>up</c> takes. <see cref="Psk"/> is raw bytes; hex parsing/validation happens at the profile/API layer.</summary>
public sealed record ConnectParams(
    string ProfileLabel, string Host, int TcpPort, int UdpPort, byte[] Psk,
    string? NodeKeyHex, string? NetworkId, string? DeviceName,
    bool FullTunnel, bool Stealth, IReadOnlyList<string> Dns);

/// <summary>The macOS client's tunnel engine: the exact lifecycle the CLI's <c>up</c> runs (utun create, register,
/// address the interface, optional full-tunnel /1 routing, overlay-IP reassignment watch, teardown on stop),
/// wrapped as a state machine the web UI can drive. Reuses IdNet.Core verbatim — no protocol code lives here.
/// The only platform differences vs the Linux engine: a <see cref="MacTun"/> and the resolved <c>ServerIp</c>
/// threaded into full-tunnel setup (macOS has no fwmark, so loop-avoidance is a per-server escape route).</summary>
public sealed class Engine
{
    private sealed class Session
    {
        public required MacTun Tun;
        public required MeshNode Node;
        public required CancellationTokenSource Cts;
        public required ConnectParams Params;
        public required IPAddress ServerIp;   // resolved server endpoint — the full-tunnel escape-route target on macOS
        public IPAddress? ConfiguredIp;
        public bool TornDown; // TeardownAsync can be reached twice (error path + finally); only the first counts
    }

    private readonly object _gate = new();
    private readonly string _keyPath;
    private Session? _session;

    public Engine(string? keyPath = null)
    {
        _keyPath = keyPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "idnet", "key.json");
    }

    /// <summary>Raised on every state/status transition (from engine worker threads — subscribers must marshal).</summary>
    public event Action? StateChanged;

    /// <summary>Peers joining/leaving the mesh, forwarded from <see cref="MeshNode.PeerPresenceChanged"/>.</summary>
    public event Action<MeshPresence>? PresenceChanged;

    public TunnelState State { get; private set; } = TunnelState.Idle;
    public string Status { get; private set; } = "idle";
    public string? ProfileLabel => _session?.Params.ProfileLabel;
    public bool FullTunnel => _session?.Params.FullTunnel ?? false;
    public bool Stealth => _session?.Params.Stealth ?? false;
    public IPAddress? OverlayIp => _session?.Node.OverlayIp;
    public string Subnet => _session?.Node.OverlaySubnet ?? "100.64.0.0/16";
    public string? ServerVersion => _session?.Node.ServerVersion;
    public string NodeIdHex => _session?.Node.NodeIdHex ?? "";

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
            // A config carrying nodeKeyHex uses the server-minted identity (same precedence rule as the CLI);
            // legacy profiles fall back to the local keypair.
            kp = !string.IsNullOrEmpty(p.NodeKeyHex)
                ? KeyPair.FromPrivate(Convert.FromHexString(p.NodeKeyHex))
                : KeyPair.LoadOrCreate(_keyPath);
        }
        catch (Exception ex) { return $"bad key material: {ex.Message}"; }

        MacTun tun;
        try { tun = new MacTun(); }
        catch (Exception ex) { return $"cannot create utun device: {ex.Message} (run as root / a launchd LaunchDaemon)"; }

        try
        {
            var cts = new CancellationTokenSource();
            var node = new MeshNode(kp, p.Psk, tun, new MeshNode.Options(
                tcpEp, udpEp,
                FullTunnel: p.FullTunnel, Stealth: p.Stealth,
                Diag: m => AppLog.Add($"[diag] {m}"),
                DnsServers: dns.Length > 0 ? dns : null,
                NetworkId: p.NetworkId, Name: p.DeviceName));
            node.PeerPresenceChanged += ForwardPresence;

            Session? session = null;
            lock (_gate)
            {
                if (_session is not null) node.PeerPresenceChanged -= ForwardPresence; // lost a race: tear down below
                else { session = new Session { Tun = tun, Node = node, Cts = cts, Params = p, ServerIp = tcpEp.Address }; _session = session; }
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

    private void ForwardPresence(MeshPresence p)
    {
        AppLog.Add(p.Joined ? $"[mesh] + {p.Name} joined  ({p.OverlayIp})" : $"[mesh] - {p.Name} left");
        PresenceChanged?.Invoke(p);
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
            var peers = s.Node.GetPeers();
            AppLog.Add(peers.Count == 0 ? "connected devices: none yet" : $"connected devices ({peers.Count}): " +
                string.Join(", ", peers.Select(x => $"{(string.IsNullOrEmpty(x.Name) ? x.NodeIdHex[..Math.Min(8, x.NodeIdHex.Length)] : x.Name)} {x.OverlayIp}")));

            if (s.Params.FullTunnel)
            {
                try
                {
                    NetConfig.SetupFullTunnel(s.Tun.Name, s.ServerIp);
                    AppLog.Add(s.Node.HasGateway
                        ? "full-tunnel ON: default route via exit gateway"
                        : "full-tunnel armed, but no exit node advertised yet — internet stays down until one joins");
                }
                catch (Exception ex)
                {
                    NetConfig.TeardownFullTunnel(s.ServerIp);
                    AppLog.Add($"could not enable full tunnel: {ex.Message} (tunnel kept up in split mode)");
                }
            }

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
        lock (_gate) if (ReferenceEquals(_session, s)) _session = null;
        try
        {
            s.Cts.Cancel();
            if (wasFullTunnel) NetConfig.TeardownFullTunnel(s.ServerIp);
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
