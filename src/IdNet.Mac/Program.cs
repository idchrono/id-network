using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using IdNet.Core;
using IdNet.Mac;
using IdNet.Mac.Web;

// idnet-mac — the idnet mesh client for macOS (the IdNet.Desktop / IdNet.Droid analogue): profiles, one-time
// join-link/config import, connect/disconnect, a local web UI (same pattern as the server's admin UI). TUN is a
// utun unit (com.apple.net.utun_control), routing is ifconfig/route. The same binary doubles as a headless
// launchd service: `idnet-mac --config FILE|URL` joins straight from a web-UI join link or config — nothing else
// to set up. (The idnet:// URL scheme needs a .app bundle, which this plain binary + launchd setup does not have
// — Mac uses the join page's "Download .json" fallback or --config URL.)

const string Usage = """
    idnet-mac — idnet mesh client for macOS (web UI, or a headless launchd service)

      idnet-mac                          start: profiles + web UI; connect from the browser
      idnet-mac --config FILE|URL        import the web-UI one-time join link (URL) or config (FILE) and
                                         connect immediately — service mode (headless-safe; nothing else to configure)
      idnet-mac cleanup-routing          remove full-tunnel /1 routes left behind (crash recovery)

    Options:
      --config FILE|URL  the server web ui's one-time join link (http://…/join/…) or a saved config FILE
                         (a bare FILE|URL argument works too). The link is single-use: this fetch burns it
                         on the server.
      --web [PORT]       embedded web UI (default port 8788, binds 127.0.0.1); --web off disables it
      --web-host HOST    bind address (default 127.0.0.1; 0.0.0.0 exposes it — the token then guards it)
      --web-token TOKEN  UI token (default: generated and printed on start)
      --full-tunnel      with --config: route ALL of this host's traffic through the mesh's exit node
      --stealth          with --config: force anti-DPI obfuscation on
      -v, --version      print the version and exit
      -h, --help         show this help

    Needs root (creates a utun + edits routes): run with sudo, or install it as a launchd LaunchDaemon
    (scripts/install-service-macos.sh).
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
        Console.WriteLine($"idnet-mac v{AppVersion.Current}");
        return 0;
}

// ---- argument parsing -----------------------------------------------------------------
string? configPath = null;
int webPort = 8788;
var webOff = false;
var webHost = "127.0.0.1";
string? webToken = null;
var fullTunnelFlag = false;
var stealthFlag = false;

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
        case "--stealth": stealthFlag = true; break;
        default:
            if (args[i].StartsWith('-')) { Console.Error.WriteLine($"unknown option: {args[i]}\n{Usage}"); return 2; }
            configPath ??= args[i]; // a bare path = the config file
            break;
    }
}

try { _ = IPAddress.Parse(webHost); } catch { Console.Error.WriteLine($"error: --web-host '{webHost}' is not an IP address"); return 2; }

AppLog.Add($"idnet-mac v{AppVersion.Current} starting");
var app = new MacApp();

// ---- service mode: --config FILE — import + connect immediately -----------------------
if (configPath is not null)
{
    ClientConfig cfg;
    try
    {
        // A one-time join link (http(s)) is fetched — and thereby consumed — over HTTP; anything else is a config file.
        cfg = configPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || configPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? await ClientConfig.FetchAsync(configPath)
            : ClientConfig.LoadFile(configPath);
    }
    catch (Exception ex) { Console.Error.WriteLine($"error: bad --config '{configPath}': {ex.Message}"); return 2; }

    var profile = app.ImportConfig(cfg.ToJson());
    if (fullTunnelFlag || stealthFlag)
        profile = app.UpsertProfile(profile with { FullTunnel = fullTunnelFlag, Stealth = stealthFlag || cfg.Stealth });

    var err = app.RequestConnect(profile, fullTunnelOverride: fullTunnelFlag ? true : null);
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

// ---- run until signalled ----------------------------------------------------------------
var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

void Shutdown()
{
    AppLog.Add("shutting down…");
    app.Engine.Shutdown();
    app.Stats.FinalFlush(); // the session-end flush races the async teardown; the force-write is the backstop
    done.TrySetResult();
}

using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx => { ctx.Cancel = true; AppLog.Add("SIGINT received"); Shutdown(); });
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; AppLog.Add("SIGTERM received"); Shutdown(); });
Console.CancelKeyPress += (_, e) => { e.Cancel = true; Shutdown(); };

await done.Task;

try { web?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* shutting down anyway */ }
Console.WriteLine("stopped.");
return 0;
