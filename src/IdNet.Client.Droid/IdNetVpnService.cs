using Android.App;
using Android.Content;
using IdNet.Core.Crypto;
using IdNet.Core.Dns;
using IdNet.Core.Mesh;
using IdNet.Core.Net;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using Android.Net;
using Android.OS;
using OperationCanceledException = System.OperationCanceledException;
using System.Net;
using IdNet.Core;
using IdNet.Core.Logging;

namespace IdNet.Client.Droid;

[Service(Name = "network.idnet.app.IdNetVpnService", Exported = true, Permission = global::Android.Manifest.Permission.BindVpnService,
          ForegroundServiceType = (Android.Content.PM.ForegroundService)(1 << 30))]
[IntentFilter(["android.net.VpnService"])]
public sealed class IdNetVpnService : VpnService
{
    public const string ActionStop = "network.idnet.app.STOP";

    public static volatile ConnectionConfig? PendingConfig;

    public static volatile bool TunnelUp;
    public static volatile string? ConnectedIp;
    public static event Action? StateChanged;
    public static MeshNode? ActiveNode => _activeNodeRef;
    private static volatile MeshNode? _activeNodeRef;

    // The node that owns the phone's tunnel — where direct peer hits (and thus access-rule enforcement) happen. In a
    // chain both hops share one network directory, so hop 0 sees every reachable member too. Null while disconnected.
    private static volatile MeshNode? _livePeerSource;

    /// <summary>The currently connected mesh's peers for the peer panel — empty while no tunnel is up.</summary>
    public static IReadOnlyList<MeshPeer> LivePeers => Volatile.Read(ref _livePeerSource)?.GetPeers() ?? [];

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
    private TunDnsResponder? _dnsResponder; // direct-doh (plan dns-two-mode-unification): answers the phone's DNS on the tunnel fd; disposed BEFORE the node (its directory reads the node's peers)

    // port-forwarding (plan port-forwarding): the session relay's listeners live only while a tunnel is up — created
    // right after a healthy session is confirmed, disposed on the teardown path with the node's other resources.
    private PortForwarder? _forwarder;
    private Action? _forwarderChangedHandler;

    // Every session transition (teardown + connect) runs under this single gate, so a user Connect can never race the auto-reconnect loop's in-flight attempt on _cts/_node/_deferred. Held only for the duration of the transition — not while a healthy session is up.
    private readonly SemaphoreSlim _transitionGate = new(1);

    // Liveness wrapper around the live AndroidTun (null until established) — see StartTunSelfTest; nulled on teardown.
    private volatile TunSelfTest? _tunProbe;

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
        AppLog.Info($"service start: action={intent?.Action ?? "<connect>"} flags={flags}");
        PortForwardRules.Load(this); // seed the accessor from prefs — every start (fresh or reconnect) sees the persisted forwards
        if (intent?.Action == ActionStop)
        {
            AppLog.Info("stop requested — tearing down tunnel");
            CancelReconnectLoop("user disconnect"); // a user Disconnect at any point cancels the loop: no further attempts, no notification spam
            _ = Task.Run(async () => { await _transitionGate.WaitAsync().ConfigureAwait(false); try { await TeardownAsync().ConfigureAwait(false); } finally { _transitionGate.Release(); } }); // gate-serialized so we can't tear down mid-transition and leave a half-built session behind
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        var cfg = PendingConfig;

        if (_cts is not null)
        {
            AppLog.Info("connection already active — restarting with the new request");
            CancelReconnectLoop("new connect request"); // a user Connect supersedes an armed loop (its in-flight attempt, if any, gets torn down below)
            if (cfg is not null) _ = Task.Run(() => TransitionAsync(cfg));
            return StartCommandResult.NotSticky;
        }

        CancelReconnectLoop("new connect request"); // loop in a backoff delay with the tunnel down: supersede it before starting fresh, so its next attempt can't race this one

        if (cfg is null) { AppLog.Error("no connection config supplied (process was killed?) — stopping"); StopSelf(); return StartCommandResult.NotSticky; }
        _ = Task.Run(() => TransitionAsync(cfg));
        return StartCommandResult.NotSticky;
    }

