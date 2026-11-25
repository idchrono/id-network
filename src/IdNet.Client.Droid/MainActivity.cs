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
          // #105 A-4: an explicitly declared soft-input mode — on Android 8–14 the keyboard behaviour otherwise
          // hung on an undeclared default; the Type.Ime() inset padding below stays (15+ forces edge-to-edge and
          // ignores adjustResize there, so the padding is what keeps the page clear of the keyboard).
          WindowSoftInputMode = Android.Views.SoftInput.AdjustResize,
          // #105 A-7: Density joined the handled set — a display-size change (developer options) reflows the
          // shell via OnConfigurationChanged instead of recreating (reloading) it.
          ConfigurationChanges = Android.Content.PM.ConfigChanges.UiMode | Android.Content.PM.ConfigChanges.Orientation
                                 | Android.Content.PM.ConfigChanges.ScreenSize | Android.Content.PM.ConfigChanges.SmallestScreenSize
                                 | Android.Content.PM.ConfigChanges.ScreenLayout | Android.Content.PM.ConfigChanges.Keyboard
                                 | Android.Content.PM.ConfigChanges.KeyboardHidden | Android.Content.PM.ConfigChanges.Navigation
                                 | Android.Content.PM.ConfigChanges.Density)]
public sealed class MainActivity : Activity
{
    /// <summary>JoinActivity hands its "profile imported" message to the SPA through this extra + the injected script.</summary>
    public const string ExtraStartupToast = "network.idnet.app.extra.STARTUP_TOAST";

    /// <summary>#105 A-5: the saved instance state's marker + payload (the WebView's current URL, hash included);
    /// its presence is what tells OnCreate "reopen the dead page" instead of loading the bare origin.</summary>
    private const string LastUrlKey = "idnet:last-url";

    private static readonly object ConsentGate = new();
    private TaskCompletionSource<bool>? _consentTcs;      // guarded by ConsentGate: the in-flight Prepare() dialog, if any
    private CancellationTokenSource? _consentDeadline;    // …and its answer-me grace period
    private static readonly object SaveGate = new();
    private byte[]? _saveBytes;   // guarded by SaveGate: the #99 payload waiting on the SAF dialog; null = no save in flight.
    private string? _saveName;    // …and its identity: name rides the chooser title + the saved-toast, mime filters the chooser.
    private string? _saveMime;    // No TCS: nobody awaits across the dialog — OnActivityResult is the whole continuation.
    private WebView _web = null!;
    private Interceptor _interceptor = null!;      // rooted peers (plan #2 V1): Java-side registrations must never outlive their Mono bridge peer
    private ConsoleToLogcat _consoleToLogcat = null!; // …so both live in fields for exactly as long as the WebView holds them
    private SaveFallback _saveFallback = null!;    // …same V1 rule for the #99 download listener (SetDownloadListener below)
    private Android.Widget.FrameLayout _shell = null!;    // the content view: holds _web, padded by the window insets
    private Android.Window.IOnBackInvokedCallback? _backCallback; // #105 A-6: the predictive-back registration (API 33+), undone in OnDestroy
    private Android.Widget.FrameLayout _fallback = null!; // #105 A-3: overlay above _web (retry card), visible only while a load/render failure owns the screen
    private Android.Widget.TextView _fallbackText = null!;

    /// <summary>The WebView and its rooted Java-side peers (V1: fields for exactly as long as the WebView holds
    /// them). Built as a method so #105 A-3 can replace a render-dead WebView with a fresh one under the same
    /// shell; every field reassignment here re-roots a fresh peer for the fresh view.</summary>
    private WebView CreateWebView()
    {
        var web = new WebView(this);
        // #105 A-1: Chromium's default WebView background is WHITE — before the SPA paints its first frame it,
        // not the shell theme, is what the user sees (white flash on every dark-theme cold start). Paint it with
        // the palette at creation; ApplyBarScheme re-paints it on a live dark/light flip.
        web.SetBackgroundColor(ShellBackground(Resources?.Configuration));
        web.Settings!.JavaScriptEnabled = true;  // the SPA needs JS; every response still comes from interception only
        web.Settings.DomStorageEnabled = true;   // localStorage exists for parity even though native mode keeps no token
        _consoleToLogcat = new ConsoleToLogcat();   // rooted in fields — see V1 note on the declarations above
        _interceptor = new Interceptor(this);
        web.SetWebChromeClient(_consoleToLogcat);
        web.SetWebViewClient(_interceptor);
        _saveFallback = new SaveFallback(SaveViaSafAsync);
        web.SetDownloadListener(_saveFallback); // #99: plain http(s) downloads never reach ShouldInterceptRequest — Chromium routes them here (V1 rooting: field + KeepAlive, like the peers above)
        return web;
    }

