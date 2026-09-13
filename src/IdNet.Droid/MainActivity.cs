using Android.App;
using Android.Content;
using IdNet.Core;
using Android.Net;
using Android.OS;
using Android.Views;
using Android.Widget;
using System.Net;
using System.Text.Json;

namespace IdNet.Droid;

/// <summary>Main screen: a combobox of named profiles with New/Import/Edit, Connect/Disconnect and the log window.
/// The connection form lives in ProfileEditActivity — here only profile names are shown, so picking a profile and
/// pressing Connect can never be sabotaged by stray keystrokes. Everything persists via ProfileStore.</summary>
[Activity(Label = "idnet", MainLauncher = true, Theme = "@android:style/Theme.Material.Light.NoActionBar")] // NoActionBar: the default theme's title bar floats over our controls
public sealed class MainActivity : Activity
{
    private const int VpnConsentRequest = 1;
    private const int FilePickRequest = 2;
    private const int EditProfileRequest = 3;

    private List<Profile> _profiles = [];
    private readonly List<string> _nameList = [];
    private ArrayAdapter<string> _names = null!;
    private Spinner _spinner = null!;
    private bool _switching; // suppresses the selection handler while we programmatically reload the list
    private int _active;     // index of the profile shown as selected (also what Connect uses)

    private TextView _status = null!;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        (_profiles, var active) = ProfileStore.Load(this);

        var form = new LinearLayout(this) { Orientation = Orientation.Vertical };
        form.SetPadding(48, 96, 48, 32); // top padding clears the status bar — controls under it swallow taps
        var scroll = new ScrollView(this); scroll.AddView(form); SetContentView(scroll);

        _nameList.AddRange(_profiles.Select(p => p.Name));