    /// <param name="reestablishing">True when called from the auto-reconnect loop: a failure is then surfaced by the loop's own "reconnecting…" notification instead of this method's user-facing "failed — …" one.</param>
    private async Task<bool> ConnectAsync(ConnectionConfig cfg, bool reestablishing = false)
    {
        _activeCfg = cfg;
        try
        {
            AppLog.Info($"connecting to {cfg.ServerEp} (udp {cfg.UdpEp}) fullTunnel={cfg.FullTunnel} transport={(cfg.Transport == DataTransport.Tcp ? "tcp" : "udp")} stealth=always apps={(cfg.AllowedApps is { Count: > 0 } a ? string.Join(",", a) : "ALL")} lan={(cfg.LocalSubnets is { Count: > 0 } l ? string.Join(",", l) : "none")} app v{AppVersion.Current} network: {DescribeNetwork()}");
            PostNotification("idnet: connecting…", LogLevel.Info);

            KeyPair kp;
            var priv = Convert.FromHexString(cfg.NodeKeyHex);
            if (priv.Length != 32) throw new FormatException("node key is not a 32-byte X25519 private key");
            kp = KeyPair.FromPrivate(priv);
            AppLog.Info($"using imported per-client key (network: {cfg.NetworkId})");

            _cts = new CancellationTokenSource();
            _deferred = new DeferredTun("idnet");

            var opt = new MeshNode.Options(cfg.ServerEp, cfg.UdpEp, FullTunnel: cfg.FullTunnel, ProtectSocket: s => { try { return Protect((int)s.Handle); } catch { return false; } }, Diag: AppLog.Debug, NetworkId: cfg.NetworkId, Name: cfg.Name, PreferredGatewayNodeId: cfg.PreferredExitNodeId, Access: PeerAccessRules.Policy, Transport: cfg.Transport);
            _node = new MeshNode(kp, cfg.Psk, _deferred, opt);
            _activeNodeRef = _node;
            UpdateFlow.ProtectSocket = s => { try { return Protect((int)s.Handle); } catch { return false; } }; // the APK download must bypass the full tunnel like the control link (no server escape route on Android)
            _node.UpdateChanged += UpdateFlow.OnAnnouncement; // plan client-auto-update task 13: an "android" entry in the registration announcement pre-downloads the APK + arms the install prompt

            // direct-doh (plan dns-two-mode-unification): the phone's resolver will be pointed at 127.0.0.1 and answered
            // on the tunnel fd. Its provider host must be pre-resolved NOW, over the ordinary network (VPN not up yet):
            // after Establish() the system resolver IS 127.0.0.1, so in full-tunnel mode that host would resolve through
            // this very responder and recurse into the DoH request it serves. Kicked off here so it overlaps registration.
            string? providerHost = null;
            Task<IPAddress[]>? pinnedTask = null;
            if (cfg.DohUrl is { Length: > 0 } dohUrl)
            {
                providerHost = new System.Uri(dohUrl).Host;
                pinnedTask = ResolveProviderAsync(providerHost, _cts!.Token);
            }

            AppLog.Info("registering with coordination server…");
            await _node.StartAsync(_cts.Token).ConfigureAwait(false);
            UpdateFlow.OnAnnouncement(_node.Update); // seed from the (re)registration's announcement — idempotent for a repeat, catches the value if it landed before subscription settled

            var ip = _node.OverlayIp ?? throw new InvalidOperationException("server did not assign an overlay IP");
            AppLog.Info($"registered — overlay IP {ip}, server v{_node.ServerVersion ?? "?"}; establishing platform tunnel…");
            var builder = new Builder(this)!;
            builder.SetSession("idnet")
                .AddAddress($"{ip}", 16)
                .AddRoute("100.64.0.0", 16);
            // The fd is non-blocking by default on Android: the first empty read returns EAGAIN/EOF and kills the pump within milliseconds of Establish — every mesh-only connect died this way ("netd wiring race" was never a race, it was this). Blocking mode must be set for ALL sessions; AndroidTun's reader assumes blocking reads.
            builder.SetBlocking(true);
            if (cfg.FullTunnel) builder.AddRoute("0.0.0.0", 0); // capture everything else too
            AddLocalSubnetBypass(builder, cfg);

            // direct-doh (plan dns-two-mode-unification): the phone's DNS is OURS to answer — 127.0.0.1 as the platform
            // resolver and a TunDnsResponder on the tunnel fd; foreign names go over DoH from the phone's own connection
            // (protected sockets, provider pinned at connect time), zone names from the peer list. NO plain-UDP
            // fallback anywhere: a DoH failure answers SERVFAIL (the phone retries), same posture as the desktop
            // resolver. System mode (no DohUrl) touches nothing: the phone's resolvers stay exactly as they are.
TunDnsResponder? dns = null;
            AndroidTun? androidTun = null;
            if (cfg.DohUrl is { Length: > 0 } url)
            {
                var node = _node!; // captured: teardown nulls the field while an in-flight answer may still read the directory
                var host = new System.Uri(url).Host;
                var pinnedIps = Array.Empty<IPAddress>();
                try { pinnedIps = await (pinnedTask ?? Task.FromResult(pinnedIps)).ConfigureAwait(false); }
                catch (Exception ex) { AppLog.Warn($"doh: could not pre-resolve provider '{host}': {ex.Message} — its name answers SERVFAIL until reconnected"); }
                if (pinnedIps.Length > 0) AppLog.Info($"doh: provider {host} pre-resolved -> {string.Join(", ", pinnedIps)}");

                var dohClient = new DohClient(url, TimeSpan.FromSeconds(5), retries: 2, useSocketMark: false,
                    m => AppLog.Debug($"[doh] {m}"),
                    protectSocket: s => { try { return Protect((int)s.Handle); } catch { return false; } }, // protect() = direct egress, before the connect
                    pinnedAddresses: pinnedIps); // recursion guard: the provider's own name never resolves through this responder
                dns = new TunDnsResponder(
                    new MeshDeviceDirectory(() => node.GetPeers(), () => (Name: node.RegisteredName, OverlayIp: node.OverlayIp)),
                    dohClient,
                    pkt => { var t = androidTun; if (t is not null) try { t.Write(pkt); } catch { /* tunnel gone */ } },
                    pinnedProviderName: host, pinnedProviderIps: pinnedIps, m => AppLog.Debug($"[dns] {m}"));
                _dnsResponder = dns;
                builder.AddDnsServer("127.0.0.1"); // the phone's resolver points at us — we answer it on the tunnel fd
                if (!cfg.FullTunnel) builder.AddRoute("127.0.0.1", 32); // split mode: declare the route or the queries never reach the tunnel
                AppLog.Info($"doh on (direct-doh): phone DNS answered on the tunnel fd — provider {url}, no plain-UDP fallback");
            }
            else
            {
                AppLog.Info("dns: system — the phone's resolvers are left exactly as they are (nothing intercepts or steers :53)");
            }

            if (cfg.AllowedApps is { Count: > 0 })
                foreach (var pkg in cfg.AllowedApps)
                    try { builder.AddAllowedApplication(pkg); } catch (Exception ex) { AppLog.Warn($"skipping app {pkg}: {ex.Message}"); }

            var swTun = System.Diagnostics.Stopwatch.StartNew();
            var pfd = builder.Establish();
            if (pfd is null) throw new InvalidOperationException("VpnService.Builder established nothing — another VPN holds the slot?");
            AppLog.Info($"tun interface up in {swTun.ElapsedMilliseconds} ms");

            // A non-null pfd is not proof the tunnel works: on some Android builds netd's wiring of the fresh interface races and fails ("No such device"), leaving a fd whose read loop dies within milliseconds. Attach first (the pump can only exit once it has this fd), then wait for that death to show up — failing THIS attempt lets the supervisor retry with a fresh Establish() instead of declaring success over a dead data plane (the FM3 "connected but tx=0" trap).
            // With direct-doh on, the tunnel fd ALSO carries the phone's DNS (UDP/53 -> 127.0.0.1): the consume
            // callback peels those off for the responder before anything reaches the mesh.
            androidTun = new AndroidTun(pfd, "idnet", consume: dns is null ? null : (pkt, len) => dns.Consume(pkt.AsSpan(0, len)));
            var probe = new TunSelfTest(androidTun); // liveness wrapper: sees every packet before mesh routing and can inject self-test probes
            _tunProbe = probe;
            _deferred.Attach(probe);

            var pump = _node.TunPump;
            await Task.WhenAny(pump, Task.Delay(TimeSpan.FromSeconds(1), _cts.Token)).ConfigureAwait(false); // returns early if the pump dies fast — no need to wait out the whole window on a dead tunnel
            if (_cts.IsCancellationRequested) throw new OperationCanceledException(); // teardown raced us mid-window — let the cancellation path handle it (WhenAny swallows the delay's OCE otherwise)
            if (pump.IsCompleted) throw new TunnelDeadOnArrivalException("tunnel read loop died immediately after establish (netd wiring race)");

            // Plan auto-reconnect: from this moment a pump exit that is NOT our own teardown = dead tunnel → re-establish with the same config. The IP watch dies with this session's CTS and restarts (with a fresh baseline) on every successful connect below.
            WatchForTunnelDeath(_node?.TunPump, _cts);
            StartIpReassignmentWatch(ip);

            // Positive liveness check for the read loop — only when there is no app allowlist: with one, the kernel does not divert its own generated traffic (the probe's echo reply) into the tunnel, so probes could never answer and would false-alarm.
            if (cfg.AllowedApps is not { Count: > 0 }) StartTunSelfTest();

            WatchNetworkChanges();

            // port-forwarding (plan port-forwarding): bind the relay's listeners on this session's overlay IP — mesh
            // peers reach the phone's forwarded targets through it; listeners close again on teardown. Failure-safe
            // like the access-policy plumbing: a relay problem must never fail the connect.
            var sessionNode = _node!; // captured: teardown nulls the field while an in-flight apply may still read the overlay IP
            _forwarder = new PortForwarder(() => PortForwardRules.Current, () => sessionNode.OverlayIp, AppLog.Debug); // the relay's diag lines already carry the "port-forward:" prefix
            try { _forwarder.Apply(); }
            catch (Exception ex) { AppLog.Error($"port-forward: apply failed: {ex.Message}"); }
            _forwarderChangedHandler = () =>
            {
                if (_cts is null) return; // teardown took the session down — nothing left to reconcile
                try { _forwarder?.Apply(); }
                catch (Exception ex) { AppLog.Warn($"port-forward: reconcile failed: {ex.Message}"); }
            };
            PortForwardRules.Changed += _forwarderChangedHandler;

            _livePeerSource = _node; // peer panel source from here until teardown
            AppLog.Info("tunnel established — traffic flows");
            SetState(true, ip.ToString());
            PostNotification($"idnet: connected — {ip}", LogLevel.Info);
            return true;
        }
        catch (OperationCanceledException) { AppLog.Info("connection cancelled (disconnect/teardown)"); return false; }
        catch (Exception ex)
        {
            var msg = FriendlyError(ex, cfg.ServerEp.Address);
            if (reestablishing || ex is TunnelDeadOnArrivalException) { AppLog.Warn($"connect failed: {ex}"); } else { AppLog.Error($"connect failed: {ex}"); } // a retried failure (loop attempt / netd race re-arm below) is degradation; a user connect that failed is final
            await TeardownAsync().ConfigureAwait(false); // nulls _activeCfg — so the retry below passes the config explicitly
            if (!reestablishing && ex is TunnelDeadOnArrivalException) ArmReconnect("tunnel died immediately after establish (netd wiring race)", cfg); // transient netd race: retry automatically instead of dead-ending on a failure screen
            else if (!reestablishing) PostNotification($"idnet: failed — {msg}", LogLevel.Info); // loop-initiated failures are surfaced by the loop's own "reconnecting…" line
            return false;
        }
    }

