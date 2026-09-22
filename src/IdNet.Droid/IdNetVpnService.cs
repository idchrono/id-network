using Android.App;
using Android.Content;
using Android.Net;
using Android.OS;
using IdNet.Core;
using OperationCanceledException = System.OperationCanceledException;
using System.Net;

namespace IdNet.Droid;

/// <summary>The VPN engine. Lifecycle: connect a MeshNode through a DeferredTun, wait for the overlay IP the server
/// assigns, configure VpnService.Builder with it, then attach the real tunnel. Core's supervisor keeps the control
/// channel alive (heartbeat + auto-reconnect); we only add Android plumbing: socket protection, routes/DNS, the
/// foreground notification, and an immediate reconnect nudge when the phone switches networks.</summary>
[Service(Name = "network.idnet.app.IdNetVpnService", Exported = true, Permission = global::Android.Manifest.Permission.BindVpnService,
          ForegroundServiceType = (Android.Content.PM.ForegroundService)(1 << 30))] // specialUse: binding enum lacks it; same constant as in PostNotification
[IntentFilter(["android.net.VpnService"])] // matches the manifest filter; also surfaces us in Settings -> Always-on VPN
public sealed class IdNetVpnService : VpnService
{
    public const string ActionStop = "network.idnet.app.STOP";
    public const string ActionDownloadUpdate = "network.idnet.app.DOWNLOAD_UPDATE";

    /// <summary>Set by MainActivity before starting us; consumed once per session. (Prefs/a config file can replace it later.)</summary>
    public static volatile ConnectionConfig? PendingConfig;

    // Live connection state for the UI: one toggle button reads this instead of guessing from its own clicks.
    public static volatile bool TunnelUp;
    public static volatile string? ConnectedIp; // shown next to the status while up
    public static event Action? StateChanged;  // fires off the UI thread — subscribers must marshal

    // Live update state for the UI: the server offers a newer build at (re)registration (in-band, so it exists
    // only while the tunnel is up); the APK downloads over the same control channel and lands in UpdateFile,
    // ready to install even after a disconnect. All statics are read/written on service threads — the activity
    // marshals via UpdateStateChanged.
    public static volatile Core.UpdateOffer? UpdateOffer;
    public static volatile string? UpdateFile;     // verified APK on disk (null until a download completes)
    public static volatile string? UpdateVersion;  // version the UpdateFile carries (kept after the offer clears, so the install row can label it)
    public static volatile string? UpdateStatus;   // null | "downloading N%" | "ready" | "error: ..."
    public static event Action? UpdateStateChanged;

    private static void FireUpdate() => UpdateStateChanged?.Invoke();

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

    public override IBinder? OnBind(Intent? intent) => null; // started service, never bound

