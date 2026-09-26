using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using IdNet.Core;
using IdNet.Client;
using IdNet.Client.Cli;
using IdNet.Client.Web;

// idnet-desktop — the idnet mesh client for Linux desktops (the IdNet.Droid analogue): profiles, one-time config
// import, connect/disconnect, a local web UI (same pattern as the server's admin UI) and an optional tray icon.
// The same binary doubles as a headless service: `idnet-desktop --config FILE` joins straight from a web-UI
// config — nothing else to set up (the tray skips itself when there is no display).

if (args.Length == 0)
{
    Console.WriteLine(CliOptions.Usage);
    return 0;
}

switch (args[0])
{
    case "cleanup-routing":
        NetConfig.CleanupRouting();
        Console.WriteLine("full-tunnel / proxy-mode routing rules and the DNS-redirection chain removed.");
        return 0;

    // ---- mesh peers + per-peer access control (plan mesh-inter-device-access) -----------------
    // One-shot commands: `peers` reads the RUNNING instance's web API, `access-rules` edits the shared rule file
    // directly — a running instance hot-reloads it through its FileSystemWatcher within ~150 ms.

    case "peers": return await PeersCommand.RunAsync(args);
    case "access-rules": return AccessRulesCommand.Run(args);

    case "-h":
    case "--help":
        Console.WriteLine(CliOptions.Usage);
        return 0;
    case "-v":
    case "--version":
        Console.WriteLine($"idnet-desktop v{AppVersion.Current}");
        return 0;
}

var (opts, parseError) = CliOptions.Parse(args);
if (parseError is not null || opts is null) { Console.Error.WriteLine(parseError!); return 2; }

// ---- single instance (plan join-links) ---------------------------------------------------------------
// The idnet:// URL-scheme handler spawns a second process, so exactly one process may own the app: the owner
// binds the control socket. A second process that carries a URL (deep link / --config URL) hands it off over
// the socket and exits 0 (the running instance imports it — never auto-connects, it must not yank a live
// session); a second process without a URL exits with a clear error instead of the old TUN/port clash.
var instance = new InstanceSocket();
instance.TryBind();
if (!instance.OwnsInstance)
{
    if (opts.ConfigPath is not null && CliOptions.IsConfigUrl(opts.ConfigPath))
    {
        try
        {
            InstanceSocket.SendUrl(instance.SocketPath, opts.ConfigPath);
            Console.WriteLine("profile import handed to the running idnet-desktop instance (it shows up in that web ui's log)");
            return 0;
        }
        catch (Exception ex)
        { Console.Error.WriteLine($"error: the running idnet-desktop instance did not accept the import: {ex.Message}"); return 1; }
    }
    Console.Error.WriteLine("error: idnet-desktop is already running — one instance per machine (open its web ui, or stop it and start again)");
    return 1;
}

AppLog.Add($"idnet-desktop v{AppVersion.Current} starting");
var app = new DesktopApp();
app.ExitNode = opts.ExitNode || Environment.GetEnvironmentVariable("IDNET_EXIT_NODE") == "1";

// The running instance's side of a deep link: fetch + import only (no auto-connect), and the AppLog line is
// visible live in the web ui's log tail over SSE.
instance.UrlReceived += url => _ = Task.Run(async () =>
{
    try
    {
        var cfg = await ClientConfig.FetchAsync(url);
        var profile = app.ImportConfig(cfg.ToJson());
        AppLog.Add($"deep link: imported '{profile.Name}' (a running instance only imports — press Connect in the web ui to switch)");
    }
    catch (Exception e) { AppLog.Add($"deep link: import failed: {e.Message}"); }
});

