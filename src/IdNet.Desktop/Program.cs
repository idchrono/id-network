using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using IdNet.Core;
using IdNet.Desktop;
using IdNet.Desktop.Web;

// idnet-desktop — the idnet mesh client for Linux desktops (the IdNet.Droid analogue): profiles, one-time config
// import, connect/disconnect, a local web UI (same pattern as the server's admin UI) and an optional tray icon.
// The same binary doubles as a headless service: `idnet-desktop --config FILE` joins straight from a web-UI
// config — nothing else to set up (the tray skips itself when there is no display).

const string Usage = """
    idnet-desktop — idnet mesh client for Linux (web UI + optional tray)

      idnet-desktop                          start: profiles + web UI; connect from the browser or the tray
      idnet-desktop --config FILE|URL        import the web-UI one-time join link (URL) or config (FILE) and
                                             connect immediately — service mode (headless-safe; nothing else to configure)
      idnet-desktop idnet://join?url=…       URL-scheme form (the join page's "Open in idnet app" button) —
                                             same as --config <url>; if an instance is already running the import
                                             is handed to it over ~/.config/idnet/ctl.sock and this process exits
      idnet-desktop cleanup-routing          remove full-tunnel / proxy-mode ip rules left behind (crash recovery)

    Options:
      --config FILE|URL  a one-time join link (http://…/join/…) from the server's web UI, or a saved config
                         FILE (offline / old-server fallback); a bare argument works too. The link is
                         single-use: this fetch burns it on the server.
      --web [PORT]       embedded web UI (default port 8788, binds 127.0.0.1); --web off disables it
      --web-host HOST    bind address (default 127.0.0.1; 0.0.0.0 exposes it — the token then guards it)
      --web-token TOKEN  UI token (default: generated and printed on start)
        --full-tunnel      with --config: route ALL of this host's traffic through the mesh's exit node
        --proxy [PORT]     with --config: proxy mode — start a local SOCKS5 proxy (default 127.0.0.1:1080) and
                           route ONLY its traffic through the mesh's exit node; the rest of the host keeps its
                           normal routing. Takes precedence over --full-tunnel.
        --stealth          with --config: force anti-DPI obfuscation on
       --exit-node        with --config: run this device as an EXIT NODE — it advertises internet exit to the
                          network and enables forwarding + MASQUERADE for the overlay range, so other devices'
                          traffic can leave the mesh through it (the network's routing rules in the server UI
                          pick who uses it; with no policy it becomes the default exit). Needs root/CAP_NET_ADMIN.
        --no-tray          don't create a tray icon even when a desktop is available
        --dns-doh-url URL  DNS-over-HTTPS provider endpoint for the session's local resolver (e.g.
        --dns-doh-route    https://cloudflare-dns.com/dns-query); overrides the active profile's doh.url
                           direct|tunnel — where the DoH traffic exits: direct (local connection, marked
                           around the tunnel) or tunnel (through the mesh's exit node); overrides doh.route.
                           Env: IDNET_DNS_DOH_URL / IDNET_DNS_DOH_ROUTE
       -v, --version      print the version and exit
       -h, --help         show this help

    Needs root or CAP_NET_ADMIN (TUN + routing): run with sudo, or `setcap cap_net_admin+ep` the binary.
    """;

if (args.Length == 0)
{
    Console.WriteLine(Usage);
    return 0;
}

switch (args[0])
{
    case "cleanup-routing":
        NetConfig.CleanupRouting();
        Console.WriteLine("full-tunnel routing rules removed.");
        return 0;
    case "-h":
    case "--help":
        Console.WriteLine(Usage);
        return 0;
    case "-v":
    case "--version":
        Console.WriteLine($"idnet-desktop v{AppVersion.Current}");
        return 0;
}

