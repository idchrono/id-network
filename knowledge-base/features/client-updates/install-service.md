---
type: Component
title: Client and server install (install-service / uninstall-service, GitHub install scripts)
description: 'The product installs, updates and removes itself: `install-service` / `uninstall-service` on every desktop client, on the OpenWrt router client (procd + UCI lifecycle) and on idnet-server; the script install surface is INSTALL.md + the static GitHub Release bootstraps under install/ (install.sh|install.ps1|install-server.sh|install-openwrt.sh — read releases/latest/download/manifest.json, SHA-256 verify, hand over to install-service) — the only one; the server-rendered /downloads/ bootstraps are gone with the downloads feature; the server installer runs the service as root by default (confined unit, ReadWritePaths= for the binary dir, the chown migration on --force) and accepts the retired --dl flags with a warning; plus the retired shell installers/deploy scripts.'
tags: [client, server, install, deploy, systemd, launchd, windows-service, procd, openwrt]
status: stable
generated: { by: agent/96-qwen4-35b-a3b, at: 2026-12-31T22:30:21+00:00 }
---

# Purpose

The product installs, updates and removes itself; there is no installer or deploy script to keep in sync with the
binaries. Every desktop client and `idnet-server`
expose the same two verbs; the root
[`INSTALL.md`](../../../INSTALL.md) on GitHub turns them into one copyable command per platform — backed by the static
bootstrap scripts under `install/` that read the official signed GitHub Release manifest. These scripts
are the only script install surface: the
server no longer hosts client downloads, so its `/downloads/` page and the server-rendered `/downloads/install*.sh`
bootstraps are gone ([below](#retired-the-server-rendered-page-bootstraps)).

```text
idnet-client-linux install-service    [--join URL|FILE] [--web [PORT]|off] [--web-host HOST]
                                      [--exit-node] [--auto-update on|off] [--prefix DIR] [--unit NAME]
                                      [--force] [--dry-run]
idnet-client-linux uninstall-service  [--prefix DIR] [--unit NAME] [--purge-data] [--dry-run]
# same shape for idnet-client-mac and idnet-client-win.exe

idnet-server install-service          [--prefix DIR] [--unit NAME] [--run-as USER] [--tcp PORT] [--udp PORT]
                                      [--data DIR] [--web-port [PORT]|off] [--trust-proxy IP|CIDR]...
                                      [--web-token-stdin | --web-token-file PATH] [--force] [--dry-run]
idnet-server uninstall-service        [--prefix DIR] [--unit NAME] [--data DIR] [--purge-data] [--dry-run]
```

Exit codes: `0` ok, `1` refused/failed (reason on stderr), `2` usage. The server's retired `--dl`, `--no-dl` and
`--dl-dir DIR` are still accepted and ignored ([below](#server-install--update)).

# Client install / update

`InstallServiceAsync` / `UninstallServiceAsync` live on `IClientPlatform` (`src/IdNet.Client.Core/Platform/ServiceInstall.cs`);
`ServiceCommand` parses the flags and `ClientHost` dispatches the verbs **before the host starts** (like `--version`), so
installing works on a machine where nothing is running and no config exists.

- **First install** copies the running binary to the platform's canonical path and registers the service:

  | platform | binary | service artefact | run as |
  |---|---|---|---|
  | Linux | `/usr/local/bin/idnet-client-linux` | `/etc/systemd/system/idnet-client-linux.service` (+ `/etc/modules-load.d/idnet.conf` → `tun`) | `root` |
  | macOS | `/usr/local/bin/idnet-client-mac` | `/Library/LaunchDaemons/network.idnet.mac.plist` | root LaunchDaemon |
  | Windows | `C:\Program Files\idnet\idnet-client-win.exe` | SCM service `idnet-client-win` + `service-args.json` | LocalSystem |
  | OpenWrt | `/usr/bin/idnet-client-openwrt` | `/etc/init.d/idnet` (procd) + `/etc/config/idnet` (UCI lifecycle: `enabled`, `web_host`, first-boot `join`) | root |

  The unit/plist/service text is rendered by the shared `IdNet.Core.Install` renderers (`SystemdUnit`,
  `LaunchDaemon`; the Windows argv comes from `WinPlatform`, the OpenWrt procd init + UCI section from
  `OpenWrtService.RenderProcdInit` / `RenderUciConfig`) so the binaries cannot drift in what they configure.
  `SystemdUnit` quotes every `ExecStart` argument and `Environment=` assignment by systemd's unit-file rules:
  whitespace, quotes, or a backslash force double quotes (with `\` and `"` escaped) and `%` is always
  doubled, so a join URL or a data dir holding a space, `%` or `\` survives intact instead of splitting the line
  or being read as a unit specifier; a control character in an `Environment=` entry is refused, not rendered.
- **OpenWrt (procd + UCI)** — UCI owns ONLY the service lifecycle; the profile, transport and rules table
  keep their existing single stores (`routing.json` unchanged). The init reads `enabled`/`web_host`/`join` at
  every start, exports `DOTNET_BUNDLE_EXTRACT_BASE_DIR=/opt/idnet/.bundle` (flash, not tmpfs — the ~100 MB
  single-file self-extract must not eat RAM) and passes a set `join` as `--config` once (the binary scrubs the
  UCI option after the import consumes the token). The stop hook runs `cleanup-routing --keep-leak-guard`
  (a restart must not fail-open); `uninstall-service` drains routing/DNS AND lifts the standing FORWARD
  guard, then removes init + UCI + binary (`--purge-data` also the state dir). Update in place never rewrites the
  init or the UCI section (a hand-pinned `web_host`/`join` survives); the equal-version/older/newer branches and
  the bounded `running` probe mirror the desktop semantics. See [OpenWrt client](../../clients/openwrt-client.md#service-lifecycle-procd--uci).
- **The Windows install dir carries a protected DACL before anything is written into it**:
  `WindowsSecretAcl.ApplyInstallDirectory` grants SYSTEM and BUILTIN\Administrators FullAccess and BUILTIN\Users
  ReadAndExecute, all inheritable, inherited ACEs stripped (`D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;RX;;;BU)`).
  `install-service --prefix` into e.g. `C:\` used to inherit Authenticated-Users *Modify* onto a LocalSystem binary —
  a standard user swapping the service exe was an escalation path. The grant fires at first install (right after
  `CreateDirectory`), before the update replaces the image, and on the equal-version branch before it writes the
  argument file — and unlike `Apply`'s best-effort role for the artifact files, **a failed grant fails the install**
  (exit 1 with the manual `icacls` spelled out): an escalation-exposed install is worse than none.
- **Update in place** is the same command re-run: the installed binary is asked for `--version`, compared with
  `AppVersion.Compare` — equal takes the three-outcome branch below, older refuses unless `--force`, newer stops the
  service, atomically replaces the bytes (`SelfInstall.ReplaceExecutable`; Windows stops the service first) and starts
  it again **once the probe says the service is actually up**. **The unit/plist/`service-args.json` is never
  rewritten** — the one exception is the one-time `--config` scrub below — so a hand-pinned `--web` /
  `--exit-node` survives. This is what a user gets when they re-run the install command from `INSTALL.md`.
- **Join** — `--join URL|FILE` goes into the service arguments on the first install only (`--config …` in the unit,
  the same pair in `service-args.json`), preserving the
  bootstrap-only import: a later update never re-imports (or resurrects) a profile, and the burned `--config` pair
  does not stay in the artifact either — the first successful import scrubs it (below). Without it the client
  starts config-less and the installer prints where to find the web token.
- **Secret artefacts** — because that pair can sit in the artifact until the first import, the unit / plist /
  `service-args.json` are **born 0600** (Windows: a protected DACL granting SYSTEM + BUILTIN\Administrators only —
  `WindowsSecretAcl.Apply` runs after every write of the artifact), and once the first bootstrap import consumes the
  one-time token, `ScrubBootstrapArgs` drops the burned `--config` pair from the artifact — found by which binary it
  runs, so a custom `--unit` / `--label` is scrubbed too — and Linux additionally runs `systemctl daemon-reload`.
  The scrub is best-effort by contract: it never throws, and a failure inside it is a silent no-op — the artifact
  stays 0600 and the token is single-use with a 10-minute TTL.
- **Service-artifact convergence** — the running service converges its own installed artifacts onto this
  binary's contract: `ConvergeServiceArtifacts()` runs at a service start right before the start-time routing drain,
  under the same service-shape gate. On Linux that is the legacy-`ExecStopPost` migration: every unit in the unit
  directory that `ExecStart`s this binary (discovered by which binary it RUNS, like the scrub — a custom
  `--unit` is covered too) and still carries the bare `<self> cleanup-routing` stop hook gets exactly that one line
  rewritten to `"<self>" cleanup-routing --keep-leak-guard` — everything else byte-identical, mode 0600 kept, then
  one best-effort `systemctl daemon-reload`; a second start rewrites nothing, and units of other binaries or
  hand-edited stop hooks are never touched. Best-effort by contract: a failed migration never fails the service
  start. The renderer itself now quotes the stop hook like `ExecStart` (`--prefix "/opt/my dir"` installs a quoted
  binary path) and gives it the flag: an automatic stop drain must NOT lift the leak guard — a crash, `systemctl
  restart` or a self-update restart used to open a fail-open window for `RestartSec` + start-up; the standing block
  belongs to the connect desire the next start re-dials (see [leak guard](../exit-routing/leak-guard.md)).
- **No token in the service definition**: the macOS plist and the units carry no admin code; the client
  generates and persists its own 0600 token (`/root/.config/idnet/web-token`, `C:\Program Files\idnet\web-token.txt`,
  `/var/root/.config/idnet/web-token` on macOS — the install output names that `<config dir>/web-token` path on Linux and
  macOS; nothing prints the generated token). `--web-token` is not an install flag. To pin a token on Linux, put
  `IDNET_WEB_TOKEN=…` into the client's **own** `/etc/idnet-client/web.env` (0600) — the unit's optional
  `EnvironmentFile=-/etc/idnet-client/web.env`, absent = nothing read. It is never the server's `/etc/idnet/web.env`,
  so a host running both does not hand the client the server's admin token.
- **Exit-node role** — `--exit-node` puts the flag into the service arguments and persists IPv4 forwarding exactly
  like the retired installer: `/etc/sysctl.d/90-idnet.conf` on Linux, and on macOS an idempotent append to
  `/etc/sysctl.conf` of a **marked block** — `# idnet exit-node — managed by idnet-client-mac install-service` above
  `net.inet.ip.forwarding=1` — written exactly once and never next to an unmarked forwarding line (that line
  is somebody else's setting, and a duplicate would make the revert ambiguous); plus the runtime `sysctl -w`. The
  mark is the ownership proof the uninstall's revert reads (below). Known macOS limitation: an exit gateway installed
  BEFORE the marking already carries an UNMARKED `net.inet.ip.forwarding=1` in `/etc/sysctl.conf` — the mark is never added
  next to an unmarked line, so the ownership-gated revert keeps that line as another owner's and forwarding must be
  removed by hand.
- **Uninstall** stops/disables and removes the unit and binary but keeps the client's state; `--purge-data` also
  removes it (Linux: the client's own `/etc/idnet-client` + the config dir, leaving the server's `/etc/idnet` in
  place; macOS: `/etc/idnet` + the config dir; the LocalSystem profile dir on Windows). Host state the product wrote
  beyond those files goes WITH the product: Linux uninstall deletes `/etc/sysctl.d/90-idnet.conf` when it
  exists and only then runs `sysctl -w net.ipv4.ip_forward=0` — the drop-in's presence is the ownership proof, and the
  revert fires even when another app also enabled forwarding (accepted; the host falls back to its distro default on
  the next boot) — then best-effort deletes the exit-NAT `IDNET`/`IDFWD` jump rules and chains
  (`ExitNode.TeardownNat`, idempotent — a plain-role host holds nothing). And the **routing/DNS +
  leak-guard state is drained with the service on all three platforms** — uninstall ends the connect desire, so a
  standing block leaves with the product rather than blocking a host whose tool is about to be deleted:
  Linux uninstall runs the drain after `disable --now` and before deleting the unit — the routing/DNS half
  (`CleanupRouting`) first, then the guard's chains (the manual `cleanup-routing` remedy's shape); Windows uninstall
  runs the drain after the stop and BEFORE deleting the binary, and the drain names STATE DIRS — the invoking
  user's dir always, the LocalSystem service's dir only once the SCM confirmed STOPPED (never drain a live
  guarded service — a stop that never reports STOPPED leaves that dir alone and one result line names
  `cleanup-routing` as the remedy to run once it is down); per drained dir it restores the adapter-DNS snapshot and
  the per-destination/DoH/mesh-direct route mirrors and restores the profile policy from that dir's `leak-guard.json`
  snapshot, so a crashed guarded run's persistent profile block never outlives the only tool that can clear it
  (best-effort by the drain's own contract, it cannot abort the uninstall); macOS uninstall waits the bootout
  teardown out (`WaitDaemonGone`, the wait — the drain must not run while the old daemon is still dialing),
  drains routing/DNS + flushes the pf guard, then reverts **only the marked forwarding block** from
  `/etc/sysctl.conf` — mark + forwarding pair removed, only then `sysctl -w net.inet.ip.forwarding=0` — while an
  unmarked forwarding line is kept with a note and forwarding left exactly as its owner set it — and only then
  deletes the plist and binary. `--dry-run` names every one of these drain steps in the plan.

`--dry-run` prints the plan and the generated unit text and touches nothing; a non-root (non-admin) run refuses with
the sudo/administrator hint.

**The three-outcome equal-version contract** — "the installed binary already matches" is not "the node is up",
and the whole reason an operator re-runs the installer on a machine that already has the client is that they suspect
the service is down. So an equal-version re-run first **probes its own service manager** and says which state it
found; a run that exits 0 leaves the service running, and the only answer for a service that cannot be brought up is
`Fail` (exit 1) carrying the manual command — never a success line.

| what the probe says | what the installer does | the line it prints |
|---|---|---|
| **running** | a true no-op: no `start`, no `bootstrap`, nothing written | `already up to date (vX) — service is running` |
| **not running** | one start/bootstrap through the same verified path the update uses, then the bounded probe | `already up to date (vX) — service was not running; started it` — on macOS `service was not loaded; started it`, because what launchd reports is registration, and the plist's `KeepAlive=true` makes loaded == running |
| **cannot be brought up** | `Fail`, with the failed call's detail AND the exact command to run by hand | Linux `… start it manually: systemctl start <unit>`; macOS `… run 'sudo launchctl bootstrap system <plist>'`; Windows `… start it with 'sc.exe start idnet-client-win'` |

Each probe is native to its platform and rides the injectable `IProcessRunner`, so CI never touches a live service
manager; the bounded waits follow the same bounded-poll shape the server installer's health check uses
(`ServiceHealth` polls `is-active` 10 × 200 ms, first poll immediate), with the house seam — an internal
pause func, so tests pause nowhere:

| platform | the probe | the ensure-start | the bounded verification |
|---|---|---|---|
| Linux | `systemctl is-active --quiet <unit>` exits 0 (`LinuxPlatform.IsActive`; a host with no systemctl, or a failed spawn, reads "not active" — the installer only ever upgrades toward an honest failure, never a false success line) | `systemctl start <unit>` under `ProcessRunner.ServiceLifecycleTimeout` | `WaitActive`: 10 × 200 ms `is-active --quiet` polls, first poll immediate, so an already-up unit costs one probe |
| macOS | `launchctl print system/<label>` exits 0 — the SAME seam self-update reads (`IsDaemonLoaded` behind `DaemonActiveProbe`; no parallel probe) | `BootstrapVerified` = `Bootstrap` (`launchctl bootstrap system <plist>`, with the legacy `launchctl load -w` fallback) followed by that probe | still not loaded afterwards ⇒ `launchd still reports system/<label> not loaded after bootstrap — run 'sudo launchctl bootstrap system <plist>'` |
| Windows | `sc.exe query idnet-client-win` names `RUNNING` (`IsServiceRunning`, whose default is the real `sc.exe query` through the runner) | `StartService`: `sc.exe start idnet-client-win`, where exit **1056** (`ERROR_SERVICE_ALREADY_RUNNING`) counts as success exactly like 0 — an idempotent re-run must not die on "already running" | `WaitServiceRunning`: 30 × 500 ms `RUNNING` polls (≈15 s in production, pinned low in tests) |

The Linux and Windows bounds are poll budgets like macOS's below, not wall clocks: every probe carries its own timeout
(`ProbeTimeout` — 10 s — on Linux, the runner's default 30 s for the `sc.exe query` probe), so what runs out is the
poll count.

The same probe closes the **update** path on all three: `updated to vX and restarted …` may only print once the service
manager agrees the service is up, and a start the manager accepts but the process then crashes out of is a `Fail`
carrying the manual command (`the service did not become active after the update — start it manually: systemctl start
<unit>`, `<name> did not report RUNNING after 'sc.exe start <name>' — start it with 'sc.exe start <name>'`). It closes
the **first-install** path on Linux and Windows only — `installed … and started …` waits for
`the service did not become active after install — …` / the `did not report RUNNING after …` failure — because the
install contract mandates first-install verification for those two platforms. macOS is deliberately outside that contract on a
fresh install: it ends on the plain `Bootstrap(label)` and prints `installed <target> and loaded <label> as root.`,
since what launchd's exit code confirms there is registration; the verified macOS paths are the equal-version
re-run and the in-place update, both through `BootstrapVerified`. `--dry-run` names
the ensure-start step it would take, and only when its read-only probe says the service is down:
`+ ensure <unit> is running: systemctl start <unit>` (Linux),
`+ ensure started: <label> is not loaded — the bootstrap above starts it` (macOS),
`+ sc.exe start idnet-client-win (ensure-start: the probe says it is not running)` versus
`= ensure-start: the probe says idnet-client-win is already running — no start step; the create lines above are the
fresh-registration plan` (Windows — the line speaks about the ensure-start decision only). Pinned by
`ServiceInstallLinuxTests`, `ServiceInstallMacTests` and `ServiceInstallWindowsTests` against the recording fake runner.

**The macOS teardown wait** — `launchctl bootout` is asynchronous: while the old instance is still running its
graceful pf/route teardown, the `bootstrap` that follows answers `Bootstrap failed: 5: Input/output error`, and the
re-run leaves the NEW binary on disk with NO registered job — a mesh node that updated "successfully" is offline until
someone runs `sudo launchctl bootstrap …` by hand. So the in-place update is
`bootout` → `WaitDaemonGone` → replace → `BootstrapVerified` → the success line. The wait polls
`launchctl print system/<label>` every 200 ms until the job leaves launchd's registry — `DaemonGoneWaitAttempts`
(`ExitTimeOutSeconds * 1000 / DaemonGonePollMs` = 50 probes) plus one last look, the count mirrored on the same
`ExitTimeOutSeconds = 10` that `MacPlatform` writes into every plist. It is a **poll budget, not a wall clock**: every
probe carries its own `ProbeTimeout`, so the note names the polls that ran out. A budget that runs out is reported, not
hidden: `note: <label> was still registered after 50 launchctl probes — continuing`, and if the bootstrap then fails the
failure names both (`<label> was still registered after 50 launchctl probes; <bootstrap error>`). The equal-version
branch never boots anything out — it only bootstraps the plist that is already there.

# Server install / update

`src/IdNet.Server/Install/ServerInstallService.cs`, dispatched by `Program.cs` before the normal flag parsing.

A first run copies the binary to `/usr/local/bin/idnet-server`, creates `/var/lib/idnet` + `bundle-extract` (0700)
and runs the service **as root by default**
(`ServerInstallOptions.RunAs = "root"`): no service account is created and the data dir is re-owned
`chown -R root:root` (the dry-run prints `+ mkdir -p '<data>' && chown -R root:root '<data>'`). `--run-as USER` keeps
the unprivileged mode — `useradd --system --no-create-home --shell /usr/sbin/nologin USER` and the data dir owned by
it; such a server checks for updates but cannot install them. It writes `/etc/idnet/web.env` `0600 root:root` when a
token was supplied — `--web-token-stdin` (the deploy procedure pipes it, so it never reaches argv) or
`--web-token-file` — renders the `idnet-server.service` unit, then `daemon-reload`, `enable --now` and a post-start
health check (`ServiceHealth.CheckRunningAsync`): a bounded `is-active` poll (10 × 200 ms), then two
`systemctl show` samples five seconds apart — longer than the unit's `RestartSec=2` — that must agree on
`active/running` with the same `MainPID` and `NRestarts` (an empty `NRestarts` on systemd < 235 falls back to
`MainPID` + state). `Type=simple` reports active the moment the process is forked, so the samples are what see a
crash-loop: a unit that never activates, or that restarts in between, fails the run — exit 1 with
`<unit> did not … — see: journalctl -u <unit> -n 50 --no-pager` on stderr and no success line. The same check closes
the re-run update path (`updated … and restarted` prints only once the unit stayed up). The unit (`SystemdUnit`):
`Restart=always`, `RestartSec=2`, `NoNewPrivileges=true`,
`ProtectSystem=full`, `ProtectHome=true`, **`ReadWritePaths=<prefix>`** on the root unit only (after `ProtectHome=`,
before `AmbientCapabilities=` — the one writable system path, so the [server self-update](../server-web-ui/server-self-update.md)
can rename a new binary over the running one; the unprivileged unit could not write there anyway and carries none),
`AmbientCapabilities=` / `CapabilityBoundingSet=CAP_NET_ADMIN`, `DeviceAllow=/dev/net/tun rw`, `KillSignal=SIGINT`,
`TimeoutStopSec=10`, `Environment=DOTNET_BUNDLE_EXTRACT_BASE_DIR=…` and `EnvironmentFile=-/etc/idnet/web.env`. No
`IDNET_DL` / `IDNET_DL_DIR` is rendered and no downloads dir is created or chowned any more.
Control characters in `--prefix`, `--unit`, `--run-as`, `--data`, `--trust-proxy` or in the token are refused at parse time
(exit 2, nothing installed), and the `web.env` token is written byte-identical unquoted unless it holds whitespace, a quote,
a backslash, a backtick or `$` — then it is double-quoted with backslash escapes for exactly those four characters
(the set systemd's env-file parser unescapes inside double quotes),
so the pinned admin code survives the round trip. Because the bounding
set carries no `CAP_DAC_OVERRIDE`, root must **own** its state — hence the chown, which migrates a host that ran as
`idnet` before; a backup dir configured outside the data dir (`directory` in `<data>/backups.json`) is re-owned
`root:root` as well when it exists, never recursively — the dir itself and the backup archives directly in it (the
plaintext `idnet-backup-*.tar.gz` shape and the sealed `….tar.gz.idnetenc` shape, selected off the backup service's
shared archive-name patterns — `BackupService.ArchiveSearchPatterns`), each by a non-recursive `chown` (the dry-run prints `+ chown root:root '<dir>' …` and one `+ chown -h …` line per
archive). The archives are re-owned with `chown -h` and a symlink named like an archive is never listed: the old
service user could write that dir, so a planted link must not make the root installer re-own its target. A
backup dir that overlaps the data dir is skipped: one inside it is covered by the data-dir chown, one that contains it
or a filesystem root is never re-owned (the dry-run prints a note, as it does when the config cannot be read). It also persists `net.ipv4.ip_forward=1` in its OWN `/etc/sysctl.d/90-idnet-server.conf` (0644, exact content, written only when it differs so a re-run is a no-op) and applies the runtime value best-effort before the restart — the built-in exit's forwarding must survive reboots, and the file is deliberately not the client's `/etc/sysctl.d/90-idnet.conf`, whose uninstall removes it. `bundle-extract/` is a regenerable single-file payload cache, not state: the runtime
re-extracts it on the next start, so `BackupService` excludes it from every data-dir archive.
`--trust-proxy` entries are never per-entry `ExecStart` arguments — since
they land in one `Environment=IDNET_WEB_TRUST_PROXY=<comma-list>` line (the
bind address is not a deploy flag at all anymore; it is the Web UI bind setting persisted in `settings.json`). Re-running it **updates the binary and restarts the service, keeping `/var/lib/idnet` (the
server key) and the unit**; a supplied `--web-token-stdin`/`--web-token-file` **always replaces `web.env`** (token
rotation works on a re-run), and `--force` **rewrites the unit from the flags given** — the supported way to change
`--web-port`, `--trust-proxy` or `--run-as` on an existing install (and the fix for an old unit still passing a flag
the server binary no longer accepts). `--force` on an existing unit first runs `EnsureUser` +
`EnsureServerDirectories` — re-owning the data dir for the unit's user — **before** writing the unit, so an `idnet`
host moving to the root default never starts a root unit over `idnet`-owned 0600 files; this one-time `--force` run
(with the original flags, through `INSTALL.md`'s `install-server.sh`) is how an existing server gains the
self-update. The retired downloads flags `--dl`, `--no-dl` and `--dl-dir DIR` (its value consumed) are accepted so an
old deploy command keeps working and earn one stderr line each before anything else runs: "warning: `{flag}` is ignored
— the server no longer hosts client downloads (clients update from GitHub Releases)". The install summary ends with an
`update :` line — the root unit: "the web ui's Server updates card (Maintenance) installs new releases"; otherwise
"runs as USER — the web ui checks for releases; install them with INSTALL.md's install-server.sh" (it replaced the
`publish:` line). `scripts/update-server.sh` and `idnet-server publish-release` were deleted (the CLI answers
`unknown command 'publish-release'`, exit 2).
`uninstall-service --purge-data` deletes `/etc/idnet`, the state dir the **installed unit** runs — its own
`--data`, read from the unit text before the unit file goes away (`systemctl cat <unit>`, else the unit file in
`/etc/systemd/system`; an explicit `--data` option wins, the option default comes last) — every `<data>.pre-restore-*`
restore safety copy (a full credential dump each, `server-key.json` included, even one kept as a manual rollback
point) and every `.<name>.restore-*` staging leftover beside the data dir. The plan is built before anything is
deleted, every removed path is named (`removed <path>`), and the archives of an external backup dir — the `directory`
in `<data>/backups.json` when it names one outside the data dir (the installer's overlap rules decide) — are **kept
and named** ("kept N backup archive(s) in <dir> — full credential dumps (server key included); delete them yourself
if this server is retired"); an unreadable manifest earns a note to check the backup disk by hand, because the purge
cannot see past it. Every path that could not be deleted is reported on stderr and the command exits 1; "the server
key is gone from this host" is printed only when nothing remained and no credential copy was kept or hidden.
`--purge-data --dry-run` lists the same plan — `+ rm -rf <path>` per path, the manifest note and the kept-archives
line — and deletes nothing. A plain uninstall also removes the server's
forwarding drop-in (`/etc/sysctl.d/90-idnet-server.conf`) and reverts `net.ipv4.ip_forward=0` only when that file
existed — its presence is the ownership proof — then best-effort drains the built-in exit's `IDNET`/`IDFWD`
chains (`ExitNode.TeardownNat`), all after `systemctl disable --now`; `--dry-run` prints every step.
`restore` (`sudo idnet-server restore <archive>`) refuses an archive whose member paths
would escape the data dir (the extraction runs as root) and reports a failed post-restore `chown` as a visible note.
its success-path start is no longer best effort: the unit goes through the same `ServiceHealth` check, and
a start that fails or a unit that does not stay running across the settle window fails the restore — exit 1 with
`restored '<archive>' into <data>, but <unit> did not stay running (…) — the previous state is in '<safety copy>'` on
stderr (the journalctl hint rides inside). The failure-path restarts (after a failed copy or extraction) stay best
effort — there the restore already failed and the restart only puts the old state back on its feet.

```bash
sudo ./idnet-server install-service --force --web-port 8787            # rewrite the unit (root default) and re-own the data dir
printf '%s\n' "$TOKEN" | sudo ./idnet-server install-service --web-token-stdin   # pin the admin code without argv
```

# The host-command seam (`ProcessRunner`)

Everything the installers run outside the process — `systemctl`, `launchctl`, `sc.exe`, `useradd`, `chown`, `tar`,
the installed binary's `--version` — goes through one seam, `IProcessRunner` / `ProcessRunner`
(`src/IdNet.Core/Install/ProcessRunner.cs`); tests inject a recording fake, so the whole install/update/uninstall
matrix is provable in CI without a systemd, launchd or SCM. Production is `UseShellExecute=false`, no shell parsing,
stdout/stderr drained concurrently so a chatty helper can never stall the installer on a full pipe.

**Every wait is bounded, and a timeout is not a result.** A nonzero exit is a *result* the installers turn
into an actionable message; a hung command never produces an exit code, so it never arrives as one.
`ProcessRunner.DefaultTimeout` (30 s) bounds the default wait, per-site call sites pass their own (probes at
seconds scale — e.g. 10 s doctor probes and iptables/ip commands, 15 s macOS `route`/`ifconfig` commands;
`Timeout.InfiniteTimeSpan` opts out), and the bounded `Run(fileName, args, timeout, stdin)` overload is a default
interface member so every existing test fake compiles unchanged. On expiry the **whole process tree is killed** and
`ProcessTimeoutException` (a `TimeoutException`) is thrown — never folded into a `ProcessResult` — so an installer
that reports a nonzero exit as a refusal can never mistake a hang (an `iptables -w` parked on the xtables lock) for
one. The message names the command, its arguments and the bound, and carries whatever the streams produced
beforehand (400-char cap, `<empty>`/`<not closed>` markers). A child that exits while a daemonized descendant keeps
the write ends open gets the same treatment: bounded 10 s drains, tree kill, a 2 s grace after the timeout kill,
and a final "exited with code N but kept stdout/stderr open" exception if the pipes still refuse — bounded beats
hung.

the runner is the shared spawn path for the whole external-command surface, not just the installers: the
Connect-path net helpers (`LeakGuard`, `DnsRedirect`, `ExitNode`, `NetConfig`'s `ip`, `MacNetConfig`, the Windows
adapter-DNS tool) and the platform doctor / system-DNS / self-update probes (`LinuxPlatform`, `MacPlatform`,
`WinPlatform`, `LinuxSystemDns`, `MacSystemDns`, `BpfFraming`) all route through it, so no host command — and no
wedged xtables-lock holder behind a bare `iptables -w` — can park Connect, a doctor refresh or a service install
(the leak guard's availability fallback is the bounded `-w 5`, see [leak guard](../exit-routing/leak-guard.md)).
Pinned by `ProcessRunnerTimeoutTests` (real child processes: timeout throws with command + args + bound, the killed
tree provably releases an `flock` lock) — the exit-0/open-pipe drain fallback above is runner behaviour but is not
pinned by a test.

# GitHub Release install scripts and INSTALL.md

The primary script install surface is on GitHub, not the server: [`INSTALL.md`](../../../INSTALL.md) at the repository
root carries five copyable one-line commands pinned to
`https://raw.githubusercontent.com/idchrono/id-network/master/install/…` (the `master` branch is the stable channel
matching `releases/latest`):

```sh
curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install.sh | sudo sh
curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install.sh | sudo sh -s -- --join 'https://<server>/join/<token>'
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072; irm https://raw.githubusercontent.com/idchrono/id-network/master/install/install.ps1 | iex
$env:IDNET_JOIN = 'https://<server>/join/<token>'; [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072; irm https://raw.githubusercontent.com/idchrono/id-network/master/install/install.ps1 | iex
curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install-server.sh | sudo sh
curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install-server.sh | sudo sh -s -- --force --web-port 8787
curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install-openwrt.sh | sh
curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install-openwrt.sh | sh -s -- --join 'https://<server>/join/<token>' --web-host 192.168.1.1
```

Platform rows: `install.sh` covers Linux x64/arm64 and macOS Apple Silicon; `install.ps1` Windows x64 (elevated
PowerShell); `install-server.sh` the Linux server x64 (and arm64 if a future manifest carries it); `install-openwrt.sh`
OpenWrt arm64 (root shell — OpenWrt's shell is root, so no `sudo`; an x86_64 router is refused explicitly).
`INSTALL.md` also carries the root/elevated
requirement, the Android APK link (`https://github.com/idchrono/id-network/releases/latest`), the re-run-to-update rule
(installed binary replaced in place; unit/plist/service args, settings and data kept), the flag pass-through examples
(`sh -s -- …`, `$env:IDNET_JOIN`), and the stable-only note (`releases/latest` serves only stable `master` releases —
releases are cut only from `master`, so there are no prereleases to skip; Linux arm64 has no official artifact and
`install.sh` stops with a clear no-artifact message).

The four scripts under `install/` are self-contained (safe to pipe to `sh`/`iex`, no sibling sourcing) and carry **no
baked offers and no `?base=` parameter** (unlike the retired page bootstraps below): each reads
`https://github.com/idchrono/id-network/releases/latest/download/manifest.json` — exactly
`UpdateFeeds.OfficialRoot + "manifest.json"` — parses the latest version entry's artifact object for its platform with
POSIX `awk` (no `jq`/Python dependency on the POSIX scripts) or `ConvertFrom-Json` (PowerShell), rejects a non-https
artifact URL or malformed 64-hex sha256, downloads the artifact (`curl` with `wget` fallback; `Invoke-WebRequest`),
verifies its SHA-256 (`sha256sum` / `shasum -a 256`; `Get-FileHash -Algorithm SHA256`), `chmod 0755` and runs
`"$TMP" install-service "$@"` (not `exec` — the EXIT trap removes the temp files after `install-service` returns).
Every refusal (unsupported host/arch, platform absent from the manifest — e.g. `linux-arm64` on the current official
release — non-root/non-admin, unfetchable/malformed manifest, checksum mismatch) aborts before executing the
downloaded file and names the cause plus `https://github.com/idchrono/id-network/releases/latest`; the install line
reads `installing idnet [server] v<version> for <platform> from GitHub Releases`. PowerShell `install.ps1` takes
`param([string]$Join = $env:IDNET_JOIN, [switch]$DryRun)` and passes `--join` / `--dry-run` to `install-service`.
`install-openwrt.sh` reuses the retired page template's host checks BEFORE any download or host mutation (the OpenWrt 24.10+
floor from `/etc/openwrt_release`, aarch64-only arch — an x86_64 router is refused explicitly — root,
`ip-full`/iproute2, `iptables-nft`, `/dev/net/tun`,
`ca-bundle`, `libstdcpp6`/`libgcc1`) and prefixes the absolute probes with the test-only root seam
`IDNET_INSTALL_TEST_ROOT` (empty by default; the shell test supplies a fixture root).

`install.ps1` is hardened for the `irm | iex` form (the
POSIX scripts keep `exit` — `curl | sh` runs a child shell): the file stays **pure ASCII** (every byte below 0x80 —
Windows PowerShell 5.1 reads BOM-less scripts in the ANSI code page, where a `—` in a string can break parsing of a
saved copy; pinned by `GithubInstallTests.Install_ps1_is_ascii_only`), and the whole logic lives in the
`Install-Idnet` function, so piping into `iex` never disturbs the host: `$ErrorActionPreference = 'Stop'` and
`$ProgressPreference = 'SilentlyContinue'` are set inside the function (the session keeps its own defaults), every
refusal `throw`s into ONE top-level catch that writes `error: <cause> - see
https://github.com/idchrono/id-network/releases/latest` to stderr and sets `$global:LASTEXITCODE` (1 on refusal, the
installer's own exit code otherwise), the script's three functions are removed when the run ends, and only a file run
exits — `if ($MyInvocation.MyCommand.Path) { exit $LASTEXITCODE }` — so a refusal keeps the window open with the
error readable instead of closing it. On Windows PowerShell (Desktop edition) the function also enables TLS 1.2
(`[Net.SecurityProtocolType]::Tls12`) for its own manifest/artifact fetches, and the documented one-liner carries the
`[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072; ` prefix
(`3072` = Tls12) because 5.1 does not enable TLS 1.2 by default on hosts whose default is `Ssl3, Tls` — without it
the `irm` download of the script itself fails before any of this runs.

Trust anchor: the same GitHub-over-HTTPS boundary that serves the script and the release; the artifact is pinned by
the manifest's SHA-256, while the manifest's Ed25519 signature is not verifiable in portable shell (documented risk; a
future verifier may add it). Tests: `GithubInstallTests` (docs contract — README `INSTALL.md` link, the five commands
(the two Windows lines carrying the TLS prefix, pinned exactly once), raw paths resolving to `install/` files on
`master`, every script's manifest URL equals `UpdateFeeds.OfficialRoot + "manifest.json"`, no `{{…}}` placeholders,
expected platform/SHA/install-service logic including the iex-safe structure strings, and the pure-ASCII byte
fact), `scripts/tests/github-install.test.sh` (fake `PATH` tools + manifest/artifact fixtures across `install.sh`,
`install-server.sh`, `install-openwrt.sh`) and `scripts/tests/github-install.test.ps1` (PowerShell 7 harness stubbing
`Invoke-WebRequest`/`Get-FileHash`, admin check and artifact invocation; its last two cases pipe the
stubbed script through `Invoke-Expression` in a child `pwsh -Command` (not `-File` — inside a runner file
`$MyInvocation.MyCommand.Path` is the runner's path, so the script's exit rule would end the child before the
assertions) and pin the iex contract: a refusal keeps the host alive reporting `$LASTEXITCODE` 1, a successful run
leaves `$ErrorActionPreference` at the default `Continue` with no leftover functions). Both run in CI: the POSIX
harness in the `script-tests` job (`scripts/tests/run-all.sh`, also a release gate), the PowerShell one in
`script-tests-windows` on a Windows runner.

# Retired: the server-rendered page bootstraps

The server-rendered page bootstraps are gone: the server renders no
`GET /downloads/install.sh?base=<https-root>`, `/downloads/install.ps1`, `/downloads/install-server.sh` or
`/downloads/install-openwrt.sh` — every `/downloads/*` path
now falls through to the server's static catch-all and answers 404. A host provisioned by a page bootstrap updates by
re-running the `INSTALL.md` one-liner (above); the OpenWrt router command is in `INSTALL.md` and the
[OpenWrt client](../../clients/openwrt-client.md#build-release-distribution) doc, and
[packaging/openwrt/README.md](../../../packaging/openwrt/README.md) documents the manual ipk path
(`opkg install ./file.ipk`, no feed hosting).

# Compatibility

- The service names and paths are pinned by the running clients' self-update: `idnet-client-linux.service`
  (derived from the installed basename), `network.idnet.mac`, `idnet-client-win`, `idnet-server.service`, and the
  OpenWrt procd unit `/etc/init.d/idnet` (the self-update restart seam); install
  paths as in the table above; state dirs unchanged. Installs created by the retired shell installers are updated in
  place by the new verbs.
- `idnet-server restore` (`sudo idnet-server restore <archive>.tar.gz`, host-side) replaces the deploy script's
  restore step; the publishing step (`idnet-server publish-release`) was itself removed — releases are
  published by CI to GitHub Releases ([official update feed](official-update-feed.md)). `scripts/build.sh --release`
  still emits the canonical artifact names + `.release-stamp` — including the `idnet-server-linux-x64` /
  `-linux-arm64` copies (COPIED, so `install-service` still finds the original `idnet-server` in the release dir) and
  the `idnet-client-openwrt-arm64` musl artifact (arm64-only; cross-compiled on every pass unless
  `--no-openwrt`).
- **Retired:** `scripts/install-service-linux.sh`, `install-service-macos.sh`,
  `install-service-windows.ps1`, `deploy-client-node.sh`, `deploy-server.sh` and their build-reuse test. Developers
  install from a local build with `scripts/build.sh` and run the binary directly (no service registration); bulk
  client provisioning over ssh uses the GitHub one-liner
  `ssh host 'curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install.sh | sudo sh -s -- --join …'`
  (the server-rendered `https://<server>/downloads/install.sh?base=…` form is gone).
