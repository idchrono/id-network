using IdNet.Client.App;
using IdNet.Client.Mac;

// idnet-client-mac — the idnet mesh client for macOS (the idnet-client-linux / IdNet.Droid analogue): profiles, one-time
// join-link/config import, connect/disconnect and a local web UI (same pattern as the server's admin UI). The TUN
// is a utun unit (com.apple.net.utun_control), routing is ifconfig/route, and the mesh DNS zone is claimed through
// /etc/resolver/idnet. The same binary doubles as a headless launchd service: `idnet-client-mac --config FILE|URL` joins
// straight from a web-UI join link — nothing else to set up (scripts/install-service-macos.sh installs it).
//
// Everything above the operating system lives in IdNet.Client.Core (ClientHost + DesktopApp + Engine + web UI),
// shared byte-for-byte with the Linux client; this project is just the Darwin layer (MacPlatform).
//
// The idnet:// URL scheme is NOT wired here: it needs a .app bundle (Info.plist CFBundleURLTypes) and this is a
// plain binary + launchd. Mac users use `--config URL` or the join page's "Download config (.json)" fallback.
// There is no menu-bar item either — the web UI is the management surface.

const string Usage = """
    idnet-client-mac — idnet mesh client for macOS (web UI, or a headless launchd service)

      idnet-client-mac                            start: profiles + web UI; connect from the browser
      idnet-client-mac --config FILE|URL          import the web-UI one-time join link (URL) or config (FILE) and
                                           connect immediately — service mode (nothing else to configure)
      idnet-client-mac cleanup-routing            remove the full-tunnel /1 routes and /etc/resolver/idnet left
                                           behind by a killed process (crash recovery)
      idnet-client-mac peers [--web-port N]       list connected mesh peers with overlay IP + DNS name, from the
    [--web-token T | $IDNET_WEB_TOKEN]     running instance's web ui (default port 8788; token printed at start)
       idnet-client-mac access-rules …             manage per-peer allow/block rules (~/.config/idnet/access-rules.json):
         list                               show the current rules
         add <nodeId> allow|block [--ports] e.g. --ports 22,80-90 (default: all ports); a running instance
                                            hot-reloads this file automatically
         remove <ruleId|nodeId>             drop one rule by id — or every rule for that node
       idnet-client-mac exit-rules …              manage per-domain exit-node routing (~/.config/idnet/routing.json):
         list                             show the default + rules; a running instance hot-reloads this file automatically
         add <nodeId> --pattern '…' [--before ruleId]   route matching domains through that gateway (first match wins)
         remove <ruleId|pattern>          drop one rule by id — or every rule with that pattern
         default set <nodeId>|clear       fallback exit-node for unmatched traffic (cleared = auto-pick as before)
         enable|disable                   master switch: off keeps the settings but ignores them (no DNS observation either)

    Options:
      --config FILE|URL  a one-time join link (http://…/join/…) from the server's web UI, or a saved config
                         FILE (offline fallback); a bare argument works too. The link is single-use: this
                         fetch burns it on the server.
      --web [PORT]       embedded web UI (default port 8788, binds 127.0.0.1); --web off disables it
      --web-host HOST    bind address (default 127.0.0.1; 0.0.0.0 exposes it — the token then guards it)
       --web-token TOKEN  UI token (default: generated and printed on start)
       --stealth          with --config: force anti-DPI obfuscation on
      -v, --version      print the version and exit
      -h, --help         show this help

    Not available on macOS (the web UI says so too): --exit-node (no iptables MASQUERADE). Every connection is full
    tunnel — macOS has no fwmark, so it is the 0.0.0.0/1 + 128.0.0.0/1 split plus a host route that keeps the client's
    own traffic to the server on the physical interface. While connected, *.idnet resolves through the client's local
    resolver; all other names keep the system DNS path. exit-rules still stores and applies its DEFAULT here — domain
    matching needs this machine's DNS observed (the redirection is Linux-only in v1).

    Needs root (creates a utun, edits routes, writes /etc/resolver): run with sudo, or install it as a launchd
    LaunchDaemon (scripts/install-service-macos.sh).
    """;

return await ClientHost.RunAsync(args, new ClientHostOptions("idnet-client-mac", Usage, new MacPlatform()));