        // The profile combobox — the only place a profile is chosen.
        _names = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerItem, _nameList);
        _names.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
        _spinner = new Spinner(this) { Adapter = _names };
        form.AddView(_spinner, Lp(LinearLayout.LayoutParams.MatchParent));

        // Spinner posts stale ItemSelected events (e.g. from NotifyDataSetChanged during import) that lag behind the real
        // selection — only honour an event whose position still matches where the spinner actually sits, else it rolls back.
        _spinner.ItemSelected += (_, e) => { if (!_switching && e.Position >= 0 && _spinner.SelectedItemPosition == e.Position) SelectProfile(e.Position); };

        var profileButtons = Row(form); // Edit sits next to New/Import: all three manage the list itself
        AddButton(profileButtons, "New", (_, _) => NewProfile());
        AddButton(profileButtons, "Import", (_, _) => ImportConfig());
        AddButton(profileButtons, "Edit", (_, _) => OpenEditor(_active));

        var connectRow = Row(form);
        var connect = AddButton(connectRow, "Connect", (_, _) => Connect()); // connects with the profile selected in the combobox
        ((LinearLayout.LayoutParams)connect.LayoutParameters!).Weight = 1; // primary action gets the wider half
        AddButton(connectRow, "Disconnect", (_, _) => StartService(new Intent(this, typeof(IdNetVpnService)).SetAction(IdNetVpnService.ActionStop)));

        _status = new TextView(this) { TextSize = 14f };
        form.AddView(_status, Lp(LinearLayout.LayoutParams.MatchParent));

        var logRow = Row(form); // logs live in their own window now — the main screen stays clean
        AddButton(logRow, "Show log", (_, _) => StartActivity(typeof(LogActivity)));

        // Version line sits below the controls (it overlapped them at the top); same stamp as the server binary.
        var verLine = new TextView(this) { TextSize = 12f }; verLine.Text = $"idnet v{AppVersion.Current}";
        form.AddView(verLine, Lp(LinearLayout.LayoutParams.MatchParent));

        AppLog.Add("app opened");
        SelectProfile(active);

        // The ongoing-connection notification needs runtime consent on Android 13+.
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu && (int)CheckSelfPermission("android.permission.POST_NOTIFICATIONS") != 0 /* PackageManager.PERMISSION_GRANTED */)
            RequestPermissions(["android.permission.POST_NOTIFICATIONS"], 0);

        // Tapping a system "always-on VPN" toggle starts us with no UI intent — just show status; the service is what matters.
    }

    private void SelectProfile(int index)
    {
        if (index >= _profiles.Count) return;
        _active = index;
        ProfileStore.Save(this, _profiles, index); // remember where we were for next launch / always-on restart
        _switching = true;
        _spinner.SetSelection(index);
        _switching = false;
        _status.Text = $"profile: {_profiles[index].Name}";
    }

    private void OpenEditor(int index)
    {
        var i = new Intent(this, typeof(ProfileEditActivity));
        i.PutExtra(ProfileEditActivity.ExtraProfileJson, JsonSerializer.Serialize(_profiles[index])); // editor works on a copy; nothing changes until Save
        _editTarget = index;
        StartActivityForResult(i, EditProfileRequest);
    }

    private int _editTarget; // which list slot the open editor belongs to (indices can't shift while it's modal)

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);

        if (requestCode == VpnConsentRequest) // consent can be denied — report it even though there is no result payload
        { if (resultCode == Result.Ok) StartVpn(); else _status.Text = "VPN permission denied"; return; }

        if (resultCode != Result.Ok || data is null) return; // cancelled dialogs change nothing

        switch (requestCode)
        {
            case EditProfileRequest:
                if (data.GetBooleanExtra("delete", false)) DeleteAt(_editTarget);
                else if (data.GetStringExtra(ProfileEditActivity.ExtraProfileJson) is string json && JsonSerializer.Deserialize<Profile>(json) is Profile updated)
                    ApplyEdited(_editTarget, updated);
                break;
            case FilePickRequest:
                ImportFromUri(data.Data!); // SAF content:// grant lives only for this read
                break;
        }
    }

    private void ApplyEdited(int index, Profile updated)
    {
        var oldName = _profiles[index].Name;
        if (updated.Name != oldName && _profiles.Any(p => p.Name == updated.Name)) updated = updated with { Name = ProfileStore.UniqueName(_profiles, updated.Name) }; // keep the combobox unambiguous
        _profiles[index] = updated;
        _nameList[index] = updated.Name;
        _names.NotifyDataSetChanged();
        SelectProfile(index);
    }

    private void DeleteAt(int index)
    {
        if (_profiles.Count <= 1) { _status.Text = "cannot delete the last profile"; return; } // editor's Delete respects this too
        _profiles.RemoveAt(index);
        _nameList.RemoveAt(index);
        _names.NotifyDataSetChanged();
        SelectProfile(Math.Min(index, _profiles.Count - 1));
    }

    private void NewProfile()
    {
        var input = new EditText(this) { Hint = "e.g. home-vps", InputType = Android.Text.InputTypes.ClassText };
        var dlg = new AlertDialog.Builder(this); // statement-per-call: the fluent setters are nullable-annotated
        dlg.SetTitle("New profile"); dlg.SetView(input);
        dlg.SetPositiveButton("Add", (_, _) =>
            {
                if (input.Text?.Trim() is not ({ Length: > 0 } name)) return; // positive callback runs on the UI thread after dismiss
                var unique = ProfileStore.UniqueName(_profiles, name);
                _profiles.Add(new Profile { Name = unique });
                _nameList.Add(unique);
                _names.NotifyDataSetChanged();
                SelectProfile(_profiles.Count - 1);
                OpenEditor(_profiles.Count - 1); // a brand-new profile is empty — go straight into editing it in its own window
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

    private void ImportFromUri(global::Android.Net.Uri uri) // System.Uri vs Android.Net.Uri — both namespaces are imported
    {
        try
        {
            using var stream = ContentResolver!.OpenInputStream(uri)!;
            var cfg = ClientConfig.Parse(new System.IO.StreamReader(stream).ReadToEnd());
            var name = ProfileStore.UniqueName(_profiles, string.IsNullOrWhiteSpace(cfg.Name) ? cfg.Server : cfg.Name!);
            _profiles.Add(new Profile { Name = name, Host = cfg.Server, TcpPort = cfg.TcpPort, UdpPort = cfg.UdpPort, PskHex = Convert.ToHexString(Convert.FromHexString(cfg.PskHex)), Stealth = cfg.Stealth });
            _nameList.Add(name);
            _names.NotifyDataSetChanged();
            SelectProfile(_profiles.Count - 1); // lands selected — press Connect (or Edit to tweak apps) 
            AppLog.Add($"imported config for {cfg.Server} (stealth={cfg.Stealth})");
        }
        catch (Exception ex) // unreadable or malformed file — report, never crash the picker flow
        {
            _status.Text = $"import failed: {ex.Message}"; AppLog.Add($"config import error: {ex}");
            Toast.MakeText(this, "bad config file", ToastLength.Long)?.Show();
        }
    }

    private void Connect()
    {
        AppLog.Add("connect pressed");
        var p = _profiles[_active]; // the combobox selection is the single source of truth — no form to validate against
        if (!IPAddress.TryParse(p.Host, out var ip)) { Fail($"profile '{p.Name}' has no valid IPv4 server host — press Edit"); return; }
        byte[] psk;
        try { psk = Convert.FromHexString(p.PskHex); } catch (FormatException) { Fail($"profile '{p.Name}' PSK is not hex — press Edit"); return; }

        SaveSelected(); // persist the active-index before dialing

        IdNetVpnService.PendingConfig = new ConnectionConfig(
            new IPEndPoint(ip, p.TcpPort), new IPEndPoint(ip, p.UdpPort), psk, p.FullTunnel, DnsServers: [IPAddress.Parse("1.1.1.1")], AllowedApps: [.. p.Apps], Stealth: p.Stealth);

        // Prepare() returns the consent-launcher intent when approval is still needed, null once granted.
        var prep = VpnService.Prepare(this);
        AppLog.Add(prep is null ? "vpn already approved — starting service" : "requesting vpn consent from system");
        if (prep is not null) { StartActivityForResult(prep, VpnConsentRequest); return; }
        StartVpn();
    }

    private void SaveSelected() => ProfileStore.Save(this, _profiles, _active); // kept as a named call site: the list mutates only via editor/import results

    private void Fail(string message)
    {
        _status.Text = message; AppLog.Add($"validation: {message}");
        Toast.MakeText(this, message, ToastLength.Short)?.Show(); // the status line can be scrolled off-screen
    }

    private void StartVpn()
    {
        try { StartForegroundService(new Intent(this, typeof(IdNetVpnService))); AppLog.Add("vpn service started"); }
        catch (Exception ex) { _status.Text = $"start failed: {ex.Message}"; Toast.MakeText(this, ex.Message, ToastLength.Long)?.Show(); AppLog.Add($"ERROR starting service: {ex}"); } // e.g. FGS disallowed by policy — surface it instead of dying silently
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
}
