using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using IdNet.Core;
using IdNet.Client;
using IdNet.Client.Web;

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
        idnet-desktop cleanup-routing          remove full-tunnel / proxy-mode ip rules and the DNS-redirection
                                               iptables chain left behind (crash recovery)
       idnet-desktop peers [--web-port N]      list connected mesh peers with overlay IP + DNS name, from the
    [--web-token T | $IDNET_WEB_TOKEN]         running instance's web ui (default port 8788; token printed at start)
        idnet-desktop access-rules …           manage per-peer allow/block rules (~/.config/idnet/access-rules.json):
          list                                 show the current rules
          add <nodeId> allow|block [--ports]   e.g. --ports 22,80-90 (default: all ports); a running instance
                                               hot-reloads this file automatically
          remove <ruleId|nodeId>               drop one rule by id — or every rule for that node

    Options:
      --config FILE|URL  a one-time join link (http://…/join/…) from the server's web UI, or a saved config
                         FILE (offline / old-server fallback); a bare argument works too. The link is
                         single-use: this fetch burns it on the server.
      --web [PORT]       embedded web UI (default port 8788, binds 127.0.0.1); --web off disables it
      --web-host HOST    bind address (default 127.0.0.1; 0.0.0.0 exposes it — the token then guards it)
      --web-token TOKEN  UI token (default: generated and printed on start)
        --full-tunnel      with --config: route ALL of this host's traffic through the mesh's exit node
        --stealth          with --config: force anti-DPI obfuscation on
       --exit-node        with --config: run this device as an EXIT NODE — it advertises internet exit to the
                          network and enables forwarding + MASQUERADE for the overlay range, so other devices'
                          traffic can leave the mesh through it (the network's routing rules in the server UI
                          pick who uses it; with no policy it becomes the default exit). Needs root/CAP_NET_ADMIN.
         --no-tray          don't create a tray icon even when a desktop is available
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
        Console.WriteLine("full-tunnel / proxy-mode routing rules and the DNS-redirection chain removed.");
        return 0;

    // ---- mesh peers + per-peer access control (plan mesh-inter-device-access) -----------------
    // One-shot commands: `peers` reads the RUNNING instance's web API, `access-rules` edits the shared rule file
    // directly — a running instance hot-reloads it through its FileSystemWatcher within ~150 ms.

    case "peers": {
        var port = 8788;
        string? token = Environment.GetEnvironmentVariable("IDNET_WEB_TOKEN");
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--web-port" && ++i < args.Length) { if (!int.TryParse(args[i], out port)) { Console.Error.WriteLine($"error: bad --web-port '{args[i]}'"); return 2; } }
            else if (args[i] == "--web-token" && ++i < args.Length) token = args[i];
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        if (!string.IsNullOrEmpty(token)) http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        HttpResponseMessage? res = null;
        try { res = await http.GetAsync($"http://127.0.0.1:{port}/api/peers"); }
        catch (Exception ex) { Console.Error.WriteLine($"error: cannot reach the running idnet-desktop web ui at 127.0.0.1:{port}: {ex.Message}"); return 1; }

        using var response = res!;
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            Console.Error.WriteLine(response.StatusCode == System.Net.HttpStatusCode.Unauthorized
                ? "error: unauthorized — pass --web-token TOKEN (printed when idnet-desktop started, also in the tray's 'Open web UI' link) or set IDNET_WEB_TOKEN"
                : $"error: /api/peers returned {(int)response.StatusCode}");
            return 1;
        }

        using var resDoc = JsonDocument.Parse(body);
        var peersArr = resDoc.RootElement.GetProperty("peers").EnumerateArray().ToArray();
        if (peersArr.Length == 0) { Console.WriteLine("no other devices connected."); return 0; }

        PrintTable(new[] { "NAME", "OVERLAY IP", "DNS NAME", "STATUS" }, peersArr.Select(p => new[] {
            PeerName(p),
            p.TryGetProperty("overlayIp", out var ip) ? ip.ToString() : "—",
            p.TryGetProperty("dnsName", out var dn) ? dn.ToString() : "—",
            p.TryGetProperty("online", out var on) && !on.GetBoolean() ? "offline" : "online",
        }).ToArray());
        return 0;

        // The display name: the device hostname, falling back to a short node id.
        static string PeerName(JsonElement p)
        {
            if (p.TryGetProperty("name", out var n))
            {
                var s = n.GetString();
                if (!string.IsNullOrEmpty(s)) return s;
            }
            var id = p.GetProperty("nodeId").GetString() ?? "";
            return id.Length > 8 ? id[..8] : (id.Length == 0 ? "?" : id);
        }
    }

    case "access-rules": {
        if (args.Length < 2) { Console.Error.WriteLine("usage: idnet-desktop access-rules list | add <nodeId> allow|block [--ports 22,80-90] | remove <ruleId|nodeId>"); return 2; }
        using var store = new AccessRuleStore(); // default path — a running instance watches this file and hot-reloads

        switch (args[1])
        {
            case "list": {
                var rules = store.Rules;
                if (rules.Count == 0) { Console.WriteLine("no access rules (default policy: allow all)."); return 0; }
                PrintTable(new[] { "ID", "NODE ID", "ACTION", "PORTS" },
                    rules.Select(r => new[] { r.Id[..8], r.NodeId, r.Action.ToString().ToLowerInvariant(), FormatPorts(r.Ports) }).ToArray());
                return 0;
            }

            case "add": {
                if (args.Length < 4) { Console.Error.WriteLine("usage: idnet-desktop access-rules add <nodeId> allow|block [--ports 22,80-90]"); return 2; }
                var action = string.Equals(args[3], "allow", StringComparison.OrdinalIgnoreCase) ? PeerAccessAction.Allow
                    : string.Equals(args[3], "block", StringComparison.OrdinalIgnoreCase) ? PeerAccessAction.Block
                    : (PeerAccessAction?)null;
                if (action is null) { Console.Error.WriteLine($"error: '{args[3]}' must be 'allow' or 'block'"); return 2; }

                List<PortRange>? ports = null;
                for (var i = 4; i < args.Length; i++)
                    if (args[i] == "--ports" && ++i < args.Length)
                        try { ports = ParsePorts(args[i]); } catch (FormatException ex) { Console.Error.WriteLine($"error: bad --ports '{args[i]}': {ex.Message}"); return 2; }

                var rule = store.Add(args[2], action.Value, ports);
                if (rule is null) { Console.Error.WriteLine("an identical rule already exists."); return 1; }
                Console.WriteLine($"added: {(rule.Action == PeerAccessAction.Block ? "block" : "allow")} {rule.NodeId} ({FormatPorts(rule.Ports)}) — a running instance picks this up automatically");
                return 0;
            }

            case "remove": {
                if (args.Length < 3) { Console.Error.WriteLine("usage: idnet-desktop access-rules remove <ruleId|nodeId>"); return 2; }
                var removed = store.Remove(args[2]);
                Console.WriteLine(removed ? $"removed rule(s) matching '{args[2]}'" : $"no rule or node matches '{args[2]}'");
                return removed ? 0 : 1;
            }

            default:
                Console.Error.WriteLine("usage: idnet-desktop access-rules list | add <nodeId> allow|block [--ports …] | remove <ruleId|nodeId>");
                return 2;
        }
    }

    case "-h":
    case "--help":
        Console.WriteLine(Usage);
        return 0;
    case "-v":
    case "--version":
        Console.WriteLine($"idnet-desktop v{AppVersion.Current}");
        return 0;
}