// ---- argument parsing -----------------------------------------------------------------
string? configPath = null;
int webPort = 8788;
var webOff = false;
var webHost = "127.0.0.1";
string? webToken = null;
var fullTunnelFlag = false;
var proxyFlag = false;
var proxyPort = 1080;
var stealthFlag = false;
var exitNodeFlag = false;
var noTray = false;
string? dohUrlFlag = null;
string? dohRouteFlag = null;

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--config":
            if (++i >= args.Length) { Console.Error.WriteLine("error: --config needs a FILE argument"); return 2; }
            configPath = args[i];
            break;
        case "--web":
            if (i + 1 < args.Length && (args[i + 1] == "off" || int.TryParse(args[i + 1], out _)))
            {
                if (args[i + 1] == "off") { webOff = true; i++; }
                else { webPort = int.Parse(args[i + 1]); i++; }
            }
            break; // bare --web = default port
        case "--web-host":
            if (++i >= args.Length) { Console.Error.WriteLine("error: --web-host needs a HOST argument"); return 2; }
            webHost = args[i];
            break;
        case "--web-token":
            if (++i >= args.Length) { Console.Error.WriteLine("error: --web-token needs a TOKEN argument"); return 2; }
            webToken = args[i];
            break;
        case "--full-tunnel": fullTunnelFlag = true; break;
        case "--proxy":
            proxyFlag = true;
            if (i + 1 < args.Length && int.TryParse(args[i + 1], out var pp) && pp is > 0 and < 65536) { proxyPort = pp; i++; }
            break;
        case "--stealth": stealthFlag = true; break;
        case "--exit-node": exitNodeFlag = true; break;
        case "--no-tray": noTray = true; break;
        case "--dns-doh-url":
            if (++i >= args.Length) { Console.Error.WriteLine("error: --dns-doh-url needs a URL argument"); return 2; }
            dohUrlFlag = args[i];
            break;
        case "--dns-doh-route":
            if (++i >= args.Length) { Console.Error.WriteLine("error: --dns-doh-route needs a direct|tunnel argument"); return 2; }
            dohRouteFlag = args[i];
            break;
        default:
            if (args[i].StartsWith('-')) { Console.Error.WriteLine($"unknown option: {args[i]}\n{Usage}"); return 2; }
            configPath ??= args[i]; // a bare path = the config file
            break;
    }
}

try { _ = IPAddress.Parse(webHost); } catch { Console.Error.WriteLine($"error: --web-host '{webHost}' is not an IP address"); return 2; }

// ---- deep link (plan join-links): idnet://join?url=<config url> — the URL-scheme handler's payload -----
// A bare idnet:// argument (what the join page's "Open in idnet app" button fires) carries the config URL as
// its `url` query param; rewrite it so the rest of start-up treats it exactly like --config URL.
if (configPath is not null && configPath.StartsWith("idnet://", StringComparison.OrdinalIgnoreCase))
{
    var deepLinkUrl = DeepLink.ConfigUrl(configPath);
    if (deepLinkUrl is null)
    { Console.Error.WriteLine($"error: cannot parse the deep link '{configPath}' (want idnet://join?url=<config url>)"); return 2; }
    configPath = deepLinkUrl;
}
static bool IsConfigUrl(string s) =>
    s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

// ---- single instance (plan join-links) ---------------------------------------------------------------
// The idnet:// URL-scheme handler spawns a second process, so exactly one process may own the app: the owner
// binds the control socket. A second process that carries a URL (deep link / --config URL) hands it off over
// the socket and exits 0 (the running instance imports it — never auto-connects, it must not yank a live
// session); a second process without a URL exits with a clear error instead of the old TUN/port clash.
var instance = new InstanceSocket();
instance.TryBind();
if (!instance.OwnsInstance)
{
    if (configPath is not null && IsConfigUrl(configPath))
    {
        try
        {
            InstanceSocket.SendUrl(instance.SocketPath, configPath);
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
app.ExitNode = exitNodeFlag || Environment.GetEnvironmentVariable("IDNET_EXIT_NODE") == "1";

// DoH (plan dns-over-https): CLI wins, then env, then the profile's stored doh.* fields. The route must be
// valid up front — a typo here would silently pick a different egress for every query.
app.DohUrlOverride = dohUrlFlag ?? Environment.GetEnvironmentVariable("IDNET_DNS_DOH_URL");
var dohRoute = dohRouteFlag ?? Environment.GetEnvironmentVariable("IDNET_DNS_DOH_ROUTE");
if (dohRoute is not null && !dohRoute.Equals("direct", StringComparison.OrdinalIgnoreCase)
    && !dohRoute.Equals("tunnel", StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine("error: --dns-doh-route / IDNET_DNS_DOH_ROUTE must be 'direct' or 'tunnel'");
    return 2;
}
app.DohRouteOverride = dohRoute;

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
if (configPath is not null)
{
    ClientConfig cfg;
    var isUrl = configPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || configPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    try { cfg = isUrl ? await ClientConfig.FetchAsync(configPath) : ClientConfig.LoadFile(configPath); }
    catch (Exception ex) { Console.Error.WriteLine($"error: bad --config '{configPath}': {ex.Message}"); return 2; }

    var profile = app.ImportConfig(cfg.ToJson());
    if (fullTunnelFlag || stealthFlag || proxyFlag)
        profile = app.UpsertProfile(profile with
        {
            FullTunnel = fullTunnelFlag,
            Stealth = stealthFlag || cfg.Stealth,
            ProxyPort = proxyFlag ? proxyPort : profile.ProxyPort,
        });

    var err = app.RequestConnect(profile, fullTunnelOverride: fullTunnelFlag ? true : null, proxyMode: proxyFlag);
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
if (!webOff)
{
    webToken ??= Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    try
    {
        web = new ClientWebServer(new WebOptions(webHost, webPort, webToken, app));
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

if (!noTray)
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
