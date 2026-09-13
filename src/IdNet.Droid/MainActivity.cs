using Android.App;
using Android.Content;
using Android.Graphics;
using IdNet.Core;
using Android.Net;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;
using System.Net;

namespace IdNet.Droid;

/// <summary>A deliberately plain code-built UI (no XAML, no resource files): a spinner of named profiles plus
/// New/Delete/Save, the connection form for the selected profile, and Connect/Disconnect. Everything persists in
/// SharedPreferences so an always-on VPN restart can reconnect without input.</summary>
[Activity(Label = "idnet", MainLauncher = true, WindowSoftInputMode = SoftInput.AdjustResize, Theme = "@android:style/Theme.Material.Light.NoActionBar")] // NoActionBar: the default theme's title bar floats over our form
public sealed class MainActivity : Activity
{
    private const int VpnConsentRequest = 1;
    private const int FilePickRequest = 2;

    private List<Profile> _profiles = [];
    private readonly List<string> _nameList = [];
    private ArrayAdapter<string> _names = null!;
    private Spinner _spinner = null!;
    private bool _switching; // suppresses the selection handler while we programmatically reload the form

    private EditText _host = null!, _tcpPort = null!, _udpPort = null!, _pskHex = null!;
    private CheckBox _fullTunnel = null!, _stealth = null!;
    private Button _editBtn = null!, _appsBtn = null!;
    private bool _editing; // form is read-only until "Edit" — selecting a profile and pressing Connect is the normal path
    private TextView _appsLabel = null!;
    private List<string> _selectedApps = []; // working copy of the split-tunnel allowlist for the profile being edited
    private TextView _status = null!, _logPanel = null!;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        (_profiles, var active) = ProfileStore.Load(this);

        var form = new LinearLayout(this) { Orientation = Orientation.Vertical };
        form.SetPadding(48, 32, 48, 32);
        var scroll = new ScrollView(this); scroll.AddView(form); SetContentView(scroll); // without this the keyboard pushes fields off-screen

        _nameList.AddRange(_profiles.Select(p => p.Name));