    /// <summary>#105 A-3: the retry card — a centered message over the shell palette + a retry button. Hidden
    /// (<see cref="ViewStates.Gone"/>) until a main-frame load error or a renderer death raises it; a committed
    /// frame lowers it again, so a stale card can never outlive the failure it reported.</summary>
    private void BuildFallback()
    {
        _fallback = new Android.Widget.FrameLayout(this) { Visibility = ViewStates.Gone };
        var box = new Android.Widget.LinearLayout(this) { Orientation = Android.Widget.Orientation.Vertical };
        box.SetGravity(Android.Views.GravityFlags.Center);
        box.SetPadding(64, 64, 64, 64);
        _fallbackText = new Android.Widget.TextView(this) { Gravity = Android.Views.GravityFlags.Center, TextSize = 16f };
        var retry = new Android.Widget.Button(this) { Text = "retry" };
        retry.Click += (_, _) => RetryLoad();
        box.AddView(_fallbackText, new Android.Widget.LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        box.AddView(retry, new Android.Widget.LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        _fallback.AddView(box, new Android.Widget.FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        AppHost.Init(this); // shared stores + THE DesktopApp on the shared AndroidPlatform (task 06/07 host bootstrap)
        var startupToast = Intent?.GetStringExtra(ExtraStartupToast);
        if (startupToast is not null)
        {
            Intent?.PutExtra(ExtraStartupToast, (string?)null); // one-shot: an activity recreation must not replay the toast
        }

        ApiDispatcher.Init(AppHost.App, this, RequestVpnConsentAsync);
        ApiDispatcher.SetStartupToast(startupToast);
        // #99: the blob bridge's commit hands the assembled bytes here on a Task.Run thread → SAF save dialog. Set once
        // per process; the static delegate rooting this activity instance is the accepted cost of the single-task shell —
        // a fresh shell re-registers on the live activity, so a stale registration across recreation self-heals.
        DownloadBridge.CommitHook = SaveViaSafAsync;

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

        _web = CreateWebView();
        // Edge-to-edge is enforced from Android 15 (target 36 here) and adjustResize is ignored there, while inside the
        // WebView env(safe-area-inset-*) is always 0 — so the native side keeps the page clear of the bars, the cutout
        // and the keyboard by padding the WebView's container (InsetsAsPadding); the strips it leaves wear the page's --bg.
        _shell = new Android.Widget.FrameLayout(this);
        _shell.SetOnApplyWindowInsetsListener(new InsetsAsPadding());
        _shell.AddView(_web, new Android.Widget.FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        BuildFallback(); // #105 A-3: hidden overlay over the WebView — a failed load or a dead renderer shows a retry card, not a dead white view
        _shell.AddView(_fallback, new Android.Widget.FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        SetContentView(_shell);
        // Must run AFTER SetContentView: on API ≥ 30 ApplyBarScheme touches Window.InsetsController, and
        // PhoneWindow.getInsetsController() dereferences the not-yet-created DecorView before SetContentView → NPE at
        // every cold start (dropbox data_app_crash ×4 on SM-A307FN). No visual reordering concern either way: the
        // _shell background is set here, before the first frame is drawn. OnConfigurationChanged needs no such care.
        ApplyBarScheme(Resources?.Configuration);
        // #105 A-5: after a process kill the shell used to always reopen at the bare origin — the tab hash the
        // SPA seeds its tab from (store.ts reads location.hash) lived only inside the dead WebView. A saved
        // bundle (process death, "Don't keep activities") now restores the native state first and falls back
        // to the last URL — either way the tab comes back. Save/restore is Android's best-effort contract:
        // form drafts may be lost on a low-memory kill (spec accepts their loss); the tab is what must hold.
        var fresh = savedInstanceState?.ContainsKey(LastUrlKey) != true;
        if (fresh)
        {
            _web.LoadUrl(ApiDispatcher.Origin);
        }
        else
        {
            var lastUrl = savedInstanceState!.GetString(LastUrlKey);
            var stateOk = false;
            try
            {
                stateOk = _web.RestoreState(savedInstanceState) is not null;
            }
            catch (Exception ex)
            {
                Android.Util.Log.Info(ApiDispatcher.LogTag, $"~ restore: native state unreadable ({ex.GetType().Name}) — falling back to the url");
            }
            if (!stateOk)
            {
                _web.LoadUrl(string.IsNullOrEmpty(lastUrl) ? ApiDispatcher.Origin : lastUrl!);
            }
        }
        Android.Util.Log.Info(ApiDispatcher.LogTag, $"shell opened app v{AppVersion.Current} origin={ApiDispatcher.Origin} fresh={fresh}");

        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu && (int)CheckSelfPermission("android.permission.POST_NOTIFICATIONS") != 0)
        {
            RequestPermissions(["android.permission.POST_NOTIFICATIONS"], 0);
        }

        // #105 A-6: the predictive-back leg (manifest enableOnBackInvokedCallback). Priority 0 (the system
        // default) REPLACES the stock back behaviour, so the guarded HandleBack answers the gesture on 33+.
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            _backCallback = new BackCallback(this);
            OnBackInvokedDispatcher?.RegisterOnBackInvokedCallback(0, _backCallback);
        }
    }

    /// <summary>SingleTask reuse path (deep link or launcher onto a live shell): hand the import message to the page
    /// that's already loaded as a DOM event — the document-start injection only exists on cold starts.</summary>
    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        Intent = intent;
        var toast = intent?.GetStringExtra(ExtraStartupToast);
        if (toast is null)
        {
            return;
        }

        intent.PutExtra(ExtraStartupToast, (string?)null);
        RunOnUiThread(() => _web.EvaluateJavascript(ShellMessageScript(toast), null));
    }

    /// <summary>#105: the page owns timers (log polling, the clock, animations) — backgrounded, the shell must
    /// stop them, not let a hidden WebView pump JS on the battery. OnPause/OnResume tell Chromium to freeze and
    /// thaw JS timers and drawing; the lifecycle guarantees OnPause only runs once OnCreate has completed, so
    /// _web is live here (the other overrides rely on the same).</summary>
    protected override void OnPause()
    {
        _web.OnPause();
        base.OnPause();
    }

    /// <summary>…and thaw them on return (see <see cref="OnPause"/>).</summary>
    protected override void OnResume()
    {
        base.OnResume();
        _web.OnResume();
    }

    /// <summary>#105 A-5: two things survive here for a process death (all routine config churn is declared
    /// handled, so this bundle mostly rides kills): the WebView's own native state (best-effort form data —
    /// a low-memory kill may drop it, accepted) and the URL with the tab hash, which OnCreate replays when
    /// the native restore comes back empty.</summary>
    protected override void OnSaveInstanceState(Bundle outState)
    {
        base.OnSaveInstanceState(outState);
        _web.SaveState(outState);
        outState.PutString(LastUrlKey, _web.Url ?? ApiDispatcher.Origin);
    }

    /// <summary>The DOM channel into a live page; detail shape ({ message, refreshProfiles }) matches App.tsx's listener —
    /// an import done while the shell runs changed profiles.json natively, so the page must refetch its profiles.</summary>
    private static string ShellMessageScript(string message)
    {
        var detail = System.Text.Json.JsonSerializer.Serialize(new { message, refreshProfiles = true });
        return $"window.dispatchEvent(new CustomEvent(\"idnet-shell-message\",{{detail:{detail}}}))";
    }

    /// <summary>Toast-only sibling of <see cref="ShellMessageScript"/>: the same DOM channel with refreshProfiles:false,
    /// which trips App.tsx's refetch gate — a finished save changed no page data, so the page must not round-trip its
    /// profiles for it (the import path above genuinely did).</summary>
    private static string ShellToastScript(string message)
    {
        var detail = System.Text.Json.JsonSerializer.Serialize(new { message, refreshProfiles = false });
        return $"window.dispatchEvent(new CustomEvent(\"idnet-shell-message\",{{detail:{detail}}}))";
    }

    /// <summary>The system back gesture walks the page history first (desktop-browser behaviour: sub-page → main),
    /// and only exits when there's nowhere left to go back to — and even then never over unsaved edits in silence
    /// (#105 A-6): <see cref="ConfirmLeaveThenFinish"/> asks the page first. Shared by both back paths: the
    /// deprecated OnBackPressed (API &lt; 33) and BackCallback (33+, predictive back).</summary>
    private void HandleBack()
    {
        if (_web.CanGoBack())
        {
            _web.GoBack(); // tab-to-tab hops never lose drafts: they live in the SPA store, not per page
            return;
        }
        ConfirmLeaveThenFinish();
    }

    /// <summary>The JS round-trip behind the guard — wired to the SPA's ONE unsaved-changes guard: dispatching a
    /// cancelable beforeunload is exactly what <c>UnsavedDot</c> listens to (its test helper asserts with the same
    /// expression), so a dirty draft prevents it and dispatchEvent answers false; the second half catches an
    /// open modal ([role="dialog"]) — leaving past either must ask, never silently drop them. A hung page must
    /// not trap Back: the answer falls through as clean after <see cref="BackGuardTimeoutMs"/>.</summary>
    private const int BackGuardTimeoutMs = 1_000; // spec default ~1 s then proceed
    private const string DirtyCheckScript = "window.dispatchEvent(new Event(\"beforeunload\",{cancelable:true}))===false||document.querySelector('[role=\"dialog\"]')!==null";

    private void ConfirmLeaveThenFinish()
    {
        var answered = 0; // first answer wins — JS round-trip or timeout
        void Answer(string jsResult)
        {
            if (Interlocked.Exchange(ref answered, 1) != 0)
            {
                return;
            }

            RunOnUiThread(() => LeaveOrAsk(jsResult));
        }
        try
        {
            _web.EvaluateJavascript(DirtyCheckScript, new JsStringCallback(Answer));
        }
        catch (Exception ex)
        {
            Android.Util.Log.Info(ApiDispatcher.LogTag, $"~ back guard: page unreachable ({ex.GetType().Name}) — nothing to lose");
            Answer("false");
            return;
        }
        _ = Task.Run(async () =>
        {
            await Task.Delay(BackGuardTimeoutMs).ConfigureAwait(false);
            Answer("false"); // the fallback the spec demands: ~1 s and a hung page still lets Back through
        });
    }

    /// <summary>The guard's verdict: clean → finish; dirty/modal → one themed ask (Stay keeps the shell; Back is
    /// never swallowed — the dialog answers the exit the gesture started).</summary>
    private void LeaveOrAsk(string dirtyJson)
    {
        if (IsFinishing || IsDestroyed)
        {
            return;
        }

        if (dirtyJson != "true")
        {
            Finish();
            return;
        }
#pragma warning disable CS8602 // Mono.Android annotates every AlertDialog.Builder fluent method as maybe-null; they never are
        new Android.App.AlertDialog.Builder(this)
            .SetTitle("leave idnet?")
            .SetMessage("There are unsaved changes or an open dialog.")
            .SetNegativeButton("stay", static (_, _) => { }) // dismiss; the shell stays
            .SetPositiveButton("leave", (s, e) => Finish())   // cancel/back-outside never reaches a button — only Leave finishes
            .SetCancelable(true)
            .Show();
#pragma warning restore CS8602
    }

    /// <summary>One-shot JS value callback (evaluateJavascript hands primitives over as strings).</summary>
    sealed class JsStringCallback(Action<string> onValue) : Java.Lang.Object, Android.Webkit.IValueCallback
    {
        public void OnReceiveValue(Java.Lang.Object? value) => onValue(value?.ToString() ?? "false");
    }

    /// <summary>Predictive-back path (API 33+, manifest enableOnBackInvokedCallback): the gesture animation runs,
    /// and the decision lands on OnBackInvoked — same HandleBack as the legacy path. The started/cancelled legs
    /// need no shell action (nothing to preview or roll back).</summary>
    sealed class BackCallback(MainActivity owner) : Java.Lang.Object, Android.Window.IOnBackInvokedCallback
    {
        public void OnBackStarted() { }
        public void OnBackCancelled() { }
        public void OnBackInvoked() => owner.HandleBack();
    }

    /// <summary>Legacy back path (API &lt; 33, or predictive back absent): the same <see cref="HandleBack"/> the
    /// dispatcher callback uses — one behaviour on every version.</summary>
    public override void OnBackPressed() => HandleBack();

    /// <summary>Shell going away (task swipe, finish, a config change we did NOT declare): tear it down HERE rather than
    /// letting Android reclaim the WebView behind our back (plan #2 V2). Order matters — close every bridge session
    /// first so no pump posts into a dying view; cancel an in-flight consent so its TCS can't hang a dead activity;
    /// then stop loading, detach from the hierarchy and destroy. The log line is the scenario tasks' teardown marker.</summary>
    protected override void OnDestroy()
    {
        Android.Util.Log.Info(ApiDispatcher.LogTag, "shell destroy: closing bridge sessions, tearing down the webview");
        if (_backCallback is not null && OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            OnBackInvokedDispatcher?.UnregisterOnBackInvokedCallback(_backCallback); // paired with the OnCreate registration
        }

        EventBridge.CloseAll(_web);
        Complete(Volatile.Read(ref _consentTcs), granted: false, "shell destroyed before an answer");
        // #99: a save waiting on its SAF dialog can never be answered from here (no activity to receive the result) —
        // drop the payload so up to 256 MiB of bytes does not outlive the shell through the static CommitHook root.
        lock (SaveGate) { _saveBytes = null; _saveName = null; _saveMime = null; }
        _web.StopLoading();
        _shell.RemoveView(_web);
        GC.KeepAlive(_interceptor);  // peers stay rooted through the last native dispatch Destroy() may flush
        GC.KeepAlive(_consoleToLogcat);
        GC.KeepAlive(_saveFallback);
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
        _web.SetDownloadListener(null); // …and the same for the #99 download listener before Destroy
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
        var bg = ShellBackground(config);
        _shell.SetBackgroundColor(bg);
        _web.SetBackgroundColor(bg); // #105 A-1: UiMode is declared handled, so a dark/light flip comes HERE — the WebView must follow or it keeps the old palette's colour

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

    /// <summary>The shell/page background for the active scheme — the single C# source of the pair the res
    /// colors carry as @color/shell_bg (#105 A-1: windowBackground paints the window from its first frame,
    /// this paints the WebView and the bar strips; all must agree or a dark-theme cold start flashes white/grey
    /// under the page until the SPA paints).</summary>
    private static Android.Graphics.Color ShellBackground(Configuration? config)
    {
        var night = config is not null && (config.UiMode & UiMode.NightMask) == UiMode.NightYes;
        return Android.Graphics.Color.ParseColor(night ? "#101418" : "#f4f6f8");
    }

    // ─────────────────────────── load/render-death fallback (#105 A-3) ───────────────────────────

    /// <summary>Raises the retry card. Runs on the UI thread (the WebViewClient hops there); colours follow the
    /// active scheme so the card is a themed surface, not a black hole over the shell.</summary>
    private void ShowLoadFallback(string message)
    {
        RunOnUiThread(() =>
        {
            var config = Resources?.Configuration;
            var night = config is not null && (config.UiMode & UiMode.NightMask) == UiMode.NightYes;
            _fallback.SetBackgroundColor(ShellBackground(config));
            _fallbackText.SetTextColor(night ? Android.Graphics.Color.White : Android.Graphics.Color.Black);
            _fallbackText.Text = message;
            _fallback.Visibility = ViewStates.Visible;
        });
    }

    /// <summary>Lowers the card — a main frame committed, so whatever the shell is showing, it is the page.</summary>
    private void HideLoadFallback() => RunOnUiThread(() => _fallback.Visibility = ViewStates.Gone);

    /// <summary>The card's button: reload the URL the shell believes it is on (the failed load's target, or the
    /// committed page's) — origin + tab hash included, so the retry lands where the user was, not on #/connection.</summary>
    private void RetryLoad()
    {
        HideLoadFallback();
        var url = _web.Url;
        _web.LoadUrl(string.IsNullOrEmpty(url) || url == "about:blank" ? ApiDispatcher.Origin : url);
    }

    /// <summary>Renderer death (crash or system reclaim) leaves a dead WebView — Android's contract is remove it,
    /// destroy it, build a new one. Teardown mirrors <see cref="OnDestroy"/>'s proven order (bridge sessions
    /// first, then the plan #2 V1/V2 rooting and wrapper-deregistration dance) for the DYING view only; the
    /// fresh view re-registers fresh peers through <see cref="CreateWebView"/>.</summary>
    private void RebuildAfterRenderDeath()
    {
        var dying = _web;
        var dyingInterceptor = _interceptor;
        var dyingConsole = _consoleToLogcat;
        var dyingSave = _saveFallback;
        EventBridge.CloseAll(dying);
        dying.StopLoading();
        _shell.RemoveView(dying);
        _web = CreateWebView();
        _shell.AddView(_web, 0, new Android.Widget.FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        ApplyBarScheme(Resources?.Configuration); // re-paint the new WebView + bars for the current scheme (also safe post-SetContentView)
        GC.KeepAlive(dyingInterceptor); // peers stay rooted through the last native dispatch Destroy() may flush
        GC.KeepAlive(dyingConsole);
        GC.KeepAlive(dyingSave);
        dying.SetWebViewClient(null!); // null! = the binding lies: null IS the documented deregistration (same call as OnDestroy)
        dying.SetWebChromeClient(null);
        dying.SetDownloadListener(null);
        dying.Destroy();
        HideLoadFallback();
        _web.LoadUrl(ApiDispatcher.Origin);
        Android.Util.Log.Info(ApiDispatcher.LogTag, "shell: webview rebuilt after render death");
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
            if (_consentTcs is not null)
            {
                return false;   // one consent at a time; the page serialises connects anyway
            }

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
        if (pending is null)
        {
            return;
        }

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
        if (requestCode == RequestCodePrepare)
        {
            Complete(Volatile.Read(ref _consentTcs), resultCode == Result.Ok, resultCode == Result.Ok ? "accepted in the system dialog" : "denied in the system dialog");
            return;
        }
        if (requestCode == RequestCodeSave)
        {
            FinishPendingSave(resultCode, data);
        }
    }

    /// <summary>Closes the in-flight consent exactly once (first answer wins — dialog, denial or deadline).</summary>
    private void Complete(TaskCompletionSource<bool>? tcs, bool granted, string outcome)
    {
        if (tcs is null)
        {
            return;
        }

        lock (ConsentGate)
        {
            if (!ReferenceEquals(_consentTcs, tcs))
            {
                return; // a stale answer for an already-finished request
            }

            _consentTcs = null;
            _consentDeadline?.Cancel();
            _consentDeadline = null;
        }
        Android.Util.Log.Info(ApiDispatcher.LogTag, $"consent: {outcome}");
        tcs.TrySetResult(granted);
    }

    // ─────────────────────────── download save target (#99) ───────────────────────────

    private const int RequestCodeSave = 43; // 42 is the VPN consent code

    /// <summary>The #99 save target — <see cref="DownloadBridge.CommitHook"/>, also called by the plain-URL fallback.
    /// Arrives on a WebView/Task.Run thread (the commit dispatch is fire-and-forget precisely so an interceptor thread
    /// never waits on a user over a dialog), so the only thing done inline is stashing the payload under
    /// <see cref="SaveGate"/> and hopping to the UI thread. The page's exports are user-clicked and effectively serial,
    /// so a second concurrent save is a bug to log, not a queue to build.</summary>
    private Task SaveViaSafAsync(string name, string mime, byte[] bytes)
    {
        lock (SaveGate)
        {
            if (_saveBytes is not null)
            {
                Android.Util.Log.Info(ApiDispatcher.LogTag, $"! download: {name} dropped — finish the current save first");
                return Task.CompletedTask;
            }
            _saveBytes = bytes;
            _saveName = name;
            _saveMime = string.IsNullOrWhiteSpace(mime) ? DownloadBridge.DefaultMime : mime; // SAF refuses a type-less create
        }
        RunOnUiThread(RunSaveDialog);
        return Task.CompletedTask; // the dialog's answer (OnActivityResult, code 43) is the whole continuation
    }

    /// <summary>UI thread: open the SAF create-document chooser with the page's name pre-filled and its mime as the
    /// filter. SAF every save (the #99 open-question resolution — an explicit destination each time, remember-last
    /// later); it grants this app URI permission on the chosen document, so the manifest needs no new permission.</summary>
    private void RunSaveDialog()
    {
        string name, mime;
        lock (SaveGate)
        {
            if (_saveBytes is null)
            {
                return; // payload dropped between the hook and this dispatch (shell torn down)
            }
            name = _saveName!;
            mime = _saveMime!;
        }
        try
        {
            StartActivityForResult(new Intent(Intent.ActionCreateDocument).SetType(mime).PutExtra(Intent.ExtraTitle, name), RequestCodeSave);
        }
        catch (Exception ex)
        {
            // No chooser (dying activity, no SAF app on the device): the payload can never land — drop it now.
            DropPendingSave($"save dialog failed to open: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>The chooser's answer. Cancel drops the pending payload with one log line and no toast — the user said
    /// no, silence is the contract. Ok claims the payload (fields nulled first, so a late second answer or a teardown
    /// finds nothing) and moves the bytes off the UI thread: a SAF provider can sit on an SD card or a cloud sync, and
    /// blocking the UI through it is exactly the ANR the 5 000-line export criterion is about.</summary>
    private void FinishPendingSave(Result resultCode, Intent? data)
    {
        byte[]? bytes;
        string? name;
        lock (SaveGate)
        {
            bytes = _saveBytes;
            name = _saveName;
            _saveBytes = null;
            _saveName = null;
            _saveMime = null;
        }
        if (bytes is null || name is null)
        {
            return; // payload already dropped (teardown raced the dialog)
        }
        if (resultCode != Result.Ok)
        {
            Android.Util.Log.Info(ApiDispatcher.LogTag, $"~ download: {name} discarded — save dialog cancelled");
            return;
        }
        var uri = data?.Data;
        if (uri is null)
        {
            Android.Util.Log.Info(ApiDispatcher.LogTag, $"! download: {name} discarded — chooser answered Ok without a uri");
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                using var stream = ContentResolver?.OpenOutputStream(uri); // default "wt": truncate, so an overwrite leaves no stale tail
                if (stream is null)
                {
                    Android.Util.Log.Info(ApiDispatcher.LogTag, $"! download: {name} discarded — provider refused the output stream");
                    return;
                }
                await stream.WriteAsync(bytes).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Android.Util.Log.Info(ApiDispatcher.LogTag, $"!! download: saving {name} failed — {ex.GetType().Name}: {ex.Message}");
                return;
            }
            // The toast names the destination the user just picked: LastPathSegment decodes to the file path on the
            // usual providers, the raw uri is the honest summary where it does not.
            var where = Android.Net.Uri.Decode(uri.LastPathSegment) ?? uri.ToString();
            RunOnUiThread(() => ToastOnPage($"saved {name} → {where}"));
        });
    }

    /// <summary>Drops a pending payload with one log line — the failure paths that leave no dialog to answer.</summary>
    private void DropPendingSave(string reason)
    {
        string? name;
        lock (SaveGate)
        {
            name = _saveName;
            _saveBytes = null;
            _saveName = null;
            _saveMime = null;
        }
        Android.Util.Log.Info(ApiDispatcher.LogTag, $"! download: {name ?? "save"} dropped — {reason}");
    }

    /// <summary>Toast over the page channel (App.tsx's toast component renders it; a native toast would ignore the
    /// shell theme and sit under system dialogs). Safe off the UI thread and on a dying shell: the file is already on
    /// disk, so a lost toast is a log line, never an exception.</summary>
    private void ToastOnPage(string message)
    {
        if (IsFinishing || IsDestroyed)
        {
            return;
        }
        try
        {
            _web.EvaluateJavascript(ShellToastScript(message), null);
        }
        catch (Exception ex)
        {
            Android.Util.Log.Info(ApiDispatcher.LogTag, $"download: save toast lost — {ex.GetType().Name}");
        }
    }

    /// <summary>Host of the shell. Intercepts every request made from <see cref="ApiDispatcher.Origin"/> and serves it
    /// from the in-process API registry; there is deliberately no localhost server on Android.
    /// <para>#105 A-3: also the shell's death sentinels — a failed main-frame load and a gone renderer raise the
    /// retry card instead of leaving a dead white WebView. The plan #2 V1 contract rules every override here:
    /// NOTHING may throw back into Chromium (an exception leaving a client wrapper is a tombstone), so each body
    /// is a swallow-everything logged hop to the UI thread.</para></summary>
    sealed class Interceptor(MainActivity owner) : WebViewClient
    {
        public override WebResourceResponse? ShouldInterceptRequest(WebView? view, IWebResourceRequest request)
            => ApiDispatcher.Handle(view!, request);

        [Obsolete("deprecated")]
        public override WebResourceResponse? ShouldInterceptRequest(WebView? view, string? url)
            => ApiDispatcher.Handle(view!, new SimpleRequest(url ?? ApiDispatcher.Origin));

        /// <summary>A main-frame load that never committed (airplane-mode launch, dead interception, refused
        /// navigation) — the user would stare at a blank WebView forever. Sub-resource errors stay silent: one
        /// failed favicon must not blank a live page.</summary>
        public override void OnReceivedError(WebView? view, IWebResourceRequest? request, WebResourceError? error)
        {
            try
            {
                if (request?.IsForMainFrame != true)
                {
                    return;
                }

                Android.Util.Log.Info(ApiDispatcher.LogTag, $"!! load error {error?.ErrorCode} {error?.Description} — {request.Url}");
                owner.ShowLoadFallback("the page failed to load\ncheck the connection and retry");
            }
            catch (Exception ex)
            {
                Android.Util.Log.Info(ApiDispatcher.LogTag, $"~ load-error report lost ({ex.GetType().Name})");
            }
        }

        /// <summary>The renderer died (crash or the system reclaimed it) — the WebView can never paint again,
        /// so answer for the process (return true) and rebuild the view. False here would take the whole app down
        /// with the renderer.</summary>
        public override bool OnRenderProcessGone(WebView? view, RenderProcessGoneDetail? detail)
        {
            try
            {
                Android.Util.Log.Info(ApiDispatcher.LogTag, $"!! renderer gone (crash={detail?.DidCrash()}) — rebuilding the webview");
                owner.RunOnUiThread(owner.RebuildAfterRenderDeath);
            }
            catch (Exception ex)
            {
                Android.Util.Log.Info(ApiDispatcher.LogTag, $"~ render-death rebuild lost ({ex.GetType().Name})");
            }
            return true;
        }

        /// <summary>A frame committed → the page owns the screen again; a raised retry card comes down (it would
        /// otherwise outlive a load error that a later navigation recovered from).</summary>
        public override void OnPageFinished(WebView? view, string? url)
        {
            try
            {
                owner.HideLoadFallback();
            }
            catch (Exception ex)
            {
                Android.Util.Log.Info(ApiDispatcher.LogTag, $"~ fallback dismiss lost ({ex.GetType().Name})");
            }
        }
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
            {
                Android.Util.Log.Info(ApiDispatcher.LogTag, $"[page] {consoleMessage.Message()}");
            }

            return true;
        }
    }

    /// <summary>#99 fallback for downloads the blob bridge never sees: plain http(s) links Chromium won't navigate to
    /// are handed to the DownloadListener instead of reaching the interceptor. Nothing may block or throw back into
    /// Chromium here (the same V1 lifetime rule as <see cref="Interceptor"/>), so the callback only hops to a pool
    /// thread: bounded GET → guessed filename → the very same SAF save target the blob path uses. No in-SPA caller
    /// today (every export is a blob); the spec asked for the fallback anyway.</summary>
    sealed class SaveFallback(Func<string, string, byte[], Task> save) : Java.Lang.Object(), IDownloadListener
    {
        // Shared client across saves (connection pool); the per-request ResponseHeadersRead is what keeps an unknown-size
        // body from being buffered whole before the cap check. Default 100 s timeout bounds a stalled download.
        private static readonly HttpClient Http = new();

        public void OnDownloadStart(string? url, string? userAgent, string? contentDisposition, string? mimeType, long contentLength)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await FetchAndSaveAsync(url, contentDisposition, mimeType).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Swallowed by contract: an exception leaving a client wrapper marshals into Chromium mid-download
                    // (the tombstone class plan #2 documented), and there is no user-facing retry either way.
                    Android.Util.Log.Info(ApiDispatcher.LogTag, $"!! download: fallback {url} failed — {ex.GetType().Name}: {ex.Message}");
                }
            });
        }

        private async Task FetchAndSaveAsync(string? url, string? contentDisposition, string? mimeType)
        {
            // Only fetchable schemes; blob:/data:/filesystem: never arrive here (the blob bridge owns those paths).
            if (!Uri.TryCreate(url, UriKind.Absolute, out var target)
                || (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps))
            {
                Android.Util.Log.Info(ApiDispatcher.LogTag, $"~ download: fallback skipped unfetchable url: {url}");
                return;
            }
            using var resp = await Http.GetAsync(target, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode(); // non-2xx lands in OnDownloadStart's catch, status code in its message
            const long cap = DownloadBridge.DefaultMaxTotalBytes; // same memory ceiling as the blob bridge — bounded either way
            if (resp.Content.Headers.ContentLength is long declared && declared > cap)
            {
                Android.Util.Log.Info(ApiDispatcher.LogTag, $"! download: fallback {url} declares {declared} B over the {cap} B cap — dropped");
                return;
            }
            using var ms = new MemoryStream();
            await using var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
            var buf = new byte[81920];
            int n;
            while ((n = await src.ReadAsync(buf).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + n > cap) // lying Content-Length (or none): the counted copy is the real cap
                {
                    Android.Util.Log.Info(ApiDispatcher.LogTag, $"! download: fallback {url} passed the {cap} B cap — dropped");
                    return;
                }
                ms.Write(buf, 0, n);
            }
            // UrlUtil names it from Content-Disposition/URL exactly as Chromium's own downloader would; the save target
            // only ever uses it as the SAF dialog title, where the user still picks the real destination.
            var name = URLUtil.GuessFileName(url, contentDisposition, mimeType);
            await save(string.IsNullOrWhiteSpace(name) ? DownloadBridge.DefaultFileName : name,
                       string.IsNullOrWhiteSpace(mimeType) ? DownloadBridge.DefaultMime : mimeType,
                       ms.ToArray()).ConfigureAwait(false);
        }
    }
}
