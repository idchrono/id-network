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
    private static readonly object SaveGate = new();
    private byte[]? _saveBytes;   // guarded by SaveGate: the #99 payload waiting on the SAF dialog; null = no save in flight.
    private string? _saveName;    // …and its identity: name rides the chooser title + the saved-toast, mime filters the chooser.
    private string? _saveMime;    // No TCS: nobody awaits across the dialog — OnActivityResult is the whole continuation.
    private WebView _web = null!;
    private Interceptor _interceptor = null!;      // rooted peers (plan #2 V1): Java-side registrations must never outlive their Mono bridge peer
    private ConsoleToLogcat _consoleToLogcat = null!; // …so both live in fields for exactly as long as the WebView holds them
    private SaveFallback _saveFallback = null!;    // …same V1 rule for the #99 download listener (SetDownloadListener below)
    private Android.Widget.FrameLayout _shell = null!;    // the content view: holds _web, padded by the window insets

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        AppHost.Init(this); // shared stores + THE DesktopApp on the shared AndroidPlatform (task 06/07 host bootstrap)
        var startupToast = Intent?.GetStringExtra(ExtraStartupToast);
        if (startupToast is not null) Intent?.PutExtra(ExtraStartupToast, (string?)null); // one-shot: an activity recreation must not replay the toast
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

        _web = new WebView(this);
        _web.Settings!.JavaScriptEnabled = true;  // the SPA needs JS; every response still comes from interception only
        _web.Settings.DomStorageEnabled = true;   // localStorage exists for parity even though native mode keeps no token
        _consoleToLogcat = new ConsoleToLogcat();   // rooted in fields — see V1 note on the declarations above
        _interceptor = new Interceptor();
        _web.SetWebChromeClient(_consoleToLogcat);
        _web.SetWebViewClient(_interceptor);
        _saveFallback = new SaveFallback(SaveViaSafAsync);
        _web.SetDownloadListener(_saveFallback); // #99: plain http(s) downloads never reach ShouldInterceptRequest — Chromium routes them here (V1 rooting: field + KeepAlive, like the peers above)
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

    /// <summary>Toast-only sibling of <see cref="ShellMessageScript"/>: the same DOM channel with refreshProfiles:false,
    /// which trips App.tsx's refetch gate — a finished save changed no page data, so the page must not round-trip its
    /// profiles for it (the import path above genuinely did).</summary>
    private static string ShellToastScript(string message)
    {
        var detail = System.Text.Json.JsonSerializer.Serialize(new { message, refreshProfiles = false });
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
