using Android.App;
using Android.Content;
using Android.Net;
using Android.OS;
using IdNet.Core;
using OperationCanceledException = System.OperationCanceledException;

namespace IdNet.Droid;

[Service(Name = "network.idnet.app.IdNetProxyService", Exported = false,
          ForegroundServiceType = (Android.Content.PM.ForegroundService)(1 << 30))]
public sealed class IdNetProxyService : Service
{
    public const string ActionStop = "network.idnet.app.PROXY_STOP";

    public static volatile ConnectionConfig? PendingConfig;

    public static volatile bool TunnelUp;
    public static volatile string? ConnectedIp;
    public static event Action? StateChanged;

    public static volatile Core.UpdateOffer? UpdateOffer;
    public static volatile string? UpdateFile;
    public static volatile string? UpdateVersion;
    public static volatile string? UpdateStatus;
    public static event Action? UpdateStateChanged;

    private static void FireUpdate() => UpdateStateChanged?.Invoke();

    private static void SetState(bool up, string? ip = null)
    {
        if (TunnelUp == up && (ip is null || ConnectedIp == ip)) return;
        TunnelUp = up; ConnectedIp = up ? ip : null; StateChanged?.Invoke();
    }

    private CancellationTokenSource? _cts;
    private MeshNode? _node;

