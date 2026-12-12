using Android.App;
using Android.Content;
using IdNet.Core;
using IdNet.Client.Tunnel;
using IdNet.Core.Logging;
using IdNet.Core.Protocol;
using Android.Net;
using Android.OS;

namespace IdNet.Client.Droid;

/// <summary>The Android foreground-service host of the shared client stack (plan android-web-ui-parity task 07).
/// This used to be a hand-rolled session manager (own connect flow, dead-on-arrival retry, pump watch, IP-watch poll,
/// self-test loop, re-establishment loop); every one of those now lives ONE level down and fires through the SAME code
/// path as Linux/macOS/Windows:
///   • session lifecycle + supervision → <see cref="Engine"/> (pump-death auto-reconnect ≤10 attempts w/ capped backoff,
///     overlay-IP reassignment watch, dead-on-arrival converging on the pump watch, user-intent-wins via DisarmReconnectLoop)
///   • TUN plumbing + TUN self-test watchdog → <see cref="AndroidPlatform"/> (two strikes kill the fd → Engine rebuilds)
///   • "the user wanted to be connected" across process/service death → DesktopApp desired state (<see cref="IdNet.Client.App.DesktopApp.TryRestoreConnection"/>)
/// What remains HERE is only what only a VpnService can do: hold the FGS type specialUse ("vpn") notification, attach this
/// instance onto the app-wide platform for Establish()/Protect(), translate Engine state transitions into the ongoing
/// notification's wording, force the control reconnect on network handover, and stop cleanly on user intent.
///
/// Started by MainActivity with an explicit action; started WITHOUT one by the system (Always-on VPN picker entry — the
/// manifest keeps the BIND_VPN_SERVICE permission + android.net.VpnService intent filter), where it resumes the persisted
/// desired connection state.</summary>
[Service(Name = "network.idnet.app.IdNetVpnService", Exported = true, Permission = global::Android.Manifest.Permission.BindVpnService,
          ForegroundServiceType = (Android.Content.PM.ForegroundService)(1 << 30))] // specialUse — mandatory FGS typing on Android 14+; subtype "vpn" via the manifest property below
[IntentFilter(["android.net.VpnService"])] // also surfaces the service in the system's Always-on VPN picker
public sealed class IdNetVpnService : VpnService
{
    public const string ActionStop = "network.idnet.app.STOP";       // explicit user disconnect — clears the desire, tears down, stops self
    public const string ActionConnect = "network.idnet.app.CONNECT"; // explicit user connect (after consent in MainActivity)
    public const string ExtraProfileId = "network.idnet.app.extra.PROFILE_ID"; // optional connect target from the SPA's POST /api/connect; #351: a compatibility seam — absent/stale ids resolve to the client's ONE profile
    public const string ExtraKeepLeakGuard = "network.idnet.app.extra.KEEP_LEAK_GUARD"; // the reconnect banner's drop half: tear the session down but keep the block (and this service — its interface owns the hold)
    private const string SystemRestartAction = "android.net.VpnService"; // how the OS names its Always-on-VPN starts — treated as a restart: resume desired state, no fresh consent assumptions

    private ConnectivityManager? _cm;
    private NetworkCallback? _netCb;
    private bool _subscribed;

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        var action = intent?.Action;
        AppLog.Info($"service start: action={action ?? "<system restart>"} flags={flags} app v{AppVersion.Current} network: {DescribeNetwork()}");

        var app = AppHost.Init(this); // roots stores + constructs THE DesktopApp on the shared AndroidPlatform
        AppHost.Platform.Attach(this); // this instance now backs Establish()/Protect() until OnDestroy — the per-app allowlist is read by the platform itself from routing.json at every establish (task 09)
        RenderNotification(); // first StartForeground of the FGS window (Android 14+ demands it promptly after start)
        if (!_subscribed) { app.StateChanged += OnEngineState; _subscribed = true; }
        WatchNetworkChanges(); // handover → Engine.ForceReconnect on loss, Engine.WakeReconnect on a new network (Core's supervisor then redials on the new default network)

        if (action == ActionStop)
        {
            // Android's block IS this service's interface: a plain stop drops it with StopSelf/OnDestroy (user intent —
            // internet restored). The reconnect banner's drop half (ExtraKeepLeakGuard, sent by the SPA's reconnect) never
            // said "stop": RequestDisconnect(keepLeakGuard) leaves the guard armed, the dying session's gone-hook re-bakes
            // the blocking stub, and the SERVICE STAYS — closing it would drop the very block the gap needs. The follow-up
            // connect lands on this live instance; an explicit Disconnect later stops self as always.
            var keepGuard = intent?.GetBooleanExtra(ExtraKeepLeakGuard, false) ?? false;
            AppLog.Info(keepGuard
                ? "reconnect drop requested — tearing down tunnel, leak guard stands (service stays)"
                : "stop requested — tearing down tunnel");
            app.RequestDisconnect(keepGuard); // user intent wins, synchronously: desire cleared + reconnect loop disarmed before the async teardown starts
            if (!keepGuard)
            {
                StopSelf();       // OnDestroy detaches + best-effort finishes the teardown
            }

            return StartCommandResult.NotSticky;
        }

