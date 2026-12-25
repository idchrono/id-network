using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Mac;
using IdNet.Client.Updates;
using IdNet.Core.Logging;
using IdNet.Storage;

// idnet-client-mac — the idnet mesh client for macOS (the idnet-client-linux / IdNet.Client.Droid analogue): profiles, one-time
// join-link/config import, connect/disconnect and a local web UI (same pattern as the server's admin UI). The TUN
// is a utun unit (com.apple.net.utun_control), routing is ifconfig/route, and system DNS is the active network service's
// DNS pointed at the session resolver on loopback (MacDnsOverride); pf carries only the leak-guard and exit-NAT runtime
// anchors. The same binary doubles as a headless launchd service: `idnet-client-mac --config FILE|URL` joins
// straight from a web-UI join link — nothing else to set up (`install-service` registers it).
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
      idnet-client-mac cleanup-routing            remove the full-tunnel /1 routes, per-destination exit routes and the exit-node NAT anchor, restore the system DNS a killed session repointed, and lift any standing leak-guard block (its pf anchor) left behind by a killed process (crash recovery); [--keep-leak-guard] drains the routing only and keeps the block
      idnet-client-mac peers [--web-port N] [--web-host IP]       list connected mesh peers with overlay IP + DNS name, from the
    [--web-token T | $IDNET_WEB_TOKEN]     running instance's web ui (default port 8788; token: the flag, the env, or
                                         <config dir>/web-token — written 0600 when the token was generated)
      idnet-client-mac doctor [--json]        run the layered connectivity checklist on the running instance's
                                         web ui (--web-port/--web-token as for peers); prints a LAYER/CHECK/STATUS/
                                         DETAIL table with hints under failures; exit 0 = no failing check, 1 = any
                                         fail or unreachable; --json prints the raw report body
       idnet-client-mac rules …                manage the ONE ordered routing table (<config dir>/routing.json):
         list                             show the domain rules switch, the default, groups + rules (switched-off ones marked "(off)"); a running instance hot-reloads this file automatically
         on|off                           switch the domain rules on/off (off keeps every group and rule, not applied); a running client in full tunnel applies it live — enable|disable are aliases
         add <nodeId> --pattern '…' [--before ruleId]   route matching domains through that gateway (first match wins)
         remove <ruleId|pattern>          drop one rule by id — or every rule with that pattern
         default set <nodeId>|clear       fallback exit-node for unmatched traffic (cleared = auto-pick as before)

    Options:
      --config FILE|URL  a one-time join link (http://…/join/…) from the server's web UI, or a saved config
                         FILE (offline fallback); a bare argument works too. The link is single-use: this
                         fetch burns it on the server.
      --web [PORT]       embedded web UI (default port 8788, binds 127.0.0.1); --web off disables it
      --web-host HOST    bind address (default 127.0.0.1; 0.0.0.0 exposes it — the token then guards it)
       --web-token TOKEN  UI token — env IDNET_WEB_TOKEN applies when the flag is absent
                          (default: generated at first start and saved to <config dir>/web-token, 0600; never printed)
      --auto-update ON|OFF  unattended self-updates: apply newer announced versions without asking (default OFF).
                         Overrides <config dir>/update-settings.json; env IDNET_AUTO_UPDATE sits between them.
      --transport UDP|TCP  data-plane transport for this run: tcp carries all mesh traffic over one TCP link to the
                         server (relay-only; for networks where UDP is lossy/blocked). Overrides <config dir>/routing.json (default udp).
      --log-level LEVEL  minimum level kept in the log files + web ui log: debug|info|warn|error (default debug);
                         env IDNET_LOG_LEVEL applies when the flag is absent. The stderr mirror always shows info and above.
      -v, --version      print the version and exit
      -h, --help         show this help

    All roles are supported on macOS: every connection is full tunnel — macOS has no fwmark, so it is the 0.0.0.0/1 + 128.0.0.0/1 split plus a host route that keeps the client's own traffic to the server on the physical interface; --exit-node NATs the overlay space out the WAN via pf (needs an active uplink); the routing table's domain rows work too — every non-exit session points the active network service's DNS at this machine's local resolver (loopback :53) and restores it on disconnect, so domain rows see real lookups.

    Needs root (creates a utun, edits routes, loads pf anchors, repoints the network service's DNS): run with sudo, or install it as a launchd
    LaunchDaemon (`install-service`). <config dir> is /var/root/.config/idnet for every root run (sudo or the
    LaunchDaemon); XDG_CONFIG_HOME overrides it.
    """;

// issue #453: macOS's stock sudoers keeps HOME (env_keep += "HOME"), so a sudo run resolves the CALLER's
// ~/.config/idnet while the LaunchDaemon resolves /var/root/.config/idnet — the install banner then names the
// wrong token file, the purge deletes the wrong directory and every sudo run leaves a root-owned idnet.db in the
// user's home. Pin a root process's config home to /var/root/.config at the very top (unless XDG_CONFIG_HOME was
// set on purpose) so ConfigPaths, the instance socket and the pf temp directory all agree with the daemon.
var rootConfigPinned = MacPlatform.PinRootConfigHome(Environment.IsPrivilegedProcess);

// …and name a profile an earlier (pre-fix) sudo run left behind in the caller's directory — never migrated (key
// material); the Warn carries the copy command instead.
if (rootConfigPinned is not null
    && MacPlatform.SudoProfileHint(ConfigPaths.Directory, Environment.GetEnvironmentVariable("HOME"), File.Exists) is { } sudoProfileHint)
{
    AppLog.Warn(sudoProfileHint);
}

SelfInstall.CleanupLeftovers(); // plan client-auto-update: a crashed update attempt may have left <exe>.new/.old behind — remove it early (best effort), before anything else that could fail

var updateSweep = SelfInstall.SweepUpdateArtifacts(); // spec #237 S2: abandoned idnet-update-* downloads in the OS temp are reclaimed at start — the 1 h floor never touches a live instance's in-flight file
if (updateSweep.Removed > 0) { AppLog.Info($"update: swept {updateSweep.Removed} artifacts ({updateSweep.FreedBytes} bytes)"); }

// plan sqlite-storage-and-server-dashboard task 12: logs persist into `<config dir>/idnet.db`; opening it must never be fatal —
// on failure the client keeps running ring-only (one warning line says so) because broken logging storage may not kill the tunnel.
ILogStore? logStore = null;
try { logStore = new SqliteLogStore(Path.Combine(ConfigPaths.Directory, "idnet.db")); }
catch (Exception ex) { AppLog.Warn($"log storage unavailable ({ex.Message}) — keeping this run's logs in memory + stderr only"); }

// plan manage-running-client task 04 (orchestrator decision: the token file lands on both Unix binaries): a
// generated web token persists 0600 to the config dir's `web-token` file — `/var/root/.config/idnet/web-token`
// for every root run (sudo or LaunchDaemon), the caller's `~/.config/idnet/web-token` otherwise — the file the
// one-shot commands authenticate from and the next start reads back instead of minting a new secret. An operator token never touches it.
return await ClientHost.RunAsync(args, new ClientHostOptions("idnet-client-mac", Usage, new MacPlatform(), ConfigPaths.File("web-token")) { LogStore = logStore });
