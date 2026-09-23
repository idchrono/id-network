using Android.App;
using Android.Content;
using IdNet.Core;
using Android.Net;
using Android.OS;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using System.Net;
using System.Text.Json;

namespace IdNet.Droid;

[Activity(Label = "idnet", MainLauncher = true, Theme = "@android:style/Theme.Material.Light.NoActionBar")]
public sealed class MainActivity : Activity
{
    private const int VpnConsentRequest = 1;
    private const int PickAppsRequest = 2;

    private List<Profile> _profiles = [];
    private List<ChainProfile> _chains = [];
    private Spinner _spinner = null!;
    private ArrayAdapter<string> _names = null!;
    private bool _switching;
    private int _active;
    private int _activeChain = -1;

    private Button _toggleBtn = null!, _settingsBtn = null!;
    private TextView _summary = null!, _status = null!;
    private CheckBox _fullTunnelCb = null!;
    private TextView _appsLabel = null!;
    private List<string> _selectedApps = [];
    private LinearLayout _updateRow = null!;
    private TextView _updateText = null!;
    private ProgressBar _updateProgress = null!;
    private Button _updateBtn = null!;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        var form = new LinearLayout(this) { Orientation = Orientation.Vertical };
        form.SetPadding(48, 96, 48, 32);
        var scroll = new ScrollView(this); scroll.AddView(form); SetContentView(scroll);

        var title = new TextView(this) { TextSize = 26f }; title.Text = "idnet";
        form.AddView(title, Lp(LinearLayout.LayoutParams.MatchParent));

        _spinner = new Spinner(this);
        form.AddView(_spinner, Lp(LinearLayout.LayoutParams.MatchParent));
        _spinner.ItemSelected += (_, e) => { if (!_switching && e.Position >= 0 && _spinner.SelectedItemPosition == e.Position) SelectItem(e.Position); };

        _summary = new TextView(this) { TextSize = 13f };
        var sumLp = Lp(LinearLayout.LayoutParams.MatchParent); sumLp.TopMargin = 8;
        form.AddView(_summary, sumLp);

        _fullTunnelCb = new CheckBox(this) { Text = "Full tunnel (all traffic through the exit node)" };
        var ftLp = Lp(LinearLayout.LayoutParams.MatchParent); ftLp.TopMargin = 16;
        form.AddView(_fullTunnelCb, ftLp);
        _fullTunnelCb.CheckedChange += (_, e) =>
        {
            var settings = ProfileStore.LoadConnectionSettings(this);
            ProfileStore.SaveConnectionSettings(this, settings with { FullTunnel = e.IsChecked });
        };

