using Android.App;
using Android.Content;
using Android.Content.Res;
using Android.OS;
using Android.Views;
using Android.Webkit;
using IdNet.Core; // AppVersion
using IdNet.Client.Tunnel; // TunnelState (desire-restore check below)

namespace IdNet.Client.Droid;

/// <summary>The shipping app window: a WebView shell around the shared client SPA (plan android-web-ui-parity task 08),
/// replacing the old hand-built widget screen — Connection/DNS/Routing/Firewall/Statistics/Updates/Logs all render in
/// the page now, fed by the same registry desktop serves over Kestrel but delivered IN-PROCESS (ApiDispatcher) with
/// live events pushed over the JS bridge (EventBridge). The component name stays network.idnet.app.MainActivity, so
/// launcher icons and the FGS notification's tap intent (<c>GetLaunchIntentForPackage</c>) keep landing here.
///
/// This activity owns exactly two native affordances the page cannot do itself:
///   • the tunnel consent handoff — POST /api/connect arrives on a network thread, we hop to the UI thread for
///     VpnService.Prepare(), show the system dialog when consent is missing, and only then resolve the request
///     (accepted → the service starts and connects; denied → an ordinary API error the page toasts);
///   • the one-shot startup toast channel from JoinActivity's deep-link import (ExtraStartupToast).</summary>
// Shell theme comes from res (values + values-night) so prefers-color-scheme follows the system; UiMode is declared
// handled so a dark/light flip updates the page's media queries live instead of recreating (reloading) the shell.
// The ordinary display-config churn (rotation, keyboard, nav bars, size/layout reflow) is declared handled too: an
// Activity recreation while interception callbacks run on pool threads was the exact trigger of tombstones #1/#2
// (plan #2 V2), so the shell survives those changes via OnConfigurationChanged instead of dying into the race.
// SingleTask: one shell instance, period — deep links and notification taps reuse it (onNewIntent) rather than
// stacking WebViews whose bridge streams would keep pumping in the background.
[Activity(Name = "network.idnet.app.MainActivity", Label = "idnet", MainLauncher = true, Theme = "@style/Shell",
          LaunchMode = Android.Content.PM.LaunchMode.SingleTask,
          ConfigurationChanges = Android.Content.PM.ConfigChanges.UiMode | Android.Content.PM.ConfigChanges.Orientation
                                 | Android.Content.PM.ConfigChanges.ScreenSize | Android.Content.PM.ConfigChanges.SmallestScreenSize
                                 | Android.Content.PM.ConfigChanges.ScreenLayout | Android.Content.PM.ConfigChanges.Keyboard
                                 | Android.Content.PM.ConfigChanges.KeyboardHidden | Android.Content.PM.ConfigChanges.Navigation)]
public sealed class MainActivity : Activity
{
    /// <summary>JoinActivity hands its "profile imported" message to the SPA through this extra + the injected script.</summary>
    public const string ExtraStartupToast = "network.idnet.app.extra.STARTUP_TOAST";

    private static readonly object ConsentGate = new();
    private TaskCompletionSource<bool>? _consentTcs;      // guarded by ConsentGate: the in-flight Prepare() dialog, if any
    private CancellationTokenSource? _consentDeadline;    // …and its answer-me grace period
    private WebView _web = null!;
    private Interceptor _interceptor = null!;      // rooted peers (plan #2 V1): Java-side registrations must never outlive their Mono bridge peer
    private ConsoleToLogcat _consoleToLogcat = null!; // …so both live in fields for exactly as long as the WebView holds them
    private Android.Widget.FrameLayout _shell = null!;    // the content view: holds _web, padded by the window insets

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        AppHost.Init(this); // shared stores + THE DesktopApp on the shared AndroidPlatform (task 06/07 host bootstrap)
        var startupToast = Intent?.GetStringExtra(ExtraStartupToast);
        if (startupToast is not null) Intent?.PutExtra(ExtraStartupToast, (string?)null); // one-shot: an activity recreation must not replay the toast
        ApiDispatcher.Init(AppHost.App, this, RequestVpnConsentAsync);
        ApiDispatcher.SetStartupToast(startupToast);

