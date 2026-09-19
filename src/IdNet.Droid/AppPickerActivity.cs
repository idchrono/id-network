using Android.App;
using Android.Content;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;
using System.Text.Json;

namespace IdNet.Droid;

/// <summary>App allowlist selection in its own window: a live search field over a checkbox list, so a long app list
/// stays navigable. Row 0 is the implicit ALL (empty allowlist); an empty result means ALL, matching Profile.Apps.
/// Only launcher-visible packages are listed — no QUERY_ALL_PACKAGES permission needed.</summary>
[Activity(Label = "Select apps", Theme = "@android:style/Theme.Material.Light.NoActionBar", WindowSoftInputMode = SoftInput.AdjustResize)]
public sealed class AppPickerActivity : Activity
{
    public const string ExtraSelectedJson = "selected_apps_json"; // JSON array of package names, in and out

    private const string AllRow = "ALL apps"; // row 0: no allowlist restriction

    private sealed record AppRow(string Label, string Pkg);

    private List<AppRow> _apps = [];     // full set, sorted by display label
    private List<AppRow> _visible = [];  // the search-filtered subset (the ALL row is not in here)
    private readonly HashSet<string> _picked = []; // source of truth; the ListView mirrors it
    private bool _all;                   // row 0 checked == allowlist disabled

    private EditText _search = null!;
    private ArrayAdapter<string> _adapter = null!;
    private ListView _list = null!;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        LoadApps();
        var installed = new HashSet<string>(_apps.Select(a => a.Pkg));
        var incoming = JsonSerializer.Deserialize<List<string>>(Intent?.GetStringExtra(ExtraSelectedJson) ?? "") ?? [];
        _picked.UnionWith(incoming.Where(installed.Contains)); // drop packages no longer installed
        _all = _picked.Count == 0; // empty allowlist IS "all apps"

        var col = new LinearLayout(this) { Orientation = Orientation.Vertical };
        col.SetPadding(32, 96, 32, 16); // top padding clears the status bar — controls under it swallow taps

        var title = new TextView(this) { TextSize = 20f }; title.Text = "Apps routed through the VPN";
        col.AddView(title);

        var note = new TextView(this) { TextSize = 11f }; note.Text = "Only apps with a launcher icon are listed.";
        col.AddView(note);

        _search = new EditText(this) { Hint = "Search apps…", InputType = InputTypes.ClassText };
        _search.AfterTextChanged += (_, _) => ApplyFilter();
        var searchLp = Lp(LinearLayout.LayoutParams.MatchParent); searchLp.TopMargin = 16;
        col.AddView(_search, searchLp);

        _adapter = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleListItemMultipleChoice, new List<string>()); // mutable backing list — the string[] ctor wraps a fixed-size list
        _list = new ListView(this) { Adapter = _adapter, ChoiceMode = ChoiceMode.Multiple };
        _list.ItemClick += (_, e) => OnRowToggled(e.Position);
        col.AddView(_list, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, 0) { Weight = 1, TopMargin = 8 });

        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var bCancel = new Button(this) { Text = "Cancel" }; bCancel.Click += (_, _) => Finish(); // back does the same
        var bOk = new Button(this) { Text = "OK" }; bOk.Click += (_, _) => SaveAndReturn();
        row.AddView(bCancel, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WrapContent, 1f)); // equal-width buttons
        row.AddView(bOk, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WrapContent, 1f));
        col.AddView(row, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent) { TopMargin = 16 });

        SetContentView(col);
        _search.RequestFocus();
        ApplyFilter();
    }

    private void LoadApps()
    {
        var pm = PackageManager!;
        var byPackage = new Dictionary<string, string>(); // package -> label (a package may expose several launch aliases)
        foreach (var ri in pm.QueryIntentActivities(new Intent(Intent.ActionMain).AddCategory(Intent.CategoryLauncher), 0L) ?? [])
            if (ri.ActivityInfo?.PackageName is { Length: > 0 } pkg)
                byPackage[pkg] = ri.LoadLabel(pm)?.ToString() ?? pkg;
        _apps = byPackage.Select(kv => new AppRow($"{kv.Value} ({kv.Key})", kv.Key))
                         .OrderBy(a => a.Label, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Rebuilds the rows from the search query and mirrors the pick state into the checkboxes.</summary>
    private void ApplyFilter()
    {
        var query = (_search.Text ?? "").Trim();
        _visible = _apps.Where(a => query.Length == 0 || a.Label.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        _adapter.Clear();
        _adapter.Add(AllRow);
        foreach (var a in _visible) _adapter.Add(a.Label);
        _list.ClearChoices();
        if (_all) _list.SetItemChecked(0, true);
        for (var i = 1; i <= _visible.Count; i++)
            if (_picked.Contains(_visible[i - 1].Pkg)) _list.SetItemChecked(i, true);
    }

    /// <summary>A multiple-choice ListView toggles the row before dispatching the click, so IsItemChecked is the NEW state.</summary>
    private void OnRowToggled(int position)
    {
        var nowChecked = _list.IsItemChecked(position);
        if (position == 0)
        {
            _all = nowChecked;
            if (_all) { _picked.Clear(); for (var i = 1; i <= _visible.Count; i++) _list.SetItemChecked(i, false); } // ALL drops every specific pick
        }
        else
        {
            var pkg = _visible[position - 1].Pkg;
            if (nowChecked) _picked.Add(pkg);
            else if (_picked.Remove(pkg) && _picked.Count == 0) { _all = true; _list.SetItemChecked(0, true); return; } // nothing picked IS "all apps"
            _all = false;
            _list.SetItemChecked(0, false); // any specific pick disables ALL
        }
    }

    private void SaveAndReturn()
    {
        var result = _picked.Count == 0 ? [] : _apps.Where(a => _picked.Contains(a.Pkg)).Select(a => a.Pkg).ToList(); // full-list order, stable
        var data = new Intent(); data.PutExtra(ExtraSelectedJson, JsonSerializer.Serialize(result));
        SetResult(Result.Ok, data); Finish();
    }

    private static LinearLayout.LayoutParams Lp(int width) => new(width, LinearLayout.LayoutParams.WrapContent);
}