        var appsRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var bApps = new Button(this) { Text = "Apps…" }; bApps.Click += (_, _) => PickApps();
        appsRow.AddView(bApps, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.WrapContent, LinearLayout.LayoutParams.WrapContent));
        _appsLabel = new TextView(this) { TextSize = 12f };
        appsRow.AddView(_appsLabel, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent));
        var appsLp = Lp(LinearLayout.LayoutParams.MatchParent); appsLp.TopMargin = 8;
        form.AddView(appsRow, appsLp);

        _toggleBtn = new Button(this) { TextSize = 20f };
        var btnLp = Lp(LinearLayout.LayoutParams.MatchParent); btnLp.TopMargin = 48;
        form.AddView(_toggleBtn, btnLp);
        _toggleBtn.Click += (_, _) => { if (IdNetVpnService.TunnelUp) Disconnect(); else Connect(); };

        var row = Row(form);
        _settingsBtn = AddButton(row, "⚙ Settings", (_, _) => StartActivity(typeof(ProfileSettingsActivity)));
        AddButton(row, "Show log", (_, _) => StartActivity(typeof(LogActivity)));

        _status = new TextView(this) { TextSize = 16f };
        var stLp = Lp(LinearLayout.LayoutParams.MatchParent); stLp.TopMargin = 24;
        form.AddView(_status, stLp);

        _updateRow = new LinearLayout(this) { Orientation = Orientation.Vertical, Visibility = ViewStates.Gone };
        var updateTopRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        updateTopRow.SetGravity(Android.Views.GravityFlags.CenterVertical);
        _updateText = new TextView(this) { TextSize = 14f };
        _updateBtn = new Button(this);
        _updateBtn.Click += (_, _) => OnUpdateButton();
        updateTopRow.AddView(_updateText, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WrapContent, 1f));
        updateTopRow.AddView(_updateBtn, Lp(LinearLayout.LayoutParams.WrapContent));
        _updateRow.AddView(updateTopRow, Lp(LinearLayout.LayoutParams.MatchParent));
        _updateProgress = new ProgressBar(this, null, Android.Resource.Attribute.ProgressBarStyleHorizontal) { Max = 100, Visibility = ViewStates.Gone };
        var progLp = Lp(LinearLayout.LayoutParams.MatchParent); progLp.TopMargin = 4;
        _updateRow.AddView(_updateProgress, progLp);
        var updLp = Lp(LinearLayout.LayoutParams.MatchParent); updLp.TopMargin = 16;
        form.AddView(_updateRow, updLp);

        var verLine = new TextView(this) { TextSize = 12f }; verLine.Text = $"idnet v{AppVersion.Current}";
        form.AddView(verLine, Lp(LinearLayout.LayoutParams.MatchParent));

        IdNetVpnService.StateChanged += OnTunnelState;
        IdNetVpnService.UpdateStateChanged += OnUpdateState;
        AppLog.Add("app opened");

        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu && (int)CheckSelfPermission("android.permission.POST_NOTIFICATIONS") != 0)
            RequestPermissions(["android.permission.POST_NOTIFICATIONS"], 0);
    }

    protected override void OnResume()
    {
        base.OnResume();
        ReloadItems();
        var settings = ProfileStore.LoadConnectionSettings(this);
        _fullTunnelCb.Checked = settings.FullTunnel;
        _selectedApps = [.. settings.AllowedApps];
        UpdateAppsLabel();
        UpdateUi();
    }

    protected override void OnDestroy()
    {
        IdNetVpnService.StateChanged -= OnTunnelState;
        IdNetVpnService.UpdateStateChanged -= OnUpdateState;
        base.OnDestroy();
    }

    private void ReloadItems()
    {
        (_profiles, var active, _chains, var activeChain) = ProfileStore.Load(this);
        _active = Math.Min(active, _profiles.Count - 1);
        _activeChain = Math.Clamp(activeChain, -1, _chains.Count - 1);

        var displayNames = new List<string>();
        foreach (var p in _profiles) displayNames.Add(p.Name);
        foreach (var c in _chains) displayNames.Add($"⛓ {c.Name}");

        _names = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerItem, displayNames);
        _names.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
        _switching = true;
        _spinner.Adapter = _names;
        var selIndex = _activeChain >= 0 ? _profiles.Count + _activeChain : _active;
        _spinner.SetSelection(Math.Clamp(selIndex, 0, displayNames.Count - 1));
        _switching = false;
    }

    private void SelectItem(int position)
    {
        if (position < _profiles.Count)
        {
            _active = position;
            _activeChain = -1;
        }
        else
        {
            _activeChain = position - _profiles.Count;
        }
        ProfileStore.Save(this, _profiles, _active, _chains, _activeChain);
        UpdateUi();
    }

    private void OnTunnelState() => RunOnUiThread(UpdateUi);
    private void OnUpdateState() => RunOnUiThread(UpdateUi);

    private void UpdateUi()
    {
        var up = IdNetVpnService.TunnelUp;
        _toggleBtn.Text = up ? "Disconnect" : "Connect";
        _toggleBtn.SetBackgroundColor(up ? Color.ParseColor("#D9534F") : Color.ParseColor("#5CB85C"));

        if (_activeChain >= 0 && _activeChain < _chains.Count)
        {
            var chain = _chains[_activeChain];
            var hop0Name = FindProfileName(chain.ProfileIds.ElementAtOrDefault(0)) ?? "?";
            var hop1Name = FindProfileName(chain.ProfileIds.ElementAtOrDefault(1)) ?? "?";
            _summary.Text = $"chain: {hop0Name} → {hop1Name}";
        }
        else if (_active < _profiles.Count)
        {
            var p = _profiles[_active];
            _summary.Text = $"{p.Host}:{p.TcpPort} · udp {p.UdpPort}";
        }

        if (up) _status.Text = $"connected — {IdNetVpnService.ConnectedIp}";
        else if (_lastShown is true || WasConnecting) { _status.Text = "disconnected"; WasConnecting = false; }
        _lastShown = up;

        var offer = IdNetVpnService.UpdateOffer;
        var ready = IdNetVpnService.UpdateFile;
        var status = IdNetVpnService.UpdateStatus;
        if (ready is not null && File.Exists(ready))
        {
            _updateRow.Visibility = ViewStates.Visible;
            _updateProgress.Visibility = ViewStates.Gone;
            _updateText.Text = offer is null ? $"v{AppVersion.Current} → v{IdNetVpnService.UpdateVersion ?? "?"} downloaded — install to apply" : $"v{AppVersion.Current} → v{offer.Version} downloaded — install to apply";
            _updateBtn.Text = "Install";
            _updateBtn.Enabled = true;
            return;
        }
        if (offer is null) { _updateRow.Visibility = ViewStates.Gone; return; }
        _updateRow.Visibility = ViewStates.Visible;
        if (status is not null && status.StartsWith("downloading"))
        {
            var pct = 0;
            var parts = status.Split(' ', '%');
            if (parts.Length >= 2 && int.TryParse(parts[1], out var parsed)) pct = parsed;
            _updateProgress.Visibility = ViewStates.Visible;
            _updateProgress.Progress = pct;
            _updateText.Text = $"v{AppVersion.Current} → v{offer.Version} · downloading… {pct}% of {(offer.Size / 1024 / 1024)} MB";
            _updateBtn.Text = "…";
            _updateBtn.Enabled = false;
        }
        else if (status is not null && status.StartsWith("error"))
        {
            _updateProgress.Visibility = ViewStates.Gone;
            _updateText.Text = $"v{AppVersion.Current} → v{offer.Version} · failed: {status}";
            _updateBtn.Text = "retry";
            _updateBtn.Enabled = true;
        }
        else
        {
            _updateProgress.Visibility = ViewStates.Gone;
            _updateText.Text = $"v{AppVersion.Current} → v{offer.Version} available ({(offer.Size / 1024 / 1024)} MB)";
            _updateBtn.Text = "Update";
            _updateBtn.Enabled = true;
        }
    }

    private string? FindProfileName(string? profileId)
    {
        if (profileId is null) return null;
        for (int i = 0; i < _profiles.Count; i++)
            if (_profiles[i].ClientId == profileId || _profiles[i].NodeKeyHex == profileId) return _profiles[i].Name;
        return null;
    }

    private void OnUpdateButton()
    {
        var ready = IdNetVpnService.UpdateFile;
        if (ready is not null && File.Exists(ready)) { InstallUpdate(ready); return; }
        if (IdNetVpnService.UpdateOffer is null) return;
        AppLog.Add("update: download requested");
        StartService(new Intent(this, typeof(IdNetVpnService)).SetAction(IdNetVpnService.ActionDownloadUpdate));
    }

    private void InstallUpdate(string apkPath)
    {
        IdnetUpdateProvider.File = apkPath;
        var uri = Android.Net.Uri.Parse($"content://{IdnetUpdateProvider.Authority}/{System.IO.Path.GetFileName(apkPath)}")!;
        var intent = new Intent(Intent.ActionView)
            .SetDataAndType(uri, "application/vnd.android.package-archive")
            .AddFlags(ActivityFlags.NewTask | ActivityFlags.GrantReadUriPermission);
        AppLog.Add("update: launching system installer");
        try { StartActivity(intent); }
        catch (Exception ex) { Fail($"installer launch failed: {ex.Message}"); }
    }

    private bool? _lastShown;
    private bool WasConnecting;

    private void Connect()
    {
        if (_activeChain >= 0 && _activeChain < _chains.Count)
        {
            ConnectChain(_chains[_activeChain]);
            return;
        }

        if (_active >= _profiles.Count) return;
        AppLog.Add("connect pressed");
        var p = _profiles[_active];
        if (!IPAddress.TryParse(p.Host, out var ip)) { Fail($"profile '{p.Name}' has no valid IPv4 server host — fix it in ⚙ Settings → Edit"); return; }
        byte[] psk;
        try { psk = Convert.FromHexString(p.PskHex); } catch (FormatException) { Fail($"profile '{p.Name}' PSK is not hex — fix it in ⚙ Settings → Edit"); return; }
        if (string.IsNullOrWhiteSpace(p.NodeKeyHex) || string.IsNullOrWhiteSpace(p.Network))
        { Fail($"profile '{p.Name}': missing node key or network — import a fresh config in ⚙ Settings"); return; }

        var gs = ProfileStore.LoadConnectionSettings(this);
        var cfg = new ConnectionConfig(
            new IPEndPoint(ip, p.TcpPort), new IPEndPoint(ip, p.UdpPort), psk, gs.FullTunnel, AllowedApps: [.. gs.AllowedApps], Stealth: p.Stealth,
            NodeKeyHex: p.NodeKeyHex, NetworkId: p.Network, Name: p.DeviceName);

        IdNetVpnService.PendingConfig = cfg;
        IdNetVpnService.PendingChainConfig = null;

        var prep = VpnService.Prepare(this);
        AppLog.Add(prep is null ? "vpn already approved — starting service" : "requesting vpn consent from system");
        if (prep is not null) { StartActivityForResult(prep, VpnConsentRequest); return; }
        StartVpn();
    }

    private void ConnectChain(ChainProfile chain)
    {
        if (chain.ProfileIds.Count != 2) { Fail($"chain '{chain.Name}' must have exactly 2 profiles"); return; }

        var hop0Profile = FindProfileById(chain.ProfileIds[0]);
        var hop1Profile = FindProfileById(chain.ProfileIds[1]);
        if (hop0Profile is null) { Fail($"chain '{chain.Name}': hop 0 profile not found"); return; }
        if (hop1Profile is null) { Fail($"chain '{chain.Name}': hop 1 profile not found"); return; }

        AppLog.Add($"chain connect pressed: {chain.Name}");

        var hop0Cfg = BuildConnectionConfig(hop0Profile);
        if (hop0Cfg is null) { Fail($"chain '{chain.Name}': hop 0 profile '{hop0Profile.Name}' is invalid"); return; }
        var hop1Cfg = BuildConnectionConfig(hop1Profile);
        if (hop1Cfg is null) { Fail($"chain '{chain.Name}': hop 1 profile '{hop1Profile.Name}' is invalid"); return; }

        IdNetVpnService.PendingChainConfig = new ChainConnectionConfig(chain.Name, hop0Cfg, hop1Cfg);
        IdNetVpnService.PendingConfig = null;

        var prep = VpnService.Prepare(this);
        AppLog.Add(prep is null ? "vpn already approved — starting chain service" : "requesting vpn consent for chain");
        if (prep is not null) { StartActivityForResult(prep, VpnConsentRequest); return; }
        StartVpn();
    }

    private ConnectionConfig? BuildConnectionConfig(Profile p)
    {
        if (!IPAddress.TryParse(p.Host, out var ip)) return null;
        byte[] psk;
        try { psk = Convert.FromHexString(p.PskHex); } catch { return null; }
        if (string.IsNullOrWhiteSpace(p.NodeKeyHex) || string.IsNullOrWhiteSpace(p.Network)) return null;
        var gs = ProfileStore.LoadConnectionSettings(this);
        return new ConnectionConfig(
            new IPEndPoint(ip, p.TcpPort), new IPEndPoint(ip, p.UdpPort), psk, gs.FullTunnel, AllowedApps: [.. gs.AllowedApps], Stealth: p.Stealth,
            NodeKeyHex: p.NodeKeyHex, NetworkId: p.Network, Name: p.DeviceName);
    }

    private Profile? FindProfileById(string id)
    {
        foreach (var p in _profiles)
            if (p.ClientId == id || p.NodeKeyHex == id) return p;
        return null;
    }

    private void Disconnect()
    {
        _status.Text = "disconnecting…";
        AppLog.Add("disconnect pressed");
        StartService(new Intent(this, typeof(IdNetVpnService)).SetAction(IdNetVpnService.ActionStop));
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == VpnConsentRequest)
        {
            if (resultCode == Result.Ok) StartVpn(); else _status.Text = "VPN permission denied";
            return;
        }
        if (requestCode == PickAppsRequest && resultCode == Result.Ok)
        {
            if (data?.GetStringExtra(AppPickerActivity.ExtraSelectedJson) is string json)
            {
                _selectedApps = JsonSerializer.Deserialize<List<string>>(json) ?? [];
                var settings = ProfileStore.LoadConnectionSettings(this);
                ProfileStore.SaveConnectionSettings(this, settings with { AllowedApps = [.. _selectedApps] });
                UpdateAppsLabel();
            }
        }
    }

    private void PickApps()
    {
        var i = new Intent(this, typeof(AppPickerActivity));
        i.PutExtra(AppPickerActivity.ExtraSelectedJson, JsonSerializer.Serialize(_selectedApps));
        StartActivityForResult(i, PickAppsRequest);
    }

    private void UpdateAppsLabel() =>
        _appsLabel.Text = _selectedApps.Count == 0 ? "via VPN apps: ALL" : $"via VPN apps: {_selectedApps.Count} selected";

    private void Fail(string message)
    {
        _status.Text = message; AppLog.Add($"validation: {message}");
        Toast.MakeText(this, message, ToastLength.Short)?.Show();
    }

    private void StartVpn()
    {
        WasConnecting = true; _status.Text = "connecting…"; UpdateUi();
        try { StartForegroundService(new Intent(this, typeof(IdNetVpnService))); AppLog.Add("vpn service started"); }
        catch (Exception ex) { _status.Text = $"start failed: {ex.Message}"; Toast.MakeText(this, ex.Message, ToastLength.Long)?.Show(); AppLog.Add($"ERROR starting service: {ex}"); }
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
        row.AddView(b, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WrapContent, 1f));
        return b;
    }

    private static LinearLayout.LayoutParams Lp(int width) => new(width, LinearLayout.LayoutParams.WrapContent);
}
