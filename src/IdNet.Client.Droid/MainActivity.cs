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

namespace IdNet.Client.Droid;

[Activity(Label = "idnet", MainLauncher = true, Theme = "@android:style/Theme.Material.Light.NoActionBar")]
public sealed class MainActivity : Activity
{
    private const int VpnConsentRequest = 1;
    private const int PickAppsRequest = 2;

    private List<Profile> _profiles = [];
    private Spinner _spinner = null!;
    private ArrayAdapter<string> _names = null!;
    private bool _switching;
    private int _active;

    private Button _toggleBtn = null!, _settingsBtn = null!;
    private TextView _summary = null!, _status = null!;
    private LinearLayout _updateRow = null!;
    private TextView _updateText = null!;
    private Button _installBtn = null!;
    private CheckBox _fullTunnelCb = null!;
    private CheckBox _dnsDohCb = null!;
    private LinearLayout _dohProviderRow = null!;
    private Spinner _dohProviderSpinner = null!;
    private EditText _dohUrlEdit = null!;
    private bool _switchingDohProvider;
    private CheckBox _tcpTransportCb = null!;
    private TextView _appsLabel = null!;
    private List<string> _selectedApps = [];
    private Spinner _gatewaySpinner = null!;
    private TextView _gatewayLabel = null!;
    private LinearLayout _gatewayRow = null!;
    private List<string> _gatewayIds = [];
    private List<string> _gatewayNames = [];

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        var form = new LinearLayout(this) { Orientation = Orientation.Vertical };
        form.SetPadding(48, 96, 48, 128);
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

        // DNS mode (plan dns-two-mode-unification): checked = direct-doh — the phone's DNS is answered on the tunnel fd
        // (zone names from the peer list, foreign names over DoH from the phone's own connection); off = system, the
        // phone's resolvers untouched. Takes effect on the next connect.
        _dnsDohCb = new CheckBox(this) { Text = "Resolve names over DoH (direct — from this phone's own connection). Off = system DNS (don't touch)" };
        form.AddView(_dnsDohCb, Lp(LinearLayout.LayoutParams.MatchParent));
        _dnsDohCb.CheckedChange += (_, e) =>
        {
            var settings = ProfileStore.LoadConnectionSettings(this);
            ProfileStore.SaveConnectionSettings(this, settings with { DnsMode = e.IsChecked ? "direct-doh" : "system" });
            UpdateDohProviderVisibility();
        };

