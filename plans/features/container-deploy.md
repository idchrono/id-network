# Container Deploy — the server runs as a container, installed over SSH in one step

Today the server can run as a container **locally** (`Dockerfile.server` + `compose.yaml`, `scripts/container.sh`), but the
remote deploy path (`scripts/deploy-server.sh`) ships the standalone **binary** + a systemd unit. Getting the *container*
onto a VPS means building, transferring and wiring everything by hand.

**Goal**: `scripts/deploy-container.sh <host>` does the whole trip over SSH — builds the version-stamped `idnet-server`
image, transfers it to the target, installs the container engine if missing, runs the server as a **systemd service**
with its data in a **host directory** (survives container removal/reinstall), **configures the firewall**, and sets up
**auto-update**. **Backups are a server feature** (`src/IdNet.Server`): configured in the web UI (schedule, retention,
"create now") and **downloaded from the web UI** — restore is `--restore FILE` (or in-place on the target). Re-running
the script updates in place; `--remove` uninstalls; `--restore FILE` brings state back.

## Deployment model

- **Image transfer, not a registry, is the default**: the image is built here (for the target's arch), then
  `docker save | gzip | ssh … docker load`. No registry or CI required. An optional `--registry REG` also pushes the same
  image — that becomes the auto-update source (below).
- **One systemd unit drives the container** (the engine is just the runtime; systemd is the supervisor):

  ```ini
  # /etc/systemd/system/idnet-server.service   (generated; ports baked in at install)
  [Unit]
  Description=idnet coordination server (container)
  After=network-online.target docker.service
  Requires=docker.service

  [Service]
  EnvironmentFile=-/etc/idnet/container.env        # IDNET_IMAGE_TAG, IDNET_WEB_TOKEN (if pinned)
  ExecStart=/usr/bin/docker run --rm --init --name idnet-server \
      --publish 7443:7443/tcp --publish 7443:7443/udp \
      --publish 127.0.0.1:8787:8787/tcp \
      --volume /var/lib/idnet:/data \
      --security-opt no-new-privileges \
      idnet-server:${IDNET_IMAGE_TAG}
  ExecStopPost=/usr/bin/docker rm -f idnet-server   # belt-and-braces
  Restart=always
  RestartSec=3

  [Install]
  WantedBy=multi-user.target
  ```

  - `--rm`: the container is **ephemeral — the state is the host directory**, not the container or a named volume.
  - `EnvironmentFile` carries the image tag (and the pinned web token): an **update only rewrites the env file and
    `systemctl restart`s** — no unit edit, no `daemon-reload`.
  - `Restart=always` is the "installed as a service" requirement: survives crashes and reboots; `journalctl -u
    idnet-server` is the log.
  - The run flags mirror the compose `server` profile. Compose stays for the local / multi-container flow; the deployed
    single-container service is a plain `run` — one service, one unit, easy to audit (non-root, no TUN, no privileges).
  - **Exit-node variant**: the generated run command switches to the compose `exit` profile's shape — host network,
    root, `NET_ADMIN`, `/dev/net/tun`, `net.ipv4.ip_forward=1`, PSK mounted read-only.
  - **Podman**: same unit with the podman binary (rootful — the uid mapping must keep the image's `app` user writable in
    `/var/lib/idnet`); the unit's binary path and `Requires=` adapt to the detected engine.

## Data persistence (must survive container removal / reinstall)

- Host directory **`/var/lib/idnet`** → `/data` bind mount. Same location the binary deploy uses for its state, so
  `--purge-data` semantics stay uniform across both flows.
- `chown 1654:1654 /var/lib/idnet` — the image's non-root `app` user (uid 1654) must own it.
- `networks.json` (the networks + **every network's PSK**, the default's included once the prerequisite fix persists it),
  `clients.json` (the client records) and the gateway key (exit variant) all live there. `docker rm -f idnet-server` or a
  full reinstall leaves the directory untouched → **every client keeps working with its existing config**.

## Firewall (configured by the script, on by default)

The install opens the ports by default (`--no-firewall` to skip) — the binary deploy's `--firewall` was opt-in; here a
closed port is the #1 "it doesn't work" cause, so the script does it unconditionally unless told otherwise:

- `ufw` → `allow ${TCP}/tcp`, `allow ${UDP}/udp`; `firewalld` → `--add-port=…/tcp,udp --permanent` + reload; neither
  present → a visible warning (same detection as `deploy-server.sh`).
- The web UI port (8787) is published to the **host loopback only** → never opened in the firewall; reach it via
  `ssh -L` (the final output prints the exact tunnel command).
- `--exit-node`: same ports (host network). `--dns`: additionally `${DNS_PORT}/udp` (foreign names are REFUSED, so
  exposing it is safe — noted in the output).
- Cloud-provider firewalls (Hetzner/AWS/…) are out of scope — the final output reminds the operator to check theirs.

## Auto-update (new version → new image, data untouched)

The image is version-stamped like the binaries (`YYYY.MM.DD.HHMMSS`, the existing `BUILD_VERSION` convention), tagged both
`idnet-server:<stamp>` and `idnet-server:latest`. Stamps are fixed-width, so string comparison == chronological.
`Dockerfile.server` gains `LABEL org.opencontainers.image.version=$BUILD_VERSION` so the update check can read the stamp
from a pulled image without parsing tags.

1. **`--update` (base mechanism)**: `deploy-container.sh <host> --update` rebuilds here, re-transfers only when the
   stamp changed, rewrites `IDNET_IMAGE_TAG` in `/etc/idnet/container.env`, `systemctl restart idnet-server`. The plain
   deploy is the same, idempotent — an operator cron re-running it on the dev machine is already "auto".
2. **Target-side timer (opt-in `--auto-update`)**: `idnet-server-update.timer` (daily, randomized start) → oneshot
   service running `/opt/idnet/idnet-update.sh`:
   - source = registry (set `--registry REG` at install; deploy pushes there): pull `REG/idnet-server:latest`, read its
     version label, compare with the running stamp;
   - no registry: scan the local image store for an `idnet-server:<stamp>` newer than the running one (a newer image can
     only get there via a re-run of deploy, e.g. from the operator's cron).
   - if newer: update the env file, `systemctl restart`, then prune images older than the last **2** stamps (rollback
     headroom). On any failure it keeps the running image and logs why.
   - **Rollback**: point the env file back at the previous stamp + restart (the previous image is kept until pruned).
- No third-party updater (no watchtower) — the check is ~30 lines of bash in the repo, same dependency-light stance.

## Backups (in-server, web UI) & restore

Backups live in **`src/IdNet.Server`**, not in shell scripts: the server snapshots its own data directory on a
schedule, and the web UI manages everything — **configure** (enabled / interval / retention), **"create now"**, list,
**download**, delete. One implementation serves both the binary and the container deploy (same binary); there is no
target-side backup timer or script anymore.

- **What a backup is**: a `tar.gz` of the whole data dir — `networks.json` (**all network PSKs**), `clients.json`,
  `updates.json` + `updates/`, the gateway key, `backups.json` — minus the backup dir itself and stray `*.tmp` files.
  The stores already persist atomically (tmp+rename: `NetworkStore.cs:196-198`, `ClientStore.cs:218-220`,
  `UpdateStore.cs:135-142,272-274`), so a snapshot is always a set of complete files.
- **Prerequisite fix (Core)** — the minted default PSK must be on disk for any backup to save it: `NetworkStore`'s
  ctor inserts the implicit `default` row (PSK included) **in memory only** (`NetworkStore.cs:79-81`) and never
  persists it — a fresh single-network server changes its PSK on every restart until the first web-UI mutation writes
  the file. The ctor must `PersistLocked()` when it inserted the default row and a path is set. Same pass: make
  `KeyPair.Save` atomic (tmp+move, `Identity.cs:27`) so a crash can't leave a torn gateway key in the data dir.
- **`BackupService` (new, `src/IdNet.Server/BackupService.cs`)**:
  - config, persisted in `<data>/backups.json` (atomic tmp+move, same convention as the other stores):
    `{ "enabled": true, "intervalHours": 24, "keep": 14, "directory": "", "entries": [ { "fileName",
    "createdAtUtc", "sizeBytes", "sha256" } ] }` — `directory` empty = `<data>/backups`; entries reconciled against the
    directory at load (a manually deleted file drops out of the list).
  - `CreateAsync()` — single-flight (a second call/`409` while one runs); walks the data dir, writes
    `<dir>/idnet-backup-<YYYY.MM.DD-HHMMSS>.tar.gz.part` (0600), then renames (atomic publish), records size + SHA-256,
    appends the entry, applies retention (oldest beyond `keep` deleted), fires a `completed`/`failed` event.
  - scheduler — a background loop (injectable clock for tests) honoring `enabled` + `intervalHours`; `[backup]` console
    lines like the other subsystems.
  - `List()` — directory scan joined with the manifest; `Delete(fileName)` — exact manifest entry only (no traversal).
- **`TarGz` writer (new, `src/IdNet.Server/TarGz.cs`)** — a minimal ustar writer (512-byte headers: name, mode 0644,
  size/mtime octal, checksum; directory entries; 512-byte padding; two end blocks) wrapped in `GZipStream`. **No `tar`
  binary dependency** — the single-binary deploy and non-Debian targets keep working. Unit-tested, incl. a round-trip
  through the system `tar` when present (skipped otherwise).
- **API** (`WebOptions` gains `BackupService? Backups = null` — nullable convention of `JoinLinkStore`; admin Bearer
  auth like every other endpoint; shapes follow `knowledge-base/web-api-contract.md`):
  - `GET /api/backups` → `{ "config": { "enabled", "intervalHours", "keep", "directory" }, "backups": [ { "fileName",
    "createdAtUtc", "sizeBytes", "sha256" } ] }`
  - `PATCH /api/backups/config` — `{ "enabled"?, "intervalHours"? (1..8760), "keep"? (1..100) }` → updated config;
    out-of-range → `400`
  - `POST /api/backups` — create now → `201 { "backup": … }`; `409` while one is running
  - `GET /api/backups/{fileName}` — **download**: `application/gzip`, `Content-Disposition: attachment;
    filename="…"`, `Cache-Control: no-store`; unknown → `404`
  - `DELETE /api/backups/{fileName}` → `204`; unknown → `404`
  - SSE: a `backup` event (`{ "status": "completed"|"failed", "fileName": … }`) on `/api/events` — the UI refetches on
    it (same cache-invalidation convention as `presence`).
- **Web UI** — a "Backups" section (same layout as networks/updates): enabled toggle, interval (hours), keep count,
  **Save**; a **Create now** button (disabled while running); a table (created, size, SHA-256 shortened + copy) with
  **Download** / **Delete** per row; refreshes on the `backup` SSE event.
- **Restore** stays a script-level operation — the UI must not replace a running server's own live state (the server
  keeps writing the very files a restore overwrites). Same sequence both ways: stop the server → **safety-copy the
  current data dir to `<data>.pre-restore-<stamp>`** → extract → chown → start:
  - from the operator's machine: `deploy-container.sh <host> --restore backup.tar.gz` — the archive travels over ssh
    stdin (like the PSK upload — never in argv or logs);
  - on the target: `sudo idnet-restore <file>` (installed by the deploy).
  - The backup file itself comes **from the web UI** (the Download button, or `curl -H "Authorization: Bearer …"`
    through the ssh tunnel).
- **Security**: a backup is a full credential dump (every network PSK + all client records) — 0600 root-owned on the
  target, Bearer-gated download, `no-store`.
- Documented caveat: restoring an **older** backup is supported (the stores are plain JSON); a backup from a newer
  server may carry fields an older build ignores (forward-compatible by convention).

## Changes by component

### 1. Server — the in-server backup feature (`src/IdNet.Server` + `src/IdNet.Core`; works for binary AND container deploys)

- `src/IdNet.Core/NetworkStore.cs` — persist the ctor-inserted `default` row (see the prerequisite fix above); test:
  fresh store, no file → `networks.json` appears with the default row carrying the supplied PSK; an existing file with
  the row is left untouched. `src/IdNet.Core/Identity.cs` — atomic `KeyPair.Save` (tmp+move).
- `src/IdNet.Server/TarGz.cs` (new) — minimal ustar+gzip writer; tests: header layout + checksum, octal size, padding,
  directory entries, gzip round-trip, extraction via the system `tar` when available (skip otherwise).
- `src/IdNet.Server/BackupService.cs` (new) — config store, single-flight `CreateAsync`, scheduler (injectable clock),
  retention, `List`/`Delete`, events; tests on a temp data dir: create → entry + valid archive; retention trims the
  oldest; scheduler fires on the injected clock only when enabled; config validation bounds; the backup dir and `*.tmp`
  files are excluded; manifest reconciles with the directory.
- `src/IdNet.Server/Web/WebServer.cs` — `WebOptions` gains `BackupService? Backups = null` (existing tests stay green —
  the `/api/backups*` routes answer 503 "backups not wired", same convention as the update store); the five endpoints
  above + the `backup` SSE event bridge.
- `src/IdNet.Server/Web/static/` — the admin UI's Backups section (`index.html` + `app.js`): config form + Save,
  Create now, table with Download/Delete, SSE refresh.
- `src/IdNet.Server/Program.cs` — construct the service on the data dir, wire it into `WebOptions`, start the scheduler
  under the main CTS, banner line (`backups  : every 24 h, keep 14 → <dir>` / `off`).
- `tests/IdNet.Tests/WebApiTests.cs` — the five endpoints: 401 without token, 400 on bad config, 201 create + 409
  concurrent, download (bytes + `Content-Disposition` + `no-store`), 404 unknown, 204 delete, SSE `backup` event shape.

### 2. `scripts/deploy-container.sh` (new)

Structure mirrors `deploy-server.sh` (probe / `rsh` / dry-run conventions):

- args: `<host>`, `--tcp/--udp/--web-port`, `--exit-node`, `--dns`, `--psk-file`, `--web-token` (via stdin),
  `--registry REG`, `--auto-update`, `--no-backup`, `--no-firewall`, `--update`, `--remove [--purge-data]`,
  `--restore FILE`, `-n/--dry-run`, `-h`
- flow: probe (systemd required; engine detection docker → podman; install docker via apt/dnf when neither present) →
  build image here (stamp + `latest`) → `save | gzip | ssh load` → data dir (mkdir + chown 1654) → env file + unit
  (+ the update timer with `--auto-update`; the in-server backup config is seeded in `<data>/backups.json` —
  `enabled: false` when `--no-backup` is passed) → firewall → start → wait for the image's healthcheck to go
  `healthy` (or TCP probe fallback) → final output (status / logs / web tunnel commands / cloud-firewall reminder)
- `--update`: rebuild, transfer on stamp change, bump the env tag, restart
- `--remove`: stop/disable unit + timers, remove container, delete unit + `/opt/idnet`; `--purge-data` additionally
  removes `/var/lib/idnet`, `/etc/idnet` and the images

### 3. `scripts/deploy-common.sh` (new, factored out)

Shared plumbing moved out of `deploy-server.sh` and sourced by both deploy scripts: `probe_target`, `rsh` + dry-run,
`open_firewall`, PSK resolution/upload, ssh port/option handling. **No behavior change** for `deploy-server.sh`
(verified by diff of its `--dry-run` output before/after).

### 4. Target-side scripts (new, small, installed to `/opt/idnet`)

- `idnet-update.sh` — auto-update check (registry pull or local-store scan → env bump → restart → prune)
- `idnet-restore` — in-place restore (stop, safety copy, extract, chown, start)
- units: `idnet-server.service` (generated per install), `idnet-server-update.{service,timer}` (only with `--auto-update`)

### 5. `Dockerfile.server`

- `LABEL org.opencontainers.image.version=$BUILD_VERSION` (the update check reads it from a pulled image).

### 6. Docs

- `README.md` — "Run in Docker": the one-command remote container deploy, alongside the binary deploy; the backups
  sentence (web UI: configure + download)
- `knowledge-base/containerization.md` — new "Deployed as a systemd service" section: unit, env file, data dir,
  update / rollback, restore, podman notes
- `knowledge-base/web-api-contract.md` — the backup endpoints + the `backup` SSE event (the C# side is a concrete
  `BackupService` in the Server project — no new Core interface, same nullable-WebOptions convention as `JoinLinkStore`)
- `knowledge-base/deploy-run.md` — the step-by-step container variant (incl. "download a backup from the web UI")
- `plans/README.md` — Features table row

## Compatibility / migration

- A host runs **either** the binary unit or the container unit — same unit name `idnet-server.service` and the same data
  dir `/var/lib/idnet`. Switching flows is `deploy-server.sh host --remove` (no `--purge-data`) then
  `deploy-container.sh host`: clients keep working, data is shared.
- `compose.yaml` is untouched (local flow, named volume) — the deployed service uses a plain `run` with the bind mount.
- Existing binary deploys and local container flows are unaffected.

## Phases (each independently verifiable; `dotnet build -c Release && dotnet test -c Release` for the server phases, `shellcheck` on every script)

1. **Server — backup prerequisites**: `NetworkStore` default-row persistence + atomic `KeyPair.Save` (+ tests).
2. **Server — `TarGz` + `BackupService`** (+ unit tests).
3. **Server — API + UI**: the five endpoints, the SSE `backup` event, `WebApiTests`, the admin-UI Backups section,
   `Program.cs` wiring + banner.
4. **Deploy — shared plumbing**: factor `scripts/deploy-common.sh`; `deploy-server.sh` `--dry-run` output unchanged.
5. **Deploy — build + transfer + engine install**: probe, build (stamp + latest), `save | load` over ssh, docker install
   on a fresh Ubuntu VM (and aarch64 build-arch check).
6. **Deploy — service + data dir**: unit + env file + `/var/lib/idnet` (chown 1654) + web token + PSK (exit variant);
   start, health, add a client through the tunnel, files (incl. `backups/`) land in the host dir; `docker rm -f` +
   restart → data intact.
7. **Deploy — firewall default-on**, incl. `--exit-node` and `--dns` port variants.
8. **Deploy — update**: `--update` round-trip with a bumped stamp; `--auto-update` timer via registry and via local
   store; rollback to the previous stamp.
9. **Deploy — restore**: `--restore` over ssh + in-place `idnet-restore`; end-to-end: download a backup from the web UI
   → restore → clients reconnect.
10. **Docs** + plan registration.

## Open questions (decisions made for this plan — adjust before implementing)

1. **Plain `docker run` under systemd, not compose/quadlet**: one service = one unit = clean restart/journal semantics;
   compose stays for local use. Quadlet remains a documented alternative for podman hosts.
2. **Firewall on by default** (requirement: "the script configures the firewall"); `--no-firewall` opts out.
3. **Data in `/var/lib/idnet`** (host bind mount, not a named volume) — that is the point of the requirement; the named
   volume `idnet-data` stays compose-local.
4. **No third-party updater**: in-repo `idnet-update.sh` (registry pull or newer local image) + systemd timer; watchtower
   deliberately not used.
5. **Backups live in the server, not in a target-side timer/script** (the requirement: configure + download from the web
   UI) — one implementation serves the binary and the container deploy alike; defaults: enabled, every 24 h, keep 14,
   directory `<data>/backups` (inside the data dir → persists with it; a custom absolute dir is configurable from the UI).
6. **Managed ustar+gzip writer** instead of shelling out to `tar` — keeps the single-binary promise (no target-`tar`
   dependency); round-trip tested against the system `tar` where present.
7. **Persisting the minted default PSK at first boot** (the `NetworkStore` ctor fix) is in scope — it is the
   precondition for a backup to capture the default network's PSK; behavior change is only for fresh single-network
   deployments (`networks.json` appears at first boot instead of at the first web-UI mutation).
8. **Unit name `idnet-server.service`** shared with the binary flow — mutually exclusive on one host, uniform
   `systemctl status idnet-server` either way.
9. **Engine install**: the script installs docker when no engine is present (apt/dnf); podman is used only if already
   installed (rootful).
