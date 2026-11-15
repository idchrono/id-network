using Android.App;
using Android.Content;
using IdNet.Core.Coordination;
using Android.OS;
using Android.Widget;

namespace IdNet.Client.Droid;

/// <summary>The landing target of the join page's "Open in idnet app" button (plan join-links): the browser fires
/// <c>idnet://join?url=&lt;…/join/&lt;token&gt;/config&gt;</c>, this activity fetches the config (the fetch consumes
/// the one-time token), imports it as a profile (made active), and hands the user back to the main screen to press
/// Connect. Every outcome — imported, expired/used, offline, cancelled — ends in a toast + a screen, so the user is
/// never left staring at a blank app.
///
/// #106 (phone polish audit): the old overlay was a bare TextView on Theme.Translucent — white text floating over the
/// browser page, unreadable, with no progress affordance, an unbounded wait and the raw exception text in the failure
/// toast. Now it is a device-themed AlertDialog (its own scrim + day/night palette resolve with the system, no new
/// resources): an indeterminate spinner while the fetch runs, a bounded wait (<see cref="ImportBudget"/>), a stable-
/// prefix error mapping in the connectErrors.ts spirit (known sentences become friendlier lines, unknown ones keep the
/// server's own readable text — a raw exception never ships to a toast), and Back cancels the in-flight import: the
/// token burns only on a successful /config response, so the link survives and "tap it again" is the honest retry.
///
/// The activity stays <c>exported</c> (browsers are other apps) and <c>NoHistory</c> (it must never be re-entered by
/// back — re-entering would try to burn the already-consumed link again); the translucent activity theme stays so the
/// browser page shows behind the dialog's scrim instead of a blank shell.
///
/// #211 adds a confirmation dialog BEFORE the first request: the fetch consumes the one-time token, and any web page
/// can fire the deep link, so the user confirms the named target host first — Cancel/Back finishes with zero requests
/// sent. The wording and host extraction are the Android-free <see cref="JoinConfirm"/> (unit-tested in IdNet.Tests).</summary>
[Activity(NoHistory = true, Exported = true, Theme = "@android:style/Theme.Translucent.NoTitleBar")]
[IntentFilter(new[] { Intent.ActionView }, Categories = new[] { Intent.CategoryDefault, Intent.CategoryBrowsable },
    DataScheme = "idnet", DataHost = "join")]
public sealed class JoinActivity : Activity
{
    /// <summary>Bounded wait for the config fetch (#106): ClientConfig.FetchAsync's own budget is 20 s; the visible
    /// promise here is tighter so the user gets the readable "did not answer" line before they start doubting the app.</summary>
    private static readonly TimeSpan ImportBudget = TimeSpan.FromSeconds(15);

    private const string TimeoutLine = "server did not answer in time — check the connection and tap the link again";

    private readonly CancellationTokenSource _cts = new();
    private AlertDialog? _confirm; // #211: the pre-fetch confirmation, dismissed by Join/Cancel — never leaked
    private AlertDialog? _overlay;
    private volatile bool _cancelled; // Back/cancel: the catch below must not double-report a walk-away the user chose
    private volatile bool _done; // the fetch outcome has been produced (success OR failure) — Back from here on is plain navigation, not a cancel

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        // The url may arrive two ways: idnet://join?url=<…> (the join page builds this) or a raw http(s) config/join
        // url used as the intent data (e.g. an "open with app" from a link preview).
        var url = ConfigUrlFrom(Intent?.Data);
        if (url is null) { FinishWithError("no join link in the incoming intent — open it from the server web ui"); return; } // the line below logs it

