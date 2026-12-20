using Android.Content;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Core.Dns;
using IdNet.Core.Updates;

namespace IdNet.Client.Droid;

/// <summary>The app-wide host bootstrap (plan android-web-ui-parity task 06): roots every Client.Core store in the
/// app-private files dir through task 01's <see cref="ConfigPaths.OverrideDirectory"/> seam, and owns THE one
/// <see cref="DesktopApp"/> instance — profiles/routing/stats/update stores all come wired
/// by its constructor; Kestrel and Cli specifics are desktop-only and deliberately absent here.
/// Deliberately free of Activity types: whichever component starts first (the VpnService or a shell) calls
/// <see cref="Init"/>, every other one reaches the same object through <see cref="App"/>.</summary>
public static class AppHost
{
    private static readonly object Gate = new();
    private static DesktopApp? _app;
    private static AndroidPlatform? _platform;

    /// <summary>The single hosted app. Throws when <see cref="Init"/> has not run yet — callers own their startup order.</summary>
    public static DesktopApp App
    {
        get
        {
            lock (Gate)
            {
                return _app ?? throw new InvalidOperationException("AppHost.Init(context) has not run yet");
            }
        }
    }

    /// <summary>The one OS layer the engine drives — created with the app, re-bound to whichever VpnService instance hosts the tunnel (<see cref="AndroidPlatform.Attach"/>).</summary>
    public static AndroidPlatform Platform
    {
        get
        {
            lock (Gate)
            {
                return _platform ?? throw new InvalidOperationException("AppHost.Init(context) has not run yet");
            }
        }
    }

    /// <summary>True once the host exists (a component that may arrive before startup can probe instead of forcing it).</summary>
    public static bool IsStarted { get { lock (Gate) { return _app is not null; } } }

    /// <summary>Create-once: root the config dir, construct the DesktopApp on THE shared
    /// <see cref="AndroidPlatform"/> (late-attaching service), and wire the Droid-side glue. Repeat calls return the
    /// existing instance untouched. An explicit <paramref name="platform"/> overrides only for tests/spikes.</summary>
    public static DesktopApp Init(Context context, IClientPlatform? platform = null)
    {
        lock (Gate)
        {
            if (_app is not null)
            {
                return _app;
            }

            var root = context.FilesDir?.Path ?? throw new InvalidOperationException("Context.FilesDir is unavailable"); // Java.IO.File.Path — the app-private files dir
            ConfigPaths.OverrideDirectory = root; // set ONCE before any store resolves a default path (task-01 seam)
            Directory.CreateDirectory(root);
            AppLog.Info($"AppHost: state dir {root}");

            _platform = new AndroidPlatform(); // no service yet: activities may open first; IdNetVpnService.Attach()es before every connect (Establish/Protect need it, nothing else does)
            _app = new DesktopApp(platform: platform ?? _platform);
            WireDroidGlue(_app, _platform, context);
            AppLog.Info($"AppHost: DesktopApp ready (platform: {_app.Engine.Platform.GetType().Name})");
            return _app;
        }
    }

    /// <summary>The Android-specific wirings Engine/DesktopApp cannot do themselves:</summary>
    private static void WireDroidGlue(DesktopApp app, AndroidPlatform platform, Context context)
    {
        // The dns-forwarding responder answers on the PLATFORM's fd but reads the ENGINE's live peer directory + own identity.
        platform.DeviceDirectoryFactory = () => new MeshDeviceDirectory(
            () => app.Engine.Peers,
            () => string.IsNullOrEmpty(app.Engine.ProfileLabel) ? null : (app.Engine.ProfileLabel!, app.Engine.OverlayIp));
        // The tunnel membership baked into every Establish(): read FRESH from the shared routing.json app groups so a web-UI edit lands
        // on the next connect even across pure auto-reconnects (plan android-web-ui-parity task 09). Both null = unrestricted.
        // The provider feeds VpnService.Builder.AddAllowedApplication / AddDisallowedApplication, which take PACKAGES (the OS
        // resolves them to uids at Establish). The app groups store the package names the SPA picked — pass them straight through.
        // It also keeps working when the tunnel runs in another process (the service attaches its own AppHost): read live settings
        // each time. Plan traffic-rules-app-groups (on top of plan full-tunnel-app-domain-rules): a per-app tunnel session (full tunnel,
        // unmatched target "this device", tunnel apps — DesktopApp.AppsOnlyVpn, computed at connect) admits only the tunnel apps;
        // any other full-tunnel session keeps every app but the "this device" ones (an exit-node session gets no routes at all).
        // Establish runs inside the session's
        // ConfigureInterface, so it sees the session being connected.
        platform.VpnMembershipProvider = () => AppVpnMembership.For(app.AppsOnlyVpn, app.SessionAppRoutes());
        // Plan traffic-rules-app-groups step 6.4: on Android 10+ the platform names the exit node of a new flow's app group (owner uid →
        // package → row, AndroidPlatform.AppFor); it reads the live table rows on every new flow, so a row change
        // reaches new flows at once while open ones keep theirs.
        platform.AppRoutesProvider = () => app.SessionAppRoutes();
        // APK pre-download escapes the full tunnel like the control link (no server escape route on Android — protect()).
        UpdateFlow.ProtectSocket = platform.SocketProtector;
        // Host capabilities behind the shared API surfaces (task 09): /api/apps enumerates launchable packages, and /api/update*
        // answers from the APK flow instead of desktop's self-replace pipeline.
        app.Apps = new PackageManagerAppInventory(context);
        app.UpdateHost = new ApkUpdateHost();
        // Plan #28 task 06: point DesktopApp's shared update-check loop at the APK flow instead of desktop's RID-based UpdateService check —
        // RidForThisMachine() is null on Android, so without this override manifest offers would never reach the installer path. Plan #53:
        // the announced update source is the only origin of offers. Registration announcements are NOT wired here: DesktopApp's own
        // Engine.UpdateChanged handler records them (UpdateService.LastAnnouncement), stores the announced root as the source and wakes
        // this loop; the recorded announcement is handed over for the hash cross-check of an offer from the connected server's own root.
        // Spec #210: the ACTIVE profile's pinned update-signing key travels too — the shared trust gate needs it for the signature layer
        // (a root no announcement vouches for lands only on a manifest signed by exactly this key).
        app.OffMeshChecker = () => UpdateFlow.CheckAsync(app.UpdateSettings.Source ?? UpdateFeeds.OfficialRoot, app.Updates.LastAnnouncement, app.ActiveProfile?.UpdateSignPublicHex is { Length: > 0 } pin ? pin : null); // spec #378: no announced source falls back to the built-in official feed
    }
}