    // Serialises every start/stop command end-to-end. Without it two near-simultaneous OnStartCommands (double tap,
    // intent redelivery) both saw _cts == null and spawned TWO MeshNodes sharing one identity — the server bounced them
    // between connections in an endless reconnect storm with stealth auth failures on every frame.
    private readonly SemaphoreSlim _startGate = new(1);

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId) => HandleStartAsync(intent, flags).GetAwaiter().GetResult(); // Android main thread: blocking here is the documented pattern and keeps commands ordered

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
            // While the VPN network is up, ConnectivityService keeps a BIND on this service — StopSelf alone never reaches
            // OnDestroy. Tear down first (closing the tun fd makes the system unbind), then stop for good.
            AppLog.Add("stop requested — tearing down tunnel");
            _ = Task.Run(TeardownAsync);
            StopSelf();
            return StartCommandResult.NotSticky;
        }
        if (intent?.Action == ActionDownloadUpdate)
        {
            // The update request rides the LIVE tunnel: it must not fall into the "restart the connection" path
            // below (PendingConfig would silently tear the session down mid-download).
            AppLog.Add("update download requested from the app");
            _ = Task.Run(DownloadUpdateCore);
            return StartCommandResult.NotSticky;
        }

        var cfg = PendingConfig; // null only when the system restarted us after a process kill (no in-memory handoff)

        if (_cts is not null) // an attempt/supervisor from a previous press (or network switch) is still running —
        {                     // honour the explicit request: restart with PendingConfig instead of silently ignoring it,
            AppLog.Add("connection already active — restarting with the new request"); // else pressing Connect after moving Wi-Fi→LTE does nothing until retry luck
            // Safe to fire-and-forget: every entry point takes _startGate, so a later command waits for this teardown+connect.
            if (cfg is not null) _ = Task.Run(async () => { await TeardownAsync().ConfigureAwait(false); await ConnectAsync(cfg).ConfigureAwait(false); });
            return StartCommandResult.NotSticky;
        }

        if (cfg is null) { AppLog.Add("ERROR: no connection config supplied (process was killed?) — stopping"); StopSelf(); return StartCommandResult.NotSticky; }
        _ = Task.Run(() => ConnectAsync(cfg));
        return StartCommandResult.NotSticky; // Core reconnects by itself; no system restart dance needed
    }

    private async Task ConnectAsync(ConnectionConfig cfg)
    {
        try
        {
            AppLog.Add($"connecting to {cfg.ServerEp} (udp {cfg.UdpEp}) fullTunnel={cfg.FullTunnel} stealth={cfg.Stealth} apps={(cfg.AllowedApps is { Count: > 0 } a ? string.Join(",", a) : "ALL")} app v{AppVersion.Current} network: {DescribeNetwork()}");
            PostNotification("idnet: connecting…");

            // Per-client identity (plan SPLIT T8): the config's node key IS the device — the server's per-client
            // record (nodeId + PSK) must match it. No local keypair fallback: re-import a fresh config.
            KeyPair kp;
            var priv = Convert.FromHexString(cfg.NodeKeyHex);
            if (priv.Length != 32) throw new FormatException("node key is not a 32-byte X25519 private key");
            kp = KeyPair.FromPrivate(priv);
            AppLog.Add($"using imported per-client key (network: {cfg.NetworkId})");

            _cts = new CancellationTokenSource();
            _deferred = new DeferredTun("idnet");

            // protect() must run before connect(): a socket already routed through our own tunnel can't be moved out of it.
            var opt = new MeshNode.Options(cfg.ServerEp, cfg.UdpEp, FullTunnel: cfg.FullTunnel, Stealth: cfg.Stealth, ProtectSocket: s => { try { return Protect((int)s.Handle); } catch { return false; } }, Diag: AppLog.Add, NetworkId: cfg.NetworkId, Name: cfg.Name);
            _node = new MeshNode(kp, cfg.Psk, _deferred, opt);
            _node.UpdateAvailable += OnServerUpdateOffer; // the server offers a newer build at (re)registration
            _node.DnsPolicyChanged += OnDnsPolicyChanged; // a DNS change mid-session only takes effect on reconnect — log it

            AppLog.Add("registering with coordination server…");
            await _node.StartAsync(_cts.Token).ConfigureAwait(false); // registers while the DeferredTun buffers everything

            var ip = _node.OverlayIp ?? throw new InvalidOperationException("server did not assign an overlay IP");
            AppLog.Add($"registered — overlay IP {ip}, server v{_node.ServerVersion ?? "?"}; establishing platform tunnel…");
            var builder = new Builder(this)!;
            builder.SetSession("idnet")
                .AddAddress($"{ip}", 16)          // our assigned address on the /16 mesh
                .AddRoute("100.64.0.0", 16);      // overlay always goes through the tunnel
            if (cfg.FullTunnel) builder.AddRoute("0.0.0.0", 0).SetBlocking(true); // capture everything else too; SetBlocking prevents DNS leaks outside the tunnel

            // DNS (plan server-controlled-dns): the server is the mesh's DNS authority and delivered its endpoint
            // (gateway IP + port) in Registered — point the phone's resolver at it. None delivered (server without
            // DNS, or no gateway) -> no AddDnsServer at all: the phone keeps its normal DNS, as with an empty profile.
            if (_node.Dns is { } dnsEp)
            {
                builder.AddDnsServer(dnsEp.Ip); // overlay IP — already covered by the 100.64.0.0/16 route above
                if (!cfg.FullTunnel && !IsOverlay(IPAddress.Parse(dnsEp.Ip))) builder.AddRoute($"{dnsEp.Ip}", 32); // split mode: a non-overlay endpoint needs its own route
                AppLog.Add($"dns: phone resolver -> {dnsEp.Ip}:{dnsEp.Port} (served by the gateway)" +
                    (dnsEp.Port == 53 ? "" : " — NOTE: Android can only query UDP/53, so a non-53 port will not resolve"));
            }

            // Split tunnel: when specific apps are picked, ONLY their traffic enters the tunnel — every other app keeps
            // using the phone's normal network. Empty list = no restriction (ALL). Allowed/disallowed lists cannot mix.
            if (cfg.AllowedApps is { Count: > 0 })
                foreach (var pkg in cfg.AllowedApps)
                    try { builder.AddAllowedApplication(pkg); } catch (Exception ex) { AppLog.Add($"skipping app {pkg}: {ex.Message}"); } // uninstalled since saved / unknown uid

            var swTun = System.Diagnostics.Stopwatch.StartNew(); // Establish() can hang behind VPN-permission or a stuck tuner — timing makes that visible
            var pfd = builder.Establish();        // null => platform refused: another VPN owns the slot / consent missing
            if (pfd is null) throw new InvalidOperationException("VpnService.Builder established nothing — another VPN holds the slot?");
            AppLog.Add($"tun interface up in {swTun.ElapsedMilliseconds} ms");
            _deferred.Attach(new AndroidTun(pfd, "idnet")); // buffered packets flush now; traffic starts flowing

            WatchNetworkChanges();                // Wi-Fi <-> LTE handover: reconnect now, don't wait for the 60 s dead-link deadline
            AppLog.Add("tunnel established — traffic flows");
            SetState(true, ip.ToString());
            PostNotification($"idnet: connected — {ip}");
        }
        catch (OperationCanceledException) { AppLog.Add("connection cancelled (disconnect/teardown)"); }
        catch (Exception ex)
        {
            var msg = FriendlyError(ex, cfg.ServerEp.Address); // e.g. a LAN address is simply unreachable from mobile data — say so
            AppLog.Add($"FAILED: {ex}"); // full type + stack into the in-app log, not just the notification shade
            await TeardownAsync().ConfigureAwait(false); // never leave half-state behind
            PostNotification($"idnet: failed — {msg}");
        }
    }

    /// <summary>Hot DNS-policy change while connected (plan server-controlled-dns). The VPN's resolver is fixed at
    /// Establish() time — changing it requires re-establishing the tunnel — so this only logs; the new endpoint is
    /// picked up on the next (re)connect.</summary>
    private void OnDnsPolicyChanged(DnsEndpoint? dns) =>
        AppLog.Add(dns is null
            ? "dns: policy cleared — the mesh no longer serves DNS (takes effect on the next reconnect)"
            : $"dns: policy changed to {dns.Ip}:{dns.Port} (takes effect on the next reconnect)");

    /// <summary>The server's Registered reply carried a newer build for this platform. Re-offered on every
    /// (re)registration until this app catches up, so a stale offer from a reconnect simply refreshes the state.</summary>
    private void OnServerUpdateOffer(Core.UpdateOffer o)
    {
        UpdateOffer = o;
        if (UpdateStatus is null || UpdateStatus.StartsWith("error")) { UpdateStatus = null; UpdateFile = null; } // a fresh offer supersedes a failed/stale one
        AppLog.Add($"update: server offers v{o.Version} (this app is v{AppVersion.Current}) — {o.Size} B, sha256 {o.Sha256[..Math.Min(12, o.Sha256.Length)]}…");
        FireUpdate();
        PostNotification($"idnet: update v{o.Version} available — press Update in the app");
    }

    /// <summary>Downloads the offered APK over the control channel (the tunnel must be up — the offer exists only
    /// because of it), verifying the SHA-256 the server announced. The verified file is installable afterwards
    /// even offline; a failed download deletes its partial and reports the error into UpdateStatus.</summary>
    private async Task DownloadUpdateCore()
    {
        var node = _node; var offer = UpdateOffer; var cts = _cts;
        if (node is null || cts is null) { AppLog.Add("update: not connected — nothing to download through"); return; }
        if (offer is null) { AppLog.Add("update: no offer from the server yet"); return; }
        if (UpdateStatus is { } s && s.StartsWith("downloading")) { AppLog.Add("update: download already in progress"); return; }

        var dir = GetExternalFilesDir(null)?.Path ?? FilesDir!.Path!; // app-private; no storage permission needed
        var dest = Path.Combine(dir, "idnet-update.apk");
        UpdateStatus = "downloading 0%"; FireUpdate();
        AppLog.Add($"update: downloading v{offer.Version} ({offer.Size} B) over the control channel");
        try
        {
            await node.DownloadUpdateAsync(offer, dest, pct =>
            {
                // progress fires per 128 KiB chunk — only surface integer-percent changes
                if (UpdateStatus != $"downloading {pct}%") { UpdateStatus = $"downloading {pct}%"; FireUpdate(); }
            }, cts.Token).ConfigureAwait(false);
            UpdateFile = dest; UpdateVersion = offer.Version; UpdateStatus = "ready"; FireUpdate();
            AppLog.Add($"update: v{offer.Version} downloaded and verified — {dest} (press Install in the app)");
            PostNotification($"idnet: update v{offer.Version} ready — press Install in the app");
        }
        catch (Exception ex)
        {
            if (File.Exists(dest)) try { File.Delete(dest); } catch { /* best effort */ }
            UpdateStatus = $"error: {ex.Message}"; FireUpdate();
            AppLog.Add($"update: FAILED — {ex}");
            PostNotification($"idnet: update failed — {ex.Message}");
        }
    }

    /// <summary>Turns raw socket errors into actionable advice for the common "works on Wi-Fi, fails on LTE" case.</summary>
    internal static string FriendlyError(Exception ex, System.Net.IPAddress host)
    {
        // Android's SocketException exposes the raw Linux errno, not the managed SocketError enum: 110 ETIMEDOUT, 113 EHOSTUNREACH, 101 ENETUNREACH.
        var se = ex as System.Net.Sockets.SocketException;
        if (se is not null && IsPrivateLan(host)) // any socket failure against a LAN address from the phone's current network — almost always "wrong network for this host"
            return $"{ex.Message} — {host} is a private LAN address, unreachable from mobile data. Use the server's public IP in ⚙ Settings → Edit and forward its ports on the router.";
        var unreachable = se?.ErrorCode is 110 or 113 or 101;
        if (unreachable)
            return $"{ex.Message} — server not reachable: check it is running, the port is forwarded through NAT/firewall, and your carrier allows inbound connections";
        return ex.Message;
    }

    private static bool IsOverlay(System.Net.IPAddress a) => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && a.GetAddressBytes() is [100, 64, ..]; // 100.64.0.0/16 mesh space (already routed)

    private static bool IsPrivateLan(System.Net.IPAddress a) =>
        a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && new byte[] { 10, 127 } .Contains(a.GetAddressBytes()[0]) /* 10/8, loopback */ ||
        (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && a.GetAddressBytes() is var b && ((b[0] == 192 && b[1] == 168) || (b[0] == 172 && b[1] >= 16 && b[1] <= 31))) /* RFC1918 */ ||
        a.IsIPv6LinkLocal;

    private void WatchNetworkChanges()
    {
        _cm = (ConnectivityManager?)GetSystemService(ConnectivityService);
        _netCb = new NetworkCallback(net => { if (IsVpn(net)) return; AppLog.Add($"network change ({DescribeNetwork()}) — forcing reconnect"); _node?.ForceReconnect(); }); // closing the control socket makes Core reconnect on the current network at once
        try { _cm?.RegisterDefaultNetworkCallback(_netCb); } catch { /* best effort */ }
    }

    /// <summary>True when a network is our own idnet VPN tunnel — its appearance/disappearance must not trigger a forced
    /// reconnect (that would be reacting to ourselves right after establishing or tearing down).</summary>
    private bool IsVpn(Network? net)
    {
        if (net is null) return false;
        try
        {
            var cm = (ConnectivityManager?)GetSystemService(ConnectivityService);
            var caps = cm?.GetNetworkCapabilities(net);
            return caps is not null && caps.HasTransport(global::Android.Net.TransportType.Vpn);
        }
        catch { return false; } // conservative: on doubt, allow the reconnect like before
    }

    /// <summary>Human-readable summary of whichever network is active right now (Wi-Fi vs cellular + interface) —
    /// the single most useful context line when a connection succeeds on one transport and fails on another.</summary>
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
            var links = cm.GetLinkProperties(net); // interface name (wlan0/rmnet0) pins down the actual path
            return links?.InterfaceName is { Length: > 0 } ifn ? $"{kind} ({ifn})" : kind;
        }
        catch (Exception ex) { return $"? ({ex.GetType().Name})"; } // never let diagnostics break a connect attempt
    }

    private readonly SemaphoreSlim _tdGate = new(1, 1); // serializes teardown: the stop intent and OnDestroy may both fire

    private async Task TeardownAsync()
    {
        await _tdGate.WaitAsync().ConfigureAwait(false);
        try
        {
            SetState(false); // UI flips back to "Connect" as soon as teardown begins, even if it was never fully up
            if (_cts is null) return;
            var swTd = System.Diagnostics.Stopwatch.StartNew(); // each step timed: a hung dispose/close shows up as one huge slice
            await _cts.CancelAsync().ConfigureAwait(false); // supervisor closes the control socket -> server observes PeerLeft

            var node = _node; // local capture: field null-state is invalidated by the event unsubscribe below
            if (node is not null)
            {
                try { node.UpdateAvailable -= OnServerUpdateOffer; } catch { /* never subscribed */ }
                try { node.DnsPolicyChanged -= OnDnsPolicyChanged; } catch { /* never subscribed */ }
                try { await node.DisposeAsync(); } catch (Exception ex) { AppLog.Add($"teardown: node dispose failed: {ex.Message}"); } // closes control TCP -> server sees PeerLeft
                AppLog.Add($"teardown: mesh node closed in {swTd.ElapsedMilliseconds} ms");
            }
            _deferred?.Dispose(); // owns AndroidTun once attached: closes streams + fd, unblocking its reader

            if (_netCb is not null) try { _cm?.UnregisterNetworkCallback(_netCb); } catch { /* best effort */ }
            _cts = null; _node = null;
            UpdateOffer = null; // the offer lives with the connection; a verified UpdateFile (if any) survives for offline install
            AppLog.Add($"teardown complete in {swTd.ElapsedMilliseconds} ms");
        }
        finally { _tdGate.Release(); }
    }

    public override void OnDestroy()
    {
        TeardownAsync().GetAwaiter().GetResult(); // Android lifecycle hook: tear down before the process goes away
        base.OnDestroy();
    }

    private void PostNotification(string text)
    {
        AppLog.Add(text);
        var nm = NotificationManager.FromContext(this)!;
        const string ChannelId = "idnet-vpn";
        if (nm.GetNotificationChannel(ChannelId) is null)
            nm.CreateNotificationChannel(new NotificationChannel(ChannelId, "idnet VPN", NotificationImportance.Low));

        // Tapping the notification reopens MainActivity. Framework Builder only — no AndroidX dependency needed.
        var tap = PackageManager!.GetLaunchIntentForPackage(PackageName!);
        var pending = PendingIntent.GetActivity(this, 0, tap, PendingIntentFlags.Immutable)!;
        var notif = new Notification.Builder(this, ChannelId)
            .SetContentTitle("idnet")
            .SetContentText(text)
            .SetSmallIcon(Android.Resource.Drawable.IcSecure) // framework resource: ApplicationInfo.Icon is 0 without a custom launcher icon, and StartForeground rejects that ("Bad notification")
            .SetOngoing(true)
            .SetContentIntent(pending)
            .Build();

        // Android 14+ requires an explicit FGS type; VPN uses specialUse (0x40000000, manifest declares subtype "vpn").
        StartForeground(1, notif, (Android.Content.PM.ForegroundService)(1 << 30));
    }
}

