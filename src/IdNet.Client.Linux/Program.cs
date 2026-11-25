using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Cli;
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

const string Binary = "idnet-client-linux";

// plan manage-running-client: the -h table is built in IdNet.Client.Core beside the commands it documents
// (Cli/CliUsage.cs) so help and dispatch cannot drift; `run` is dispatched below — Linux-only, hence includeRun.
var usage = CliUsage.For(Binary, "idnet mesh client for Linux", includeRun: true);

// plan linux-per-app-split-tunnel step 9: `run` is Linux-only, so it is dispatched here rather than in ClientHost — and before the
// update-leftover cleanup: it is an unprivileged per-launch helper (possibly fired many times from scripts) that must not race a
// running root instance's self-update by deleting its staged <exe>.new; the instance's own start does that cleanup.
if (args.Length > 0 && args[0] == "run")
{
    return RunCommand.Run(args, Binary);
}

SelfInstall.CleanupLeftovers(); // plan client-auto-update: a crashed update attempt may have left <exe>.new/.old behind — remove it early (best effort), before anything else that could fail

var updateSweep = SelfInstall.SweepUpdateArtifacts(); // spec #237 S2: abandoned idnet-update-* downloads in the OS temp are reclaimed at start — the 1 h floor never touches a live instance's in-flight file
if (updateSweep.Removed > 0) { AppLog.Info($"update: swept {updateSweep.Removed} artifacts ({updateSweep.FreedBytes} bytes)"); }

// plan sqlite-storage-and-server-dashboard task 12: logs persist into `<config dir>/idnet.db`; opening it must never be fatal —
// on failure the client keeps running ring-only (one warning line says so) because broken logging storage may not kill the tunnel.
ILogStore? logStore = null;
try { logStore = new SqliteLogStore(Path.Combine(ConfigPaths.Directory, "idnet.db")); }
catch (Exception ex) { AppLog.Warn($"log storage unavailable ({ex.Message}) — keeping this run's logs in memory + stderr only"); }

// plan manage-running-client task 04: a generated web token persists 0600 to ~/.config/idnet/web-token — the file
// the one-shot commands authenticate from and the next start reads back instead of minting a new secret. Windows
// keeps the installer's file beside the exe; an operator token (--web-token/IDNET_WEB_TOKEN) never touches it.
return await ClientHost.RunAsync(args, new ClientHostOptions(Binary, usage, new LinuxPlatform(), ConfigPaths.File("web-token")) { LogStore = logStore });
