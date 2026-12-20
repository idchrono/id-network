using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Cli;
using IdNet.Client.OpenWrt;
using IdNet.Client.Updates;
using IdNet.Core.Logging;
using IdNet.Storage;

// idnet-client-openwrt — the idnet mesh client for OpenWrt routers (the idnet-client-linux analogue on the shared
// Client.Core): the router joins the mesh as an ordinary member and acts as a FULL-TUNNEL GATEWAY for its home LAN —
// LAN devices without a client egress through the mesh exit selected by the one rules table, with the desktop
// kill-switch promise extended to forwarded traffic (the FORWARD leak guard). Administered the OpenWrt way: a procd
// service, UCI lifecycle config (/etc/config/idnet) and a hybrid LuCI app (native status/connect/service pages, deep
// pages embed the existing SPA).
//
// Everything above the operating system lives in IdNet.Client.Core (ClientHost + DesktopApp + Engine + web UI),
// shared with the Linux/macOS clients; this project is the OpenWrt layer — OpenWrtPlatform (TUN, the reused NetConfig
// policy routing + OpenWrtGateway LAN MASQUERADE/FORWARD guard, OpenWrtDns dnsmasq chain, OpenWrtSystemDns WAN
// resolver detection, procd/UCI service install). Published self-contained for linux-musl-arm64 / linux-musl-x64.
//
// The same binary doubles as a headless procd service: `idnet-client-openwrt --config '<join-link>'` joins straight
// from a web-UI config — nothing else to set up. `run` (the Linux per-app systemd user-scope helper) is not offered:
// the router cannot see LAN devices' apps, so per-app rows are refused by name.

const string Binary = "idnet-client-openwrt";

// The -h table is built in IdNet.Client.Core beside the commands it documents (Cli/CliUsage.cs) so help and dispatch
// cannot drift; `run` is Linux-desktop-only, hence includeRun: false.
var usage = CliUsage.For(Binary, "idnet mesh client for OpenWrt routers", includeRun: false);

SelfInstall.CleanupLeftovers(); // a crashed update attempt may have left <exe>.new/.old behind — remove it early (best effort), before anything else that could fail

var updateSweep = SelfInstall.SweepUpdateArtifacts(); // abandoned idnet-update-* downloads in the OS temp are reclaimed at start
if (updateSweep.Removed > 0) { AppLog.Info($"update: swept {updateSweep.Removed} artifacts ({updateSweep.FreedBytes} bytes)"); }

// Logs persist into `<config dir>/idnet.db`; opening it must never be fatal — on failure the client keeps running
// ring-only (one warning line says so) because broken logging storage may not kill the tunnel. musl SQLite rides the
// existing bundle (SourceGear.sqlite3 ships linux-musl-* runtimes); when the native is absent the catch fires the
// ring-only fallback warning and the client keeps running.
ILogStore? logStore = null;
try { logStore = new SqliteLogStore(Path.Combine(ConfigPaths.Directory, "idnet.db")); }
catch (Exception ex) { AppLog.Warn($"log storage unavailable ({ex.Message}) — keeping this run's logs in memory + stderr only"); }

// A generated web token persists 0600 to <config dir>/web-token — the file the one-shot commands authenticate from
// and the next start reads back instead of minting a new secret. The LuCI view reads it through rpcd (root-only ACL).
return await ClientHost.RunAsync(args, new ClientHostOptions(Binary, usage, new OpenWrtPlatform(), ConfigPaths.File("web-token")) { LogStore = logStore });
