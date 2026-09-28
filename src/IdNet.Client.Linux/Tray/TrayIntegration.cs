using System.Diagnostics;
using IdNet.Client.App;
using IdNet.Client.Tunnel;

namespace IdNet.Client.Linux.Tray;

/// <summary>The Linux desktop integration <see cref="ClientHost"/> starts once the web UI is up: a libappindicator
/// tray icon that mirrors the tunnel state and offers "open web ui / connect / quit". Entirely optional — no
/// display (a service, an SSH session), <c>--no-tray</c> or a missing libappindicator3 all end with the web UI as
/// the only interface, which is exactly how the headless service has always run.</summary>
internal sealed class TrayIntegration : IDisposable
{
    private readonly DesktopApp _app;
    private readonly string _url;
    private readonly string? _token;
    private Tray? _tray;

    private TrayIntegration(DesktopApp app, string url, string? token) { _app = app; _url = url; _token = token; }

    /// <summary>The <see cref="ClientHostOptions.DesktopIntegration"/> hook: null when no tray was created.</summary>
    public static IDisposable? TryStart(ClientHostContext ctx)
    {
        if (ctx.Options.NoTray) return null;
        if (!HasDisplay()) { AppLog.Add("no display — running headless (web ui only)"); return null; }

        var integration = new TrayIntegration(ctx.App, ctx.WebUrl, ctx.WebToken);
        if (!Tray.TryCreate("idnet-client-linux", integration.OpenUrl, integration.ToggleConnect, ctx.Shutdown, out var tray))
        {
            AppLog.Add("tray unavailable (no libappindicator3) — web ui only");
            return null;
        }
        integration._tray = tray;
        ctx.App.StateChanged += integration.Update;
        integration.Update();
        AppLog.Add("tray icon active");
        return integration;
    }

    private static bool HasDisplay() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    private void OpenUrl()
    {
        if (_url.Length == 0) return;
        try
        {
            var psi = new ProcessStartInfo("xdg-open", $"{_url}/?token={_token}") { UseShellExecute = false };
            Process.Start(psi);
        }
        catch (Exception e) { AppLog.Add($"cannot open browser: {e.Message}"); }
    }

    private void ToggleConnect()
    {
        if (_app.Engine.State is TunnelState.Connected or TunnelState.Connecting)
        {
            _app.RequestDisconnect();
            return;
        }
        var e = _app.RequestConnect(profileId: null);
        if (e is not null) AppLog.Add($"connect failed: {e}");
    }

    private void Update()
    {
        if (_tray is null) return;
        var st = _app.Engine.State;
        var status = _app.Engine.Status;
        var error = status.StartsWith("error:", StringComparison.Ordinal);
        _tray.SetState(st == TunnelState.Connected, error,
            st == TunnelState.Connected ? $"idnet {_app.Engine.OverlayIp}" : (error ? "idnet error" : "idnet"));
    }

    public void Dispose()
    {
        _app.StateChanged -= Update;
        _tray?.Dispose();
        _tray = null;
    }
}
