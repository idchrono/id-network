using Android.App;
using Android.Content;
using IdNet.Core.Coordination;
using Android.OS;
using Android.Widget;

namespace IdNet.Client.Droid;

/// <summary>The landing target of the join page's "Open in idnet app" button (plan join-links): the browser fires
/// <c>idnet://join?url=&lt;…/join/&lt;token&gt;/config&gt;</c>, this near-transparent activity fetches the config
/// (the fetch consumes the one-time token), imports it as a profile (made active), and hands the user back to the
/// main screen to press Connect. Every outcome — imported, expired/used, offline — ends in a toast + main screen,
/// so the user is never left staring at a blank app.
///
/// The activity is <c>exported</c> (browsers are other apps) and <c>NoHistory</c> (it must never be re-entered by
/// back — re-entering would try to burn the already-consumed link again).</summary>
[Activity(NoHistory = true, Exported = true, Theme = "@android:style/Theme.Translucent.NoTitleBar")]
[IntentFilter(new[] { Intent.ActionView }, Categories = new[] { Intent.CategoryDefault, Intent.CategoryBrowsable },
    DataScheme = "idnet", DataHost = "join")]
public sealed class JoinActivity : Activity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        var label = new TextView(this)
        {
            Text = "importing profile…",
            TextSize = 18f,
            Gravity = Android.Views.GravityFlags.Center,
        };
        SetContentView(label, new Android.Views.ViewGroup.LayoutParams(
            Android.Views.ViewGroup.LayoutParams.MatchParent, Android.Views.ViewGroup.LayoutParams.MatchParent));

        // The url may arrive two ways: idnet://join?url=<…> (the join page builds this) or a raw http(s) config/join
        // url used as the intent data (e.g. an "open with app" from a link preview).
        var url = ConfigUrlFrom(Intent?.Data);
        if (url is null) { FinishWithError("no join link in the incoming intent — open it from the server web ui"); return; }

        // The fetch is network-bound: keep the UI thread free. Import goes through DesktopApp now (task 07): profiles are
        // the shared JSON store after migration, and Engine resolves a hostname server at connect time — the old import-time
        // A-record fix exists because the pre-Engine phone dialed IPv4 literals only.
        _ = Task.Run(async () =>
        {
            try
            {
                var app = AppHost.Init(this);
                var profile = await app.ImportFromUrlAsync(url); // burns the one-time token; re-import of the same device updates in place and activates it
                RunOnUiThread(() =>
                {
                    AppLog.Info($"deep link: imported '{profile.Name}'");
                    // The shell IS the main screen now — land there on Connection with the success shown by the SPA itself
                    // (a native Toast would sit over a freshly loading WebView and could be missed mid-load).
                    FinishWithMain(toast: $"profile '{profile.Name}' imported — press Connect");
                });
            }
            catch (Exception ex)
            {
                RunOnUiThread(() => FinishWithError(ex.Message));
            }
        });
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
        Toast.MakeText(this, message, ToastLength.Long)?.Show();
        FinishWithMain();
    }
}