    private readonly SemaphoreSlim _startGate = new(1);
    private readonly SemaphoreSlim _tdGate = new(1, 1);

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId) => HandleStartAsync(intent, flags).GetAwaiter().GetResult();

    private async Task<StartCommandResult> HandleStartAsync(Intent? intent, StartCommandFlags flags)
    {
        await _startGate.WaitAsync().ConfigureAwait(false);
        try { return StartCore(intent, flags); }
        finally { _startGate.Release(); }
    }

    private StartCommandResult StartCore(Intent? intent, StartCommandFlags flags)
    {
        AppLog.Add($"proxy service start: action={intent?.Action ?? "<connect>"} flags={flags}");
        if (intent?.Action == ActionStop)
        {
            AppLog.Add("proxy stop requested — tearing down");
            _ = Task.Run(TeardownAsync);
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        var cfg = PendingConfig;

        if (_cts is not null)
        {
            AppLog.Add("proxy connection already active — restarting with the new request");
            if (cfg is not null) _ = Task.Run(async () => { await TeardownAsync().ConfigureAwait(false); await ConnectAsync(cfg).ConfigureAwait(false); });
            return StartCommandResult.NotSticky;
        }

        if (cfg is null) { AppLog.Add("ERROR: no connection config supplied (process was killed?) — stopping"); StopSelf(); return StartCommandResult.NotSticky; }
        _ = Task.Run(() => ConnectAsync(cfg));
        return StartCommandResult.NotSticky;
    }

    private async Task ConnectAsync(ConnectionConfig cfg)
    {
        try
        {
            AppLog.Add($"proxy connecting to {cfg.ServerEp} (udp {cfg.UdpEp}) stealth={cfg.Stealth} app v{AppVersion.Current} network: {DescribeNetwork()}");
            PostNotification("idnet proxy: connecting…");

            KeyPair kp;
            var priv = Convert.FromHexString(cfg.NodeKeyHex);
            if (priv.Length != 32) throw new FormatException("node key is not a 32-byte X25519 private key");
            kp = KeyPair.FromPrivate(priv);
            AppLog.Add($"using imported per-client key (network: {cfg.NetworkId})");

            _cts = new CancellationTokenSource();

            var (tunA, tunB) = LoopbackTun.CreatePair();
            _ = Task.Run(() => DrainTunAsync(tunB));
            var opt = new MeshNode.Options(cfg.ServerEp, cfg.UdpEp, FullTunnel: false, Stealth: cfg.Stealth, ProtectSocket: null, Diag: AppLog.Add, NetworkId: cfg.NetworkId, Name: cfg.Name);
            _node = new MeshNode(kp, cfg.Psk, tunA, opt);
            _node.UpdateAvailable += OnServerUpdateOffer;

            AppLog.Add("registering with coordination server (proxy mode)…");
            await _node.StartAsync(_cts.Token).ConfigureAwait(false);

            var ip = _node.OverlayIp ?? throw new InvalidOperationException("server did not assign an overlay IP");
            AppLog.Add($"registered — overlay IP {ip}, server v{_node.ServerVersion ?? "?"}");

            SetState(true, ip.ToString());
            PostNotification($"idnet proxy: connected — {ip}");
            AppLog.Add("proxy mode active — mesh reachable, no VPN icon");
        }
        catch (OperationCanceledException) { AppLog.Add("proxy connection cancelled (disconnect/teardown)"); }
        catch (Exception ex)
        {
            var msg = IdNetVpnService.FriendlyError(ex, cfg.ServerEp.Address);
            AppLog.Add($"PROXY FAILED: {ex}");
            await TeardownAsync().ConfigureAwait(false);
            PostNotification($"idnet proxy: failed — {msg}");
        }
    }

    private void OnServerUpdateOffer(Core.UpdateOffer o)
    {
        UpdateOffer = o;
        if (UpdateStatus is null || UpdateStatus.StartsWith("error")) { UpdateStatus = null; UpdateFile = null; }
        AppLog.Add($"update: server offers v{o.Version} (this app is v{AppVersion.Current}) — {o.Size} B, sha256 {o.Sha256[..Math.Min(12, o.Sha256.Length)]}…");
        FireUpdate();
        PostNotification($"idnet: update v{o.Version} available — press Update in the app");
    }

    private async Task DrainTunAsync(ITun tun)
    {
        try { await tun.RunAsync(static (_, _, _) => default, _cts?.Token ?? CancellationToken.None).ConfigureAwait(false); }
        catch (OperationCanceledException) { /* normal shutdown */ }
        catch (Exception ex) { AppLog.Add($"proxy tun drain: {ex.Message}"); }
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

    private async Task TeardownAsync()
    {
        await _tdGate.WaitAsync().ConfigureAwait(false);
        try
        {
            SetState(false);
            if (_cts is null) return;
            var swTd = System.Diagnostics.Stopwatch.StartNew();
            await _cts.CancelAsync().ConfigureAwait(false);

            var node = _node;
            if (node is not null)
            {
                try { node.UpdateAvailable -= OnServerUpdateOffer; } catch { /* never subscribed */ }
                try { await node.DisposeAsync(); } catch (Exception ex) { AppLog.Add($"proxy teardown: node dispose failed: {ex.Message}"); }
                AppLog.Add($"proxy teardown: mesh node closed in {swTd.ElapsedMilliseconds} ms");
            }

            _cts = null; _node = null;
            UpdateOffer = null;
            AppLog.Add($"proxy teardown complete in {swTd.ElapsedMilliseconds} ms");
        }
        finally { _tdGate.Release(); }
    }

    public override void OnDestroy()
    {
        TeardownAsync().GetAwaiter().GetResult();
        base.OnDestroy();
    }

    private void PostNotification(string text)
    {
        AppLog.Add(text);
        var nm = NotificationManager.FromContext(this)!;
        const string ChannelId = "idnet-proxy";
        if (nm.GetNotificationChannel(ChannelId) is null)
            nm.CreateNotificationChannel(new NotificationChannel(ChannelId, "idnet Proxy", NotificationImportance.Low));

        var tap = PackageManager!.GetLaunchIntentForPackage(PackageName!);
        var pending = PendingIntent.GetActivity(this, 0, tap, PendingIntentFlags.Immutable)!;
        var notif = new Notification.Builder(this, ChannelId)
            .SetContentTitle("idnet")
            .SetContentText(text)
            .SetSmallIcon(Android.Resource.Drawable.IcSecure)
            .SetOngoing(true)
            .SetContentIntent(pending)
            .Build();

        StartForeground(2, notif, (Android.Content.PM.ForegroundService)(1 << 30));
    }
}
