using System.Globalization;
using System.Text.Json;
using Android.Content;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Core.Dns;

namespace IdNet.Client.Droid;

/// <summary>The app-wide host bootstrap (plan android-web-ui-parity task 06): roots every Client.Core store in the
/// app-private files dir through task 01's <see cref="ConfigPaths.OverrideDirectory"/> seam, migrates the legacy
/// SharedPreferences data onto those stores once (<see cref="LegacySettingsMigration"/>) BEFORE anything reads them,
/// and owns THE one <see cref="DesktopApp"/> instance — profiles/routing/access-rules/port-forwards/stats/update
/// stores all come wired by its constructor; Kestrel and Cli specifics are desktop-only and deliberately absent here.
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
        get { lock (Gate) return _app ?? throw new InvalidOperationException("AppHost.Init(context) has not run yet"); }
    }

    /// <summary>The one OS layer the engine drives — created with the app, re-bound to whichever VpnService instance hosts the tunnel (<see cref="AndroidPlatform.Attach"/>).</summary>
    public static AndroidPlatform Platform
    {
        get { lock (Gate) return _platform ?? throw new InvalidOperationException("AppHost.Init(context) has not run yet"); }
    }

    /// <summary>True once the host exists (a component that may arrive before startup can probe instead of forcing it).</summary>
    public static bool IsStarted { get { lock (Gate) return _app is not null; } }

    /// <summary>Create-once: root the config dir, migrate legacy prefs into it, construct the DesktopApp on THE shared
    /// <see cref="AndroidPlatform"/> (late-attaching service), and wire the Droid-side glue. Repeat calls return the
    /// existing instance untouched. An explicit <paramref name="platform"/> overrides only for tests/spikes.</summary>
    public static DesktopApp Init(Context context, IClientPlatform? platform = null)
    {
        lock (Gate)
        {
            if (_app is not null) return _app;

            var root = context.FilesDir?.Path ?? throw new InvalidOperationException("Context.FilesDir is unavailable"); // Java.IO.File.Path — the app-private files dir
            ConfigPaths.OverrideDirectory = root; // set ONCE before any store resolves a default path (task-01 seam)
            Directory.CreateDirectory(root);
            AppLog.Info($"AppHost: state dir {root}");

            MigrateLegacySettings(context, root);

            _platform = new AndroidPlatform(); // no service yet: activities may open first; IdNetVpnService.Attach()es before every connect (Establish/Protect need it, nothing else does)
            _app = new DesktopApp(platform: platform ?? _platform);
            WireDroidGlue(_app, _platform, context);
            LandLegacyAllowedApps(_app); // task 06 stashed the raw legacy list at legacy-migration/allowed-apps.json — move it into its real routing.json slot now
            AppLog.Info($"AppHost: DesktopApp ready (platform: {_app.Engine.Platform.GetType().Name})");
            return _app;
        }
    }

    /// <summary>The Android-specific wirings Engine/DesktopApp cannot do themselves:</summary>
    private static void WireDroidGlue(DesktopApp app, AndroidPlatform platform, Context context)
    {
        // The direct-doh responder answers on the PLATFORM's fd but reads the ENGINE's live peer directory + own identity.
        platform.DeviceDirectoryFactory = () => new MeshDeviceDirectory(
            () => app.Engine.Peers,
            () => string.IsNullOrEmpty(app.Engine.ProfileLabel) ? null : (app.Engine.ProfileLabel!, app.Engine.OverlayIp));
        // The VPN membership baked into every Establish(): read FRESH from the shared routing.json app groups so a web-UI edit lands
        // on the next connect even across pure auto-reconnects (plan android-web-ui-parity task 09). Both null = unrestricted.
        // The provider feeds VpnService.Builder.AddAllowedApplication / AddDisallowedApplication, which take PACKAGES (the OS
        // resolves them to uids at Establish). The app groups store the package names the SPA picked — pass them straight through.
        // It also keeps working when the tunnel runs in another process (the service attaches its own AppHost): read live settings
        // each time. Plan traffic-rules-app-groups (on top of plan full-tunnel-app-domain-rules): a per-app VPN session (full tunnel,
        // unmatched target "this device", tunnel apps — DesktopApp.AppsOnlyVpn, computed at connect) admits only the tunnel apps;
        // any other full-tunnel session keeps every app but the "this device" ones; mesh-only sessions get no routes at all, and
        // DesktopApp already turns "this device" without tunnel apps into a mesh-only connect. Establish runs inside the session's
        // ConfigureInterface, so it sees the session being connected.
        platform.VpnMembershipProvider = () => AppVpnMembership.For(app.AppsOnlyVpn, app.SessionAppRoutes());
        // Plan traffic-rules-app-groups step 6.4: on Android 10+ the platform names the exit node of a new flow's app group (owner uid →
        // package → group, AndroidPlatform.GatewayFor); it reads the live session's routes on every new flow, so a group's node change
        // reaches new flows at once while open ones keep theirs.
        platform.AppRoutesProvider = () => app.SessionAppRoutes();
        // APK pre-download escapes the full tunnel like the control link (no server escape route on Android — protect()).
        UpdateFlow.ProtectSocket = platform.SocketProtector;
        // Registration announcements feed the persistent install prompt (plan client-auto-update task 13), as they did
        // when the bespoke service subscribed to each session node directly.
        app.Engine.UpdateChanged += a => UpdateFlow.OnAnnouncement(a);
        // Host capabilities behind the shared API surfaces (task 09): /api/apps enumerates launchable packages, and /api/update*
        // answers from the APK flow instead of desktop's self-replace pipeline.
        app.Apps = new PackageManagerAppInventory(context);
        app.UpdateHost = new ApkUpdateHost();
    }

    /// <summary>Task 06's one-time landing: the legacy AllowedApps array it preserved byte-for-byte at
    /// legacy-migration/allowed-apps.json moves into the RoutingSettings slot that exists for it now, then the stash is deleted.
    /// A slot already configured by the user wins (a re-run after an explicit clear must not resurrect the old list). Best effort.</summary>
    private static void LandLegacyAllowedApps(DesktopApp app)
    {
        try
        {
            var path = LegacySettingsMigration.AllowedAppsCarryOverPath(ConfigPaths.Directory);
            if (!File.Exists(path)) return;
            var stashed = File.ReadAllText(path);
            var list = JsonSerializer.Deserialize<List<string>>(stashed) ?? [];
            if (list.Count > 0 && app.Routing.AllowedApps.Count == 0)
            {
                app.Routing.SetAllowedApps(list);
                AppLog.Info($"AppHost: landed {list.Count} legacy allowed-app(s) into routing.json [{string.Join(", ", list)}]");
            }
            else
            {
                AppLog.Info("AppHost: legacy allowed-apps carry-over empty or superseded — dropping the stash");
            }
            File.Delete(path);
        }
        catch (Exception ex) { AppLog.Warn($"allowed-apps carry-over landing failed ({ex.Message}) — keeping the stash for the next start"); }
    }

    /// <summary>The one-time SharedPreferences → shared-stores move. A failure here must never block startup: the
    /// stores simply fall back to their defaults and the prefs stay intact for the next attempt.</summary>
    private static void MigrateLegacySettings(Context context, string root)
    {
        try
        {
            var result = LegacySettingsMigration.Run(
                new LegacyPrefsReader(context),
                root,
                clearLegacyPrefs: () => ClearLegacyPrefs(context),
                log: m => AppLog.Warn(m)); // migration lines are Warn-level: rare, one-shot, worth seeing in the panel

            if (result.Migrated.Count > 0) AppLog.Info($"AppHost: migrated legacy settings [{string.Join(", ", result.Migrated)}]");
            foreach (var section in result.SkippedCorruptSections)
                AppLog.Error($"AppHost: legacy section '{section}' was corrupt — skipped, raw bytes kept under {LegacySettingsMigration.MigrationDirName}/");
            if (!result.Succeeded)
                AppLog.Error("AppHost: legacy settings migration incomplete — old prefs kept, will retry on next start");
        }
        catch (Exception e)
        {
            AppLog.Error($"AppHost: legacy settings migration threw ({e}) — starting with default stores, old prefs kept");
        }
    }

    /// <summary>Removes every key of the legacy file. Synchronous Commit (not Apply): "prefs cleared" must be durable
    /// before we claim the migration is done.</summary>
    private static void ClearLegacyPrefs(Context context)
    {
        var editor = context.GetSharedPreferences(LegacySettingsMigration.PrefsFileName, FileCreationMode.Private)?.Edit();
        if (editor is null || !editor.Clear().Commit())
            throw new InvalidOperationException("SharedPreferences edit commit failed");
    }
}

/// <summary>The device-side <see cref="ILegacyKeyValueReader"/>: probes the value as string first (the JSON blobs and
/// host/psk keys), then int (active_profile, tcp, udp) and bool (full_tunnel), stringifying invariant-culture. The
/// typed SharedPreferences getters throw ClassCastException across types, hence the ladder.</summary>
internal sealed class LegacyPrefsReader : ILegacyKeyValueReader
{
    private readonly ISharedPreferences _prefs;

    public LegacyPrefsReader(Context context) =>
        _prefs = context.GetSharedPreferences(LegacySettingsMigration.PrefsFileName, FileCreationMode.Private)!;

    public string? Get(string key)
    {
        try { return _prefs.GetString(key, null); }
        catch (Java.Lang.ClassCastException) { /* stored numeric or boolean — fall through */ }
        if (!_prefs.Contains(key)) return null;
        try { return _prefs.GetInt(key, 0).ToString(CultureInfo.InvariantCulture); }
        catch (Java.Lang.ClassCastException) { }
        return _prefs.GetBoolean(key, false) ? "true" : "false";
    }
}
