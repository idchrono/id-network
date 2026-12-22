---
type: Feature
title: Server self-update (the Server updates card)
description: 'Since spec #461 the server updates itself from the official update feed (GitHub Releases), like the clients: ServerUpdateService checks the signed manifest for the server''s own platform key (server-linux-x64), records the #301 check outcome, and on one confirmed admin press streams the artifact into the data dir, verifies its SHA-256, renames it over the running binary and shuts down in order — systemd''s Restart=always starts the new build. In-place install needs uid 0 + a systemd start (INVOCATION_ID) + a writable binary directory, which the root-by-default, confined server unit provides (CAP_NET_ADMIN only, NoNewPrivileges, ProtectSystem=full with one ReadWritePaths= for the install prefix). Admin API GET /api/server/update + POST …/check + POST …/run, the server-update SSE record and the ServerUpdatePanel card first on the Maintenance tab.'
tags: [server, updates, web-ui, systemd, security]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-12-22T12:00:00+05:00 }
sources:
  - id: spec-461
    resource: https://github.com/idchrono/id-network/issues/461
    title: 'Client updates come only from GitHub Releases: remove the server''s release hosting (downloads, publish-release, announcement, signing key) and add server self-update from the web UI'
  - id: server-update-service
    resource: src/IdNet.Server/Updates/ServerUpdateService.cs
    title: ServerUpdateService — platform key (server-linux-x64 / server-linux-arm64), single-flight CheckAsync against UpdateFeeds.OfficialRoot with the built-in release key, the #301 outcomes, ApplyAsync (apply gate, streamed SHA-256 download into <data>, SelfReplace.ReplaceExecutable, orderly shutdown), CanInstall probes (uid 0, INVOCATION_ID, write probe)
  - id: server-update-endpoints
    resource: src/IdNet.Server/Web/ServerUpdateEndpoints.cs
    title: GET /api/server/update, POST /api/server/update/check, POST /api/server/update/run — 200/202/409/502/503, Bearer + 2FA gated
  - id: events
    resource: src/IdNet.Server/Web/EventsEndpoint.cs
    title: the server-update SSE record on /api/events (ServerUpdateService.Changed)
  - id: self-replace
    resource: src/IdNet.Core/Updates/SelfReplace.cs
    title: the shared atomic replace (<path>.new → 0755 → rename) + CleanupLeftovers + CannotWriteError, moved out of the client's SelfInstall so client and server run one implementation
  - id: update-http
    resource: src/IdNet.Core/Updates/UpdateHttp.cs
    title: the shared bounded manifest GET (15 s, 2 MiB cap, #203/#376 root cause) and the streamed, incrementally hashed artifact download (DownloadVerifiedAsync)
  - id: program
    resource: src/IdNet.Server/Program.cs
    title: startup CleanupLeftovers(ProcessPath); ServerUpdateService built with the web host (RequestShutdown = the SIGINT/SIGTERM cancellation), Start after the web host is up, Dispose on shutdown
  - id: server-install
    resource: src/IdNet.Server/Install/ServerInstallService.cs
    title: RunAs root by default; ReadWritePaths=<prefix> for the root unit only; chown -R root:root of the data dir (the idnet → root migration, also on --force)
  - id: systemd-unit
    resource: src/IdNet.Core/Install/SystemdUnit.cs
    title: ServiceDescriptor.ReadWritePaths rendered only when set (after ProtectHome=, before AmbientCapabilities=)
  - id: panel
    resource: src/IdNet.Server/Web/ui/src/components/ServerUpdatePanel.tsx
    title: the Server updates card — version line, check now, the last-check line, Update behind a restart confirm, the unavailable hint with the copyable INSTALL.md command, the updating poll of /api/auth/status + reload
  - id: maintenance
    resource: src/IdNet.Server/Web/ui/src/components/MaintenancePage.tsx
    title: Maintenance = Server updates card → Backups → Temporary files; the server build tile in the state strip
  - id: tests
    resource: tests/IdNet.Tests/ServerUpdateServiceTests.cs
    title: check outcomes against a fake feed (test key), apply gate, SHA mismatch leaves the binary untouched, CanInstall reasons through the seams, replace-then-shutdown order; with ServerUpdateWebApiTests (snapshot, 202/409/502, 401, SSE) and the server-update-panel vitest suite
---

# Purpose

Before spec [#461](https://github.com/idchrono/id-network/issues/461) the server could not update itself: its unit
ran as the unprivileged `idnet` user under `ProtectSystem=full`, so the operator re-ran an installer over ssh. Since
#461 the server has the same model as the clients ([client self-update](../client-updates/client-self-update.md)): it
checks the [official update feed](../client-updates/official-update-feed.md) (GitHub Releases) for its own artifact,
shows the outcome on the admin web UI's **Server updates** card, and one confirmed **Update** press installs the new
binary in-process and restarts. Installing is **manual only** — there is no auto-update switch, because a server
restart reconnects every client and a human picks the moment.

# The check (`ServerUpdateService.CheckAsync`)

`src/IdNet.Server/Updates/ServerUpdateService.cs`:

- **Platform key.** `PlatformKeyFor(RuntimeInformation.OSArchitecture)`: x64 → `server-linux-x64`, arm64 →
  `server-linux-arm64`, anything else → none. The official release carries only `server-linux-x64`, so an arm64 host
  checks to `no-artifact`.
- **Fetch.** `{UpdateFeeds.OfficialRoot}manifest.json` through the shared bounded GET (`UpdateHttp.FetchManifestAsync`
  in `IdNet.Core` — 15 s, 2 MiB cap, the [#203](https://github.com/idchrono/id-network/issues/203)/#376 root-cause
  wording), the same code the desktop client uses.
- **Select and verify.** `UpdateOffers.SelectOffer` for the platform key against the running build
  (`AppVersion.Current`, strictly newer only; the offer URL is the artifact's own `releases/download/<tag>/<file>`
  `Url`), then `UpdateOffers.VerifyOffer` with **no announcement** and the built-in release key
  (`UpdateFeeds.ReleasePublicKeyHex`) — the [#210](https://github.com/idchrono/id-network/issues/210) signature rule,
  fail-closed.
- **Outcome.** Every check records `LastCheck(AtUtc, Outcome, Detail)` with the clients'
  [#301](https://github.com/idchrono/id-network/issues/301) meanings:

  | outcome | when | detail | state |
  |---|---|---|---|
  | `ok` | an offer landed | the offered version | `update-available` |
  | `unreachable` | the fetch failed, answered nothing, or served malformed JSON | the root cause / the URL / the parse error | unchanged (no error) |
  | `no-artifact` | no platform key for this architecture, or the feed has no entry for it | names the platform | `up-to-date` (offer and error cleared) |
  | `not-newer` | the newest build for this platform is not newer | that version | `up-to-date` (offer and error cleared) |
  | `rejected` | the signature gate or the 2 MiB cap refused the manifest | null — the wording is in `error` | `error` |

  `latestVersion` is the newest stamp the feed publishes (any platform), monotonic. A new offer logs one Info line
  (`[update] server update available: vX (this server is vY) — install it from the web ui's Server updates card`); a
  rejection logs a Warn.
- **Triggers.** One check right after the web host is up, then every ~6 h (`Start`), and on
  `POST /api/server/update/check`. Checks are **single-flight**: a trigger while one runs joins that check and answers
  its result — checks never stack.

# The run (`ServerUpdateService.ApplyAsync`)

One **apply gate** (a 1-slot semaphore) holds the whole run. Refusals answer `409` and download nothing:

- `an update is already being applied` — the gate is taken, or the service is already `updating`;
- `no server update available` — no standing offer;
- the `installUnavailable` reason — `CanInstall` is false (re-probed per run).

Otherwise the run streams the offer's `Url` into `<data>/idnet-server-update-<version>-<guid>` through the shared
`UpdateHttp.DownloadVerifiedAsync` (10 min budget, the manifest-declared size + 1 MiB margin as the stream cap,
incremental SHA-256), then calls `SelfReplace.ReplaceExecutable(staged, Environment.ProcessPath)` — copy to
`<path>.new`, `chmod 0755`, rename over the binary (atomic on one filesystem). The temp file is deleted on every path;
one a killed or crashed run left behind is swept when the service is constructed at the next start (every top-level
`<data>/idnet-server-update-*`, best effort, logged), before any download can run.
An HTTP error, a timeout, an over-size stream, a SHA-256 mismatch or a replace failure leaves the installed binary
untouched, sets `error` to `<reason> — the installed server was not changed` and answers `502`.

On success the state becomes `updating`, the run answers `202` with that snapshot, logs
`[update] installed vX over <path> — shutting down in order; systemd restarts the new binary`, and — 500 ms later, so
the `202` reaches the browser — calls `RequestShutdown`, which `Program.cs` wires to the same cancellation SIGINT and
SIGTERM trigger. The process exits with code 0 and systemd's `Restart=always` (`RestartSec=2`) starts the new binary
from disk. No `systemctl` call is made: under `CapabilityBoundingSet=CAP_NET_ADMIN` a D-Bus restart may be refused,
while exiting needs no privilege. The gate stays taken while the process is on its way out. There is no automatic
rollback: a new binary that crash-loops leaves the server down, and the recovery is to download the previous release's
`idnet-server-linux-x64` asset and run its `sudo ./idnet-server-linux-x64 install-service`.

At startup `Program.cs` runs `SelfReplace.CleanupLeftovers(Environment.ProcessPath)` first thing, deleting a
`<binary>.new` (or `.old`) a crashed install left behind — as the clients do.

# `CanInstall`

Three conditions, in order; the first that fails is `installUnavailable`:

1. **uid 0** (`Environment.IsPrivilegedProcess`) — otherwise: "the service runs as `<user>` — re-run
   `install-service --force` with your install flags (it now runs as root by default) to enable updates from this page";
2. **started by systemd** (`INVOCATION_ID` is set) — otherwise the reason names INSTALL.md's server command;
3. **the binary's directory is writable** — a probe file `.idnet-server-write-probe-<guid>` can be created and
   deleted there — otherwise the reason names the directory and `install-service --force` (an executable path the
   process cannot determine refuses here too, naming INSTALL.md's server command).

The answer is computed once on first read and re-probed at every run. A non-systemd run (a manual or dev run) or a
`--run-as <user>` unit still checks; only **Update** stays disabled.

# The root unit and its confinement

`install-service` runs the service as **root by default** since #461 (`--run-as USER` keeps the unprivileged mode,
where the card checks but cannot install). The unit stays confined — see
[install and update](../client-updates/install-service.md#server-install--update):

- `CapabilityBoundingSet=CAP_NET_ADMIN` (+ the same ambient set): no `CAP_DAC_OVERRIDE`, `CAP_SYS_ADMIN`, `CAP_CHOWN`,
  `CAP_SETUID` and so on;
- `NoNewPrivileges=true`, `ProtectHome=true`, `DeviceAllow=/dev/net/tun rw`;
- `ProtectSystem=full` keeps `/usr`, `/boot` and `/etc` read-only, with **one** exception rendered only for the root
  unit: `ReadWritePaths=<--prefix>` (default `/usr/local/bin`), the binary's directory;
- `Restart=always`, `RestartSec=2` — the restart path of the run above.

Because the bounding set has no `CAP_DAC_OVERRIDE`, root cannot read a file another user owns at mode 0600, so the
data dir must be root-owned: a root install runs `chown -R root:root <data>` — also on `--force` over an existing
unit, which migrates a host that was installed as `idnet`. A backup dir configured **outside** the data dir (the
`directory` in `<data>/backups.json`, read the way `BackupService` resolves it) is re-owned too when it exists — the
old account created it, and root could not write archives there — but never recursively, since it is an operator-chosen
dir: a non-recursive `chown root:root` of the dir itself and a `chown -h root:root` of each `idnet-backup-*.tar.gz`
archive directly in it, nothing else. A symlink named like an archive is never re-owned: the old account could write
that dir, so a planted link must not hand root's chown another target. A backup dir that overlaps the data dir is skipped — one inside it is covered by the data-dir chown, one
that contains it (e.g. `/var/lib` for `/var/lib/idnet`) or a filesystem root is never re-owned. The dry-run prints
exactly those steps, or a note when the dir contains the data dir or `backups.json` cannot be read (then it is skipped). No `idnet` user is created for root; an existing one is
left in place.

# Admin API and SSE

| route | answer |
|---|---|
| `GET /api/server/update` | `200` the snapshot |
| `POST /api/server/update/check` | `200` the fresh snapshot (joins a running check) |
| `POST /api/server/update/run` | `202` the `updating` snapshot · `409 {error}` refused · `502 {error}` download/verify/replace failed |

Snapshot: `{ currentVersion, latestVersion?, state: "up-to-date"|"update-available"|"updating"|"error", version?,
error?, lastCheck?: { atUtc, outcome, detail? }, canInstall, installUnavailable? }` (nulls omitted). All three routes
are Bearer-gated (`401`) and behind the 2FA session gate like every `/api` route; `503` while the service is not wired
(the service exists only when the web host runs). Neither POST is bound to the request: a closed tab cancels neither a
check other callers joined nor a half-done install. Every state change raises `ServerUpdateService.Changed`, which
`/api/events` pushes as a named `server-update` record (`{ "state": "…" }`). Full contract:
[web-api-contract](../../server/web-api-contract.md#server-updates--the-servers-own-self-update-461).

# The Server updates card

`ServerUpdatePanel` (`src/IdNet.Server/Web/ui/src/components/ServerUpdatePanel.tsx`, story `Server/ServerUpdatePanel`)
sits first on the Maintenance tab, above Backups ([control center](control-center.md)). It loads
`GET /api/server/update` on mount and on every `server-update` SSE record (the store's `serverUpdateRev`), and shows:

- `running v<currentVersion>`, the state line (`Up to date`, `Update available — vX` with "Published on GitHub
  Releases; verified before it replaces this server's binary.", or the error) and a `feed latest vX` line unless
  another line already names that version;
- **check now** (`#check-server-update`) — its reply is the fresh snapshot;
- the last-check line `#server-update-last-check` with the #301 tone (warn for `unreachable` and `rejected`, dim
  otherwise) — shown for **every** recorded outcome, `ok` and `rejected` included (the client panel hides those two);
- **Update** (`#run-server-update`) only in `update-available`, behind a kit confirm "Install vX? The server restarts
  and every client reconnects.";
- while `canInstall` is false (and not updating): Update disabled with the reason as its title, the reason as a warn
  line, and a copyable command block (`#server-update-command`) holding INSTALL.md's server one-liner with `--force` —
  the command text is a UI constant (`SERVER_INSTALL_COMMAND`), not a server field;
- in `updating`: "updating… the server is restarting"; the card remembers the build that was running when `updating`
  began and polls the public `GET /api/auth/status` every 2 s until its `version` differs from it, then reloads the
  page — a later snapshot (an SSE-triggered pull from the restarted server) showing a different `currentVersion`
  reloads too, so the watch never ends without reloading once another build answers.

The Maintenance state strip's **server build** tile mirrors the snapshot (`maint-server`). Demo:
`IDNET_UI_DEMO_SERVERUPDATE=current|available|error|unavailable|updating`; `Server/Composites` renders each state;
`node scripts/ui-visual-check-server.mjs` with `UI_SERVER_UPDATE_CONFIRM=1` also captures the restart confirm.

# Limits

- Linux + systemd only; arm64 hosts check to `no-artifact` until a `server-linux-arm64` release exists.
- Only stable releases (`releases/latest`) are offered — the same channel the clients follow.
- The restart window is about 2–3 s (`RestartSec=2` plus startup); every client reconnects.
- The process runs as root inside the unit's limits; operators who prefer the old posture install with
  `--run-as idnet`, which keeps the check and disables the button.