        bool systemRestart = action is null or "" or SystemRestartAction; // Android starts an Always-on VPN service with action "android.net.VpnService" (observed on SM-A307FN), not a null intent
        if (app.Engine.State != TunnelState.Idle)
        {
            AppLog.Info(systemRestart ? "session already live — nothing to restore" : "connection already active — connect request ignored");
            return StartCommandResult.NotSticky;
        }

        string? err;
        if (systemRestart)
        {
            if (!app.ConnectionState.ConnectOnStart)
            {
                AppLog.Warn("service restarted with no desired connection state — stopping"); // old code: "no connection config supplied (process was killed?) — stopping"
                StopSelf();
                return StartCommandResult.NotSticky;
            }
            err = app.TryRestoreConnection(connectAlreadyRequested: false); // resumes "wanted connected with profile X" across crashes/reboots/service restarts
        }
        else
        {
            err = app.RequestConnect(intent?.GetStringExtra(ExtraProfileId)); // #351: the extra is a compatibility seam — any/absent id connects the ONE stored profile; marks the desire standing on acceptance
        }

        // A synchronous validation refusal never reaches Engine.Status, so it would otherwise surface nowhere.
        if (err is not null)
        {
            PostNotification($"idnet: failed — {err}", LogLevel.Error);
        }