        ShowConfirm(url); // #211: name the target and get a yes BEFORE any request — the fetch below burns the one-time token
    }

    /// <summary>#211: the confirmation before the network. Any web page can fire this deep link and the fetch consumes the
    /// one-time token, so the dialog names the exact target host (<see cref="JoinConfirm"/>) first; Cancel or Back finishes
    /// without sending anything and the link stays redeemable — exactly like cancelling mid-import, only earlier.</summary>
    private void ShowConfirm(string url)
    {
        var dlg = new AlertDialog.Builder(this, Android.Resource.Style.ThemeDeviceDefaultDialogAlert)
            .SetTitle("join a network?")!
            .SetMessage(JoinConfirm.Body(url))!
            .SetPositiveButton("Join", (_, _) => StartImport(url))! // the button dismisses the dialog, then the import begins
            .SetNegativeButton("Cancel", (_, _) => Finish())! // quiet finish — nothing was requested, nothing to apologize about
            .SetCancelable(true)!
            .SetOnCancelListener(new CancelToImport(Finish))! // Back over the confirmation is the same cancel path
            .Create()!;
        dlg.SetCanceledOnTouchOutside(false); // touches through the scrim must not read as an answer either way
        dlg.Show();
        _confirm = dlg;
    }

    private void StartImport(string url)
    {
        _confirm = null; // Join dismissed the confirmation (default button behavior)

        ShowOverlay();
        _cts.CancelAfter(ImportBudget); // the bounded wait starts with the fetch (#106); Cancel() on any earlier outcome wins

        // The fetch is network-bound: keep the UI thread free. Import goes through DesktopApp: profiles live in
        // the shared JSON store, and Engine resolves a hostname server at connect time.
        _ = Task.Run(async () =>
        {
            try
            {
                var app = AppHost.Init(this);
                var profile = await app.ImportFromUrlAsync(url, _cts.Token); // burns the one-time token; re-import of the same device updates in place and activates it
                _done = true;
                RunOnUiThread(() =>
                {
                    if (_cancelled || IsFinishing || IsDestroyed) return; // the user already left with their own toast
                    CloseOverlay();
                    AppLog.Info($"deep link: imported '{profile.Name}'");
                    // The shell IS the main screen now — land there on Connection with the success shown by the SPA itself
                    // (a native Toast would sit over a freshly loading WebView and could be missed mid-load).
                    FinishWithMain(toast: $"profile '{profile.Name}' imported — press Connect");
                });
            }
            catch (Exception ex)
            {
                _done = true;
                AppLog.Error($"deep link import failed: {ex.GetType().Name}: {ex.Message}"); // full detail stays in the log…
                RunOnUiThread(() =>
                {
                    if (_cancelled) return; // CancelImport already said "cancelled — the link was not used"
                    FinishWithError(ExplainImportError(ex)); // the toast + log get the mapped, human line (#106)
                });
            }
        });
    }

    /// <summary>The themed wait: device AlertDialog (day/night resolves with the system), its dim scrim over the browser
    /// page behind, spinner + message inside. Cancelable — Back / the system cancel gesture is the import's cancel path.</summary>
    private void ShowOverlay()
    {
        var density = Resources!.DisplayMetrics!.Density;
        var pad = (int)(24 * density + 0.5f); // 24 dp
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetGravity(Android.Views.GravityFlags.CenterVertical); // LinearLayout's gravity is a setter method in the binding
        row.SetPadding(pad, pad, pad, pad);
        row.AddView(new ProgressBar(this) { Indeterminate = true });
        var label = new TextView(this) { Text = "importing profile…", TextSize = 16f };
        var labelParams = new LinearLayout.LayoutParams(Android.Views.ViewGroup.LayoutParams.WrapContent, Android.Views.ViewGroup.LayoutParams.WrapContent)
        {
            LeftMargin = (int)(12 * density + 0.5f), // 12 dp — the label never hugs the spinner
        };
        row.AddView(label, labelParams);
        var dlg = new AlertDialog.Builder(this, Android.Resource.Style.ThemeDeviceDefaultDialogAlert)
            .SetView(row)!
            .SetCancelable(true)!
            .SetOnCancelListener(new CancelToImport(CancelImport))! // Back while the dialog is up arrives here
            .Create()!;
        dlg.SetCanceledOnTouchOutside(false); // touches through the scrim must not silently kill the only feedback the user has
        dlg.Show();
        _overlay = dlg;
    }

    protected override void OnDestroy()
    {
        _confirm?.Dismiss(); // #211: a confirmation that never got its answer dies with the activity, silently
        _overlay?.Dismiss(); // never leak the window if the activity dies mid-import
        _cts.Cancel(); // an orphaned fetch would only burn the link on a screen nobody sees
        _cts.Dispose();
        base.OnDestroy();
    }

    /// <summary>Back while the import is in flight: cancel the fetch (the token stays unredeemed — the join link was
    /// never consumed), say so, and finish. The dialog's own cancel gesture funnels here through its OnCancelListener;
    /// this override is the net for the dialog-is-gone edge (API 33+ moved back to OnBackInvokedCallback — a translucent
    /// one-shot activity like this gets there via the dialog, and where it does not, cancelling is the safe default).</summary>
