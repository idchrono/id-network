using Android.App;
using Android.Content;
using Android.Net;
using Android.Net.Vpn;
using Android.OS;
using IdNet.Core;

namespace IdNet.Droid;

/// <summary>The VPN engine. Lifecycle: connect a MeshNode through a DeferredTun, wait for the overlay IP the server
/// assigns, configure VpnService.Builder with it, then attach the real tunnel. Core's supervisor keeps the control
/// channel alive (heartbeat + auto-reconnect); we only add Android plumbing: socket protection, routes/DNS, the
/// foreground notification, and an immediate reconnect nudge when the phone switches networks.</summary>
[Service(Name = "network.idnet.app.IdNetVpnService", Exported = true, Permission = Manifest.PermissionBindVpnService)]
[IntentFilter([VpnService.ServiceInterfaceName])]
public sealed class IdNetVpnService : VpnService
{
    public const string ActionStop = "network.idnet.app.STOP";

    /// <summary>Set by MainActivity before starting us; consumed once per session. (Prefs/a config file can replace it later.)</summary>
    public static volatile ConnectionConfig? PendingConfig;

    private CancellationTokenSource? _cts;
    private MeshNode? _node;
    private DeferredTun? _deferred;
    private ConnectivityManager? _cm;
    private NetworkCallback? _netCb;

    public override IBinder? OnBind(Intent? intent) => null; // started service, never bound

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == ActionStop) { StopSelf(); return StartCommandResult.NotSticky; }
        if (_cts is not null) return StartCommandResult.StartNotSticky; // already connected

        var cfg = PendingConfig ?? throw new InvalidOperationException("no connection config supplied");
        _ = Task.Run(() => ConnectAsync(cfg));
        return StartCommandResult.StartNotSticky; // Core reconnects by itself; no system restart dance needed
    }

    private async Task ConnectAsync(ConnectionConfig cfg)
    {
        try
        {
            PostNotification("idnet: connecting…");

            var keyPath = Path.Combine(FilesDir!, "key.json"); // app-private storage; same JSON format as the CLI's --key file
            var kp = KeyPair.LoadOrCreate(keyPath);

            _cts = new CancellationTokenSource();
            _deferred = new DeferredTun("idnet");

            // protect() must run before connect(): a socket already routed through our own tunnel can't be moved out of it.
            var opt = new MeshNode.Options(cfg.ServerEp, cfg.UdpEp, FullTunnel: cfg.FullTunnel, ProtectSocket: s => { try { return Protect((int)s.Handle); } catch { return false; } });
            _node = new MeshNode(kp, cfg.Psk, _deferred, opt);

            await _node.StartAsync(_cts.Token).ConfigureAwait(false); // registers while the DeferredTun buffers everything

            var ip = _node.OverlayIp ?? throw new InvalidOperationException("server did not assign an overlay IP");
            var builder = new Builder()!
                .SetSession("idnet")
                .AddAddress($"{ip}/16")
                .AddRoute("100.64.0.0", 16);                  // mesh overlay always goes through the tunnel
            if (cfg.FullTunnel) builder.AddRoute("0.0.0.0", 0); // capture everything else too
            foreach (var dns in cfg.DnsServers) builder.AddDns(dns.ToString()!); // without DNS, resolution leaks or dies once we take the default route

            var pfd = builder.Establish();                    // null => platform refused: another VPN owns the slot / consent missing
            if (pfd is null) throw new InvalidOperationException("VpnService.Builder established nothing — another VPN holds the slot?");
            _deferred.Attach(new AndroidTun(pfd));            // buffered packets flush now; traffic starts flowing

            WatchNetworkChanges();                            // Wi-Fi <-> LTE handover: reconnect now, don't wait for the 60 s dead-link deadline
            PostNotification($"idnet: connected — {ip}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await TeardownAsync().ConfigureAwait(false);      // never leave half-state behind
            PostNotification($"idnet: failed — {ex.Message}");
        }
    }

    private void WatchNetworkChanges()
    {
        _cm = (ConnectivityManager?)GetSystemService(ConnectivityService);
        _netCb = new NetworkCallback(() => _node?.ForceReconnect()); // closing the control socket makes Core reconnect on the current network at once
        try { _cm?.RegisterDefaultNetworkCallback(_netCb); } catch { /* best effort */ }
    }

    private async Task TeardownAsync()
    {
        if (_cts is null) return;
        await _cts.CancelAsync().ConfigureAwait(false); // supervisor closes the control socket -> server observes PeerLeft

        try { _node?.Dispose(); } catch { /* already gone */ }
        _deferred?.Dispose(); // owns AndroidTun once attached: closes streams + fd, unblocking its reader

        if (_netCb is not null) try { _cm?.UnregisterNetworkCallback(_netCb); } catch { /* best effort */ }
        _cts = _node = null;
    }

    protected override void Dispose()
    {
        TeardownAsync().GetAwaiter().GetResult(); // best-effort synchronous teardown when the system kills us
        base.Dispose();
    }

    private void PostNotification(string text)
    {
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
            .SetSmallIcon(ApplicationInfo!.Icon) // app icon as the small icon: avoids shipping binary drawable resources
            .SetOngoing(true)
            .SetContentIntent(pending)
            .Build();

        // Android 14+ requires an explicit FGS type; VPN uses specialUse (manifest declares subtype "vpn").
        StartForeground(1, notif, Android.Content.PM.ForegroundService.SpecialUse);
    }
}

/// <summary>One connection attempt's settings. The UI builds this and hands it over via PendingConfig + start intent.</summary>
public sealed record ConnectionConfig(System.Net.IPEndPoint ServerEp, System.Net.IPEndPoint UdpEp, byte[] Psk, bool FullTunnel, IReadOnlyList<System.Net.IPAddress> DnsServers);

/// <summary>Bridges ConnectivityManager callbacks to a lambda; kept as a field so we can unregister cleanly.</summary>
internal sealed class NetworkCallback : ConnectivityManager.NetworkCallback
{
    private readonly Action _onNetworkChanged;
    public NetworkCallback(Action onNetworkChanged) => _onNetworkChanged = onNetworkChanged;

    // The default-network callback fires for the initial network too — a harmless nudge when nothing is broken.
    public override void OnAvailable(Network? network) => _onNetworkChanged();
    public override void OnLost(Network? network) => _onNetworkChanged();
}
