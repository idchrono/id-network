using IdNet.Client.App;
using IdNet.Client.Linux;
using IdNet.Client.Updates;

// idnet-client-linux — the idnet mesh client for Linux desktops (the IdNet.Client.Droid analogue): profiles, one-time config
// import, connect/disconnect and a local web UI (same pattern as the server's admin UI).
// The same binary doubles as a headless service: `idnet-client-linux --config FILE` joins straight from a web-UI
// config — nothing else to set up.
//
// Everything above the operating system lives in IdNet.Client.Core (ClientHost + DesktopApp + Engine + web UI),
// shared with the macOS client; this project is the Linux layer — LinuxPlatform (TUN, routing, DNS redirect).

const string Usage = """
    idnet-client-linux — idnet mesh client for Linux

      idnet-client-linux                          start: profiles + web UI; connect from the browser
      idnet-client-linux --config FILE|URL        import the web-UI one-time join link (URL) or config (FILE) and
                                             connect immediately — service mode (headless-safe; nothing else to configure)
      idnet-client-linux idnet://join?url=…       URL-scheme form (the join page's "Open in idnet app" button) —
                                             same as --config <url>; if an instance is already running the import
                                             is handed to it over ~/.config/idnet/ctl.sock and this process exits
        idnet-client-linux cleanup-routing          remove full-tunnel / proxy-mode ip rules and the DNS-redirection
                                               iptables chain left behind (crash recovery)
       idnet-client-linux peers [--web-port N]      list connected mesh peers with overlay IP + DNS name, from the
    [--web-token T | $IDNET_WEB_TOKEN]         running instance's web ui (default port 8788; token printed at start)
        idnet-client-linux access-rules …           manage per-peer allow/block rules (~/.config/idnet/access-rules.json):
          list                                 show the current rules
          add <nodeId> allow|block [--ports]   e.g. --ports 22,80-90 (default: all ports); a running instance
                                                hot-reloads this file automatically
          remove <ruleId|nodeId>               drop one rule by id — or every rule for that node
        idnet-client-linux exit-rules …            manage per-domain exit-node routing (~/.config/idnet/routing.json):
          list                                 show the default + rules; a running instance hot-reloads this file automatically
          add <nodeId> --pattern '…' [--before ruleId]   route matching domains through that gateway (first match wins)
          remove <ruleId|pattern>              drop one rule by id — or every rule with that pattern
          default set <nodeId>|clear           fallback exit-node for unmatched traffic (cleared = auto-pick as before)
          enable|disable                       master switch: off keeps the settings but ignores them (no DNS observation either)
          observe on|off                       capture mode: run DNS observation even with ZERO rules, so a fresh device can start capturing; nothing is routed by it until you add rules (list cleared each connect)
          add-from-capture <nodeId> [--all|--domain a,b]   one rule per captured domain — pattern matches that domain + its subdomains only; idempotent re-runs

    Options:
      --config FILE|URL  a one-time join link (http://…/join/…) from the server's web UI, or a saved config
                         FILE (offline / old-server fallback); a bare argument works too. The link is
                         single-use: this fetch burns it on the server.
      --web [PORT]       embedded web UI (default port 8788, binds 127.0.0.1); --web off disables it
      --web-host HOST    bind address (default 127.0.0.1; 0.0.0.0 exposes it — the token then guards it)
       --web-token TOKEN  UI token (default: generated and printed on start)
         --stealth          with --config: force anti-DPI obfuscation on
        --exit-node        with --config: run this device as an EXIT NODE — it advertises internet exit to the
                           network and enables forwarding + MASQUERADE for the overlay range, so other devices'
                           traffic can leave the mesh through it (the network's routing rules in the server UI
                            pick who uses it; with no policy it becomes the default exit). Needs root/CAP_NET_ADMIN.
          --no-dns         with --exit-node: do NOT serve mesh DNS on this node — full-tunnel clients fall back to
                           legacy plaintext :53 egress through its NAT (default: ON, provider in ~/.config/idnet/dns.json)
        --doh-url PROVIDER  with --exit-node: the DoH provider foreign names are forwarded to — a preset
                           (cloudflare | google | adguard) or an https URL; overrides dns.json. Default: cloudflare.
      --auto-update ON|OFF  unattended self-updates: apply newer announced versions without asking (default OFF).
                           Overrides ~/.config/idnet/update-settings.json; env IDNET_AUTO_UPDATE sits between them.
      --transport UDP|TCP  data-plane transport for this run: tcp carries all mesh traffic over one TCP link to the
                           server (relay-only; for networks where UDP is lossy/blocked). Overrides ~/.config/idnet/routing.json (default udp).
         -v, --version      print the version and exit
       -h, --help         show this help

    Needs root or CAP_NET_ADMIN (TUN + routing): run with sudo, or `setcap cap_net_admin+ep` the binary.
    """;

SelfInstall.CleanupLeftovers(); // plan client-auto-update: a crashed update attempt may have left <exe>.new/.old behind — remove it early (best effort), before anything else that could fail

return await ClientHost.RunAsync(args, new ClientHostOptions("idnet-client-linux", Usage, new LinuxPlatform()) { });