    /// <summary>One atomic session transition: tear down whatever exists, then connect with cfg. Every caller goes through here — a fresh user Connect, a superseding one, and each auto-reconnect attempt — so two transitions can never interleave on _cts/_node/_deferred (the race that let a reconnect-loop teardown kill a just-established user session). A transition that started while we waited is torn down first; the gate covers only teardown + establish, not a session's lifetime.</summary>
    private async Task<bool> TransitionAsync(ConnectionConfig cfg, bool reestablishing = false)
    {
        await _transitionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_cts is not null || _node is not null) await TeardownAsync().ConfigureAwait(false); // a superseding transition may have run while we waited — always start from a clean slate (no-op when nothing exists yet)
            return await ConnectAsync(cfg, reestablishing).ConfigureAwait(false);
        }
        finally { _transitionGate.Release(); }
    }

/// <summary>Resolves the DoH provider host's IPv4 addresses over the ordinary network (the VPN is not up yet — see
    /// ConnectAsync for why this must land before Establish()). A failure is a caller-handled condition (the provider's
    /// name answers SERVFAIL from the responder), never a connect failure. IPv4 only: the tunnel's DNS answers are IPv4.
    /// Capped at 5 s so a stalled lookup never delays the connect noticeably.</summary>
    private static async Task<System.Net.IPAddress[]> ResolveProviderAsync(string host, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        return await System.Net.Dns.GetHostAddressesAsync(host, System.Net.Sockets.AddressFamily.InterNetwork, cts.Token).ConfigureAwait(false);
    }

    /// <summary>The full-tunnel LAN bypass (a machine-local setting, not per profile): each configured CIDR becomes a
    /// disallowed route so traffic to it stays on the phone's physical interface. Best effort per entry — a bad CIDR is
    /// logged and skipped instead of failing the tunnel.</summary>
    private static void AddLocalSubnetBypass(Builder builder, ConnectionConfig cfg)
    {
        if (!cfg.FullTunnel || cfg.LocalSubnets is not { Count: > 0 }) return; // split mode has no default route to carve out of
        foreach (var cidr in cfg.LocalSubnets)
            try
            {
                var parts = cidr.Split('/');
                builder.ExcludeRoute(new IpPrefix(Java.Net.InetAddress.GetByAddress(IPAddress.Parse(parts[0]).GetAddressBytes()), (short)(parts.Length > 1 ? int.Parse(parts[1]) : 32)));
            }
            catch (Exception ex) { AppLog.Warn($"skipping local subnet {cidr}: {ex.Message}"); }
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

    private static bool IsPrivateLan(System.Net.IPAddress a) =>
        a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && new byte[] { 10, 127 } .Contains(a.GetAddressBytes()[0]) ||
        (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && a.GetAddressBytes() is var b && ((b[0] == 192 && b[1] == 168) || (b[0] == 172 && b[1] >= 16 && b[1] <= 31))) ||
        a.IsIPv6LinkLocal;

    private void WatchNetworkChanges()
    {
        _cm = (ConnectivityManager?)GetSystemService(ConnectivityService);
        _netCb = new NetworkCallback(
            net => { if (IsVpn(net)) return; AppLog.Info($"network available ({DescribeNetwork()})"); ReconnectOnNewNetwork(); },   // plan auto-reconnect: re-arm the loop on a fresh default network
            net => { if (IsVpn(net)) return; AppLog.Info($"network change ({DescribeNetwork()}) — forcing reconnect"); _node?.ForceReconnect(); });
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

    /// <summary>Arms the re-establishment loop — idempotent: only one loop at a time. Captures the active config NOW, before any teardown clears it (TeardownAsync nulls _activeCfg); callers that already tore down pass their config explicitly via <paramref name="cfgOverride"/>. A fresh arm is always a fresh failure sequence following an established session, so the attempt budget resets here.</summary>
    private void ArmReconnect(string reason, ConnectionConfig? cfgOverride = null)
    {
        CancellationTokenSource cts; ConnectionConfig? single;
        lock (_reconLock)
        {
            if (_reconCts is not null) { AppLog.Info($"auto-reconnect already running ({reason}) — deferring to it"); return; } // never silently: an unlogged death here was the FM3 "connected but dead" trap that left tx=0 with no trace
            single = cfgOverride ?? _activeCfg;
            if (single is null) { AppLog.Warn($"reconnect: tunnel died ({reason}) but no active config to re-establish — not arming"); return; }
            cts = new CancellationTokenSource();
            _reconCts = cts;
        }
        _reconAttempts = 0; // one 10-attempt budget per failure sequence (reset only by a Connected state that held, or OnAvailable re-arm)
        AppLog.Warn($"auto-reconnect armed ({reason}) — up to {MeshNode.MaxReconnectAttempts} attempts");
        PostNotification($"idnet: reconnecting…", LogLevel.Info);
        _ = Task.Run(() => ReestablishLoopAsync(cts, single));
    }

    /// <summary>The bounded re-establishment loop: teardown + full connect with the captured config (the existing user-facing flow), retrying failures on a capped exponential backoff. Exits on success — the live session's own pump watch arms again if it dies later; on cancellation (user Stop/Connect) — silently, no spam; or on budget exhaustion — visible "press Connect" state.</summary>
    private async Task ReestablishLoopAsync(CancellationTokenSource cts, ConnectionConfig cfg)
    {
        var ct = cts.Token;
        try
        {
            while (!ct.IsCancellationRequested && _reconAttempts < MeshNode.MaxReconnectAttempts)
            {
                // One atomic gate-serialized transition (teardown + connect), so a user Connect landing mid-attempt can't interleave on the shared session fields. The gate is released again during backoff below, keeping user actions responsive between attempts.
                bool ok = await TransitionAsync(cfg, reestablishing: true).ConfigureAwait(false);
                if (ok) { _reconAttempts = 0; AppLog.Info("auto-reconnect: tunnel re-established"); return; } // success — a fresh budget for the next failure sequence

                if (ct.IsCancellationRequested) return;   // user Stop/Connect landed mid-attempt: no further attempts, no notification spam
                _reconAttempts++;
                PostNotification($"idnet: reconnecting… (attempt {_reconAttempts}/{MeshNode.MaxReconnectAttempts})", LogLevel.Warn);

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
            PostNotification($"idnet: reconnect failed after {MeshNode.MaxReconnectAttempts} attempts — press Connect", LogLevel.Error);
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
            if (!attemptCts.IsCancellationRequested) ArmReconnect("tun pump exited"); // the already-armed case logs inside instead of being swallowed silently
        });
    }

    /// <summary>Watches for an overlay IP reassignment: the VpnService address is fixed at Establish() time, but a server restart resets its allocation counter and hands us a NEW ip on (re)register — until then the tunnel sits on a dead address. Polls every 5 s against the baked-in baseline; dies with this session's CTS, so it can never fire on a stale value after teardown.</summary>
    private void StartIpReassignmentWatch(IPAddress ip0)
    {
        var cts = _cts; if (cts is null) return;
        Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(5), cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                var cur0 = _node?.OverlayIp; // null-safe: a racing teardown may have nulled the node — its cancellation ends us on the next tick anyway
                if (cur0 is not null && !cur0.Equals(ip0)) { AppLog.Warn($"overlay IP reassigned: was {ip0}, now {cur0} — re-establishing tunnel"); ArmReconnect("overlay IP reassigned"); return; }
            }
        });
    }

    /// <summary>Positive liveness check for the TUN read loop. The pump-death watch only fires when the reader task EXITS; a reader that is alive but never reads (observed on an Android 15 emulator build — fd open, no thread in read(), "connected" with tx=0 forever) would otherwise be invisible and unrecoverable by any other means here. Every tick we inject an ICMP echo request addressed to our own overlay IP: the local stack answers it and routes the reply out via our tunnel route (100.64/16 dev tun), so only a live reader can see it — <see cref="TunSelfTest"/> swallows that reply before mesh routing ever does. Two consecutive failures re-arm the reconnect loop; one success resets the count.</summary>
    private void StartTunSelfTest()
    {
        var cts = _cts; if (cts is null) return; // dies with this session's CTS, like every other watch — it can never fire on a stale value after teardown
        Task.Run(async () =>
        {
            int fails = 0;
            while (!cts.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(30), cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                var probe = _tunProbe; if (probe is null) continue; // a racing teardown already took the session down — its cancellation ends us on the next tick anyway
                var ip = _node?.OverlayIp; if (ip is null) continue;
                bool ok;
                try { ok = await probe.ProbeAsync(ip, TimeSpan.FromSeconds(3), cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                if (ok) fails = 0; // a single spurious miss (e.g. probing the old instance right after a DNS-rebuild swap disposes it) must not count against us twice in a row
                else
                {
                    fails++;
                    AppLog.Warn($"tun self-test: no echo reply ({fails} in a row) — TUN read loop may be dead");
                    if (fails >= 2) ArmReconnect("tun self-test failed twice in a row"); // bounded by the loop's own attempt budget and visible, not silent
                }
            }
        });
    }

    /// <summary>Plan auto-reconnect re-arm: a new default network while the loop is armed and the tunnel down resets the attempt budget (making outages longer than the ~3-minute retry window recoverable) and pokes an immediate retry instead of waiting out the backoff. Never fires for first-time connects — only mid-session failures.</summary>
    private void ReconnectOnNewNetwork()
    {
        if (_reconCts is null || TunnelUp) return; // loop not armed, or tunnel already up: nothing to re-arm
        _reconAttempts = 0;
        AppLog.Info("new default network available — resetting reconnect attempts and retrying now");
        _pokeTcs?.TrySetResult(true);   // no poke pending (loop between attempts) → the next iteration starts immediately anyway
    }

    /// <summary>Cancels an armed reconnect loop. Called on user Stop, a new user Connect (supersession), and service destruction — a user Disconnect at any point wins over the loop.</summary>
    private void CancelReconnectLoop(string why)
    {
        CancellationTokenSource? cts;
        lock (_reconLock) { if (_reconCts is null) return; cts = _reconCts; _reconCts = null; }
        AppLog.Info($"auto-reconnect loop stopped ({why})");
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

            try { _dnsResponder?.Dispose(); } catch { /* best effort */ } // stops the DoH client FIRST: its directory still reads the node's peers
            _dnsResponder = null;

            // port-forwarding (plan port-forwarding): listeners live only while the session does — closed BEFORE the
            // node (whose overlay IP the relay's apply reads), like the DNS responder above.
            try { _forwarder?.Dispose(); } catch { /* best effort */ }
            _forwarder = null;
            if (_forwarderChangedHandler is not null) { try { PortForwardRules.Changed -= _forwarderChangedHandler; } catch { } }
            _forwarderChangedHandler = null;

            var node = _node;
            if (node is not null)
            {
                try { node.UpdateChanged -= UpdateFlow.OnAnnouncement; } catch { } // the flow itself keeps its offer across sessions (persistent prompt) — only the event source goes away here
                try { await node.DisposeAsync(); } catch (Exception ex) { AppLog.Warn($"teardown: node dispose failed: {ex.Message}"); }
                AppLog.Info($"teardown: mesh node closed in {swTd.ElapsedMilliseconds} ms");
            }
            _tunProbe = null; // stop the self-test timer from probing a device we are about to close (a probe racing Dispose just fails and is absorbed by its two-strikes policy)
            _deferred?.Dispose();

            if (_netCb is not null) try { _cm?.UnregisterNetworkCallback(_netCb); } catch { }
            _livePeerSource = null; // node is disposed by now — never read a torn-down node for the peer panel
            _cts?.Dispose();
            _cts = null; _node = null;
            _activeCfg = null;
            _activeNodeRef = null;
            AppLog.Info($"teardown complete in {swTd.ElapsedMilliseconds} ms");
        }
        finally { _tdGate.Release(); }
    }

    public override void OnDestroy()
    {
        CancelReconnectLoop("service destroyed"); // no reconnect loop may outlive the service
        bool gated = false;
        try { gated = _transitionGate.Wait(TimeSpan.FromSeconds(2)); } catch (ObjectDisposedException) { /* process is going anyway */ }
        try { TeardownAsync().GetAwaiter().GetResult(); } finally { if (gated) _transitionGate.Release(); } // best effort: don't block the main thread for a full in-flight connect, but don't race one either when we can avoid it
        base.OnDestroy();
    }

    private void PostNotification(string text, LogLevel level)
    {
        AppLog.Log(level, text); // the notification text doubles as the log line, at the caller's level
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

public sealed record ConnectionConfig(System.Net.IPEndPoint ServerEp, System.Net.IPEndPoint UdpEp, byte[] Psk, bool FullTunnel, IReadOnlyList<string>? AllowedApps = null, string NodeKeyHex = null!, string NetworkId = null!, string Name = "", string? PreferredExitNodeId = null, IReadOnlyList<string>? LocalSubnets = null, DataTransport Transport = DataTransport.Udp, string? DohUrl = null);

/// <summary>The TUN read loop died within a second of Establish() — netd's wiring race on some Android builds. Transient:
/// the supervisor retries with a fresh Establish() instead of surfacing a dead-end failure to the user.</summary>
internal sealed class TunnelDeadOnArrivalException(string message) : Exception(message);

internal sealed class NetworkCallback : ConnectivityManager.NetworkCallback
{
    private readonly Action<Network?> _onAvailable; // a new default network appeared — plan auto-reconnect re-arms the loop here (OnLost alone is not enough: it also fires on handovers where availability follows)
    private readonly Action<Network?> _onLost;      // the previous default network went away — drop the control socket so the Core supervisor reconnects immediately

    public NetworkCallback(Action<Network?> onAvailable, Action<Network?> onLost) { _onAvailable = onAvailable; _onLost = onLost; }

    public override void OnAvailable(Network? network) => _onAvailable(network);
    public override void OnLost(Network? network) => _onLost(network);
}