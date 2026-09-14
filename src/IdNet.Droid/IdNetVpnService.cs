using Android.App;
using Android.Content;
using Android.Net;
using Android.OS;
using IdNet.Core;
using OperationCanceledException = System.OperationCanceledException;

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

    /// <summary>Set by MainActivity before starting us; consumed once per session. (Prefs/a config file can replace it later.)</summary>
    public static volatile ConnectionConfig? PendingConfig;

    // Live connection state for the UI: one toggle button reads this instead of guessing from its own clicks.
    public static volatile bool TunnelUp;
    public static volatile string? ConnectedIp; // shown next to the status while up
    public static event Action? StateChanged;  // fires off the UI thread — subscribers must marshal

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

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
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
        var cfg = PendingConfig; // null only when the system restarted us after a process kill (no in-memory handoff)

        if (_cts is not null) // an attempt/supervisor from a previous press (or network switch) is still running —
        {                     // honour the explicit request: restart with PendingConfig instead of silently ignoring it,
            AppLog.Add("connection already active — restarting with the new request"); // else pressing Connect after moving Wi-Fi→LTE does nothing until retry luck
            if (cfg is not null) _ = Task.Run(async () => { await TeardownAsync().ConfigureAwait(false); await ConnectAsync(cfg); });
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
            AppLog.Add($"connecting to {cfg.ServerEp} (udp {cfg.UdpEp}) fullTunnel={cfg.FullTunnel} stealth={cfg.Stealth} apps={(cfg.AllowedApps is { Count: > 0 } a ? string.Join(",", a) : "ALL")} app v{AppVersion.Current}");
            PostNotification("idnet: connecting…");

            var keyPath = Path.Combine(FilesDir!.Path!, "key.json"); // app-private storage; same JSON format as the CLI's --key file
            var kp = KeyPair.LoadOrCreate(keyPath);

            _cts = new CancellationTokenSource();
            _deferred = new DeferredTun("idnet");

            // protect() must run before connect(): a socket already routed through our own tunnel can't be moved out of it.
            var opt = new MeshNode.Options(cfg.ServerEp, cfg.UdpEp, FullTunnel: cfg.FullTunnel, Stealth: cfg.Stealth, ProtectSocket: s => { try { return Protect((int)s.Handle); } catch { return false; } });
            _node = new MeshNode(kp, cfg.Psk, _deferred, opt);

            AppLog.Add("registering with coordination server…");
            await _node.StartAsync(_cts.Token).ConfigureAwait(false); // registers while the DeferredTun buffers everything

            var ip = _node.OverlayIp ?? throw new InvalidOperationException("server did not assign an overlay IP");
            AppLog.Add($"registered — overlay IP {ip}, server v{_node.ServerVersion ?? "?"}; establishing platform tunnel…");
            var builder = new Builder(this)!;
            builder.SetSession("idnet")
                .AddAddress($"{ip}", 16)          // our assigned address on the /16 mesh
                .AddRoute("100.64.0.0", 16);      // overlay always goes through the tunnel
            if (cfg.FullTunnel) builder.AddRoute("0.0.0.0", 0); // capture everything else too
            foreach (var dns in cfg.DnsServers) builder.AddDnsServer(dns.ToString()!); // without DNS, resolution leaks or dies once we take the default route

            // Split tunnel: when specific apps are picked, ONLY their traffic enters the tunnel — every other app keeps
            // using the phone's normal network. Empty list = no restriction (ALL). Allowed/disallowed lists cannot mix.
            if (cfg.AllowedApps is { Count: > 0 })
                foreach (var pkg in cfg.AllowedApps)
                    try { builder.AddAllowedApplication(pkg); } catch (Exception ex) { AppLog.Add($"skipping app {pkg}: {ex.Message}"); } // uninstalled since saved / unknown uid

            var pfd = builder.Establish();        // null => platform refused: another VPN owns the slot / consent missing
            if (pfd is null) throw new InvalidOperationException("VpnService.Builder established nothing — another VPN holds the slot?");
            _deferred.Attach(new AndroidTun(pfd)); // buffered packets flush now; traffic starts flowing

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

    private static bool IsPrivateLan(System.Net.IPAddress a) =>
        a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && new byte[] { 10, 127 } .Contains(a.GetAddressBytes()[0]) /* 10/8, loopback */ ||
        (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && a.GetAddressBytes() is var b && ((b[0] == 192 && b[1] == 168) || (b[0] == 172 && b[1] >= 16 && b[1] <= 31))) /* RFC1918 */ ||
        a.IsIPv6LinkLocal;

    private void WatchNetworkChanges()
    {
        _cm = (ConnectivityManager?)GetSystemService(ConnectivityService);
        _netCb = new NetworkCallback(() => _node?.ForceReconnect()); // closing the control socket makes Core reconnect on the current network at once
        try { _cm?.RegisterDefaultNetworkCallback(_netCb); } catch { /* best effort */ }
    }

    private readonly SemaphoreSlim _tdGate = new(1, 1); // serializes teardown: the stop intent and OnDestroy may both fire

    private async Task TeardownAsync()
    {
        await _tdGate.WaitAsync().ConfigureAwait(false);
        try
        {
            SetState(false); // UI flips back to "Connect" as soon as teardown begins, even if it was never fully up
            if (_cts is null) return;
            await _cts.CancelAsync().ConfigureAwait(false); // supervisor closes the control socket -> server observes PeerLeft

            try { await _node!.DisposeAsync(); } catch (Exception ex) { AppLog.Add($"teardown: node dispose failed: {ex.Message}"); }
            _deferred?.Dispose(); // owns AndroidTun once attached: closes streams + fd, unblocking its reader

            if (_netCb is not null) try { _cm?.UnregisterNetworkCallback(_netCb); } catch { /* best effort */ }
            _cts = null; _node = null;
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

/// <summary>One connection attempt's settings. The UI builds this and hands it over via PendingConfig + start intent.</summary>
public sealed record ConnectionConfig(System.Net.IPEndPoint ServerEp, System.Net.IPEndPoint UdpEp, byte[] Psk, bool FullTunnel, IReadOnlyList<System.Net.IPAddress> DnsServers, IReadOnlyList<string>? AllowedApps = null, bool Stealth = false);

/// <summary>Bridges ConnectivityManager callbacks to a lambda; kept as a field so we can unregister cleanly.</summary>
internal sealed class NetworkCallback : ConnectivityManager.NetworkCallback
{
    private readonly Action _onNetworkChanged;
    public NetworkCallback(Action onNetworkChanged) => _onNetworkChanged = onNetworkChanged;

    // The default-network callback fires for the initial network too — a harmless nudge when nothing is broken.
    public override void OnAvailable(Network? network) => _onNetworkChanged();
    public override void OnLost(Network? network) => _onNetworkChanged();
}