/// <summary>One connection attempt's settings. The UI builds this and hands it over via PendingConfig + start intent.
/// NodeKeyHex/NetworkId are the per-client identity — always present (the UI refuses to connect without them).
/// DNS is not configured here (plan server-controlled-dns): the server delivers its endpoint in Registered and the
/// service reads it from the node before Establish().</summary>
public sealed record ConnectionConfig(System.Net.IPEndPoint ServerEp, System.Net.IPEndPoint UdpEp, byte[] Psk, bool FullTunnel, IReadOnlyList<string>? AllowedApps = null, bool Stealth = false, string NodeKeyHex = null!, string NetworkId = null!, string Name = "", bool ProxyMode = false);

/// <summary>Bridges ConnectivityManager callbacks to a lambda; kept as a field so we can unregister cleanly.</summary>
internal sealed class NetworkCallback : ConnectivityManager.NetworkCallback
{
    private readonly Action<Network?> _onNetworkChanged; // the specific network involved — lets us ignore our own tun0 events
    public NetworkCallback(Action<Network?> onNetworkChanged) => _onNetworkChanged = onNetworkChanged;

    // The default-network callback fires for the initial network too — a harmless nudge when nothing is broken.
    public override void OnAvailable(Network? network) => _onNetworkChanged(network);
    public override void OnLost(Network? network) => _onNetworkChanged(network);
}