        // The direct-doh provider editor: preset spinner + a free-text URL field for the custom slot (IdNet.Core.DohProviders).
        _dohProviderRow = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var providerLabel = new TextView(this) { TextSize = 12f }; providerLabel.Text = "DoH provider";
        _dohProviderRow.AddView(providerLabel, Lp(LinearLayout.LayoutParams.MatchParent));
        _dohProviderSpinner = new Spinner(this);
        _dohProviderRow.AddView(_dohProviderSpinner, Lp(LinearLayout.LayoutParams.MatchParent));
        var dohAdapter = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerItem, DohProviderChoices());
        dohAdapter.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
        _dohProviderSpinner.Adapter = dohAdapter;
        _dohProviderSpinner.ItemSelected += OnDohProviderSelected;
        _dohUrlEdit = new EditText(this) { Hint = "DoH endpoint: absolute http(s) URL" };
        _dohProviderRow.AddView(_dohUrlEdit, Lp(LinearLayout.LayoutParams.MatchParent));
        _dohUrlEdit.TextChanged += (_, _) => { if (CustomProviderSelected) PersistCustomDohUrl(); };
        var dohLp = Lp(LinearLayout.LayoutParams.MatchParent); dohLp.TopMargin = 4;
        form.AddView(_dohProviderRow, dohLp);

        // Data-plane transport (plan tcp-data-transport): a manual "UDP is bad here" switch — takes effect on the next connect.
        _tcpTransportCb = new CheckBox(this) { Text = "TCP transport (relay all traffic over TCP; for networks where UDP is lossy or blocked)" };
        form.AddView(_tcpTransportCb, Lp(LinearLayout.LayoutParams.MatchParent));
        _tcpTransportCb.CheckedChange += (_, e) =>
        {
            var settings = ProfileStore.LoadConnectionSettings(this);
            ProfileStore.SaveConnectionSettings(this, settings with { Transport = e.IsChecked ? "tcp" : "udp" });
        };

        var appsRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var bApps = new Button(this) { Text = "Apps…" }; bApps.Click += (_, _) => PickApps();
        appsRow.AddView(bApps, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.WrapContent, LinearLayout.LayoutParams.WrapContent));
        _appsLabel = new TextView(this) { TextSize = 12f };
        appsRow.AddView(_appsLabel, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent));
        var appsLp = Lp(LinearLayout.LayoutParams.MatchParent); appsLp.TopMargin = 8;
        form.AddView(appsRow, appsLp);

        _gatewayRow = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _gatewayLabel = new TextView(this) { TextSize = 13f }; _gatewayLabel.Text = "Exit node: auto";
        _gatewayRow.AddView(_gatewayLabel, Lp(LinearLayout.LayoutParams.MatchParent));
        _gatewaySpinner = new Spinner(this);
        _gatewayRow.AddView(_gatewaySpinner, Lp(LinearLayout.LayoutParams.MatchParent));
        _gatewaySpinner.ItemSelected += OnGatewayItemSelected;
        var gwLp = Lp(LinearLayout.LayoutParams.MatchParent); gwLp.TopMargin = 8;
        form.AddView(_gatewayRow, gwLp);
        _gatewayRow.Visibility = ViewStates.Gone;

        _toggleBtn = new Button(this) { TextSize = 20f };
        var btnLp = Lp(LinearLayout.LayoutParams.MatchParent); btnLp.TopMargin = 48;
        form.AddView(_toggleBtn, btnLp);
        _toggleBtn.Click += (_, _) => { if (IdNetVpnService.TunnelUp) Disconnect(); else Connect(); };

        var row = Row(form);
        _settingsBtn = AddButton(row, "⚙ Settings", (_, _) => StartActivity(typeof(ProfileSettingsActivity)));
        AddButton(row, "Peers…", (_, _) => StartActivity(typeof(PeerListActivity))); // mesh peer panel (plan mesh-inter-device-access)
        AddButton(row, "Show log", (_, _) => StartActivity(typeof(LogActivity)));

        _status = new TextView(this) { TextSize = 16f };
        var stLp = Lp(LinearLayout.LayoutParams.MatchParent); stLp.TopMargin = 24;
        form.AddView(_status, stLp);

        var verLine = new TextView(this) { TextSize = 12f }; verLine.Text = $"idnet v{AppVersion.Current}";
        form.AddView(verLine, Lp(LinearLayout.LayoutParams.MatchParent));

        // Persistent update prompt (plan client-auto-update task 13): shown while an offer stands — re-offered on every resume until the user installs or dismisses this version.
        _updateRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        _updateText = new TextView(this) { TextSize = 13f, Gravity = Android.Views.GravityFlags.CenterVertical };
        _updateRow.AddView(_updateText, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WrapContent, 1f));
        _installBtn = new Button(this) { Text = "Install" }; _installBtn.Click += (_, _) => UpdateAction();
        _updateRow.AddView(_installBtn, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.WrapContent, LinearLayout.LayoutParams.WrapContent));
        var dismissBtn = new Button(this) { Text = "Dismiss" }; dismissBtn.Click += (_, _) => UpdateFlow.Dismiss(); // quiet for THIS version only — a newer offer prompts again
        _updateRow.AddView(dismissBtn, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.WrapContent, LinearLayout.LayoutParams.WrapContent));
        var upLp = Lp(LinearLayout.LayoutParams.MatchParent); upLp.TopMargin = 8;
        form.AddView(_updateRow, upLp);
        _updateRow.Visibility = ViewStates.Gone;

        IdNetVpnService.StateChanged += OnTunnelState;
        UpdateFlow.Changed += OnUpdateFlow; // offer/download/error transitions arrive from the control + download threads (named handler: unsubscribes symmetrically in OnDestroy)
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
        _dnsDohCb.Checked = settings.DohEnabled;
        _tcpTransportCb.Checked = settings.EffectiveTransport == IdNet.Core.Mesh.DataTransport.Tcp;
        LoadDohProviderUi(settings);
        _selectedApps = [.. settings.AllowedApps];
        UpdateAppsLabel();
        UpdateUi();
        UpdateFlow.EnsureDownloading(); // resume is the retry hook for a failed pre-download (no-op unless an undismissed offer stands with nothing staged)
    }

    protected override void OnDestroy()
    {
        IdNetVpnService.StateChanged -= OnTunnelState;
        UpdateFlow.Changed -= OnUpdateFlow;
        base.OnDestroy();
    }

    private void OnUpdateFlow() => RunOnUiThread(RenderUpdate); // offer/download/error transitions arrive from the control + download threads

    private void ReloadItems()
    {
        (_profiles, var active) = ProfileStore.Load(this);
        _active = Math.Min(active, _profiles.Count - 1);

        var displayNames = new List<string>();
        foreach (var p in _profiles) displayNames.Add(p.Name);

        _names = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerItem, displayNames);
        _names.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
        _switching = true;
        _spinner.Adapter = _names;
        _spinner.SetSelection(Math.Clamp(_active, 0, displayNames.Count - 1));
        _switching = false;
    }

    private void SelectItem(int position)
    {
        _active = position;
        ProfileStore.Save(this, _profiles, _active);
        UpdateUi();
    }

    // Position 0 is "auto"; item i (i >= 1) maps to gateway index i-1 in _gatewayIds.
    private void OnGatewayItemSelected(object? sender, AdapterView.ItemSelectedEventArgs e)
    {
        // Swapping the adapter posts an async ItemSelected(0); ignore stale events that no longer match
        // the current selection (same guard pattern as the profile spinner above).
        if (_gatewaySpinner.SelectedItemPosition != e.Position) return;
        var settings = ProfileStore.LoadConnectionSettings(this);
        string? nodeIdHex = null;
        string name = "auto";
        if (e.Position > 0 && e.Position <= _gatewayIds.Count)
        {
            nodeIdHex = _gatewayIds[e.Position - 1];
            name = _gatewayNames[e.Position - 1];
        }
        ProfileStore.SaveConnectionSettings(this, settings with { PreferredExitNodeId = nodeIdHex });
        _gatewayLabel.Text = nodeIdHex is null ? "Exit node: auto" : $"Exit node: {name}";
        AppLog.Add(nodeIdHex is null ? "gateway: preference cleared (auto)" : $"gateway: selected {nodeIdHex}");
        IdNetVpnService.ActiveNode?.SetPreferredGateway(nodeIdHex);
    }

    private void OnTunnelState() => RunOnUiThread(UpdateUi);

    private void UpdateUi()
    {
        var up = IdNetVpnService.TunnelUp;
        _toggleBtn.Text = up ? "Disconnect" : "Connect";
        _toggleBtn.SetBackgroundColor(up ? Color.ParseColor("#D9534F") : Color.ParseColor("#5CB85C"));

        if (_active < _profiles.Count)
        {
            var p = _profiles[_active];
            _summary.Text = $"{p.Host}:{p.TcpPort} · udp {p.UdpPort}";
        }

        if (up) _status.Text = $"connected — {IdNetVpnService.ConnectedIp}";
        else if (_lastShown is true || WasConnecting) { _status.Text = "disconnected"; WasConnecting = false; }
        _lastShown = up;

                var node = IdNetVpnService.ActiveNode;
        var gateways = node?.GetAvailableGateways() ?? [];
        if (up && gateways.Count > 0)
        {
            _gatewayRow.Visibility = ViewStates.Visible;
            // Rebuild the adapter only when the gateway set changed — every swap posts an async ItemSelected(0).
            if (_gatewayIds.Count != gateways.Count || !gateways.All(g => _gatewayIds.Contains(g.NodeIdHex)))
            {
                var items = new List<string> { "auto (first available)" };
                _gatewayIds = [];
                _gatewayNames = [];
                foreach (var g in gateways)
                {
                    _gatewayIds.Add(g.NodeIdHex);
                    _gatewayNames.Add(g.Name);
                    items.Add($"{g.Name}{(g.OverlayIp is not null ? $", {g.OverlayIp}" : "")} ({g.NodeIdHex})");
                }
                var gwAdapter = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerItem, items);
                gwAdapter.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
                _gatewaySpinner.Adapter = gwAdapter;
            }

            // Mirror the saved preference only: "auto" stays auto until the user explicitly picks a gateway.
            int sel = 0;
            string? gwLabel = null;
            var settings = ProfileStore.LoadConnectionSettings(this);
            if (settings.PreferredExitNodeId is { } preferred)
            {
                var i = _gatewayIds.IndexOf(preferred);
                if (i >= 0) { sel = i + 1; gwLabel = _gatewayNames[i]; }
            }
            _gatewaySpinner.SetSelection(sel);
            _gatewayLabel.Text = gwLabel is null ? "Exit node: auto" : $"Exit node: {gwLabel}";
        }
        else
        {
            _gatewayRow.Visibility = ViewStates.Gone;
        }

        RenderUpdate();
    }

    // ---- update prompt (plan client-auto-update task 13) ----------------------------------------------------

    private void RenderUpdate()
    {
        var s = UpdateFlow.Current();
        if (s.Offer is null || s.Dismissed)
        {
            _updateRow.Visibility = ViewStates.Gone; // no offer, or this exact version was dismissed — quiet until it changes
            return;
        }

        _updateRow.Visibility = ViewStates.Visible;
        if (s.Error is not null)
        {
            _updateText.Text = $"update v{s.Offer.Version} failed — {s.Error}"; // visible error, e.g. sha256 mismatch — the button becomes the retry
            _installBtn.Text = "Retry";
        }
        else if (s.StagedApkPath is not null)
        {
            _updateText.Text = $"update available: v{s.Offer.Version} — ready to install"; // hash-verified APK staged in app files dir
            _installBtn.Text = "Install";
        }
        else if (s.Downloading)
        {
            _updateText.Text = $"downloading update v{s.Offer.Version}…"; // pre-download while connected ("auto" on Android — the install dialog itself is never auto-confirmed)
            _installBtn.Text = "Wait";
        }
        else
        {
            _updateText.Text = $"update available: v{s.Offer.Version}";
            _installBtn.Text = "Download"; // offer without a staged artifact yet (e.g. the pre-download failed earlier and was retried away) — fetch now
        }
    }

    private void UpdateAction()
    {
        var s = UpdateFlow.Current();
        if (s.StagedApkPath is not null)
        {
            var staged = UpdateFlow.StagedApkForInstall();
            if (staged is null) { Fail("no verified update to install — retry"); return; }
            AppLog.Add($"update: v{s.Offer?.Version} install requested from main screen");
            ApkInstaller.Install(this, staged); // PackageInstaller session; the SYSTEM dialog asks for confirmation — no silent install exists here
        }
        else
        {
            UpdateFlow.EnsureDownloading(); // Retry / Download label → kick the pipeline (guarded no-op if one is already running)
        }
    }

    // ---- DoH provider editor (plan dns-two-mode-unification) -------------------------------------------------

