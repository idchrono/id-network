using Android.App;
using Android.Content;
using Android.Net;
using Android.OS;
using IdNet.Core;
using OperationCanceledException = System.OperationCanceledException;
using System.Net;

namespace IdNet.Droid;

[Service(Name = "network.idnet.app.IdNetVpnService", Exported = true, Permission = global::Android.Manifest.Permission.BindVpnService,
          ForegroundServiceType = (Android.Content.PM.ForegroundService)(1 << 30))]
[IntentFilter(["android.net.VpnService"])]
public sealed class IdNetVpnService : VpnService
{
    public const string ActionStop = "network.idnet.app.STOP";

    public static volatile ConnectionConfig? PendingConfig;
    public static volatile ChainConnectionConfig? PendingChainConfig;

    public static volatile bool TunnelUp;
    public static volatile string? ConnectedIp;
    public static event Action? StateChanged;
    public static MeshNode? ActiveNode => _activeNodeRef;
    private static volatile MeshNode? _activeNodeRef;

    private static void SetState(bool up, string? ip = null)
    {
        if (TunnelUp == up && (ip is null || ConnectedIp == ip)) return;
        TunnelUp = up; ConnectedIp = up ? ip : null; StateChanged?.Invoke();
    }

    private CancellationTokenSource? _cts;
    private MeshNode? _node;
    private DeferredTun? _deferred;
    private ConnectivityManager? _cm;
    private NetworkCallback? _netCb;
    private ConnectionConfig? _activeCfg;

    private CancellationTokenSource? _chainCts1;
    private MeshNode? _chainNode1;
    private ITun? _chainTun1A;
    private ITun? _chainTun1B;
    private Task? _chainDrainTask;
    private bool _isChain;
    private ChainConnectionConfig? _activeChainCfg;
    private readonly SemaphoreSlim _dnsRebuildGate = new(1, 1);

    // In-session auto-reconnect (plan auto-reconnect): a live tunnel can die without user action — the system tears the VPN fd away on Wi-Fi↔LTE handover / airplane mode, and a server restart reassigns overlay IPs. The loop below rebuilds the session with the same config, bounded by MeshNode.MaxReconnectAttempts so a permanently broken setup ends in a visible "press Connect" state instead of retrying forever.
    private readonly object _reconLock = new();
    private CancellationTokenSource? _reconCts;   // non-null while ReestablishLoopAsync runs — doubles as the idempotent "loop armed" flag
    private volatile int _reconAttempts;          // failures in the current sequence: reset on arm (a fresh failure sequence), on success, and by OnAvailable re-arm
    private TaskCompletionSource<bool>? _pokeTcs; // completed to cut a backoff delay short when a new default network appears mid-loop

    public override IBinder? OnBind(Intent? intent) => null;

