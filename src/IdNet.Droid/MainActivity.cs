using Android.App;
using Android.Content;
using IdNet.Core;
using Android.Net;
using Android.OS;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using System.Net;

namespace IdNet.Droid;

/// <summary>Main screen, kept deliberately friendly: pick a profile in the combobox, press one big button that toggles
/// Connect/Disconnect by itself (driven by real tunnel state from the service), open ⚙ Settings for all profile
/// management, and Show log for diagnostics. Profiles live in ProfileStore; this screen reloads them on resume.</summary>
[Activity(Label = "idnet", MainLauncher = true, Theme = "@android:style/Theme.Material.Light.NoActionBar")] // NoActionBar: the default theme's title bar floats over our controls
public sealed class MainActivity : Activity
{
    private const int VpnConsentRequest = 1;

    private List<Profile> _profiles = [];
    private Spinner _spinner = null!;
    private ArrayAdapter<string> _names = null!;
    private bool _switching; // suppresses the selection handler while we programmatically reload the list
    private int _active;     // index of the profile Connect will use

    private Button _toggleBtn = null!, _settingsBtn = null!;
    private TextView _summary = null!, _status = null!;
    private LinearLayout _updateRow = null!;
    private TextView _updateText = null!;
    private ProgressBar _updateProgress = null!;
    private Button _updateBtn = null!;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        var form = new LinearLayout(this) { Orientation = Orientation.Vertical };
        form.SetPadding(48, 96, 48, 32); // top padding clears the status bar — controls under it swallow taps
        var scroll = new ScrollView(this); scroll.AddView(form); SetContentView(scroll);

        var title = new TextView(this) { TextSize = 26f }; title.Text = "idnet";
        form.AddView(title, Lp(LinearLayout.LayoutParams.MatchParent));

        _spinner = new Spinner(this);
        form.AddView(_spinner, Lp(LinearLayout.LayoutParams.MatchParent));
        // Spinner posts stale ItemSelected events (e.g. from adapter swaps) that lag behind the real selection — only
        // honour an event whose position still matches where the spinner actually sits, else it rolls back.
        _spinner.ItemSelected += (_, e) => { if (!_switching && e.Position >= 0 && _spinner.SelectedItemPosition == e.Position) SelectProfile(e.Position); };

        _summary = new TextView(this) { TextSize = 13f }; // one-liner describing the selected profile: host, ports, flags
        var sumLp = Lp(LinearLayout.LayoutParams.MatchParent); sumLp.TopMargin = 8;
        form.AddView(_summary, sumLp);

        _toggleBtn = new Button(this) { TextSize = 20f }; // one button for both directions — its label mirrors tunnel state
        var btnLp = Lp(LinearLayout.LayoutParams.MatchParent); btnLp.TopMargin = 48;
        form.AddView(_toggleBtn, btnLp);
        _toggleBtn.Click += (_, _) => { if (IdNetVpnService.TunnelUp) Disconnect(); else Connect(); };

        var row = Row(form); // secondary actions stay out of the way but visible
        _settingsBtn = AddButton(row, "⚙ Settings", (_, _) => StartActivity(typeof(ProfileSettingsActivity)));
        AddButton(row, "Show log", (_, _) => StartActivity(typeof(LogActivity)));

        _status = new TextView(this) { TextSize = 16f };
        var stLp = Lp(LinearLayout.LayoutParams.MatchParent); stLp.TopMargin = 24;
        form.AddView(_status, stLp);

        // Update row: appears when the server offers a newer build (in-band, while the tunnel is up) or a
        // verified APK is already on disk. Hidden otherwise — no clutter for up-to-date phones.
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

        // Version line sits below the controls (it overlapped them at the top); same stamp as the server binary.
        var verLine = new TextView(this) { TextSize = 12f }; verLine.Text = $"idnet v{AppVersion.Current}";
        form.AddView(verLine, Lp(LinearLayout.LayoutParams.MatchParent));

