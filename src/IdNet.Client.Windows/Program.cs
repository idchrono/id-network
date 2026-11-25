using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Updates;
using IdNet.Client.Windows;

// idnet-client-win — the idnet mesh client for Windows (the idnet-client-linux / idnet-client-mac analogue): profiles,
// one-time join-link/config import, connect/disconnect and a local web UI. The TUN is a Wintun adapter (pre-signed
// driver from the WireGuard project), routing is IP Helper API P/Invoke — every connection is full tunnel: the classic
// 0.0.0.0/1 + 128.0.0.0/1 split on the adapter plus a host escape that keeps this client's own traffic to the server
// on the physical interface (Windows has no fwmark). The same binary doubles as a headless Windows service:
// `idnet-client-win --config FILE|URL` joins straight from it — nothing else to set up
// (`install-service` registers it; scripts/url-scheme-windows.ps1 makes idnet:// join links clickable).
//
// Everything above the operating system lives in IdNet.Client.Core (ClientHost + DesktopApp + Engine + web UI),
// shared byte-for-byte with the Linux/Mac clients; this project is just the Win32 layer (WinPlatform).

const string Usage = """
    idnet-client-win — idnet mesh client for Windows (web UI, or a headless service)

      idnet-client-win                            start: profiles + web UI; connect from the browser
      idnet-client-win --config FILE|URL          import the web-UI one-time join link (URL) or config (FILE) and
                                           connect immediately — service mode (nothing else to configure); a bare
                                           argument works too, which is how the idnet:// URL scheme hands it over
      idnet-client-win cleanup-routing            remove the full-tunnel /1 routes, restore any adapter-DNS override, drop per-destination exit routes and lift any standing leak-guard block left behind by a killed process (crash recovery; run elevated); [--keep-leak-guard] drains the routing only and keeps the block
      idnet-client-win peers [--web-port N]       list connected mesh peers with overlay IP + DNS name, from the
    [--web-token T | $IDNET_WEB_TOKEN]     running instance's web ui (default port 8788; token printed at start)
      idnet-client-win doctor [--json]        run the layered connectivity checklist on the running instance's
                                         web ui (--web-port/--web-token as for peers); prints a LAYER/CHECK/STATUS/
                                         DETAIL table with hints under failures; exit 0 = no failing check, 1 = any
                                         fail or unreachable; --json prints the raw report body
       idnet-client-win access-rules …             manage per-peer allow/block rules (%LOCALAPPDATA%\idnet\access-rules.json):
         list                               show the current rules
         add <nodeId> allow|block [--ports] e.g. --ports 22,80-90 (default: all ports); a running instance
                                            hot-reloads this file automatically
         remove <ruleId|nodeId>             drop one rule by id — or every rule for that node
       idnet-client-win rules …                manage the ONE ordered routing table (%LOCALAPPDATA%\idnet\routing.json):
         list                             show the domain rules switch, the default, groups + rules (switched-off ones marked "(off)"); a running instance hot-reloads this file automatically
         on|off                           switch the domain rules on/off (off keeps every group and rule, not applied); a running client in full tunnel applies it live — enable|disable are aliases
         add <nodeId> --pattern '…' [--before ruleId]   route matching domains through that gateway (first match wins)
         remove <ruleId|pattern>          drop one rule by id — or every rule with that pattern
         default set <nodeId>|clear       fallback exit-node for unmatched traffic (cleared = auto-pick as before)
         observe on|off                   capture mode: run DNS observation even with ZERO rules, so a fresh device can start capturing; nothing is routed by it until you add rules (list cleared each connect)
         add-from-capture <nodeId> [--all|--domain a,b]   one rule per captured domain — pattern matches that domain + its subdomains only; idempotent re-runs

    Options:
      --config FILE|URL  a one-time join link (http://…/join/…) from the server's web UI, or a saved config
                         FILE (offline fallback); a bare argument works too. The link is single-use: this
                         fetch burns it on the server.
      --web [PORT]       embedded web UI (default port 8788, binds 127.0.0.1); --web off disables it
      --web-host HOST    bind address (default 127.0.0.1; 0.0.0.0 exposes it — the token then guards it)
       --web-token TOKEN  UI token — env IDNET_WEB_TOKEN applies when the flag is absent
                          (default: generated and printed on start)
      --auto-update ON|OFF  unattended self-updates: apply newer announced versions without asking (default OFF).
                         Overrides %LOCALAPPDATA%\idnet\update-settings.json; env IDNET_AUTO_UPDATE sits between them.
      --transport UDP|TCP  data-plane transport for this run: tcp carries all mesh traffic over one TCP link to the
                         server (relay-only; for networks where UDP is lossy/blocked). Overrides %LOCALAPPDATA%\idnet\routing.json (default udp).
      --log-level LEVEL  minimum level kept in the log files + web ui log: debug|info|warn|error (default debug);
                         env IDNET_LOG_LEVEL applies when the flag is absent. The stderr mirror always shows info and above.
      -v, --version      print the version and exit
      -h, --help         show this help

    Not available on Windows yet (the web UI says so too): --exit-node — NATting the overlay range needs a WFP callout driver, deferred to v2; run the exit node on a Linux or macOS member. Everything else is at parity with them: every connection is full tunnel — 0.0.0.0/1 + 128.0.0.0/1 through the Wintun adapter, with a host route that keeps this client's own traffic to the server on the physical interface and the table's local rows staying out; the routing table's domain rows work too — while they are active, the default-route-owning network interface's DNS servers point at this machine's local resolver (restored exactly when done).

    Needs elevation (creates/opens the Wintun adapter, edits routes): run from an administrator terminal, or install
    it as a service (`install-service`). State lives under %LOCALAPPDATA%\idnet\.
    """;

SelfInstall.CleanupLeftovers(); // plan client-auto-update: a crashed update attempt may have left <exe>.new/.old behind — remove it early (best effort), before anything else that could fail

var updateSweep = SelfInstall.SweepUpdateArtifacts(); // spec #237 S2: abandoned idnet-update-* downloads in the OS temp are reclaimed at start (the service too — its --service branch is below) — the 1 h floor never touches a live instance's in-flight file
if (updateSweep.Removed > 0) { AppLog.Info($"update: swept {updateSweep.Removed} artifacts ({updateSweep.FreedBytes} bytes)"); }

// plan windows-client-real-service: `--service` is the installer's machine-facing contract (binPath = "<exe> --service"),
// deliberately NOT in the user-facing usage above — it enters the SCM dispatcher (ServiceRuntime), which only means
// anything when the process was started by the service control manager. The client's own arguments come from the
// installer-generated service-args.json beside the exe, not from the command line.
if (args.Length > 0 && args[0] == "--service")
{
    return ServiceRuntime.Run(args.Skip(1).ToArray(), Usage);
}

// plan sqlite-storage-and-server-dashboard task 12: logs persist into `<config dir>/idnet.db`; a store that fails to open
// downgrades this run to ring-only instead of killing the client (see DesktopLogStorage).
return await ClientHost.RunAsync(args, new ClientHostOptions("idnet-client-win", Usage, new WinPlatform()) { LogStore = DesktopLogStorage.TryOpen() });