        _names = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerItem, _nameList);
        _names.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
        _spinner = new Spinner(this) { Adapter = _names };
        form.AddView(_spinner, Lp(LinearLayout.LayoutParams.MatchParent));
        // Spinner posts stale ItemSelected events (e.g. from NotifyDataSetChanged during import) that lag behind the real
        // selection — only honour an event whose position still matches where the spinner actually sits, else it rolls back.
        _spinner.ItemSelected += (_, e) => { if (!_switching && e.Position >= 0 && _spinner.SelectedItemPosition == e.Position) SelectProfile(e.Position); };

        var profileButtons = Row(form);
        AddButton(profileButtons, "New", (_, _) => NewProfile());
        AddButton(profileButtons, "Delete", (_, _) => DeleteProfile());
        AddButton(profileButtons, "Import", (_, _) => ImportConfig()); // paste a server-generated config (contains the PSK)

        _host = AddLabeled(form, "Server host (IPv4)", "");
        _tcpPort = AddNumeric(form, "TCP port", "7443");
        _udpPort = AddNumeric(form, "UDP port", "7443");
        _pskHex = AddLabeled(form, "PSK (hex)", "");

        _fullTunnel = new CheckBox(this) { Text = "Full tunnel (all traffic through the exit node)" };
        form.AddView(_fullTunnel);

        _stealth = new CheckBox(this) { Text = "Obfuscate traffic (anti-DPI)" }; // ChaCha20-Poly1305 + padding; server auto-detects per connection
        form.AddView(_stealth);

        var appsRow = Row(form);
        _appsBtn = AddButton(appsRow, "Apps…", (_, _) => PickApps());
        _appsLabel = new TextView(this) { TextSize = 12f };
        appsRow.AddView(_appsLabel, Lp(LinearLayout.LayoutParams.MatchParent)); // summary of the split-tunnel selection

        var connectRow = Row(form);
        var connect = AddButton(connectRow, "Connect", (_, _) => Connect());
        ((LinearLayout.LayoutParams)connect.LayoutParameters!).Weight = 1; // primary action gets the wider half
        AddButton(connectRow, "Disconnect", (_, _) => StartService(new Intent(this, typeof(IdNetVpnService)).SetAction(IdNetVpnService.ActionStop)));

        var saveRow = Row(form);
        _editBtn = AddButton(saveRow, "Edit", (_, _) => ToggleEditing()); // form is locked until pressed; becomes Save while editing
        AddButton(saveRow, "Show log", (_, _) => ToggleLog());
        AddButton(saveRow, "Copy logs", (_, _) => CopyLogs());
        AddButton(saveRow, "Clear log", (_, _) => AppLog.Clear());

        _status = new TextView(this) { TextSize = 14f }; // readable size; default was too small on some screens
        form.AddView(_status, Lp(LinearLayout.LayoutParams.MatchParent));

        // Version line sits below the controls (it overlapped them at the top); same stamp as the server binary.
        var verLine = new TextView(this) { TextSize = 12f }; verLine.Text = $"idnet v{AppVersion.Current}";
        form.AddView(verLine, Lp(LinearLayout.LayoutParams.MatchParent));

        _logPanel = new TextView(this) { TextSize = 10f, Typeface = Typeface.Monospace, Visibility = ViewStates.Gone };
        form.AddView(_logPanel, Lp(LinearLayout.LayoutParams.MatchParent));

        AppLog.Changed += RefreshLogIfVisible;
        AppLog.Add("app opened");
        SelectProfile(active, loadForm: true);

        // The ongoing-connection notification needs runtime consent on Android 13+.
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu && (int)CheckSelfPermission("android.permission.POST_NOTIFICATIONS") != 0 /* PackageManager.PERMISSION_GRANTED */)
            RequestPermissions(["android.permission.POST_NOTIFICATIONS"], 0);

        // Tapping a system "always-on VPN" toggle starts us with no UI intent — just show status; the service is what matters.
    }

    private void SelectProfile(int index, bool loadForm = false)
    {
        if (index >= _profiles.Count) return;
        ProfileStore.Save(this, _profiles, index); // remember where we were for next launch / always-on restart
        var p = _profiles[index];
        if (!loadForm && !_switching && (_host.Text ?? "").Trim() != "" && FormDiffers(p))
            SaveSelected(); // don't silently drop edits when switching profiles

        _switching = true;
        _spinner.SetSelection(index);
        LoadForm(p);
        SetEditing(false); // switching profiles always lands on the read-only view of the newly selected one
        _status.Text = $"profile: {p.Name}";
        _switching = false;
    }

    private void CopyLogs()
    {
        var clip = (global::Android.Content.ClipboardManager?)GetSystemService(ClipboardService); // ClipboardService constant from Context; Text.* variants are the legacy ones
        if (clip is null) { _status.Text = "clipboard unavailable"; return; }
        clip.PrimaryClip = global::Android.Content.ClipData.NewPlainText("idnet logs", AppLog.Snapshot());
        Toast.MakeText(this, $"copied {AppLog.LineCount} lines", ToastLength.Short)?.Show(); // also handy when the panel itself is off-screen
    }

    private void ToggleLog()
    {
        _logPanel.Visibility = _logPanel.Visibility == ViewStates.Gone ? ViewStates.Visible : ViewStates.Gone;
        RefreshLogIfVisible();
    }

    private void RefreshLogIfVisible() => RunOnUiThread(() =>
    {
        if (_logPanel.Visibility != ViewStates.Gone) _logPanel.Text = AppLog.Snapshot(); // newest line last: scroll the page down to see it
    });

    protected override void OnDestroy()
    {
        AppLog.Changed -= RefreshLogIfVisible;
        base.OnDestroy();
    }

    private void NewProfile()
    {
        var input = new EditText(this) { Hint = "e.g. home-vps", InputType = InputTypes.ClassText };
        var dlg = new AlertDialog.Builder(this); // statement-per-call: the fluent setters are nullable-annotated
        dlg.SetTitle("New profile"); dlg.SetView(input);
        dlg.SetPositiveButton("Add", (_, _) =>
            {
                if (input.Text?.Trim() is not ({ Length: > 0 } name)) return; // positive callback runs on the UI thread after dismiss
                SaveSelected(); // persist current edits before reshuffling list indices under them
                var unique = ProfileStore.UniqueName(_profiles, name);
                _profiles.Add(new Profile { Name = unique });
                _nameList.Add(unique);
                _names.NotifyDataSetChanged();
                SelectProfile(_profiles.Count - 1, loadForm: true);
                SetEditing(true); // a brand-new profile is empty — go straight into editing it
            });
        dlg.SetNegativeButton("Cancel", (_, _) => { });
        dlg.Show();
    }

    /// <summary>Opens the system document picker (visual file browser) to choose a server-generated config JSON
    /// (idnet gen-config — embeds the PSK). Kills manual hex-key retyping that caused most "MAC mismatch" failures.</summary>
    private void ImportConfig()
    {
        var pick = new Intent(Intent.ActionOpenDocument)!; // SAF: no storage permission needed, user picks explicitly
        pick.AddCategory(Intent.CategoryOpenable);
        pick.SetType("*/*"); // the concrete filter goes in ExtraMimeTypes — many providers report .json as application/octet-stream
        pick.PutExtra(Intent.ExtraMimeTypes, ["application/json", "text/plain", "text/json"]);
        try { StartActivityForResult(pick, FilePickRequest); }
        catch (Exception ex) { _status.Text = $"no file picker available: {ex.Message}"; AppLog.Add($"file picker error: {ex}"); } // rare: device without a SAF provider
    }

    /// <summary>Turns a parsed config into a freshly added + selected profile.</summary>
    private void ImportProfile(ClientConfig cfg)
    {
        var name = ProfileStore.UniqueName(_profiles, string.IsNullOrWhiteSpace(cfg.Name) ? cfg.Server : cfg.Name!);
        _profiles.Add(new Profile { Name = name, Host = cfg.Server, TcpPort = cfg.TcpPort, UdpPort = cfg.UdpPort, PskHex = Convert.ToHexString(Convert.FromHexString(cfg.PskHex)), Stealth = cfg.Stealth });
        _nameList.Add(name);
        _names.NotifyDataSetChanged();
        SelectProfile(_profiles.Count - 1, loadForm: true); // lands read-only — pick it from the spinner and press Connect
        AppLog.Add($"imported config for {cfg.Server} (stealth={cfg.Stealth})");
    }

    /// <summary>Edit↔Save toggle: the form is read-only by default so "pick profile → Connect" can never be sabotaged by a
    /// stray keystroke; pressing Edit unlocks every field, pressing Save validates + persists and locks again.</summary>
    private void ToggleEditing()
    {
        if (!_editing)
        {
            SetEditing(true);
            _status.Text = "editing — press Save when done";
            return;
        }
        if (SaveSelected()) SetEditing(false); // invalid input keeps the form open with the error in status
    }

    private void SetEditing(bool on)
    {
        _editing = on;
        foreach (var v in new Android.Views.View[] { _host, _tcpPort, _udpPort, _pskHex, _fullTunnel, _stealth, _appsBtn })
            v.Enabled = on;
        _editBtn.Text = on ? "Save" : "Edit";
    }

    private bool SaveSelected()
    {
        var idx = (int)_spinner.SelectedItemId;
        if (!CollectForm(out var host, out var tcp, out var udp, out var pskHex)) return false; // status already explains the problem
        _profiles[idx] = _profiles[idx] with { Host = host, TcpPort = tcp, UdpPort = udp, PskHex = pskHex, FullTunnel = _fullTunnel.Checked, Stealth = _stealth.Checked, Apps = [.. _selectedApps] };
        ProfileStore.Save(this, _profiles, idx);
        _status.Text = $"saved '{_profiles[idx].Name}'";
        return true;
    }

    private void Connect()
    {
        AppLog.Add("connect pressed");
        if (!CollectForm(out var hostStr, out var tcp, out var udp, out var pskHex)) return; // status + toast explain the problem
        SaveSelected();

        IdNetVpnService.PendingConfig = new ConnectionConfig(
            new IPEndPoint(IPAddress.Parse(hostStr), tcp), new IPEndPoint(IPAddress.Parse(hostStr), udp),
            Convert.FromHexString(pskHex), _fullTunnel.Checked, DnsServers: [IPAddress.Parse("1.1.1.1")], AllowedApps: [.. _selectedApps], Stealth: _stealth.Checked);

        // Prepare() returns the consent-launcher intent when approval is still needed, null once granted.
        var prep = VpnService.Prepare(this);
        AppLog.Add(prep is null ? "vpn already approved — starting service" : "requesting vpn consent from system");
        if (prep is not null) { StartActivityForResult(prep, VpnConsentRequest); return; }
        StartVpn();
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == FilePickRequest)
        {
            if (resultCode != Result.Ok || data?.Data is not global::Android.Net.Uri uri) return; // user cancelled — nothing to do
            try
            {
                using var stream = ContentResolver!.OpenInputStream(uri)!; // SAF content:// grant lives only for this read
                var cfg = ClientConfig.Parse(new System.IO.StreamReader(stream).ReadToEnd());
                ImportProfile(cfg);
            }
            catch (Exception ex) // unreadable or malformed file — report, never crash the picker flow
            {
                _status.Text = $"import failed: {ex.Message}"; AppLog.Add($"config import error: {ex}");
                Toast.MakeText(this, "bad config file", ToastLength.Long)?.Show();
            }
            return;
        }
        if (requestCode == VpnConsentRequest && resultCode == Result.Ok) StartVpn(); // consent granted -> proceed
        else _status.Text = "VPN permission denied";
    }

    private void StartVpn()
    {
        try { StartForegroundService(new Intent(this, typeof(IdNetVpnService))); AppLog.Add("vpn service started"); }
        catch (Exception ex) { _status.Text = $"start failed: {ex.Message}"; Toast.MakeText(this, ex.Message, ToastLength.Long)?.Show(); AppLog.Add($"ERROR starting service: {ex}"); } // e.g. FGS disallowed by policy — surface it instead of dying silently
    }

    /// <summary>Reads the form and validates it; on failure sets a status message and returns false.</summary>
    private bool CollectForm(out string host, out int tcp, out int udp, out string pskHex)
    {
        host = (_host.Text ?? "").Trim(); tcp = 0; udp = 0; pskHex = "";
        if (!int.TryParse(_tcpPort.Text, out tcp) || !int.TryParse(_udpPort.Text, out udp)) { Fail("bad port"); return false; }
        // normalize hex case for storage/comparison
        try { pskHex = Convert.ToHexString(Convert.FromHexString((_pskHex.Text ?? "").Trim())); } catch (FormatException) { Fail("PSK must be hex"); return false; }
        if (!IPAddress.TryParse(host, out _)) { Fail("server must be an IPv4 address"); return false; } // MVP: literal IPv4 only
        return true;
    }

    private void Fail(string message)
    {
        _status.Text = message; AppLog.Add($"validation: {message}");
        Toast.MakeText(this, message, ToastLength.Short)?.Show(); // the status line can be scrolled off-screen behind the keyboard
    }

    private void UpdateAppsLabel() =>
        _appsLabel.Text = _selectedApps.Count == 0 ? "via VPN apps: ALL" : $"via VPN apps: {_selectedApps.Count} selected";

    /// <summary>Multi-select dialog of installed launchable apps; index 0 is the implicit ALL (empty allowlist).
    /// Only launcher-visible packages are listed — no QUERY_ALL_PACKAGES permission needed, and those are exactly the
    /// user-meaningful choices.</summary>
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
        dlg.SetPositiveButton("OK", (_, _) => { _selectedApps = [.. picked]; UpdateAppsLabel(); SaveSelected(); }); // empty set == ALL, same meaning as the checkbox at index 0
        dlg.SetNegativeButton("Cancel", (_, _) => { });
        dlg.Show();
    }

    private void DeleteProfile()
    {
        if (_profiles.Count <= 1) { _status.Text = "cannot delete the last profile"; return; }
        var idx = (int)_spinner.SelectedItemId;
        _profiles.RemoveAt(idx);
        _nameList.RemoveAt(idx);
        _names.NotifyDataSetChanged();
        ProfileStore.Save(this, _profiles, Math.Min(idx, _profiles.Count - 1));
        SelectProfile(Math.Min(idx, _profiles.Count - 1), loadForm: true);
    }

    private bool FormDiffers(Profile p) =>
        (_host.Text ?? "").Trim() != p.Host || (_pskHex.Text ?? "").Trim() != p.PskHex ||
        _tcpPort.Text != p.TcpPort.ToString() || _udpPort.Text != p.UdpPort.ToString() || _fullTunnel.Checked != p.FullTunnel ||
        _stealth.Checked != p.Stealth || !_selectedApps.SequenceEqual(p.Apps);

    private void LoadForm(Profile p)
    {
        _host.Text = p.Host;
        _tcpPort.Text = p.TcpPort.ToString();
        _udpPort.Text = p.UdpPort.ToString();
        _pskHex.Text = p.PskHex;
        _fullTunnel.Checked = p.FullTunnel;
        _stealth.Checked = p.Stealth;
        _selectedApps = [.. p.Apps];
        UpdateAppsLabel();
    }

    private LinearLayout Row(LinearLayout parent)
    {
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var lp = Lp(LinearLayout.LayoutParams.MatchParent);
        lp.TopMargin = 16;
        parent.AddView(row, lp);
        return row;
    }

    private Button AddButton(LinearLayout row, string text, EventHandler handler)
    {
        var b = new Button(this) { Text = text };
        b.Click += handler;
        row.AddView(b, Lp(LinearLayout.LayoutParams.WrapContent));
        return b;
    }

    private static LinearLayout.LayoutParams Lp(int width) => new(width, LinearLayout.LayoutParams.WrapContent);

    private static EditText AddLabeled(LinearLayout parent, string label, string value)
    {
        var t = new TextView(parent.Context!) { Text = label };
        var lp = Lp(LinearLayout.LayoutParams.WrapContent);
        lp.TopMargin = 24;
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
