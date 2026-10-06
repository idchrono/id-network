using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Widget;

namespace IdNet.Client.Droid;

/// <summary>The log in its own window: live-updating monospace panel with Copy/Clear actions, so the main screen stays a
/// clean profile picker instead of scrolling debug output.</summary>
[Activity(Label = "idnet logs", Theme = "@android:style/Theme.Material.Light.NoActionBar")]
public sealed class LogActivity : Activity
{
    private TextView _panel = null!;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        var col = new LinearLayout(this) { Orientation = Orientation.Vertical };
        col.SetPadding(32, 96, 32, 128); // top padding clears the status bar — buttons under it swallow taps

        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var bCopy = new Button(this) { Text = "Copy logs" }; bCopy.Click += (_, _) => CopyLogs();
        row.AddView(bCopy, Lp(LinearLayout.LayoutParams.WrapContent));
        var bClear = new Button(this) { Text = "Clear log" }; bClear.Click += (_, _) => AppLog.Clear();
        row.AddView(bClear, Lp(LinearLayout.LayoutParams.WrapContent));
        col.AddView(row);

        _panel = new TextView(this) { TextSize = 10f, Typeface = Typeface.Monospace };
        _panel.SetTextIsSelectable(true); // long-press to select fragments too
        var scroll = new ScrollView(this); scroll.AddView(_panel);
        col.AddView(scroll, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, 0) { Weight = 1 });

        SetContentView(col);
        AppLog.Changed += Refresh;
        Refresh();
    }

    private void CopyLogs()
    {
        var clip = (global::Android.Content.ClipboardManager?)GetSystemService(ClipboardService); // ClipboardService constant from Context; Text.* variants are the legacy ones
        if (clip is null) return;
        clip.PrimaryClip = global::Android.Content.ClipData.NewPlainText("idnet logs", AppLog.Snapshot());
        Toast.MakeText(this, $"copied {AppLog.LineCount} lines", ToastLength.Short)?.Show();
    }

    private void Refresh() => RunOnUiThread(() => _panel.Text = AppLog.Snapshot()); // newest line last: scroll the page down to see it

    protected override void OnDestroy()
    {
        AppLog.Changed -= Refresh;
        base.OnDestroy();
    }

    private static LinearLayout.LayoutParams Lp(int width) => new(width, LinearLayout.LayoutParams.WrapContent);
}