        // An OEM kill takes the whole process down together with the tunnel, but the desire ("wanted connected") stands
        // on disk — and the desktop contract restores that desire on every interactive start. The shell does the same:
        // an ACTION-LESS service start lands exactly on IdNetVpnService's systemRestart branch → TryRestoreConnection,
        // so reopening after a silent death converges to connecting→connected instead of stuck-idle. Safe by existing
        // guards: the service ignores starts while Engine.State != Idle (no double-connect), and RequestDisconnect
        // clears the desire synchronously, so user intent still wins. JoinActivity must NOT gain this kick.
        if (AppHost.App.ConnectionState.ConnectOnStart && AppHost.App.Engine.State == TunnelState.Idle)
        {
            Android.Util.Log.Info(ApiDispatcher.LogTag, "shell: desired connection stands, engine idle — starting service to restore");
            StartForegroundService(new Intent(this, typeof(IdNetVpnService)));
        }

        _web = new WebView(this);
        _web.Settings!.JavaScriptEnabled = true;  // the SPA needs JS; every response still comes from interception only
        _web.Settings.DomStorageEnabled = true;   // localStorage exists for parity even though native mode keeps no token
        _consoleToLogcat = new ConsoleToLogcat();   // rooted in fields — see V1 note on the declarations above
        _interceptor = new Interceptor();
        _web.SetWebChromeClient(_consoleToLogcat);
        _web.SetWebViewClient(_interceptor);
        // Edge-to-edge is enforced from Android 15 (target 36 here) and adjustResize is ignored there, while inside the
        // WebView env(safe-area-inset-*) is always 0 — so the native side keeps the page clear of the bars, the cutout
        // and the keyboard by padding the WebView's container (InsetsAsPadding); the strips it leaves wear the page's --bg.
        _shell = new Android.Widget.FrameLayout(this);
        _shell.SetOnApplyWindowInsetsListener(new InsetsAsPadding());
        _shell.AddView(_web, new Android.Widget.FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        SetContentView(_shell);
        // Must run AFTER SetContentView: on API ≥ 30 ApplyBarScheme touches Window.InsetsController, and
        // PhoneWindow.getInsetsController() dereferences the not-yet-created DecorView before SetContentView → NPE at
        // every cold start (dropbox data_app_crash ×4 on SM-A307FN). No visual reordering concern either way: the
        // _shell background is set here, before the first frame is drawn. OnConfigurationChanged needs no such care.
        ApplyBarScheme(Resources?.Configuration);
        _web.LoadUrl(ApiDispatcher.Origin);
        Android.Util.Log.Info(ApiDispatcher.LogTag, $"shell opened app v{AppVersion.Current} origin={ApiDispatcher.Origin}");

        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu && (int)CheckSelfPermission("android.permission.POST_NOTIFICATIONS") != 0)
            RequestPermissions(["android.permission.POST_NOTIFICATIONS"], 0);
    }

    /// <summary>SingleTask reuse path (deep link or launcher onto a live shell): hand the import message to the page
    /// that's already loaded as a DOM event — the document-start injection only exists on cold starts.</summary>
    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        Intent = intent;
        var toast = intent?.GetStringExtra(ExtraStartupToast);
        if (toast is null) return;
        intent.PutExtra(ExtraStartupToast, (string?)null);
        RunOnUiThread(() => _web.EvaluateJavascript(ShellMessageScript(toast), null));
    }

    /// <summary>The DOM channel into a live page; detail shape ({ message, refreshProfiles }) matches App.tsx's listener —
    /// an import done while the shell runs changed profiles.json natively, so the page must refetch its profiles.</summary>
    private static string ShellMessageScript(string message)
    {
        var detail = System.Text.Json.JsonSerializer.Serialize(new { message, refreshProfiles = true });
        return $"window.dispatchEvent(new CustomEvent(\"idnet-shell-message\",{{detail:{detail}}}))";
    }

    /// <summary>The system back gesture walks the page history first (desktop-browser behaviour: sub-page → main),
    /// and only exits when there's nowhere left to go back to.</summary>
    public override void OnBackPressed()
    {
        if (_web.CanGoBack()) _web.GoBack();
        else base.OnBackPressed();
    }

    /// <summary>Shell going away (task swipe, finish, a config change we did NOT declare): tear it down HERE rather than
    /// letting Android reclaim the WebView behind our back (plan #2 V2). Order matters — close every bridge session
    /// first so no pump posts into a dying view; cancel an in-flight consent so its TCS can't hang a dead activity;
    /// then stop loading, detach from the hierarchy and destroy. The log line is the scenario tasks' teardown marker.</summary>
    protected override void OnDestroy()
    {
        Android.Util.Log.Info(ApiDispatcher.LogTag, "shell destroy: closing bridge sessions, tearing down the webview");
        EventBridge.CloseAll(_web);
        Complete(Volatile.Read(ref _consentTcs), granted: false, "shell destroyed before an answer");
        _web.StopLoading();
        _shell.RemoveView(_web);
        GC.KeepAlive(_interceptor);  // peers stay rooted through the last native dispatch Destroy() may flush
        GC.KeepAlive(_consoleToLogcat);
        // Deregister the client wrappers BEFORE destroying the view (plan #2 discriminator bisect, task 10): Chromium
        // holds JNI globals on these Java-side wrappers and hands callbacks to their Mono trampolines from pool threads.
        // While those interceptions are in flight, Destroy()/reclaim makes Chromium drop the wrapper globals from the UI
        // thread — trampoline marshalling and that delete race inside ART's global table and abort under CheckJNI
        // ("accessed deleted Global" / "attempt to remove stale Global", tombstones of tasks 06/07/10). Setting null
        // first stops all callback routing into the dying shell and moves the wrapper-global releases onto this quiesced
        // UI thread (StopLoading already ran), closing the window the race lived in; both teardown-variant controls in
        // task 10 came up clean against reproducing fix-set controls.
        _web.SetWebViewClient(null);
        _web.SetWebChromeClient(null);
        _web.Destroy();
        base.OnDestroy();
    }

    // ─────────────────────────── edge-to-edge shell ───────────────────────────

    /// <summary>uiMode and the ordinary display-config churn are declared handled (see the attribute), so a dark/light
    /// flip or a rotation lands here instead of recreating the shell: the page re-themes itself through its media query,
    /// the native strips around it follow here.</summary>
    public override void OnConfigurationChanged(Configuration? newConfig)
    {
        base.OnConfigurationChanged(newConfig!);
        ApplyBarScheme(newConfig);
        // Rotation moves bars/cutout to other edges without necessarily re-dispatching insets — ask explicitly so the
        // InsetsAsPadding listener reruns on the config that actually arrived.
        _shell.RequestApplyInsets();
    }

    /// <summary>Paints the shell in the page's --bg for the active scheme (client Web/ui/src/style.css: dark #101418,
    /// light #f4f6f8) — under edge-to-edge the transparent bars show it, below API 35 the bars get it as their colour —
    /// and turns the bar icons dark on the light scheme so they don't vanish into the light strip.</summary>
    private void ApplyBarScheme(Configuration? config)
    {
        var night = config is not null && (config.UiMode & UiMode.NightMask) == UiMode.NightYes;
        var bg = Android.Graphics.Color.ParseColor(night ? "#101418" : "#f4f6f8");
        _shell.SetBackgroundColor(bg);

        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            const int lightBars = (int)(WindowInsetsControllerAppearance.LightStatusBars | WindowInsetsControllerAppearance.LightNavigationBars);
            Window?.InsetsController?.SetSystemBarsAppearance(night ? 0 : lightBars, lightBars);
        }
        else
        {
#pragma warning disable CA1422, CS0618 // pre-30 route (SystemUiVisibility); the InsetsController branch above covers API 30+
            var decor = Window?.DecorView;
            if (decor is not null)
            {
                var flags = (SystemUiFlags)decor.SystemUiVisibility & ~(SystemUiFlags.LightStatusBar | SystemUiFlags.LightNavigationBar);
                if (!night)
                {
                    flags |= SystemUiFlags.LightStatusBar | SystemUiFlags.LightNavigationBar;
                }
                decor.SystemUiVisibility = (StatusBarVisibility)flags;
            }
#pragma warning restore CA1422, CS0618
        }

        if (!OperatingSystem.IsAndroidVersionAtLeast(35))
        {
#pragma warning disable CA1422, CS0618 // bar colours are ignored from API 35 (edge-to-edge: the bars are transparent over _shell)
            Window?.SetStatusBarColor(bg);
            Window?.SetNavigationBarColor(bg);
#pragma warning restore CA1422, CS0618
        }
    }

    // ─────────────────────────── tunnel consent handoff ───────────────────────────

    private const int RequestCodePrepare = 42;
    private static readonly TimeSpan AnswerMeMillis = TimeSpan.FromMilliseconds(120_000); // OS dialog + reading a deep-link toast

    /// <summary>Raised by ApiDispatcher for POST /api/connect on a WebView network thread. Must complete before the
    /// service starts: this is where the user grants or denies Android's per-app tunnel permission. Denied/timed-out
    /// → false → the dispatcher answers the page with a plain API error it toasts like any other failure.</summary>
    private async Task<bool> RequestVpnConsentAsync()
    {
        lock (ConsentGate)
        {
            if (_consentTcs is not null) return false;   // one consent at a time; the page serialises connects anyway
            _consentTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _consentDeadline?.Cancel();
            _consentDeadline = new CancellationTokenSource(AnswerMeMillis);
            var tcs = _consentTcs;
            _consentDeadline.Token.Register(() => Complete(tcs, granted: false, "timed out after 120s (dialog dismissed without an answer)"));
        }
        RunOnUiThread(RunConsentDialog);
        return await _consentTcs.Task;
    }

    /// <summary>UI thread: reuse an already-granted tunnel permission, else ask Prepare() and show its intent when it answers me.</summary>
    private void RunConsentDialog()
    {
        var pending = Volatile.Read(ref _consentTcs);
        if (pending is null) return;
        try
        {
            var prepare = Android.Net.VpnService.Prepare(this);
            if (prepare is null)
            {
                Complete(pending, granted: true, "granted (tunnel permission already remembered by the system)");
                return;
            }
            StartActivityForResult(prepare, RequestCodePrepare); // the system's per-app tunnel consent dialog
        }
        catch (Exception ex)
        {
            Complete(pending, granted: false, $"prepare failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode != RequestCodePrepare) return;
        Complete(Volatile.Read(ref _consentTcs), resultCode == Result.Ok, resultCode == Result.Ok ? "accepted in the system dialog" : "denied in the system dialog");
    }

    /// <summary>Closes the in-flight consent exactly once (first answer wins — dialog, denial or deadline).</summary>
    private void Complete(TaskCompletionSource<bool>? tcs, bool granted, string outcome)
    {
        if (tcs is null) return;
        lock (ConsentGate)
        {
            if (!ReferenceEquals(_consentTcs, tcs)) return; // a stale answer for an already-finished request
            _consentTcs = null;
            _consentDeadline?.Cancel();
            _consentDeadline = null;
        }
        Android.Util.Log.Info(ApiDispatcher.LogTag, $"consent: {outcome}");
        tcs.TrySetResult(granted);
    }

    /// <summary>Host of the shell. Intercepts every request made from <see cref="Origin"/> and serves it from the
    /// in-process API registry; there is deliberately no localhost server on Android.</summary>
    sealed class Interceptor : WebViewClient
    {
        public override WebResourceResponse? ShouldInterceptRequest(WebView? view, IWebResourceRequest request)
            => ApiDispatcher.Handle(view!, request);

        [Obsolete("deprecated")]
        public override WebResourceResponse? ShouldInterceptRequest(WebView? view, string? url)
            => ApiDispatcher.Handle(view!, new SimpleRequest(url ?? ApiDispatcher.Origin));
    }

    /// <summary>Fallback path for pre-API-21 style requests; modern Chromium always uses the request overload above.</summary>
    sealed class SimpleRequest(string url) : Java.Lang.Object(), IWebResourceRequest
    {
        public bool IsForMainFrame => true;
        public bool HasGesture => false;
        public bool IsRedirect => false;
        public string Method => "GET";
        public Android.Net.Uri Url { get; } = Android.Net.Uri.Parse(url)!;
        public IDictionary<string, string>? RequestHeaders => null;
        public void Dispose() { }
    }

    /// <summary>Pads the shell by the system bars, the display cutout and the on-screen keyboard (GetInsets takes the
    /// per-edge max, so the keyboard's bottom replaces the nav bar's while it is up), then consumes them so the WebView
    /// inside isn't padded a second time. API 26–29 only has the legacy system-window insets.</summary>
    sealed class InsetsAsPadding : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View? v, WindowInsets? insets)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var edges = insets!.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout() | WindowInsets.Type.Ime())!;
                v!.SetPadding(edges.Left, edges.Top, edges.Right, edges.Bottom);
                return WindowInsets.Consumed!;
            }
#pragma warning disable CA1422, CS0618 // legacy system-window insets; the typed branch above covers API 30+
            v!.SetPadding(insets!.SystemWindowInsetLeft, insets.SystemWindowInsetTop, insets.SystemWindowInsetRight, insets.SystemWindowInsetBottom);
            return insets.ConsumeSystemWindowInsets()!;
#pragma warning restore CA1422, CS0618
        }
    }

    /// <summary>Console output from the page lands in logcat under our tag (the only DOM introspection we have).</summary>
    sealed class ConsoleToLogcat : WebChromeClient
    {
        public override bool OnConsoleMessage(ConsoleMessage? consoleMessage)
        {
            if (consoleMessage is not null)
                Android.Util.Log.Info(ApiDispatcher.LogTag, $"[page] {consoleMessage.Message()}");
            return true;
        }
    }
}
