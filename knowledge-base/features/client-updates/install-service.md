---
type: Component
title: Client and server install (install-service / uninstall-service, page bootstraps)
description: 'The product installs, updates and removes itself: `install-service` / `uninstall-service` on every desktop client and on idnet-server, the `/downloads/install.sh|install.ps1|install-server.sh` bootstraps the public page renders (incl. the spec #234 one-command server install/update), the one-command https rule, and the retired shell installers/deploy scripts.'
tags: [client, server, install, deploy, systemd, launchd, windows-service]
status: stable
generated: { by: agent/qwen3.8-flash-next, at: 2026-11-21T01:40:00+05:00 }
sources:
  - id: spec-277
    resource: https://github.com/idchrono/id-network/issues/277
    title: "Full-project review 2026-11-20 A: credential files — join token in service units (born 0600, post-import scrub)"
  - id: spec-248
    resource: https://github.com/idchrono/id-network/issues/248
    title: 'The server unit sets DOTNET_BUNDLE_EXTRACT_BASE_DIR=<data>/bundle-extract — a regenerable payload cache excluded from every data-dir backup and re-extracted on the next start'
  - id: spec-247
    resource: https://github.com/idchrono/id-network/issues/247
    title: 'Uninstall and exit-role changes must remove host state — uninstall removes the exit role’s sysctl drop-in (+ ip_forward revert, ownership-gated) and the IDNET/IDFWD chains; the Windows uninstall drains guard/routing state before deleting the binary'
  - id: spec-245
    resource: https://github.com/idchrono/id-network/issues/245
    title: 'Every external host command needs a timeout; iptables -w waits unbounded and hangs Connect — ProcessRunner gains the bounded wait + tree kill contract and becomes the shared runner for every host command in the product'
  - id: process-runner
    resource: src/IdNet.Core/Install/ProcessRunner.cs
    title: The one host-command seam — ProcessResult/ProcessTimeoutException, IProcessRunner (+ bounded default-interface overload), ProcessRunner with DefaultTimeout + concurrent drains + tree kill
  - id: spec-236
    resource: https://github.com/idchrono/id-network/issues/236
    title: "Server CLI slim-down — install-service renders --web-port in ExecStart and writes --trust-proxy as Environment=IDNET_WEB_TRUST_PROXY (no --web-host); update-server.sh --web-port forwarding, --keep-stage and post-publish remote+local artifact pruning"
  - id: spec-234
    resource: https://github.com/idchrono/id-network/issues/234
    title: 'Downloads page: downloadable server binary + one-command server install — the Linux-only install-server.sh bootstrap handing the verified binary to idnet-server install-service'
  - id: spec-215
    resource: https://github.com/idchrono/id-network/issues/215
    title: 'Self-installing client and server: install/update from the downloads page and retire the install/deploy scripts'
  - id: service-install-core
    resource: src/IdNet.Core/Install/ServiceDescriptor.cs
    title: ServiceDescriptor + SystemdUnit/LaunchDaemon renderers + ProcessRunner seam — the platform-neutral install core both binaries use
  - id: client-install-seam
    resource: src/IdNet.Client.Core/Platform/ServiceInstall.cs
    title: ServiceInstallOptions/ServiceInstallArgs/ServiceInstallResult + IClientPlatform.InstallServiceAsync / UninstallServiceAsync
  - id: client-cli
    resource: src/IdNet.Client.Core/Cli/ServiceCommand.cs
    title: install-service / uninstall-service flag parsing, exit codes (0 ok, 1 refused, 2 usage), printed result
  - id: linux-install
    resource: src/IdNet.Client.Linux/LinuxPlatform.cs
    title: Linux installer — canonical name, systemd unit, tun modules-load, exit-node sysctl drop-in, version guard through --version, stop → replace → start update, purge
  - id: mac-install
    resource: src/IdNet.Client.Mac/MacPlatform.cs
    title: macOS installer — LaunchDaemon plist without a token, launchctl bootstrap/bootout, /etc/sysctl.conf forwarding append, purge
  - id: win-install
    resource: src/IdNet.Client.Windows/WinPlatform.cs
    title: Windows installer — Program Files copy, service-args.json, sc.exe create/failure/failureflag/start, stop → replace → start, LocalSystem state purge
  - id: server-install
    resource: src/IdNet.Server/Install/ServerInstallService.cs
    title: idnet-server install-service / uninstall-service — user, dirs, 0600 web.env (token via stdin/file), systemd unit, enable/start, in-place update
  - id: bootstraps
    resource: src/IdNet.Server/Web/InstallerScripts.cs
    title: Server-rendered install bootstraps — https base validation + per-platform offers baked from the catalog (client platforms RenderUnix/RenderWindows, server platforms RenderServer)
  - id: installer-templates
    resource: src/IdNet.Server/Web/installers/install-server.sh
    title: The committed bootstrap templates — POSIX install.sh (Linux + macOS), its PowerShell twin install.ps1, and (spec #234) the server bootstrap install-server.sh (all under Web/installers/, embedded, never served raw)
  - id: page-install-block
    resource: src/IdNet.Server/Web/ui/src/downloads.tsx
    title: Public downloads page — the install/update Panel, the https gate, the demo-only ?demo-https=1 escape
---

# Purpose

The product installs, updates and removes itself; there is no installer or deploy script to keep in sync with the
binaries (spec [#215](https://github.com/idchrono/id-network/issues/215)). Every desktop client and `idnet-server`
expose the same two verbs, and the public `/downloads/` page turns them into one copyable command per OS.

```text
idnet-client-linux install-service    [--join URL|FILE] [--web [PORT]|off] [--web-host HOST]
                                      [--exit-node] [--auto-update on|off] [--prefix DIR] [--unit NAME]
                                      [--force] [--dry-run]
idnet-client-linux uninstall-service  [--prefix DIR] [--unit NAME] [--purge-data] [--dry-run]
# same shape for idnet-client-mac and idnet-client-win.exe

idnet-server install-service          [--prefix DIR] [--unit NAME] [--run-as USER] [--tcp PORT] [--udp PORT]
                                      [--data DIR] [--web-port [PORT]|off] [--trust-proxy IP|CIDR]...
                                      [--dl|--no-dl] [--dl-dir DIR]
                                      [--web-token-stdin | --web-token-file PATH] [--force] [--dry-run]
idnet-server uninstall-service        [--prefix DIR] [--unit NAME] [--data DIR] [--purge-data] [--dry-run]
```

Exit codes: `0` ok, `1` refused/failed (reason on stderr), `2` usage.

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

  The unit/plist/service text is rendered by the shared `IdNet.Core.Install` renderers (`SystemdUnit`,
  `LaunchDaemon`; the Windows argv comes from `WinPlatform`) so the two binaries cannot drift in what they configure.
- **Update in place** is the same command re-run: the installed binary is asked for `--version`, compared with
  `AppVersion.Compare` — equal prints `already up to date` and changes nothing, older refuses unless `--force`, newer
  stops the service, atomically replaces the bytes (`SelfInstall.ReplaceExecutable`; Windows stops the service first)
  and starts it again. **The unit/plist/`service-args.json` is never rewritten** — the one exception is the one-time
  `--config` scrub below (#277) — so a hand-pinned `--web` / `--exit-node` survives. This is what a user gets when
  they re-run the `/downloads/` command.
- **Join** — `--join URL|FILE` goes into the service arguments on the first install only (`--config …` in the unit,
  the same pair in `service-args.json`), preserving the [#205](https://github.com/idchrono/id-network/issues/205)
  bootstrap-only import: a later update never re-imports (or resurrects) a profile, and the burned `--config` pair
  does not stay in the artifact either — the first successful import scrubs it (#277, below). Without it the client
  starts config-less and the installer prints where to find the web token.
- **Secret artefacts** (#277) — because that pair can sit in the artifact until the first import, the unit / plist /
  `service-args.json` are **born 0600** (Windows: a protected DACL granting SYSTEM + BUILTIN\Administrators only —
  `WindowsSecretAcl.Apply` runs after every write of the artifact), and once the first bootstrap import consumes the
  one-time token, `ScrubBootstrapArgs` drops the burned `--config` pair from the artifact — found by which binary it
  runs, so a custom `--unit` / `--label` is scrubbed too — and Linux additionally runs `systemctl daemon-reload`.
  The scrub is best-effort by contract: it never throws, and a failure inside it is a silent no-op — the artifact
  stays 0600 and the token is single-use with a 10-minute TTL.
- **No token in the service definition** (#211): the macOS plist and the units carry no admin code; the client
  generates and persists its own 0600 token (`/root/.config/idnet/web-token`, `C:\Program Files\idnet\web-token.txt`,
  macOS console log). `--web-token` is not an install flag.
- **Exit-node role** — `--exit-node` puts the flag into the service arguments and persists IPv4 forwarding exactly
  like the retired installer: `/etc/sysctl.d/90-idnet.conf` on Linux, an idempotent `net.inet.ip.forwarding=1` append
  to `/etc/sysctl.conf` on macOS, plus the runtime `sysctl -w`.
- **Uninstall** stops/disables and removes the unit and binary but keeps the client's state; `--purge-data` also
  removes it (`/etc/idnet` + the config dir; the LocalSystem profile dir on Windows). Host state the product wrote
  beyond those files goes WITH the product (#247): Linux uninstall deletes `/etc/sysctl.d/90-idnet.conf` when it
  exists and only then runs `sysctl -w net.ipv4.ip_forward=0` — the drop-in's presence is the ownership proof, and the
  revert fires even when another app also enabled forwarding (accepted; the host falls back to its distro default on
  the next boot) — then best-effort deletes the exit-NAT `IDNET`/`IDFWD` jump rules and chains
  (`ExitNode.TeardownNat`, idempotent — a plain-role host holds nothing). Windows uninstall runs the existing
  `CleanupRouting` drain after the stop and BEFORE deleting the binary, so a crashed guarded run's persistent profile
  block never outlives the only tool that can clear it (the drain is best-effort by its own contract and cannot abort
  the uninstall).

`--dry-run` prints the plan and the generated unit text and touches nothing; a non-root (non-admin) run refuses with
the sudo/administrator hint.

# Server install / update

`src/IdNet.Server/Install/ServerInstallService.cs`, dispatched by `Program.cs` before the normal flag parsing.

A first run copies the binary to `/usr/local/bin/idnet-server`, creates the `idnet` system user (`useradd --system
--no-create-home --shell /usr/sbin/nologin`, `--run-as` overrides), `/var/lib/idnet` + `bundle-extract` (0700) and the
downloads dir (default `/var/lib/idnet-downloads`), writes `/etc/idnet/web.env` `0600 root:root` when a token was
supplied — `--web-token-stdin` (the deploy procedure pipes it, so it never reaches argv, #211) or `--web-token-file` —
renders the `idnet-server.service` unit (hardening, `CAP_NET_ADMIN`, `/dev/net/tun`, `Environment=IDNET_DL`/`IDNET_DL_DIR`,
`DOTNET_BUNDLE_EXTRACT_BASE_DIR`, `EnvironmentFile=-/etc/idnet/web.env`), then `daemon-reload`, `enable --now` and a
bounded `is-active` wait. `bundle-extract/` is a regenerable single-file payload cache, not state: the runtime
re-extracts it on the next start, so `BackupService` excludes it from every data-dir archive
([#248](https://github.com/idchrono/id-network/issues/248)). `--trust-proxy` entries are never per-entry `ExecStart` arguments — since
[#236](https://github.com/idchrono/id-network/issues/236) they land in one `Environment=IDNET_WEB_TRUST_PROXY=<comma-list>` line (the
bind address is not a deploy flag at all anymore; it is the Web UI bind setting persisted in `settings.json`). Re-running it **updates the binary and restarts the service, keeping `/var/lib/idnet` (the
server key) and the unit**; a supplied `--web-token-stdin`/`--web-token-file` **always replaces `web.env`** (token
rotation works on a re-run), and `--force` **rewrites the unit from the flags given** — the supported way to change
`--web-port`, `--dl` or `--trust-proxy` on an existing install (and the fix for an old unit still passing a flag the server binary no
longer accepts). The one-command wrapper
`scripts/update-server.sh <user@host>` builds a release, copies it over and runs both verbs for you (rollback copy at
`/opt/idnet/idnet-server.prev`, admin token over ssh stdin, `--no-clients` for a server-only update). After a successful `publish-release` the wrapper
**prunes the release artifacts** — remote target dir minus `idnet-server` + `idnet-server.prev`, and the local `artifacts/release-<version>/` —
keeping the server's downloads dir the single copy of the bytes (#236; `--keep-stage` opts out); its forwarding flags read `--web-port`
(the old `--web` / `--web-host` pair is gone).
`uninstall-service --purge-data` deletes `/etc/idnet` and the state dir. `publish-release` writes into the dir the unit
serves: without `--dl-dir` it reads `IDNET_DL_DIR`/`--dl-dir` from the installed unit, so a publish run from
`/opt/idnet` cannot silently land in `/opt/idnet/idnet-downloads` while the server serves `/var/lib/idnet-downloads`.
`restore` (`sudo idnet-server restore <archive>`) refuses an archive whose member paths
would escape the data dir (the extraction runs as root) and reports a failed post-restore `chown` as a visible note.

```bash
sudo ./idnet-server install-service --web-port 8787 --dl --dl-dir /var/lib/idnet-downloads
printf '%s\n' "$TOKEN" | sudo ./idnet-server install-service --web-token-stdin   # pin the admin code without argv
```

# The host-command seam (`ProcessRunner`)

Everything the installers run outside the process — `systemctl`, `launchctl`, `sc.exe`, `useradd`, `chown`, `tar`,
the installed binary's `--version` — goes through one seam, `IProcessRunner` / `ProcessRunner`
(`src/IdNet.Core/Install/ProcessRunner.cs`); tests inject a recording fake, so the whole install/update/uninstall
matrix is provable in CI without a systemd, launchd or SCM. Production is `UseShellExecute=false`, no shell parsing,
stdout/stderr drained concurrently so a chatty helper can never stall the installer on a full pipe.

**#245 — every wait is bounded, and a timeout is not a result.** A nonzero exit is a *result* the installers turn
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

Since #245 the runner is the shared spawn path for the whole external-command surface, not just the installers: the
Connect-path net helpers (`LeakGuard`, `DnsRedirect`, `ExitNode`, `NetConfig`'s `ip`, `MacNetConfig`, the Windows
adapter-DNS tool) and the platform doctor / system-DNS / self-update probes (`LinuxPlatform`, `MacPlatform`,
`WinPlatform`, `LinuxSystemDns`, `MacSystemDns`, `BpfFraming`) all route through it, so no host command — and no
wedged xtables-lock holder behind a bare `iptables -w` — can park Connect, a doctor refresh or a service install
(the leak guard's availability fallback is the bounded `-w 5`, see [leak guard](../exit-routing/leak-guard.md)).
Pinned by `ProcessRunnerTimeoutTests` (real child processes: timeout throws with command + args + bound, the killed
tree provably releases an `flock` lock) — the exit-0/open-pipe drain fallback above is runner behaviour but is not
pinned by a test.

# Page bootstraps and the https rule

`GET /downloads/install.sh?base=<https-root>`, `/downloads/install.ps1?base=…` and — since spec
[#234](https://github.com/idchrono/id-network/issues/234) — `/downloads/install-server.sh?base=…` (see
[downloads endpoint](downloads-endpoint.md#install-bootstraps-specs-215-234)) render committed templates with the current
per-platform offer (version, absolute URL, sha256) baked in. The bootstrap downloads, verifies the hash and hands the
verified file to `install-service`, so the install logic stays in the binary; a mismatch, unsupported OS, missing offer or non-root run
aborts before anything executes.

The public page (`downloads.tsx`) renders four copyable commands — Linux (x64/arm64 auto), macOS (Apple Silicon),
Windows (x64, elevated) and **Linux · server** — built from `location.origin`:

```sh
curl -fsSL 'https://<server>/downloads/install.sh?base=<url-encoded root>' | sudo sh
irm 'https://<server>/downloads/install.ps1?base=<url-encoded root>' | iex
curl -fsSL 'https://<server>/downloads/install-server.sh?base=<url-encoded root>' | sudo sh
curl -fsSL 'https://<server>/downloads/install-server.sh?base=<url-encoded root>' | sudo sh -s -- --web-port 8787 --run-as idnet
```

**Commands are shown only when the page is served over https.** Over http the block renders a single hint instead:
piping a script over cleartext is unverifiable code execution, and the server cannot repair that from inside the
script. (The fixtures demo serves http, so a dev-only `?demo-https=1` flag renders the block for the visual checks.)

**The `Linux · server` row installs or updates `idnet-server` itself** (spec #234, note `#downloads-install-server-note`
under the block): a **one-command server install/update** for machines that have no build checkout — the rendered
`install-server.sh` bakes the `server-linux-x64` / `server-linux-arm64` offers, needs root, detects `uname -s/-m`, and
after a matching sha256 runs the downloaded binary's own `install-service "$@"` (the EXIT trap removes the temp file
when it returns). Re-running it after publishing a
new release replaces the binary in place, **keeping the unit and `web.env`** (the same re-run semantics as
`install-service` above). Anything after `sh -s --` is forwarded verbatim to `install-service` — install flags like
`--web-port 8787` or `--run-as idnet` arrive untouched. The one-command form carries **no token flag**: without
`--web-token-stdin`/`--web-token-file` (which a plain `| sudo sh` never supplies) the server **mints its own admin code
at first start** (0600 in the data dir). The scope is **Linux only** — systemd is the only server service, so the
`server-*` offers stop at `server-linux-x64` / `server-linux-arm64`, and any other OS aborts with a pointer to the
downloads page and a manual `idnet-server install-service` run. The row needs no extra trust story: whoever reaches the
public page may install a server, and it sits behind the same https gate as the client commands.

# Compatibility

- The service names and paths are pinned by the running clients' self-update: `idnet-client-linux.service`
  (derived from the installed basename), `network.idnet.mac`, `idnet-client-win`, `idnet-server.service`; install
  paths as in the table above; state dirs unchanged. Installs created by the retired shell installers are updated in
  place by the new verbs.
- `idnet-server publish-release` (see [downloads endpoint](downloads-endpoint.md)) and `idnet-server restore`
  (`sudo idnet-server restore <archive>.tar.gz`, host-side) replace the deploy script's publishing and restore steps;
  `scripts/build.sh --release` emits the canonical artifact names + `.release-stamp` the command consumes — since spec
  #234 that includes the `idnet-server-linux-x64` / `-linux-arm64` copies (COPIED, so `install-service` still finds the
  original `idnet-server` in the release dir).
- **Retired (spec #215):** `scripts/install-service-linux.sh`, `install-service-macos.sh`,
  `install-service-windows.ps1`, `deploy-client-node.sh`, `deploy-server.sh` and their build-reuse test. Developers
  install from a local build with `scripts/build.sh` and run the binary directly (no service registration); bulk
  client provisioning over ssh is `ssh host 'curl -fsSL https://<server>/downloads/install.sh?base=… | sudo sh'`.
