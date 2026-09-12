using Android.App;
using Android.Content;
using Android.Net;
using Android.OS;
using Android.Widget;
using System.Net;

namespace IdNet.Droid;

/// <summary>A deliberately plain code-built UI (no XAML, no resource files): server host/port, PSK hex, full-tunnel toggle,
/// connect/disconnect. Settings persist in SharedPreferences so an always-on VPN restart can reconnect without input.</summary>
[Activity(Label = "idnet", MainLauncher = true)]
public sealed class MainActivity : Activity
{
    private const int VpnConsentRequest = 1;

    // SharedPreferences keys (also the contract for future config import).
    private const string HostKey = "host", TcpKey = "tcp", UdpKey = "udp", PskHexKey = "psk_hex", FullTunnelKey = "full_tunnel";

    private EditText _host = null!, _tcpPort = null!, _udpPort = null!, _pskHex = null!;
    private CheckBox _fullTunnel = null!;
    private TextView _status = null!;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        var sp = GetSharedPreferences("idnet", FileCreationMode.Private)!;
        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        root.SetPadding(48, 48, 48, 48);

        _host = AddLabeled(root, "Server host (IPv4)", sp.GetString(HostKey, "") ?? "");
        _tcpPort = AddNumeric(root, "TCP port", sp.GetInt(TcpKey, 7443).ToString());
        _udpPort = AddNumeric(root, "UDP port", sp.GetInt(UdpKey, 7443).ToString());
        _pskHex = AddLabeled(root, "PSK (hex)", sp.GetString(PskHexKey, "") ?? "");

        _fullTunnel = new CheckBox(this) { Text = "Full tunnel (all traffic through the exit node)" };
        _fullTunnel.Checked = sp.GetBoolean(FullTunnelKey, false);
        root.AddView(_fullTunnel);

        var connect = new Button(this) { Text = "Connect" };
        connect.Click += (_, _) => Connect();
        root.AddView(connect);

        var disconnect = new Button(this) { Text = "Disconnect" };
        disconnect.Click += (_, _) => StartService(new Intent(this, typeof(IdNetVpnService)).SetAction(IdNetVpnService.ActionStop));
        root.AddView(disconnect);

        _status = new TextView(this);
        root.AddView(_status);

        SetContentView(root);

        // The ongoing-connection notification needs runtime consent on Android 13+.
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu && (int)CheckSelfPermission("android.permission.POST_NOTIFICATIONS") != 0 /* PackageManager.PERMISSION_GRANTED */)
            RequestPermissions(["android.permission.POST_NOTIFICATIONS"], 0);

        // Tapping a system "always-on VPN" toggle starts us with no UI intent — just show status; the service is what matters.
    }

    private void Connect()
    {
        if (!int.TryParse(_tcpPort.Text, out var tcp) || !int.TryParse(_udpPort.Text, out var udp)) { _status.Text = "bad port"; return; }
        byte[] psk;
        try { psk = Convert.FromHexString((_pskHex.Text ?? "").Trim()); } catch { _status.Text = "PSK must be hex"; return; }

        // Persist before connecting so the system can restart the service unattended (always-on VPN).
        GetSharedPreferences("idnet", FileCreationMode.Private)!.Edit()!
            .PutString(HostKey, _host.Text ?? "").PutInt(TcpKey, tcp).PutInt(UdpKey, udp)
            .PutString(PskHexKey, _pskHex.Text ?? "").PutBoolean(FullTunnelKey, _fullTunnel.Checked).Apply();

        // MVP: literal IPv4 only (the CLI resolves names; a resolver can be added here later).
        if (!IPAddress.TryParse((_host.Text ?? "").Trim(), out var ip)) { _status.Text = "server must be an IPv4 address"; return; }

        IdNetVpnService.PendingConfig = new ConnectionConfig(
            new IPEndPoint(ip, tcp), new IPEndPoint(ip, udp), psk, _fullTunnel.Checked, DnsServers: [IPAddress.Parse("1.1.1.1")]);

        // The system requires explicit consent for the first VPN launch of a session; afterwards Prepare() returns non-null.
        if (VpnService.Prepare(this) is null) { StartActivityForResult(new Intent(this, typeof(VpnService)), VpnConsentRequest); return; }
        StartVpn();
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == VpnConsentRequest && resultCode == Result.Ok) StartVpn(); // consent granted -> proceed
        else _status.Text = "VPN permission denied";
    }

    private void StartVpn() => StartForegroundService(new Intent(this, typeof(IdNetVpnService)));

    private static EditText AddLabeled(LinearLayout parent, string label, string value)
    {
        parent.AddView(new TextView(parent.Context!) { Text = label });
        var edit = new EditText(parent.Context!) { Text = value };
        parent.AddView(edit);
        return edit;
    }

    private static EditText AddNumeric(LinearLayout parent, string label, string value)
    {
        var e = AddLabeled(parent, label, value);
        e.InputType = Android.Text.InputTypes.ClassNumber; // numeric keyboard for ports
        return e;
    }
}