    private readonly SemaphoreSlim _startGate = new(1);

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId) => HandleStartAsync(intent, flags).GetAwaiter().GetResult();

    private async Task<StartCommandResult> HandleStartAsync(Intent? intent, StartCommandFlags flags)
    {
        await _startGate.WaitAsync().ConfigureAwait(false);
        try { return StartCore(intent, flags); }
        finally { _startGate.Release(); }
    }

    private StartCommandResult StartCore(Intent? intent, StartCommandFlags flags)
    {
        AppLog.Add($"service start: action={intent?.Action ?? "<connect>"} flags={flags}");
        if (intent?.Action == ActionStop)
        {
            AppLog.Add("stop requested — tearing down tunnel");
            CancelReconnectLoop("user disconnect"); // a user Disconnect at any point cancels the loop: no further attempts, no notification spam
            _ = Task.Run(TeardownAsync);
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        var cfg = PendingConfig;
        var chainCfg = PendingChainConfig;

        if (_cts is not null)
        {
            AppLog.Add("connection already active — restarting with the new request");
            CancelReconnectLoop("new connect request"); // a user Connect supersedes an armed loop (its in-flight attempt, if any, gets torn down below)
            if (cfg is not null || chainCfg is not null)
                _ = Task.Run(async () => { await TeardownAsync().ConfigureAwait(false); if (chainCfg is not null) await ConnectChainAsync(chainCfg).ConfigureAwait(false); else await ConnectAsync(cfg!).ConfigureAwait(false); });
            return StartCommandResult.NotSticky;
        }

        CancelReconnectLoop("new connect request"); // loop in a backoff delay with the tunnel down: supersede it before starting fresh, so its next attempt can't race this one

        if (chainCfg is not null)
        {
            _ = Task.Run(() => ConnectChainAsync(chainCfg));
            return StartCommandResult.NotSticky;
        }

        if (cfg is null) { AppLog.Add("ERROR: no connection config supplied (process was killed?) — stopping"); StopSelf(); return StartCommandResult.NotSticky; }
        _ = Task.Run(() => ConnectAsync(cfg));
        return StartCommandResult.NotSticky;
    }

    /// <param name="reestablishing">True when called from the auto-reconnect loop: a failure is then surfaced by the loop's own "reconnecting…" notification instead of this method's user-facing "failed — …" one.</param>
    private async Task<bool> ConnectAsync(ConnectionConfig cfg, bool reestablishing = false)
    {
        _isChain = false;
        _activeCfg = cfg;
        _activeChainCfg = null;
        try
        {
            AppLog.Add($"connecting to {cfg.ServerEp} (udp {cfg.UdpEp}) fullTunnel={cfg.FullTunnel} stealth={cfg.Stealth} apps={(cfg.AllowedApps is { Count: > 0 } a ? string.Join(",", a) : "ALL")} app v{AppVersion.Current} network: {DescribeNetwork()}");
            PostNotification("idnet: connecting…");

            KeyPair kp;
            var priv = Convert.FromHexString(cfg.NodeKeyHex);
            if (priv.Length != 32) throw new FormatException("node key is not a 32-byte X25519 private key");
            kp = KeyPair.FromPrivate(priv);
            AppLog.Add($"using imported per-client key (network: {cfg.NetworkId})");

            _cts = new CancellationTokenSource();
            _deferred = new DeferredTun("idnet");

            var opt = new MeshNode.Options(cfg.ServerEp, cfg.UdpEp, FullTunnel: cfg.FullTunnel, Stealth: cfg.Stealth, ProtectSocket: s => { try { return Protect((int)s.Handle); } catch { return false; } }, Diag: AppLog.Add, NetworkId: cfg.NetworkId, Name: cfg.Name, PreferredGatewayNodeId: cfg.PreferredExitNodeId);
            _node = new MeshNode(kp, cfg.Psk, _deferred, opt);
            _activeNodeRef = _node;
            _node.DnsPolicyChanged += OnDnsPolicyChanged;

            AppLog.Add("registering with coordination server…");
            await _node.StartAsync(_cts.Token).ConfigureAwait(false);

            var ip = _node.OverlayIp ?? throw new InvalidOperationException("server did not assign an overlay IP");
            AppLog.Add($"registered — overlay IP {ip}, server v{_node.ServerVersion ?? "?"}; establishing platform tunnel…");
            var builder = new Builder(this)!;
            builder.SetSession("idnet")
                .AddAddress($"{ip}", 16)
                .AddRoute("100.64.0.0", 16);
            if (cfg.FullTunnel) builder.AddRoute("0.0.0.0", 0).SetBlocking(true);

            if (_node.Dns is { } dnsEp)
            {
                builder.AddDnsServer(dnsEp.Ip);
                if (!cfg.FullTunnel && !IsOverlay(IPAddress.Parse(dnsEp.Ip))) builder.AddRoute($"{dnsEp.Ip}", 32);
                AppLog.Add($"dns: phone resolver -> {dnsEp.Ip}:{dnsEp.Port} (served by the gateway)" +
                    (dnsEp.Port == 53 ? "" : " — NOTE: Android can only query UDP/53, so a non-53 port will not resolve"));
            }

            if (cfg.AllowedApps is { Count: > 0 })
                foreach (var pkg in cfg.AllowedApps)
                    try { builder.AddAllowedApplication(pkg); } catch (Exception ex) { AppLog.Add($"skipping app {pkg}: {ex.Message}"); }

            var swTun = System.Diagnostics.Stopwatch.StartNew();
            var pfd = builder.Establish();
            if (pfd is null) throw new InvalidOperationException("VpnService.Builder established nothing — another VPN holds the slot?");
            AppLog.Add($"tun interface up in {swTun.ElapsedMilliseconds} ms");
            _deferred.Attach(new AndroidTun(pfd, "idnet"));

            // Plan auto-reconnect: from this moment a pump exit that is NOT our own teardown = dead tunnel → re-establish with the same config. The IP watch dies with this session's CTS and restarts (with a fresh baseline) on every successful connect below.
            WatchForTunnelDeath(_node?.TunPump, _cts);
            StartIpReassignmentWatch(ip, null);

            WatchNetworkChanges();
            AppLog.Add("tunnel established — traffic flows");
            SetState(true, ip.ToString());
            PostNotification($"idnet: connected — {ip}");
            return true;
        }
        catch (OperationCanceledException) { AppLog.Add("connection cancelled (disconnect/teardown)"); return false; }
        catch (Exception ex)
        {
            var msg = FriendlyError(ex, cfg.ServerEp.Address);
            AppLog.Add($"FAILED: {ex}");
            await TeardownAsync().ConfigureAwait(false);
            if (!reestablishing) PostNotification($"idnet: failed — {msg}"); // loop-initiated failures are surfaced by the loop's own "reconnecting…" line
            return false;
        }
    }

    /// <param name="reestablishing">True when called from the auto-reconnect loop — see <see cref="ConnectAsync"/>.</param>
    private async Task<bool> ConnectChainAsync(ChainConnectionConfig chainCfg, bool reestablishing = false)
    {
        _isChain = true;
        _activeChainCfg = chainCfg;
        _activeCfg = null;
        var hop0 = chainCfg.Hop0;
        var hop1 = chainCfg.Hop1;
        try
        {
            AppLog.Add($"chain connect: {chainCfg.ChainName} — hop0={hop0.ServerEp} hop1={hop1.ServerEp} app v{AppVersion.Current} network: {DescribeNetwork()}");
            PostNotification($"idnet chain: connecting hop 1/2…");

            _cts = new CancellationTokenSource();
            _chainCts1 = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);

            _deferred = new DeferredTun("idnet0");

            var opt0 = new MeshNode.Options(hop0.ServerEp, hop0.UdpEp, FullTunnel: false, Stealth: hop0.Stealth, ProtectSocket: s => { try { return Protect((int)s.Handle); } catch { return false; } }, Diag: m => AppLog.Add($"[hop0] {m}"), NetworkId: hop0.NetworkId, Name: hop0.Name);
            KeyPair kp0;
            var priv0 = Convert.FromHexString(hop0.NodeKeyHex);
            if (priv0.Length != 32) throw new FormatException("hop 0 node key is not a 32-byte X25519 private key");
            kp0 = KeyPair.FromPrivate(priv0);

            _node = new MeshNode(kp0, hop0.Psk, _deferred, opt0);

            AppLog.Add("chain: registering hop 0…");
            await _node.StartAsync(_cts.Token).ConfigureAwait(false);

            var ip0 = _node.OverlayIp ?? throw new InvalidOperationException("hop 0 server did not assign an overlay IP");
            AppLog.Add($"chain hop 0 registered — overlay IP {ip0}");

            PostNotification("idnet chain: connecting hop 2/2…");

            var (tunA, tunB) = LoopbackTun.CreatePair();
            _chainTun1A = tunA;
            _chainTun1B = tunB;
            _chainDrainTask = Task.Run(() => DrainTunAsync(tunB, _chainCts1.Token));

            KeyPair kp1;
            var priv1 = Convert.FromHexString(hop1.NodeKeyHex);
            if (priv1.Length != 32) throw new FormatException("hop 1 node key is not a 32-byte X25519 private key");
            kp1 = KeyPair.FromPrivate(priv1);

            var opt1 = new MeshNode.Options(hop1.ServerEp, hop1.UdpEp, FullTunnel: hop1.FullTunnel, Stealth: hop1.Stealth, ProtectSocket: _ => true, Diag: m => AppLog.Add($"[hop1] {m}"), NetworkId: hop1.NetworkId, Name: hop1.Name);
            _chainNode1 = new MeshNode(kp1, hop1.Psk, tunA, opt1);

            AppLog.Add("chain: registering hop 1…");
            await _chainNode1.StartAsync(_chainCts1.Token).ConfigureAwait(false);

            var ip1 = _chainNode1.OverlayIp ?? throw new InvalidOperationException("hop 1 server did not assign an overlay IP");
            AppLog.Add($"chain hop 1 registered — overlay IP {ip1}");

            var dnsEp = _node.Dns ?? _chainNode1.Dns;
            if (dnsEp is not null && IPAddress.TryParse(dnsEp.Ip, out var dnsIp))
                _node.AddDnsServers([dnsIp]);

            var builder = new Builder(this)!;
            builder.SetSession($"idnet-chain:{chainCfg.ChainName}")
                .AddAddress($"{ip0}", 16)
                .AddRoute("100.64.0.0", 16);
            if (hop1.FullTunnel) builder.AddRoute("0.0.0.0", 0).SetBlocking(true);

            if (dnsEp is not null)
            {
                builder.AddDnsServer(dnsEp.Ip);
                if (!hop1.FullTunnel && !IsOverlay(IPAddress.Parse(dnsEp.Ip))) builder.AddRoute($"{dnsEp.Ip}", 32);
                AppLog.Add($"chain dns: phone resolver -> {dnsEp.Ip}:{dnsEp.Port}");
            }

            if (hop0.AllowedApps is { Count: > 0 })
                foreach (var pkg in hop0.AllowedApps)
                    try { builder.AddAllowedApplication(pkg); } catch (Exception ex) { AppLog.Add($"skipping app {pkg}: {ex.Message}"); }

            var swTun = System.Diagnostics.Stopwatch.StartNew();
            var pfd = builder.Establish();
            if (pfd is null) throw new InvalidOperationException("VpnService.Builder established nothing — another VPN holds the slot?");
            AppLog.Add($"chain tun interface up in {swTun.ElapsedMilliseconds} ms");
            _deferred.Attach(new AndroidTun(pfd, "idnet0"));

            // Plan auto-reconnect: death of EITHER hop (tun EOF or IP reassignment) re-establishes the whole chain from the same config.
            WatchForTunnelDeath(_node?.TunPump, _cts);              // hop 0 — the VpnService fd behind the DeferredTun
            WatchForTunnelDeath(_chainNode1?.TunPump, _chainCts1);  // hop 1 — the LoopbackTun pair

            _node.DnsPolicyChanged += OnDnsPolicyChanged;
            _chainNode1.DnsPolicyChanged += OnDnsPolicyChanged;

            StartIpReassignmentWatch(ip0, ip1);   // a server restart resets its IP allocation counter — either hop's reassignment breaks the chain

            WatchNetworkChanges();
            AppLog.Add($"chain established — traffic flows through {chainCfg.ChainName}");
            SetState(true, ip1.ToString());
            PostNotification($"idnet chain: connected — {ip1}");
            return true;
        }
        catch (OperationCanceledException) { AppLog.Add("chain connection cancelled (disconnect/teardown)"); return false; }
        catch (Exception ex)
        {
            var msg = FriendlyError(ex, hop0.ServerEp.Address);
            AppLog.Add($"CHAIN FAILED: {ex}");
            await TeardownAsync().ConfigureAwait(false);
            if (!reestablishing) PostNotification($"idnet chain: failed — {msg}"); // loop-initiated failures are surfaced by the loop's own "reconnecting…" line
            return false;
        }
    }

    private async Task DrainTunAsync(ITun tun, CancellationToken ct)
    {
        try { await tun.RunAsync(static (_, _, _) => default, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppLog.Add($"chain drain: {ex.Message}"); }
    }

    private void OnDnsPolicyChanged(DnsEndpoint? dns)
    {
        AppLog.Add(dns is null
            ? "dns: policy cleared — rebuilding tunnel without DNS"
            : $"dns: policy changed to {dns.Ip}:{dns.Port} — rebuilding tunnel with new DNS");
        _ = Task.Run(() => RebuildTunnelForDnsAsync(dns));
    }

    private async Task RebuildTunnelForDnsAsync(DnsEndpoint? dns)
    {
        if (!await _dnsRebuildGate.WaitAsync(0).ConfigureAwait(false))
        {
            AppLog.Add("dns: rebuild already in progress — skipping");
            return;
        }
        try
        {
            if (_cts is null || _deferred is null) return;
            if (_isChain) await RebuildChainTunnelForDnsAsync(dns).ConfigureAwait(false);
            else await RebuildSingleTunnelForDnsAsync(dns).ConfigureAwait(false);
        }
        catch (Exception ex) { AppLog.Add($"dns: tunnel rebuild failed: {ex.Message}"); }
        finally { _dnsRebuildGate.Release(); }
    }

    private Task RebuildSingleTunnelForDnsAsync(DnsEndpoint? dns)
    {
        var cfg = _activeCfg ?? throw new InvalidOperationException("no active config for DNS rebuild");
        var ip = _node?.OverlayIp ?? throw new InvalidOperationException("no overlay IP for DNS rebuild");
        AppLog.Add("dns: rebuilding VPN interface…");
        var builder = new Builder(this)!;
        builder.SetSession("idnet")
            .AddAddress($"{ip}", 16)
            .AddRoute("100.64.0.0", 16);
        if (cfg.FullTunnel) builder.AddRoute("0.0.0.0", 0).SetBlocking(true);
        if (dns is not null)
        {
            builder.AddDnsServer(dns.Ip);
            if (!cfg.FullTunnel && !IsOverlay(IPAddress.Parse(dns.Ip))) builder.AddRoute($"{dns.Ip}", 32);
        }
        if (cfg.AllowedApps is { Count: > 0 })
            foreach (var pkg in cfg.AllowedApps)
                try { builder.AddAllowedApplication(pkg); } catch (Exception ex) { AppLog.Add($"skipping app {pkg}: {ex.Message}"); }
        var pfd = builder.Establish();
        if (pfd is null) { AppLog.Add("dns: VpnService.Builder established nothing during rebuild"); return Task.CompletedTask; }
        _deferred.Swap(new AndroidTun(pfd, "idnet"));
        AppLog.Add(dns is null
            ? "dns: tunnel rebuilt — no DNS server configured"
            : $"dns: tunnel rebuilt — resolver -> {dns.Ip}:{dns.Port}");
        return Task.CompletedTask;
    }

    private Task RebuildChainTunnelForDnsAsync(DnsEndpoint? dns)
    {
        var chainCfg = _activeChainCfg ?? throw new InvalidOperationException("no active chain config for DNS rebuild");
        var hop0 = chainCfg.Hop0;
        var hop1 = chainCfg.Hop1;
        var ip0 = _node?.OverlayIp ?? throw new InvalidOperationException("no hop0 overlay IP for DNS rebuild");

        if (dns is not null && IPAddress.TryParse(dns.Ip, out var dnsIp))
            _node?.AddDnsServers([dnsIp]);

        AppLog.Add("dns: rebuilding chain VPN interface…");
        var builder = new Builder(this)!;
        builder.SetSession($"idnet-chain:{chainCfg.ChainName}")
            .AddAddress($"{ip0}", 16)
            .AddRoute("100.64.0.0", 16);
        if (hop1.FullTunnel) builder.AddRoute("0.0.0.0", 0).SetBlocking(true);
        if (dns is not null)
        {
            builder.AddDnsServer(dns.Ip);
            if (!hop1.FullTunnel && !IsOverlay(IPAddress.Parse(dns.Ip))) builder.AddRoute($"{dns.Ip}", 32);
        }
        if (hop0.AllowedApps is { Count: > 0 })
            foreach (var pkg in hop0.AllowedApps)
                try { builder.AddAllowedApplication(pkg); } catch (Exception ex) { AppLog.Add($"skipping app {pkg}: {ex.Message}"); }
        var pfd = builder.Establish();
        if (pfd is null) { AppLog.Add("dns: VpnService.Builder established nothing during chain rebuild"); return Task.CompletedTask; }
        _deferred.Swap(new AndroidTun(pfd, "idnet0"));
        AppLog.Add(dns is null
            ? "dns: chain tunnel rebuilt — no DNS server configured"
            : $"dns: chain tunnel rebuilt — resolver -> {dns.Ip}:{dns.Port}");
        return Task.CompletedTask;
    }

    internal static string FriendlyError(Exception ex, System.Net.IPAddress host)
    {
        var se = ex as System.Net.Sockets.SocketException;
        if (se is not null && IsPrivateLan(host))
            return $"{ex.Message} — {host} is a private LAN address, unreachable from mobile data. Use the server's public IP in ⚙ Settings → Edit and forward its ports on the router.";
        var unreachable = se?.ErrorCode is 110 or 113 or 101;
        if (unreachable)
            return $"{ex.Message} — server not reachable: check it is running, the port is forwarded through NAT/firewall, and your carrier allows inbound connections";
        return ex.Message;
    }

    private static bool IsOverlay(System.Net.IPAddress a) => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && a.GetAddressBytes() is [100, 64, ..];

    private static bool IsPrivateLan(System.Net.IPAddress a) =>
        a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && new byte[] { 10, 127 } .Contains(a.GetAddressBytes()[0]) ||
        (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && a.GetAddressBytes() is var b && ((b[0] == 192 && b[1] == 168) || (b[0] == 172 && b[1] >= 16 && b[1] <= 31))) ||
        a.IsIPv6LinkLocal;

    private void WatchNetworkChanges()
    {
        _cm = (ConnectivityManager?)GetSystemService(ConnectivityService);
        _netCb = new NetworkCallback(
            net => { if (IsVpn(net)) return; AppLog.Add($"network available ({DescribeNetwork()})"); ReconnectOnNewNetwork(); },   // plan auto-reconnect: re-arm the loop on a fresh default network
            net => { if (IsVpn(net)) return; AppLog.Add($"network change ({DescribeNetwork()}) — forcing reconnect"); _node?.ForceReconnect(); });
        try { _cm?.RegisterDefaultNetworkCallback(_netCb); } catch { }
    }

    private bool IsVpn(Network? net)
    {
        if (net is null) return false;
        try
        {
            var cm = (ConnectivityManager?)GetSystemService(ConnectivityService);
            var caps = cm?.GetNetworkCapabilities(net);
            return caps is not null && caps.HasTransport(global::Android.Net.TransportType.Vpn);
        }
        catch { return false; }
    }

    private string DescribeNetwork()
    {
        try
        {
            var cm = (ConnectivityManager?)GetSystemService(ConnectivityService);
            var net = cm?.ActiveNetwork;
            if (net is null) return "none";
            var caps = cm!.GetNetworkCapabilities(net)!;
            var kind = caps switch
            {
                _ when caps.HasTransport(global::Android.Net.TransportType.Wifi) => "wifi",
                _ when caps.HasTransport(global::Android.Net.TransportType.Cellular) => "cellular",
                _ when caps.HasTransport(global::Android.Net.TransportType.Ethernet) => "ethernet",
                _ => "other"
            };
            var links = cm.GetLinkProperties(net);
            return links?.InterfaceName is { Length: > 0 } ifn ? $"{kind} ({ifn})" : kind;
        }
        catch (Exception ex) { return $"? ({ex.GetType().Name})"; }
    }

    // ---- in-session auto-reconnect (plan auto-reconnect) ----------------------------------------------

    /// <summary>Arms the re-establishment loop — idempotent: only one loop at a time. Captures the active config NOW, before any teardown clears it (TeardownAsync nulls _activeCfg/_activeChainCfg). A fresh arm is always a fresh failure sequence following an established session, so the attempt budget resets here.</summary>
    private void ArmReconnect(string reason)
    {
        bool isChain; CancellationTokenSource cts; ConnectionConfig? single; ChainConnectionConfig? chainCfg;
        lock (_reconLock)
        {
            if (_reconCts is not null) return; // already armed — both chain hops can die in the same instant, and a pump-death + IP-reassignment pair can race too
            isChain = _isChain; single = _activeCfg; chainCfg = _activeChainCfg;
            if (single is null && chainCfg is null) { AppLog.Add($"reconnect: tunnel died ({reason}) but no active config to re-establish — not arming"); return; }
            cts = new CancellationTokenSource();
            _reconCts = cts;
        }
        _reconAttempts = 0; // one 10-attempt budget per failure sequence (reset only by a Connected state that held, or OnAvailable re-arm)
        var label = isChain ? "idnet chain" : "idnet";
        AppLog.Add($"tunnel lost mid-session ({reason}) — auto-reconnecting (up to {MeshNode.MaxReconnectAttempts} attempts)");
        PostNotification($"{label}: reconnecting…");
        _ = Task.Run(() => ReestablishLoopAsync(cts, isChain ? chainCfg : null, single));
    }

    /// <summary>The bounded re-establishment loop: teardown + full connect with the captured config (the existing user-facing flow), retrying failures on a capped exponential backoff. Exits on success — the live session's own pump watch arms again if it dies later; on cancellation (user Stop/Connect) — silently, no spam; or on budget exhaustion — visible "press Connect" state.</summary>
    private async Task ReestablishLoopAsync(CancellationTokenSource cts, ChainConnectionConfig? chainCfg, ConnectionConfig? cfg)
    {
        var ct = cts.Token;
        try
        {
            while (!ct.IsCancellationRequested && _reconAttempts < MeshNode.MaxReconnectAttempts)
            {
                await TeardownAsync().ConfigureAwait(false); // clean slate (no-op if already down — the previous attempt's failure path tears down itself)

                bool ok = chainCfg is not null ? await ConnectChainAsync(chainCfg, reestablishing: true).ConfigureAwait(false) : await ConnectAsync(cfg!, reestablishing: true).ConfigureAwait(false);
                if (ok) { _reconAttempts = 0; AppLog.Add("auto-reconnect: tunnel re-established"); return; } // success — a fresh budget for the next failure sequence

                if (ct.IsCancellationRequested) return;   // user Stop/Connect landed mid-attempt: no further attempts, no notification spam
                _reconAttempts++;
                var label = chainCfg is not null ? "idnet chain" : "idnet";
                PostNotification($"{label}: reconnecting… (attempt {_reconAttempts}/{MeshNode.MaxReconnectAttempts})");

                // Backoff — cut short when a new default network appears (OnAvailable resets the counter and pokes us). A cancelled delay must abort, not loop once more.
                var delay = Task.Delay(MeshNode.ReconnectBackoff(_reconAttempts), ct);
                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pokeTcs = tcs;
                try { await Task.WhenAny(delay, tcs.Task).ConfigureAwait(false); }
                finally { if (ReferenceEquals(_pokeTcs, tcs)) _pokeTcs = null; }
                if (ct.IsCancellationRequested)
                {
                    try { await delay.ConfigureAwait(false); } catch (OperationCanceledException) { /* user Stop/Connect — abort without looping once more */ }
                    return;
                }
            }

            if (ct.IsCancellationRequested) return; // user intent — silent exit
            SetState(false);
            PostNotification($"idnet: reconnect failed after {MeshNode.MaxReconnectAttempts} attempts — press Connect");
        }
        finally
        {
            lock (_reconLock) { if (ReferenceEquals(_reconCts, cts)) _reconCts = null; } // a superseding user connect already took the slot out from under us
        }
    }

    /// <summary>Wires a one-shot continuation on one hop's TUN pump: when it exits without this attempt's cancellation token being requested, the tunnel died under us (system tore the VPN fd away / device gone) → arm re-establishment. Each session builds fresh nodes, so each node instance is watched exactly once. Null-safe for a racing teardown that nulls the fields between Establish() and this call.</summary>
    private void WatchForTunnelDeath(Task? pump, CancellationTokenSource? attemptCts)
    {
        if (pump is null || attemptCts is null) return; // no tunnel to die — registration failed, or a teardown already took the session down
        _ = Task.Run(async () =>
        {
            try { await pump.ConfigureAwait(false); } catch (OperationCanceledException) { /* intentional teardown raced us */ return; } catch { /* unexpected fault — a dead read loop is a dead tunnel either way */ }
            if (!attemptCts.IsCancellationRequested && _reconCts is null) ArmReconnect("tun pump exited");
        });
    }

    /// <summary>Watches for an overlay IP reassignment: the VpnService address is fixed at Establish() time, but a server restart resets its allocation counter and hands us a NEW ip on (re)register — until then the tunnel sits on a dead address. Polls every 5 s against the baked-in baseline; dies with this session's CTS, so it can never fire on a stale value after teardown.</summary>
    private void StartIpReassignmentWatch(IPAddress ip0, IPAddress? ip1)
    {
        var cts = _cts; if (cts is null) return;
        bool chain = _isChain; // captured: teardown flips the live field while we may still be polling
        Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(5), cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                var cur0 = _node?.OverlayIp; // null-safe: a racing teardown may have nulled the node — its cancellation ends us on the next tick anyway
                if (cur0 is not null && !cur0.Equals(ip0)) { AppLog.Add($"overlay IP reassigned: was {ip0}, now {cur0} — re-establishing tunnel"); ArmReconnect("overlay IP reassigned"); return; }
                if (!chain) continue;
                var cur1 = _chainNode1?.OverlayIp;
                if (cur1 is not null && ip1 is not null && !cur1.Equals(ip1)) { AppLog.Add($"chain hop 1 overlay IP reassigned: was {ip1}, now {cur1} — re-establishing chain"); ArmReconnect("overlay IP reassigned"); return; }
            }
        });
    }

    /// <summary>Plan auto-reconnect re-arm: a new default network while the loop is armed and the tunnel down resets the attempt budget (making outages longer than the ~3-minute retry window recoverable) and pokes an immediate retry instead of waiting out the backoff. Never fires for first-time connects — only mid-session failures.</summary>
    private void ReconnectOnNewNetwork()
    {
        if (_reconCts is null || TunnelUp) return; // loop not armed, or tunnel already up: nothing to re-arm
        _reconAttempts = 0;
        AppLog.Add("new default network available — resetting reconnect attempts and retrying now");
        _pokeTcs?.TrySetResult(true);   // no poke pending (loop between attempts) → the next iteration starts immediately anyway
    }

    /// <summary>Cancels an armed reconnect loop. Called on user Stop, a new user Connect (supersession), and service destruction — a user Disconnect at any point wins over the loop.</summary>
    private void CancelReconnectLoop(string why)
    {
        CancellationTokenSource? cts;
        lock (_reconLock) { if (_reconCts is null) return; cts = _reconCts; _reconCts = null; }
        AppLog.Add($"auto-reconnect loop stopped ({why})");
        try { cts.Cancel(); } catch (ObjectDisposedException) { /* already gone */ }
    }

    private readonly SemaphoreSlim _tdGate = new(1, 1);

    private async Task TeardownAsync()
    {
        await _tdGate.WaitAsync().ConfigureAwait(false);
        try
        {
            SetState(false);
            if (_cts is null) return;
            var swTd = System.Diagnostics.Stopwatch.StartNew();
            await _cts.CancelAsync().ConfigureAwait(false);

            if (_isChain)
            {
                var node1 = _chainNode1;
                if (node1 is not null)
                {
                    try { node1.DnsPolicyChanged -= OnDnsPolicyChanged; } catch { }
                    try { await node1.DisposeAsync(); } catch (Exception ex) { AppLog.Add($"chain teardown: hop1 node dispose failed: {ex.Message}"); }
                }
                try { _chainTun1A?.Dispose(); } catch (Exception ex) { AppLog.Add($"chain teardown: tun1A dispose failed: {ex.Message}"); }
                try { _chainTun1B?.Dispose(); } catch (Exception ex) { AppLog.Add($"chain teardown: tun1B dispose failed: {ex.Message}"); }
                if (_chainDrainTask is not null) try { await _chainDrainTask.ConfigureAwait(false); } catch { }
                _chainNode1 = null; _chainTun1A = null; _chainTun1B = null; _chainDrainTask = null;
                _chainCts1?.Dispose(); _chainCts1 = null;
            }

            var node = _node;
            if (node is not null)
            {
                try { node.DnsPolicyChanged -= OnDnsPolicyChanged; } catch { }
                try { await node.DisposeAsync(); } catch (Exception ex) { AppLog.Add($"teardown: node dispose failed: {ex.Message}"); }
                AppLog.Add($"teardown: mesh node closed in {swTd.ElapsedMilliseconds} ms");
            }
            _deferred?.Dispose();

            if (_netCb is not null) try { _cm?.UnregisterNetworkCallback(_netCb); } catch { }
            _cts?.Dispose();
            _cts = null; _node = null; _isChain = false;
            _activeCfg = null; _activeChainCfg = null;
            _activeNodeRef = null;
            AppLog.Add($"teardown complete in {swTd.ElapsedMilliseconds} ms");
        }
        finally { _tdGate.Release(); }
    }

    public override void OnDestroy()
    {
        CancelReconnectLoop("service destroyed"); // no reconnect loop may outlive the service
        TeardownAsync().GetAwaiter().GetResult();
        base.OnDestroy();
    }

    private void PostNotification(string text)
    {
        AppLog.Add(text);
        var nm = NotificationManager.FromContext(this)!;
        const string ChannelId = "idnet-vpn";
        if (nm.GetNotificationChannel(ChannelId) is null)
            nm.CreateNotificationChannel(new NotificationChannel(ChannelId, "idnet VPN", NotificationImportance.Low));

        var tap = PackageManager!.GetLaunchIntentForPackage(PackageName!);
        var pending = PendingIntent.GetActivity(this, 0, tap, PendingIntentFlags.Immutable)!;
        var notif = new Notification.Builder(this, ChannelId)
            .SetContentTitle("idnet")
            .SetContentText(text)
            .SetSmallIcon(Android.Resource.Drawable.IcSecure)
            .SetOngoing(true)
            .SetContentIntent(pending)
            .Build();

        StartForeground(1, notif, (Android.Content.PM.ForegroundService)(1 << 30));
    }
}

public sealed record ConnectionConfig(System.Net.IPEndPoint ServerEp, System.Net.IPEndPoint UdpEp, byte[] Psk, bool FullTunnel, IReadOnlyList<string>? AllowedApps = null, bool Stealth = false, string NodeKeyHex = null!, string NetworkId = null!, string Name = "", string? PreferredExitNodeId = null);

public sealed record ChainConnectionConfig(string ChainName, ConnectionConfig Hop0, ConnectionConfig Hop1);

internal sealed class NetworkCallback : ConnectivityManager.NetworkCallback
{
    private readonly Action<Network?> _onAvailable; // a new default network appeared — plan auto-reconnect re-arms the loop here (OnLost alone is not enough: it also fires on handovers where availability follows)
    private readonly Action<Network?> _onLost;      // the previous default network went away — drop the control socket so the Core supervisor reconnects immediately

    public NetworkCallback(Action<Network?> onAvailable, Action<Network?> onLost) { _onAvailable = onAvailable; _onLost = onLost; }

    public override void OnAvailable(Network? network) => _onAvailable(network);
    public override void OnLost(Network? network) => _onLost(network);
}