private static List<string> DohProviderChoices() => [.. IdNet.Core.Dns.DohProviders.PresetNames, "custom"];

// "custom" is the slot right after the presets.
private bool CustomProviderSelected => _dohProviderSpinner.SelectedItemPosition == IdNet.Core.Dns.DohProviders.PresetNames.Count;

private void OnDohProviderSelected(object? sender, AdapterView.ItemSelectedEventArgs e)
{
    // Swapping the adapter / resume-sync posts an async ItemSelected; ignore stale events (same guard pattern as the other spinners).
    if (_switchingDohProvider || _dohProviderSpinner.SelectedItemPosition != e.Position) return;
    UpdateDohProviderVisibility();
    var settings = ProfileStore.LoadConnectionSettings(this);
    if (e.Position >= 0 && e.Position < IdNet.Core.Dns.DohProviders.PresetNames.Count)
        ProfileStore.SaveConnectionSettings(this, settings with { DohProvider = IdNet.Core.Dns.DohProviders.PresetNames[e.Position] });
    else
        ProfileStore.SaveConnectionSettings(this, settings with { DohProvider = _dohUrlEdit.Text?.ToString()?.Trim() });
}

private void PersistCustomDohUrl()
{
    if (!CustomProviderSelected) return; // a preset selection owns the stored value — typing is only persisted for the custom slot
    var settings = ProfileStore.LoadConnectionSettings(this);
    ProfileStore.SaveConnectionSettings(this, settings with { DohProvider = _dohUrlEdit.Text?.ToString()?.Trim() });
}