        IdNetVpnService.StateChanged += OnTunnelState; // flip the button the moment the tunnel really goes up/down
        IdNetProxyService.StateChanged += OnTunnelState; // separate service (no VPN icon)
        IdNetVpnService.UpdateStateChanged += OnUpdateState; // download progress / offer changes come off service threads
        IdNetProxyService.UpdateStateChanged += OnUpdateState;
        AppLog.Add("app opened");

        // The ongoing-connection notification needs runtime consent on Android 13+.
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu && (int)CheckSelfPermission("android.permission.POST_NOTIFICATIONS") != 0 /* PackageManager.PERMISSION_GRANTED */)
            RequestPermissions(["android.permission.POST_NOTIFICATIONS"], 0);

        // Tapping a system "always-on VPN" toggle starts us with no UI intent — just show status; the service is what matters.
    }

    protected override void OnResume()
    {
        base.OnResume();
        ReloadProfiles(); // settings window (or an editor there) may have added/renamed/deleted profiles while we were away
        UpdateUi();
    }

    protected override void OnDestroy()
    {
        IdNetVpnService.StateChanged -= OnTunnelState;
        IdNetProxyService.StateChanged -= OnTunnelState;
        IdNetVpnService.UpdateStateChanged -= OnUpdateState;
        IdNetProxyService.UpdateStateChanged -= OnUpdateState;
        base.OnDestroy();
    }

    private void ReloadProfiles()
    {
        (_profiles, var active) = ProfileStore.Load(this);
        _active = Math.Min(active, _profiles.Count - 1); // list may have shrunk while settings was open
        _names = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerItem, _profiles.Select(p => p.Name).ToList());
        _names.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
        _switching = true;
        _spinner.Adapter = _names; // a fresh adapter every resume — no stale rows after deletions (notifyDataSetChanged on Spinner leaves the old selection text)
        _spinner.SetSelection(_active);
        _switching = false;
    }

    private void SelectProfile(int index)
    {
        if (index >= _profiles.Count) return;
        _active = index;
        ProfileStore.Save(this, _profiles, index); // remember where we were for next launch / always-on restart
        UpdateUi();
    }

    private void OnTunnelState() => RunOnUiThread(UpdateUi); // service fires from worker threads
    private void OnUpdateState() => RunOnUiThread(UpdateUi); // same — update state changes arrive from service threads

    /// <summary>Update row: offer (download it) / in-flight progress / verified file (install it) / failure (retry).
    /// A verified file stays actionable after a disconnect — installing it needs no tunnel.</summary>
    private void UpdateUi()
    {
        var up = IsTunnelUp;
        _toggleBtn.Text = up ? "Disconnect" : "Connect";
        _toggleBtn.SetBackgroundColor(up ? Color.ParseColor("#D9534F") : Color.ParseColor("#5CB85C")); // red = active call to stop, green = go
        var p = _active < _profiles.Count ? _profiles[_active] : null;
        if (p is not null)
            _summary.Text = $"{p.Host}:{p.TcpPort} · udp {p.UdpPort}{(p.ProxyMode ? " · proxy (no VPN icon)" : p.FullTunnel ? " · full tunnel" : "")}{(p.Dns.Count > 0 ? $" · dns {p.Dns.Count}" : "")}" +
                              $"{(p.DohEnabled && !p.ProxyMode ? $" · doh ({p.DohRoute})" : "")}" +
                              $" · apps {(p.Apps.Count == 0 ? "ALL" : p.Apps.Count.ToString())}";

        if (up) _status.Text = $"connected — {GetConnectedIp()}"; // green comes with the button; keep text plain
        else if (_lastShown is true || WasConnecting) { _status.Text = "disconnected"; WasConnecting = false; } // falling edge only: never clobbers validation errors shown while idle
        _lastShown = up;

        var offer = GetUpdateOffer();
        var ready = GetUpdateFile();
        var status = GetUpdateStatus();
        if (ready is not null && File.Exists(ready))
        {
            _updateRow.Visibility = ViewStates.Visible;
            _updateProgress.Visibility = ViewStates.Gone;
            _updateText.Text = offer is null ? $"v{AppVersion.Current} → v{GetUpdateVersion() ?? "?"} downloaded — install to apply" : $"v{AppVersion.Current} → v{offer.Version} downloaded — install to apply";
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

    private static bool IsTunnelUp => IdNetVpnService.TunnelUp || IdNetProxyService.TunnelUp;
    private static string? GetConnectedIp() => IdNetVpnService.ConnectedIp ?? IdNetProxyService.ConnectedIp;
    private static Core.UpdateOffer? GetUpdateOffer() => IdNetVpnService.UpdateOffer ?? IdNetProxyService.UpdateOffer;
    private static string? GetUpdateFile() => IdNetVpnService.UpdateFile ?? IdNetProxyService.UpdateFile;
    private static string? GetUpdateVersion() => IdNetVpnService.UpdateVersion ?? IdNetProxyService.UpdateVersion;
    private static string? GetUpdateStatus() => IdNetVpnService.UpdateStatus ?? IdNetProxyService.UpdateStatus;

    private void OnUpdateButton()
    {
        var ready = GetUpdateFile();
        if (ready is not null && File.Exists(ready)) { InstallUpdate(ready); return; }
        if (GetUpdateOffer() is null) return; // row is visible only with an offer or a file
        AppLog.Add("update: download requested");
        StartService(new Intent(this, typeof(IdNetVpnService)).SetAction(IdNetVpnService.ActionDownloadUpdate));
    }

    /// <summary>Hands the verified APK to the system installer via the in-house content provider. On Android 11+
    /// the package installer shows its own "install apps from this source" consent screen when the per-app
    /// permission is not granted yet, so no pre-check is needed (the binding doesn't expose
    /// Settings.CanInstallPackages at all — and this project stays AndroidX-free).</summary>
    private void InstallUpdate(string apkPath)
    {
        IdnetUpdateProvider.File = apkPath;
        // The path segment must match the APK's file name — the provider resolves URIs by it (and rejects anything else).
        var uri = Android.Net.Uri.Parse($"content://{IdnetUpdateProvider.Authority}/{System.IO.Path.GetFileName(apkPath)}")!;
        var intent = new Intent(Intent.ActionView)
            .SetDataAndType(uri, "application/vnd.android.package-archive")
            .AddFlags(ActivityFlags.NewTask | ActivityFlags.GrantReadUriPermission);
        AppLog.Add("update: launching system installer");
        try { StartActivity(intent); }
        catch (Exception ex) { Fail($"installer launch failed: {ex.Message}"); }
    }

    private bool? _lastShown; // last rendered tunnel state — lets us print "disconnected" exactly once on the falling edge
    private bool WasConnecting; // suppresses our own "connecting…" line once the tunnel actually drops, without clobbering errors

    private void Connect()
    {
        if (_active >= _profiles.Count) return;
        AppLog.Add("connect pressed");
        var p = _profiles[_active]; // the combobox selection is the single source of truth — no form to validate against
        if (!IPAddress.TryParse(p.Host, out var ip)) { Fail($"profile '{p.Name}' has no valid IPv4 server host — fix it in ⚙ Settings → Edit"); return; }
        byte[] psk;
        try { psk = Convert.FromHexString(p.PskHex); } catch (FormatException) { Fail($"profile '{p.Name}' PSK is not hex — fix it in ⚙ Settings → Edit"); return; }
        if (string.IsNullOrWhiteSpace(p.NodeKeyHex) || string.IsNullOrWhiteSpace(p.Network))
        { Fail($"profile '{p.Name}': missing node key or network — import a fresh config in ⚙ Settings"); return; }

        // DoH (plan dns-over-https): enabled with a broken endpoint is a foot-gun — refuse loudly, like the other fields.
        Core.DohOptions? doh = null;
        if (p.DohEnabled)
        {
            var url = p.DohUrl.Trim();
            if (url.Length == 0 || !System.Uri.TryCreate(url, System.UriKind.Absolute, out var u) || (u.Scheme != System.Uri.UriSchemeHttp && u.Scheme != System.Uri.UriSchemeHttps))
            { Fail($"profile '{p.Name}': DoH is enabled but '{p.DohUrl}' is not an http(s) endpoint — fix it in ⚙ Settings → Edit"); return; }
            var routeRaw = p.DohRoute.Trim().ToLowerInvariant();
            if (routeRaw is not ("direct" or "tunnel"))
            { Fail($"profile '{p.Name}': DoH route must be 'direct' or 'tunnel' (got '{p.DohRoute}')"); return; }
            doh = new Core.DohOptions(true, url, (Core.DohRoute)Enum.Parse(typeof(Core.DohRoute), routeRaw, true));
        }

        var dns = p.Dns.Count > 0 ? [.. p.Dns.Select(IPAddress.Parse)] : new List<IPAddress> { IPAddress.Parse("1.1.1.1") };
        var cfg = new ConnectionConfig(
            new IPEndPoint(ip, p.TcpPort), new IPEndPoint(ip, p.UdpPort), psk, p.FullTunnel, DnsServers: dns, AllowedApps: [.. p.Apps], Stealth: p.Stealth,
            NodeKeyHex: p.NodeKeyHex, NetworkId: p.Network, Name: p.DeviceName, ProxyMode: p.ProxyMode,
            // DoH needs the VPN to intercept the phone's DNS — in proxy mode there is no VPN, so it does not apply.
            Doh: p.ProxyMode ? null : doh);

        if (p.ProxyMode)
        {
            if (doh is not null) AppLog.Add("doh: ignored in proxy mode (no VPN to intercept the phone's DNS)");
            AppLog.Add("starting proxy service (no VPN icon)");
            IdNetProxyService.PendingConfig = cfg;
            StartProxy();
            return;
        }

        IdNetVpnService.PendingConfig = cfg;

        // Prepare() returns the consent-launcher intent when approval is still needed, null once granted.
        var prep = VpnService.Prepare(this);
        AppLog.Add(prep is null ? "vpn already approved — starting service" : "requesting vpn consent from system");
        if (prep is not null) { StartActivityForResult(prep, VpnConsentRequest); return; }
        StartVpn();
    }

    private void Disconnect()
    {
        _status.Text = "disconnecting…"; // immediate feedback; the service flips TunnelUp when teardown completes
        AppLog.Add("disconnect pressed");
        if (IdNetProxyService.TunnelUp)
            StartService(new Intent(this, typeof(IdNetProxyService)).SetAction(IdNetProxyService.ActionStop));
        else
            StartService(new Intent(this, typeof(IdNetVpnService)).SetAction(IdNetVpnService.ActionStop));
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode != VpnConsentRequest) return; // profile management happens in the settings window now
        if (resultCode == Result.Ok) StartVpn(); else _status.Text = "VPN permission denied"; // consent granted -> proceed
    }

    private void Fail(string message)
    {
        _status.Text = message; AppLog.Add($"validation: {message}");
        Toast.MakeText(this, message, ToastLength.Short)?.Show(); // the status line can be scrolled off-screen
    }

    private void StartVpn()
    {
        WasConnecting = true; _status.Text = "connecting…"; UpdateUi();
        try { StartForegroundService(new Intent(this, typeof(IdNetVpnService))); AppLog.Add("vpn service started"); }
        catch (Exception ex) { _status.Text = $"start failed: {ex.Message}"; Toast.MakeText(this, ex.Message, ToastLength.Long)?.Show(); AppLog.Add($"ERROR starting service: {ex}"); } // e.g. FGS disallowed by policy — surface it instead of dying silently
    }

    private void StartProxy()
    {
        WasConnecting = true; _status.Text = "connecting (proxy)…"; UpdateUi();
        try { StartForegroundService(new Intent(this, typeof(IdNetProxyService))); AppLog.Add("proxy service started"); }
        catch (Exception ex) { _status.Text = $"start failed: {ex.Message}"; Toast.MakeText(this, ex.Message, ToastLength.Long)?.Show(); AppLog.Add($"ERROR starting proxy service: {ex}"); }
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
        row.AddView(b, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WrapContent, 1f)); // equal-width friendly buttons
        return b;
    }

    private static LinearLayout.LayoutParams Lp(int width) => new(width, LinearLayout.LayoutParams.WrapContent);
}
