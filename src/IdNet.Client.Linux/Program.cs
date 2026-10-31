using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Linux;
using IdNet.Client.Updates;
using IdNet.Core.Logging;
using IdNet.Storage;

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
      idnet-client-linux doctor [--json]        run the layered connectivity checklist on the running instance's
                                             web ui (--web-port/--web-token as for peers); prints a LAYER/CHECK/
                                             STATUS/DETAIL table with hints under failures; exit 0 = no failing
                                             check, 1 = any fail or unreachable; --json prints the raw report body
        idnet-client-linux access-rules …           manage per-peer allow/block rules (~/.config/idnet/access-rules.json):
          list                                 show the current rules
          add <nodeId> allow|block [--ports]   e.g. --ports 22,80-90 (default: all ports); a running instance
                                                hot-reloads this file automatically
          remove <ruleId|nodeId>               drop one rule by id — or every rule for that node
        idnet-client-linux route-mode [full|apps|domains|mesh] print or set how this machine routes while connected (applies at the next connect):
          full = everything via the exit node · apps = only selected apps · domains = per-domain exit rules · mesh = peers only
        idnet-client-linux exit-rules …            manage per-domain exit-node routing (~/.config/idnet/routing.json):
          list                                 show the domain rules switch, the default, groups + rules (switched-off ones marked "(off)"); a running instance hot-reloads this file automatically
          on|off                               switch the domain rules on/off (off keeps every group and rule, not applied); a running client in full tunnel applies it live — enable|disable are aliases
          add <nodeId> --pattern '…' [--before ruleId]   route matching domains through that gateway (first match wins)
          remove <ruleId|pattern>              drop one rule by id — or every rule with that pattern
          default set <nodeId>|clear           fallback exit-node for unmatched traffic (cleared = auto-pick as before)
          observe on|off                       capture mode: run DNS observation even with ZERO rules, so a fresh device can start capturing; nothing is routed by it until you add rules (list cleared each connect)
          add-from-capture <nodeId> [--all|--domain a,b]   one rule per captured domain — pattern matches that domain + its subdomains only; idempotent re-runs
        idnet-client-linux run <desktop-id> [-- cmd args]   start an app (its .desktop Exec, or the given command) in its own
                                               systemd user scope so per-app tunnel selection catches it — for apps
                                               started from a terminal; run as your desktop user (no root, no sudo)

    Options:
      --config FILE|URL  a one-time join link (http://…/join/…) from the server's web UI, or a saved config
                         FILE (offline / old-server fallback); a bare argument works too. The link is
                         single-use: this fetch burns it on the server.
      --web [PORT]       embedded web UI (default port 8788, binds 127.0.0.1); --web off disables it
      --web-host HOST    bind address (default 127.0.0.1; 0.0.0.0 exposes it — the token then guards it)
       --web-token TOKEN  UI token — env IDNET_WEB_TOKEN applies when the flag is absent
                          (default: generated and printed on start)
         --stealth          deprecated no-op — stealth is always on; accepted so old units/scripts still start
         --exit-node        with --config: run this device as an EXIT NODE — it advertises internet exit to the
                            network and enables forwarding + MASQUERADE for the overlay range, so other devices'
                            traffic can leave the mesh through it (the network's routing rules in the server UI
                             pick who uses it; with no policy it becomes the default exit). Needs root/CAP_NET_ADMIN.
      --auto-update ON|OFF  unattended self-updates: apply newer announced versions without asking (default OFF).
                           Overrides ~/.config/idnet/update-settings.json; env IDNET_AUTO_UPDATE sits between them.
      --transport UDP|TCP  data-plane transport for this run: tcp carries all mesh traffic over one TCP link to the
                           server (relay-only; for networks where UDP is lossy/blocked). Overrides ~/.config/idnet/routing.json (default udp).
      --log-level LEVEL  minimum level kept in the log files + web ui log: debug|info|warn|error (default debug);
                         env IDNET_LOG_LEVEL applies when the flag is absent. The stderr mirror always shows info and above.
         -v, --version      print the version and exit
       -h, --help         show this help

    Needs root or CAP_NET_ADMIN (TUN + routing): run with sudo, or `setcap cap_net_admin+ep` the binary.
    """;

// plan linux-per-app-split-tunnel step 9: `run` is Linux-only, so it is dispatched here rather than in ClientHost — and before the
// update-leftover cleanup: it is an unprivileged per-launch helper (possibly fired many times from scripts) that must not race a
// running root instance's self-update by deleting its staged <exe>.new; the instance's own start does that cleanup.
if (args.Length > 0 && args[0] == "run")
{
    return RunCommand.Run(args, "idnet-client-linux");
}

SelfInstall.CleanupLeftovers(); // plan client-auto-update: a crashed update attempt may have left <exe>.new/.old behind — remove it early (best effort), before anything else that could fail

// plan sqlite-storage-and-server-dashboard task 12: logs persist into `<config dir>/idnet.db`; opening it must never be fatal —
// on failure the client keeps running ring-only (one warning line says so) because broken logging storage may not kill the tunnel.
ILogStore? logStore = null;
try { logStore = new SqliteLogStore(Path.Combine(ConfigPaths.Directory, "idnet.db")); }
catch (Exception ex) { AppLog.Warn($"log storage unavailable ({ex.Message}) — keeping this run's logs in memory + stderr only"); }

return await ClientHost.RunAsync(args, new ClientHostOptions("idnet-client-linux", Usage, new LinuxPlatform()) { LogStore = logStore });
