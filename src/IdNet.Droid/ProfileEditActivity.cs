using Android.App;
using Android.Content;
using Android.OS;
using Android.Views;
using Android.Text;
using Android.Widget;
using System.Net;
using System.Text.Json;

namespace IdNet.Droid;

/// <summary>The separate edit window for one profile (opened from the main screen's Edit button). Receives the profile as
/// JSON, returns it via SetResult — Save validates, Delete asks for confirmation and hands a delete flag back. Back discards.</summary>
[Activity(Label = "Edit profile", WindowSoftInputMode = SoftInput.AdjustResize, Theme = "@android:style/Theme.Material.Light.NoActionBar")]
public sealed class ProfileEditActivity : Activity
{
    public const string ExtraProfileJson = "profile_json"; // serialized Profile in and out

    private EditText _name = null!, _host = null!, _tcpPort = null!, _udpPort = null!, _pskHex = null!;
    private CheckBox _fullTunnel = null!, _stealth = null!, _proxyMode = null!;
    private TextView _appsLabel = null!;
    private List<string> _selectedApps = [];
    private EditText _dns = null!;
    private Profile _orig = null!; // the profile as opened — Save carries over its non-editable per-client identity

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        var p = _orig = JsonSerializer.Deserialize<Profile>(Intent?.GetStringExtra(ExtraProfileJson) ?? "") ?? new Profile();

        var form = new LinearLayout(this) { Orientation = Orientation.Vertical };
        form.SetPadding(48, 96, 48, 32); // top padding clears the status bar — controls under it swallow taps
        var scroll = new ScrollView(this); scroll.AddView(form); SetContentView(scroll); // keyboard must not cover fields

        _name = AddLabeled(form, "Profile name", p.Name);
        _host = AddLabeled(form, "Server host (IPv4)", p.Host);
        _tcpPort = AddNumeric(form, "TCP port", p.TcpPort.ToString());
        _udpPort = AddNumeric(form, "UDP port", p.UdpPort.ToString());

        // Imported profiles carry their own key + PSK from the config — the PSK below is then just the imported
        // value, not something to manage. A hand-made profile can't connect until a config is imported for it.
        _pskHex = AddLabeled(form, p.NodeKeyHex.Length > 0 ? "PSK (hex) — from imported config" : "PSK (hex)", p.PskHex);
        if (p.NodeKeyHex.Length > 0)
        {
            var note = new TextView(this) { Text = $"Per-client device {(p.ClientId.Length > 0 ? p.ClientId : "—")} · network {p.Network} — its key is fixed by the imported config and cannot be changed here.", TextSize = 11f };
            form.AddView(note);
        }
        _dns = AddLabeled(form, "DNS via tunnel (IPv4, comma-separated; needs exit node)", string.Join(", ", p.Dns));

        _fullTunnel = new CheckBox(this) { Text = "Full tunnel (all traffic through the exit node)", Checked = p.FullTunnel };
        form.AddView(_fullTunnel);

        _stealth = new CheckBox(this) { Text = "Obfuscate traffic (anti-DPI)", Checked = p.Stealth }; // server auto-detects per connection
        form.AddView(_stealth);

        _proxyMode = new CheckBox(this) { Text = "Proxy mode (no VPN icon in status bar)", Checked = p.ProxyMode };
        form.AddView(_proxyMode);
        var proxyNote = new TextView(this) { Text = "Mesh connects without VpnService — no system tunnel, no VPN icon. Peers reachable by overlay IP; full tunnel and per-app split are ignored.", TextSize = 11f };
        form.AddView(proxyNote);

