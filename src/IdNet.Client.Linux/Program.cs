using IdNet.Client.App;
using IdNet.Client.Linux;
using IdNet.Client.Linux.Tray;

// idnet-client-linux — the idnet mesh client for Linux desktops (the IdNet.Droid analogue): profiles, one-time config
// import, connect/disconnect, a local web UI (same pattern as the server's admin UI) and an optional tray icon.
// The same binary doubles as a headless service: `idnet-client-linux --config FILE` joins straight from a web-UI
// config — nothing else to set up (the tray skips itself when there is no display).
//
// Everything above the operating system lives in IdNet.Client.Core (ClientHost + DesktopApp + Engine + web UI),
// shared with the macOS client; this project is the Linux layer — LinuxPlatform, extended mode and the tray.

const string Usage = """
    idnet-client-linux — idnet mesh client for Linux (web UI + optional tray)

      idnet-client-linux                          start: profiles + web UI; connect from the browser or the tray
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

return await ClientHost.RunAsync(args, new ClientHostOptions("idnet-client-linux", Usage, new LinuxPlatform())
{
    DesktopIntegration = TrayIntegration.TryStart,
});