        return StartCommandResult.NotSticky;
    }

    private void OnEngineState() => RenderNotification(); // fires from engine worker threads; NotificationManager/StartForeground are thread-safe (the bespoke service posted from Task.Run too)

    /// <summary>The ongoing notification's text, derived from the Engine state machine and worded exactly like the old
    /// bespoke lines: "connecting…" / "connected — ip" / "reconnecting… (attempt N/10)" / "failed — …" /
    /// "reconnect failed after 10 attempts — press Connect". Plan android-leak-guard (#126): while the block stands and
    /// no session holds, the guard's truth is the notification — the same overlay the desktop /api/state projects, and
    /// silent while Connected (a guard doing its job says nothing).</summary>
    private void RenderNotification()
    {
        var e = AppHost.App.Engine;
        if (e.State != TunnelState.Connected && AppHost.App.LeakGuardIntent()?.Armed == true)
        {
            PostNotification("idnet: leak guard active — internet blocked, retrying", LogLevel.Warn);
            return;
        }
        switch (e.State)
        {
            case TunnelState.Connected:
                PostNotification($"idnet: connected — {e.OverlayIp}", LogLevel.Info);
                return;
            case TunnelState.Connecting when e.AutoReconnectActive || e.Status.StartsWith("reconnecting"):
                PostNotification($"idnet: {e.Status}", LogLevel.Warn); // "idnet: reconnecting…" then "(attempt N/10)" — same two lines as before
                return;
            case TunnelState.Connecting:
                PostNotification("idnet: connecting…", LogLevel.Info);
                return;
            default: // Idle — either a clean stop or a surfaced failure ("error: …" status line)
                var s = e.Status;
                if (s.StartsWith("error: "))
                {
                    var msg = s["error: ".Length..];
                    PostNotification(msg.Contains("reconnect failed after") ? $"idnet: {msg}" : $"idnet: failed — {msg}", LogLevel.Error);
                    return;
                }
                PostNotification($"idnet: {s}", LogLevel.Info);
                return;
        }
    }

    // ---- network handover ------------------------------------------------------------------------------------

    /// <summary>A default-network callback: on loss of the previous network, drop the control socket NOW (Engine.ForceReconnect)
    /// so Core's supervisor redials on the fresh network instead of waiting out its 60 s dead-link deadline. That redial usually
    /// fails (no network yet) and parks the supervisor in its 1→30 s backoff, so OnAvailable wakes it (Engine.WakeReconnect,
    /// spec #318) — a no-op while the link is up, so the callback's firing at registration and for non-default networks
    /// never drops a healthy link.</summary>
    private void WatchNetworkChanges()
    {
        if (_netCb is not null)
        {
            return;
        }

        _cm = (ConnectivityManager?)GetSystemService(ConnectivityService);
        _netCb = new NetworkCallback(
            net =>
            {
                if (IsVpn(net))
                {
                    return;
                }

                AppLog.Info($"network available ({DescribeNetwork()}) — waking a pending reconnect");
                try
                {
                    if (AppHost.IsStarted)
                    {
                        AppHost.App.Engine.WakeReconnect();
                    }
                }
                catch (Exception ex) { AppLog.Warn($"wake reconnect failed: {ex.Message}"); }
            },
            net =>
            {
                if (IsVpn(net))
                {
                    return;
                }

                AppLog.Info($"network change ({DescribeNetwork()}) — forcing reconnect");
                try { if (AppHost.IsStarted) { AppHost.App.Engine.ForceReconnect(); } } catch (Exception ex) { AppLog.Warn($"force reconnect failed: {ex.Message}"); }
            });
        try { _cm?.RegisterDefaultNetworkCallback(_netCb); } catch { }
    }

    private bool IsVpn(Network? net)
    {
        if (net is null)
        {
            return false;
        }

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
            if (net is null)
            {
                return "none";
            }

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

    public override void OnDestroy()
    {
        AppLog.Info("service destroyed");
        if (_subscribed && AppHost.IsStarted) { try { AppHost.App.StateChanged -= OnEngineState; } catch { } _subscribed = false; }
        if (_netCb is not null)
        {
            try { _cm?.UnregisterNetworkCallback(_netCb); } catch { }
        }

        _netCb = null;
        // A live session cannot survive this service anyway — the interface dies with our credentials. Finish its teardown
        // best-effort so the server sees PeerLeft and the platform watchdog/responder stop touching a dead fd (the desire,
        // if any, stays on disk for the next start).
        if (AppHost.IsStarted)
        {
            try { AppHost.App.Engine.DisconnectAsync().GetAwaiter().GetResult(); } catch (Exception ex) { AppLog.Warn($"teardown on destroy: {ex.Message}"); }
        }

        AppHost.Platform.Detach(this);
        base.OnDestroy();
    }

    /// <summary>System-initiated teardown (plan android-leak-guard, #126): the user flipped the tunnel off in system
    /// settings or a device policy revoked it — that IS the user intent the guard honors. Clear the desire and remove
    /// the block through the same disconnect path an explicit press takes; without it the desired-state supervisor
    /// would burn retries against a re-Establish the framework refuses until fresh consent. The engine teardown rides
    /// the request — no interface is left half-owned.</summary>
    public override void OnRevoke()
    {
        AppLog.Warn("system revoked the tunnel — clearing the desired connection (reconnecting takes a fresh Connect + consent)");
        try { if (AppHost.IsStarted) { AppHost.App.RequestDisconnect(); } } catch (Exception ex) { AppLog.Warn($"revoke teardown: {ex.Message}"); }
        StopSelf();
        base.OnRevoke();
    }

    private void PostNotification(string text, LogLevel level)
    {
        AppLog.Log(level, text); // the notification text doubles as the log line, at the caller's level
        var nm = NotificationManager.FromContext(this)!;
        const string ChannelId = "idnet-vpn";
        if (nm.GetNotificationChannel(ChannelId) is null)
        {
            nm.CreateNotificationChannel(new NotificationChannel(ChannelId, "idnet tunnel", NotificationImportance.Low));
        }

        var tap = PackageManager!.GetLaunchIntentForPackage(PackageName!);
        var pending = PendingIntent.GetActivity(this, 0, tap, PendingIntentFlags.Immutable)!;
        var notif = new Notification.Builder(this, ChannelId)
            .SetContentTitle("idnet")
            .SetContentText(text)
            .SetSmallIcon(Android.Resource.Drawable.IcSecure)
            .SetOngoing(true)
            .SetContentIntent(pending)
            .Build();

        // The 3-arg overload with the specialUse type is API 29+ (Android 14 requires the service type); on API 26-28
        // it doesn't exist at runtime and the call is a NoSuchMethodError that kills the service (#305) — there the
        // 2-arg overload is the only one the OS has.
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            StartForeground(1, notif, (Android.Content.PM.ForegroundService)(1 << 30));
        }
        else
        {
            StartForeground(1, notif);
        }
    }
}

internal sealed class NetworkCallback : ConnectivityManager.NetworkCallback
{
    private readonly Action<Network?> _onAvailable; // a new default network appeared — wake a pending control reconnect (a no-op while the link is up)
    private readonly Action<Network?> _onLost;      // the previous default network went away — drop the control socket so Core's supervisor reconnects immediately

    public NetworkCallback(Action<Network?> onAvailable, Action<Network?> onLost) { _onAvailable = onAvailable; _onLost = onLost; }

    public override void OnAvailable(Network? network) => _onAvailable(network);
    public override void OnLost(Network? network) => _onLost(network);
}