// ---- service mode: --config FILE|URL — import + connect immediately --------------------
// A URL (plan join-links) is the server's one-time join link — the config is fetched over HTTP (the server
// burns the link on this fetch); a FILE path keeps the offline / old-server fallback.
if (opts.ConfigPath is not null)
{
    ClientConfig cfg;
    var isUrl = CliOptions.IsConfigUrl(opts.ConfigPath);
    try { cfg = isUrl ? await ClientConfig.FetchAsync(opts.ConfigPath) : ClientConfig.LoadFile(opts.ConfigPath); }
    catch (Exception ex) { Console.Error.WriteLine($"error: bad --config '{opts.ConfigPath}': {ex.Message}"); return 2; }

    var profile = app.ImportConfig(cfg.ToJson());
    if (opts.Stealth)
        profile = app.UpsertProfile(profile with { Stealth = true });

    // --full-tunnel picks the mode for this connection (and persists it as the selected mode); the profile
    // itself no longer carries a mode.
    var err = app.RequestConnect(profile, fullTunnel: opts.FullTunnel);
    if (err is not null)
    {
        // Stay up: the web UI can fix the profile (bad PSK/host) and retry without restarting the service.
        AppLog.Add($"initial connect failed: {err} (staying up — fix it in the web ui)");
        Console.Error.WriteLine($"initial connect failed: {err} (staying up — fix it in the web ui)");
    }
}

// ---- web control plane (same pattern as the server's admin UI) -------------------------
ClientWebServer? web = null;
string url = "";
var webToken = opts.WebToken;
if (!opts.WebOff)
{
    webToken ??= Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    try
    {
        web = new ClientWebServer(new WebOptions(opts.WebHost, opts.WebPort, webToken!, app));
        web.Start();
        url = web.BaseUrl;
        Console.WriteLine($"web ui    : {url}   token: {webToken}");
        Console.WriteLine($"open      : {url}/?token={webToken}   (SSH-tunnel in from another machine, like the server ui)");
    }
    catch (Exception ex)
    {
        AppLog.Add($"web ui failed to start: {ex.Message}");
        Console.Error.WriteLine($"web ui failed to start: {ex.Message}");
    }
}

// ---- run until signalled (declared early: the tray callbacks close over Shutdown) --------
var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

void Shutdown()
{
    AppLog.Add("shutting down…");
    app.Engine.Shutdown();
    app.Stats.FinalFlush(); // the session-end flush races the async teardown; the force-write is the backstop
    app.Dispose();         // stop the access-rules file watcher (plan mesh-inter-device-access)
    instance.Dispose(); // stop the control listener + unlink the socket (the next start re-probes either way)
    done.TrySetResult();
}

// ---- tray (optional; skipped headless) --------------------------------------------------
Tray? tray = null;
bool HasDisplay() =>
    !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
    !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

void OpenUrl()
{
    if (url.Length == 0) return;
    try
    {
        var psi = new ProcessStartInfo("xdg-open", $"{url}/?token={webToken}") { UseShellExecute = false };
        Process.Start(psi);
    }
    catch (Exception e) { AppLog.Add($"cannot open browser: {e.Message}"); }
}

void ToggleConnect()
{
    if (app.Engine.State == TunnelState.Connected || app.Engine.State == TunnelState.Connecting)
    {
        app.RequestDisconnect();
        return;
    }
    var e = app.RequestConnect(profileId: null);
    if (e is not null) AppLog.Add($"connect failed: {e}");
}

void UpdateTray()
{
    if (tray is null) return;
    var st = app.Engine.State;
    var status = app.Engine.Status;
    var error = status.StartsWith("error:", StringComparison.Ordinal);
    tray.SetState(st == TunnelState.Connected, error,
        st == TunnelState.Connected ? $"idnet {app.Engine.OverlayIp}" : (error ? "idnet error" : "idnet"));
}

if (!opts.NoTray)
{
    if (HasDisplay())
    {
        if (Tray.TryCreate("idnet-desktop", OpenUrl, ToggleConnect, () => Shutdown(), out var t))
        {
            tray = t;
            app.StateChanged += UpdateTray;
            UpdateTray();
            AppLog.Add("tray icon active");
        }
        else AppLog.Add("tray unavailable (no libappindicator3) — web ui only");
    }
    else AppLog.Add("no display — running headless (web ui only)");
}

using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx => { ctx.Cancel = true; AppLog.Add("SIGINT received"); Shutdown(); });
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; AppLog.Add("SIGTERM received"); Shutdown(); });
Console.CancelKeyPress += (_, e) => { e.Cancel = true; Shutdown(); };

await done.Task;

try { web?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* shutting down anyway */ }
tray?.Dispose();
Console.WriteLine("stopped.");
return 0;