#pragma warning disable CA1422 // OnBackPressed is obsolete on 33+: kept as the fallback cancel path, see summary
    public override void OnBackPressed()
    {
        CancelImport();
        base.OnBackPressed();
    }
#pragma warning restore CA1422

    private void CancelImport()
    {
        if (_cancelled || _done) return; // after the outcome exists, Back is plain navigation — and never claims the link survived
        _cancelled = true;
        _cts.Cancel();
        Toast.MakeText(this, "import cancelled — the join link was not used, tap it again to retry", ToastLength.Long)?.Show();
        Finish(); // the dialog-cancel path has no other navigation: the window is translucent, staying up would strand a blank screen
    }

    private void CloseOverlay()
    {
        _overlay?.SetOnCancelListener(null); // a result path closing the dialog must not read as a user cancel
        _overlay?.Dismiss();
        _overlay = null;
    }

    /// <summary>The dialog cancel gesture → the import's cancel path (the binding takes the listener interface, not a delegate).</summary>
    private sealed class CancelToImport : Java.Lang.Object, Android.Content.IDialogInterfaceOnCancelListener
    {
        private readonly Action _onCancel;
        public CancelToImport(Action onCancel) => _onCancel = onCancel;
        public void OnCancel(Android.Content.IDialogInterface? dialog) => _onCancel();
    }

    /// <summary>Stable-prefix mapping, the web connectErrors.ts idiom: the sentences FetchAsync writes for the known
    /// failures become friendlier lines, unknown-but-readable text (the server's own 4xx explanations) is kept
    /// verbatim, and an empty message falls back to a generic line — never a raw stack trace.</summary>
    private static string ExplainImportError(Exception ex)
    {
        if (ex is System.OperationCanceledException) return TimeoutLine; // reached only via CancelAfter — Back funnels through CancelImport, guarded by _cancelled upstream
        var m = ex.Message ?? "";
        if (m.StartsWith("fetching the config timed out", StringComparison.Ordinal)) return TimeoutLine;
        if (m.StartsWith("join link is expired", StringComparison.Ordinal)) return m; // already the human-readable sentence FetchAsync wrote for a 404
        if (ex is System.Net.Http.HttpRequestException) return "could not reach the server — check the connection and tap the link again";
        return string.IsNullOrWhiteSpace(m) ? "import failed — check the server address and try again" : m;
    }

    private static string? ConfigUrlFrom(Android.Net.Uri? data)
    {
        if (data is null) return null;
        if (data.Scheme is "http" or "https") return data.ToString();
        if (data.Scheme == "idnet")
            return string.IsNullOrWhiteSpace(data.GetQueryParameter("url")) ? null : data.GetQueryParameter("url");
        return null;
    }

    private void FinishWithMain(string? toast = null)
    {
        var intent = new Intent(this, typeof(MainActivity)); // fresh shell instance → loads the SPA at #/connection (the store default)
        if (toast is not null) intent.PutExtra(MainActivity.ExtraStartupToast, toast); // injected into the page's document-start script
        StartActivity(intent);
        Finish();
    }

    private void FinishWithError(string message)
    {
        AppLog.Error($"deep link import failed: {message}");
        CloseOverlay();
        Toast.MakeText(this, message, ToastLength.Long)?.Show();
        FinishWithMain();
    }
}
