using System.Net;

namespace IdNet.Client.Cli;

/// <summary>Start-up options for idnet-desktop — everything after the one-shot command dispatch
/// (<c>cleanup-routing</c>, <c>peers</c>, <c>access-rules</c>, help/version).</summary>
public sealed record StartOptions(
    string? ConfigPath, int WebPort, bool WebOff, string WebHost, string? WebToken,
    bool FullTunnel, bool Stealth, bool ExitNode, bool NoTray);

/// <summary>The CLI's argument parsing + the usage text. One-shot commands are dispatched before this runs;
/// errors come back as a message to print and exit 2 with (the exact strings the binary has always printed).</summary>
internal static class CliOptions
{
    public const int DefaultWebPort = 8788;

    /// <summary>The usage text: printed for a bare start, -h/--help and unknown options.</summary>
    public const string Usage = """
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

    /// <summary>Parses the start-up arguments. Returns the options, or an error message (printed verbatim by the caller).</summary>
    public static (StartOptions? Options, string? Error) Parse(string[] args)
    {
        string? configPath = null;
        var webPort = DefaultWebPort;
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
                    if (++i >= args.Length) return (null, "error: --config needs a FILE argument");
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
                    if (++i >= args.Length) return (null, "error: --web-host needs a HOST argument");
                    webHost = args[i];
                    break;
                case "--web-token":
                    if (++i >= args.Length) return (null, "error: --web-token needs a TOKEN argument");
                    webToken = args[i];
                    break;
                case "--full-tunnel": fullTunnelFlag = true; break;
                case "--stealth": stealthFlag = true; break;
                case "--exit-node": exitNodeFlag = true; break;
                case "--no-tray": noTray = true; break;
                default:
                    if (args[i].StartsWith('-')) return (null, $"unknown option: {args[i]}\n{Usage}");
                    configPath ??= args[i]; // a bare path = the config file
                    break;
            }
        }

        try { _ = IPAddress.Parse(webHost); } catch { return (null, $"error: --web-host '{webHost}' is not an IP address"); }

        // ---- deep link (plan join-links): idnet://join?url=<config url> — the URL-scheme handler's payload -----
        // A bare idnet:// argument (what the join page's "Open in idnet app" button fires) carries the config URL as
        // its `url` query param; rewrite it so the rest of start-up treats it exactly like --config URL.
        if (configPath is not null && configPath.StartsWith("idnet://", StringComparison.OrdinalIgnoreCase))
        {
            var deepLinkUrl = DeepLink.ConfigUrl(configPath);
            if (deepLinkUrl is null) return (null, $"error: cannot parse the deep link '{configPath}' (want idnet://join?url=<config url>)");
            configPath = deepLinkUrl;
        }

        return (new StartOptions(configPath, webPort, webOff, webHost, webToken, fullTunnelFlag, stealthFlag, exitNodeFlag, noTray), null);
    }

    /// <summary>True when the value is an http(s) URL — a one-time join link to fetch, not a config file path.</summary>
    public static bool IsConfigUrl(string s) =>
        s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
}