        var appsRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var bApps = new Button(this) { Text = "Apps…" }; bApps.Click += (_, _) => PickApps();
        appsRow.AddView(bApps, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.WrapContent, LinearLayout.LayoutParams.WrapContent));
        _appsLabel = new TextView(this) { TextSize = 12f };
        appsRow.AddView(_appsLabel, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent));
        form.AddView(appsRow);
        UpdateAppsLabel();

        var btnRow = Row(form);
        var btnSave = new Button(this) { Text = "Save" }; btnSave.Click += (_, _) => SaveAndReturn();
        var saveLp = Lp(0); saveLp.Weight = 1; // primary action gets the wider half
        btnRow.AddView(btnSave, saveLp);
        var bDel = new Button(this) { Text = "Delete" }; bDel.Click += (_, _) => ConfirmDelete();
        btnRow.AddView(bDel, Lp(LinearLayout.LayoutParams.WrapContent));

        _selectedApps = [.. p.Apps]; UpdateAppsLabel();
    }

    private void SaveAndReturn()
    {
        if (!Validate(out var msg)) { Fail(msg); return; } // stay open so the user can fix it
        List<string> dns;
        try { dns = [.. (_dns.Text ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(x => System.Net.IPAddress.Parse(x).ToString())]; }
        catch (FormatException) { Fail("DNS: every server must be an IPv4 address"); return; }
        var updated = new Profile
        {
            Name = _name.Text!.Trim(), Host = (_host.Text ?? "").Trim(), TcpPort = int.Parse(_tcpPort.Text!), UdpPort = int.Parse(_udpPort.Text!),
            PskHex = Convert.ToHexString(Convert.FromHexString((_pskHex.Text ?? "").Trim())), // normalize hex case for storage/comparison
            FullTunnel = _fullTunnel.Checked, Stealth = _stealth.Checked, ProxyMode = _proxyMode.Checked, Apps = [.. _selectedApps], Dns = dns,
            // Per-client identity is not editable in the form — carry it through unchanged (plan SPLIT T8).
            NodeKeyHex = _orig.NodeKeyHex, ClientId = _orig.ClientId, Network = _orig.Network, DeviceName = _orig.DeviceName,
        };
        var data = new Intent(); data.PutExtra(ExtraProfileJson, JsonSerializer.Serialize(updated));
        SetResult(Result.Ok, data); Finish();
    }

    private void ConfirmDelete()
    {
        var dlg = new AlertDialog.Builder(this); // statement-per-call: the fluent setters are nullable-annotated
        dlg.SetTitle($"Delete profile '{_name.Text?.Trim()}'?");
        dlg.SetMessage("The saved configuration will be removed from this phone.");
        dlg.SetPositiveButton("Delete", (_, _) =>
            { var data = new Intent(); data.PutExtra("delete", true); SetResult(Result.Ok, data); Finish(); });
        dlg.SetNegativeButton("Cancel", (_, _) => { });
        dlg.Show();
    }

    private bool Validate(out string error)
    {
        if (string.IsNullOrWhiteSpace(_name.Text)) { error = "profile name is required"; return false; }
        if (!int.TryParse(_tcpPort.Text, out var tcp) || !int.TryParse(_udpPort.Text, out _) || tcp is < 1 or > 65535) { error = "bad port"; return false; }
        try { Convert.FromHexString((_pskHex.Text ?? "").Trim()); } catch (FormatException) { error = "PSK must be hex"; return false; }
        if (!IPAddress.TryParse((_host.Text ?? "").Trim(), out _)) { error = "server must be an IPv4 address"; return false; } // MVP: literal IPv4 only
        error = ""; return true;
    }

    private void Fail(string message)
    {
        AppLog.Add($"profile validation: {message}");
        Toast.MakeText(this, message, ToastLength.Short)?.Show();
    }

    private void UpdateAppsLabel() =>
        _appsLabel.Text = _selectedApps.Count == 0 ? "via VPN apps: ALL" : $"via VPN apps: {_selectedApps.Count} selected";

    /// <summary>Multi-select dialog of installed launchable apps; index 0 is the implicit ALL (empty allowlist).
    /// Only launcher-visible packages are listed — no QUERY_ALL_PACKAGES permission needed.</summary>
    private void PickApps()
    {
        var pm = PackageManager!;
        var byLabel = new SortedList<string, string>(StringComparer.OrdinalIgnoreCase); // app label -> package (dedupe launch aliases)
        foreach (var ri in pm.QueryIntentActivities(new Intent(Intent.ActionMain).AddCategory(Intent.CategoryLauncher), 0L) ?? [])
            if (ri.ActivityInfo?.PackageName is { Length: > 0 } pkg && !byLabel.ContainsKey(pkg))
                byLabel[ri.LoadLabel(pm) + $" ({pkg})"] = pkg;

        var labels = new List<string> { "ALL apps" }; // index 0 = no allowlist restriction
        labels.AddRange(byLabel.Keys);
        var checkedItems = new bool[labels.Count];
        if (_selectedApps.Count == 0) checkedItems[0] = true; else for (var i = 1; i < labels.Count; i++) checkedItems[i] = _selectedApps.Contains(byLabel[labels[i]]);

        var picked = new HashSet<string>(_selectedApps); // live working set while the dialog is open
        var st = (bool[])checkedItems.Clone();            // mirror of checkbox states — the widget does not write back into checkedItems

        var dlg = new AlertDialog.Builder(this); // statement-per-call: the fluent setters are nullable-annotated
        dlg.SetTitle("Apps routed through the VPN");
        dlg.SetMultiChoiceItems(labels.ToArray(), checkedItems, (_, e) =>
        {
            st[e.Which] = !st[e.Which]; // each event is exactly one toggle of that row
            if (e.Which == 0) { picked.Clear(); for (var i = 1; i < st.Length; i++) st[i] = false; return; } // checking ALL drops every specific pick
            var pkg = byLabel[labels[e.Which]];
            if (st[e.Which]) picked.Add(pkg); else picked.Remove(pkg);
        });
        dlg.SetPositiveButton("OK", (_, _) => { _selectedApps = [.. picked]; UpdateAppsLabel(); }); // empty set == ALL, same meaning as the checkbox at index 0
        dlg.SetNegativeButton("Cancel", (_, _) => { });
        dlg.Show();
    }

    private static LinearLayout Row(LinearLayout parent)
    {
        var row = new LinearLayout(parent.Context!) { Orientation = Orientation.Horizontal };
        var lp = Lp(LinearLayout.LayoutParams.MatchParent); lp.TopMargin = 16;
        parent.AddView(row, lp);
        return row;
    }

    private static LinearLayout.LayoutParams Lp(int width) => new(width, LinearLayout.LayoutParams.WrapContent);

    private static EditText AddLabeled(LinearLayout parent, string label, string value)
    {
        var t = new TextView(parent.Context!) { Text = label };
        var lp = Lp(LinearLayout.LayoutParams.WrapContent); lp.TopMargin = 24;
        parent.AddView(t, lp);
        var edit = new EditText(parent.Context!) { Text = value };
        parent.AddView(edit);
        return edit;
    }

    private static EditText AddNumeric(LinearLayout parent, string label, string value)
    {
        var e = AddLabeled(parent, label, value);
        e.InputType = InputTypes.ClassNumber; // numeric keyboard for ports
        return e;
    }
}