private void UpdateDohProviderVisibility()
{
    _dohProviderRow.Visibility = _dnsDohCb.Checked ? ViewStates.Visible : ViewStates.Gone;
    _dohUrlEdit.Visibility = CustomProviderSelected ? ViewStates.Visible : ViewStates.Gone;
}

private void LoadDohProviderUi(ConnectionSettings settings)
{
    var value = settings.DohProvider?.Trim();
    var idx = -1;
    if (value is not null)
        for (var i = 0; i < IdNet.Core.Dns.DohProviders.PresetNames.Count; i++)
            if (string.Equals(IdNet.Core.Dns.DohProviders.PresetNames[i], value, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
    _switchingDohProvider = true;
    try
    {
        _dohProviderSpinner.SetSelection(idx >= 0 ? idx : IdNet.Core.Dns.DohProviders.PresetNames.Count); // a stored URL or junk → the custom slot
        _dohUrlEdit.Text = idx >= 0 ? "" : value ?? "";
        UpdateDohProviderVisibility();
    }
    finally { _switchingDohProvider = false; }
}

private bool? _lastShown;
    private bool WasConnecting;

    private void Connect()
    {
        if (_active >= _profiles.Count) return;
        AppLog.Add("connect pressed");
        var p = _profiles[_active];
        if (!IPAddress.TryParse(p.Host, out var ip)) { Fail($"profile '{p.Name}' has no valid IPv4 server host — fix it in ⚙ Settings → Edit"); return; }
        byte[] psk;
        try { psk = Convert.FromHexString(p.PskHex); } catch (FormatException) { Fail($"profile '{p.Name}' PSK is not hex — fix it in ⚙ Settings → Edit"); return; }
        if (string.IsNullOrWhiteSpace(p.NodeKeyHex) || string.IsNullOrWhiteSpace(p.Network))
        { Fail($"profile '{p.Name}': missing node key or network — import a fresh config in ⚙ Settings"); return; }

        var gs = ProfileStore.LoadConnectionSettings(this);
        // Connect-time validation mirrors the desktop rules (plan dns-two-mode-unification): a CUSTOM provider must be
        // an absolute http(s) URL — a bad value fails the connect instead of silently degrading.
        if (gs.DohEnabled && IdNet.Core.Dns.DohProviders.Resolve(gs.DohProvider) is null)
        { Fail($"profile's DoH provider '{gs.DohProvider}' is not a preset or absolute http(s) URL — fix it in the DNS block"); return; }

        var cfg = new ConnectionConfig(
            new IPEndPoint(ip, p.TcpPort), new IPEndPoint(ip, p.UdpPort), psk, gs.FullTunnel, AllowedApps: [.. gs.AllowedApps], Stealth: p.Stealth,
            NodeKeyHex: p.NodeKeyHex, NetworkId: p.Network, Name: p.DeviceName, PreferredExitNodeId: gs.PreferredExitNodeId, LocalSubnets: [.. gs.LocalSubnets],
            Transport: gs.EffectiveTransport, DohUrl: gs.DohEnabled ? IdNet.Core.Dns.DohProviders.Resolve(gs.DohProvider) : null);

        IdNetVpnService.PendingConfig = cfg;

        var prep = VpnService.Prepare(this);
        AppLog.Add(prep is null ? "vpn already approved — starting service" : "requesting vpn consent from system");
        if (prep is not null) { StartActivityForResult(prep, VpnConsentRequest); return; }
        StartVpn();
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