// ---- one-shot command helpers (peers / access-rules) ------------------------------------

// A fixed-width column table for the CLI's list commands.
static void PrintTable(string[] headers, string[][] rows)
{
    var widths = headers.Select((h, i) => Math.Max(h.Length, rows.Max(r => r[i].Length))).ToArray();
    Console.WriteLine(string.Join("  ", headers.Select((h, i) => h.PadRight(widths[i]))));
    foreach (var row in rows)
        Console.WriteLine(string.Join("  ", row.Select((c, i) => c.PadRight(widths[i]))).TrimEnd());
}

// "22", "80-90" — or "all ports" for a wildcard rule.
static string FormatPorts(IReadOnlyList<PortRange>? ports) =>
    ports is null || ports.Count == 0 ? "all ports" : string.Join(", ", ports.OrderBy(p => p.Start).Select(p => p.Start == p.End ? $"{p.Start}" : $"{p.Start}-{p.End}"));

// Parses the CLI's --ports value: comma-separated single ports ("22") and inclusive ranges ("80-90").
static List<PortRange> ParsePorts(string s) =>
    [.. s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(part =>
    {
        var dash = part.IndexOf('-');
        if (dash < 0) return new PortRange(int.Parse(part), int.Parse(part));
        var a = int.Parse(part[..dash]); var b = int.Parse(part[(dash + 1)..]);
        if (a is < 0 or > 65535 || b is < 0 or > 65535) throw new FormatException("ports must be in 0-65535");
        return new PortRange(Math.Min(a, b), Math.Max(a, b));
    })];

// ---- argument parsing -----------------------------------------------------------------
string? configPath = null;
int webPort = 8788;
var webOff = false;
var webHost = "127.0.0.1";
string? webToken = null;
var fullTunnelFlag = false;
var stealthFlag = false;
var exitNodeFlag = false;
var noTray = false;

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
        case "--exit-node": exitNodeFlag = true; break;
        case "--no-tray": noTray = true; break;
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
    if (stealthFlag)
        profile = app.UpsertProfile(profile with { Stealth = true });

    // --full-tunnel picks the mode for this connection (and persists it as the selected mode); the profile
    // itself no longer carries a mode.
    var err = app.RequestConnect(profile, fullTunnel: fullTunnelFlag);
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
