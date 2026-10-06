using Android.App;
using Android.Content;
using Android.OS;
using Android.Views;
using Android.Text;
using Android.Widget;
using System.Net;
using System.Text.Json;

namespace IdNet.Client.Droid;

/// <summary>The separate edit window for one profile (opened from the main screen's Edit button). Receives the profile as
/// JSON, returns it via SetResult — Save validates, Delete asks for confirmation and hands a delete flag back. Back discards.</summary>
[Activity(Label = "Edit profile", WindowSoftInputMode = SoftInput.AdjustResize, Theme = "@android:style/Theme.Material.Light.NoActionBar")]
public sealed class ProfileEditActivity : Activity
{
    public const string ExtraProfileJson = "profile_json";

    private EditText _name = null!, _host = null!, _tcpPort = null!, _udpPort = null!, _pskHex = null!;
    private Profile _orig = null!;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        var p = _orig = JsonSerializer.Deserialize<Profile>(Intent?.GetStringExtra(ExtraProfileJson) ?? "") ?? new Profile();

        var form = new LinearLayout(this) { Orientation = Orientation.Vertical };
        form.SetPadding(48, 96, 48, 128); // top padding clears the status bar — controls under it swallow taps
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
        // No DNS fields (plan server-controlled-dns): the server is the mesh's DNS authority — the phone's
        // resolver is pointed at the server's endpoint automatically when the tunnel comes up.

        var btnRow = Row(form);
        var btnSave = new Button(this) { Text = "Save" }; btnSave.Click += (_, _) => SaveAndReturn();
        var saveLp = Lp(0); saveLp.Weight = 1;
        btnRow.AddView(btnSave, saveLp);
        var bDel = new Button(this) { Text = "Delete" }; bDel.Click += (_, _) => ConfirmDelete();
        btnRow.AddView(bDel, Lp(LinearLayout.LayoutParams.WrapContent));
    }

    private void SaveAndReturn()
    {
        if (!Validate(out var msg)) { Fail(msg); return; }
        var updated = new Profile
        {
            Name = _name.Text!.Trim(), Host = (_host.Text ?? "").Trim(), TcpPort = int.Parse(_tcpPort.Text!), UdpPort = int.Parse(_udpPort.Text!),
            PskHex = Convert.ToHexString(Convert.FromHexString((_pskHex.Text ?? "").Trim())),
            Stealth = true,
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
