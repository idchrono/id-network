using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Text.Style;
using Android.Widget;
using IdNet.Core.Logging;

namespace IdNet.Client.Droid;

/// <summary>The log in its own window: live-updating monospace panel with Copy/Clear actions, so the main screen stays a
/// clean profile picker instead of scrolling debug output. Each line shows its level: a one-letter marker column (D/I/W/E) plus a
/// colour — debug dimmed grey, warn amber, error red, info the default text colour. Copy keeps the unmarked legacy lines.</summary>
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

    private void Refresh() => RunOnUiThread(() => _panel.TextFormatted = Render(AppLog.LeveledLines())); // newest line last: scroll the page down to see it

    /// <summary>`<marker> <HH:mm:ss.fff message>` per line, coloured by level (the span covers the whole line, marker included).</summary>
    private static SpannableStringBuilder Render(IReadOnlyList<(LogLevel Level, string Text)> lines)
    {
        var sb = new SpannableStringBuilder();
        var length = 0; // UTF-16 length so far == the Java char index the spans use
        foreach (var (level, text) in lines)
        {
            var line = $"{Marker(level)} {text}";
            if (length > 0)
            {
                sb.Append("\n");
                length++;
            }

            sb.Append(line);
            if (LevelColor(level) is { } color)
            {
                sb.SetSpan(new ForegroundColorSpan(color), length, length + line.Length, SpanTypes.ExclusiveExclusive);
            }

            length += line.Length;
        }

        return sb;
    }

    private static char Marker(LogLevel level) => level switch
    {
        LogLevel.Debug => 'D',
        LogLevel.Info => 'I',
        LogLevel.Warn => 'W',
        _ => 'E',
    };

    private static Color? LevelColor(LogLevel level) => level switch
    {
        LogLevel.Debug => Color.ParseColor("#9aa4af"), // dimmed: the same grey as the peer list's offline rows
        LogLevel.Warn => Color.ParseColor("#b26a00"),
        LogLevel.Error => Color.ParseColor("#c62828"),
        _ => null, // info keeps the panel's default text colour
    };

    protected override void OnDestroy()
    {
        AppLog.Changed -= Refresh;
        base.OnDestroy();
    }

    private static LinearLayout.LayoutParams Lp(int width) => new(width, LinearLayout.LayoutParams.WrapContent);
}
