# Container Deploy — the server and the client run as containers, installed over SSH in one step

## Status: Completed (2026-09-24 — 034e97c)

Two deploy forms, one shared foundation.

**Server.** Today the server can run as a container **locally** (`Dockerfile.server` + `compose.yaml`,
`scripts/container.sh`) — it is the only supported server deployment (the standalone-binary deploy scripts were
removed). Getting the *container* onto a VPS still means building, transferring and wiring everything by hand.

**Client.** The client already runs in a container (compose `node` profile, `Dockerfile`), but only in a
bridge network namespace — the mesh then covers the container's traffic only. The missing form is the "as before"
one: the client container on the user's own Linux machine (workstation/VPS) that tunnels the **whole host** —
`--network host` with TUN, policy routing and iptables acting on the host directly, reproducing the native binary
install (full tunnel, system DNS redirect, web UI on the host's `127.0.0.1:8788`).

**Goal**: `scripts/deploy-container.sh <host>` (server) and `scripts/deploy-client-container.sh <host>` (client) do
the whole trip over SSH on a **shared script library** — build the version-stamped image, transfer it via
`docker save | gzip | ssh docker load` (engine auto-installed if missing), run it as a **systemd service** with its
state in a **host directory** (survives container removal/reinstall), configure the firewall, and support in-place
`--update` and `--remove [--purge-data]`. Server-specific: **auto-update** (systemd timer, registry or newer local
image) and **backups as a server feature** in the web UI (configure schedule/retention, create now, download the
archive) with restore via the deploy script. Client-specific: host-network + TUN + `NET_ADMIN`, `iptables` in the
client image, optional config upload (file or join-link URL, burned on the operator's machine), `--full-tunnel` /
`--exit-node` variants.

## Context

- **Server reference**: the compose `server` profile's run flags. Compose stays for the local / multi-container
  flow; the deployed single-container service is a plain `run` — one service, one unit, easy to audit (non-root, no
  TUN, no privileges).
- **Client analysis (2026-09-23)**: in host-net mode the container shares the host's network namespace, so TUN
  creation, `ip route/rule` policy routing, `iptables` chains, `SO_MARK`/`SO_BINDTODEVICE` all act on the host
  exactly as the native binary does; the web UI lands on the host loopback; the tray and deep links are the only
  native extras lost (headless-safe). Nothing in the C# code blocks containerization — everything is `ip`/`iptables`
  shell-outs + TUN, all Linux-only paths that fail gracefully.
- **Client gaps**: `Dockerfile` (client) installs only `iproute2` (line 30). `src/IdNet.Core/DnsRedirect.cs:73` and
  `src/IdNet.Core/ExitNode.cs:23` shell out to `iptables` → without it, server-controlled DNS redirect and exit-node
  MASQUERADE are dead in the client image (non-fatal warnings, tunnel stays up). And `docker/entrypoint-node.sh`
  currently **always** forces `--config` (and exits 1 without one) — it cannot start a no-config, web-UI-driven
  instance, which `deploy-desktop.sh` supports.
- **Binary flows (behavioral references)**: client — `scripts/deploy-desktop.sh` + `scripts/install-service-linux.sh
  desktop`: unit `idnet-desktop.service`, root, `KillSignal=SIGINT`, `cleanup-routing` in `ExecStopPost` for
  full-tunnel (install-service-linux.sh:179-180), `tun` module load (install-service-linux.sh:208-210), `ip_forward` sysctl
  persist for exit-node (install-service-linux.sh:156-159), web UI 8788 on loopback.
- **Client state dir**: `~/.config/idnet/` — `profiles.json`, `stats.json`, `ctl.sock` (ProfileStore.cs:66,
  StatsStore.cs:115, InstanceSocket.cs:34) → `/root/.config/idnet` in the container (the compose `node` profile
  already bind-mounts exactly this path).
- The compose `node` profile stays as-is (bridge mesh-node use case); this plan adds the deployed host-net variant as
  a plain `docker run` under systemd — the same split the server side makes between compose (local) and the deployed
  service.

## Shared foundation (both deploys)

### Image transfer, not a registry, is the default

The image is built here (for the target's arch, the `BUILD_VERSION` convention from `scripts/build.sh`), then
`docker save | gzip | ssh … docker load`. No registry or CI required. An optional `--registry REG` (server script)
also pushes the same image — that becomes the auto-update source (below).

### Version stamps

`YYYY.MM.DD.HHMMSS` (the existing `BUILD_VERSION` convention), tagged both `<image>:<stamp>` and `<image>:latest`.
Stamps are fixed-width, so string comparison == chronological. Both `Dockerfile.server` and the client `Dockerfile`
gain `LABEL org.opencontainers.image.version=$BUILD_VERSION` so the update check can read the stamp from a pulled
image without parsing tags.

### Engine detection & install

The probe detects docker → podman; when neither is present the script installs docker via apt/dnf. Podman is used
only when already installed; the client host-net flow must be **rootful** (host net + `NET_ADMIN` + NAT); the unit's
binary path and `Requires=` adapt to the detected engine.

### One systemd unit drives the container

The engine is just the runtime; systemd is the supervisor:

- The container is **ephemeral** (`--rm`) — the state is the host directory, not the container or a named volume.
- An `EnvironmentFile` (0600) carries the image tag (and the pinned web token): an **update only rewrites the env
  file and `systemctl restart`s** — no unit edit, no `daemon-reload`.
- `Restart=always` is the "installed as a service" requirement: survives crashes and reboots; `journalctl -u <unit>`
  is the log.
- Plain `docker run` under systemd, not compose/quadlet: one service = one unit = clean restart/journal semantics;
  compose stays for local use; quadlet remains a documented alternative for podman hosts.

### Secrets over ssh stdin

PSK, web token and the client config travel over ssh stdin only (existing convention) — never in argv or logs. A
generated web token is printed once at install and pinned in the 0600 env file.

### Script conventions & shared library

Both scripts follow the probe / `rsh` / dry-run conventions of the existing `scripts/deploy-*.sh`, and share a new
helper library `scripts/lib/deploy-common.sh`: probe (systemd, engine detect/install), `rsh`, image build (stamp +
latest) + `save | gzip | load` transfer, env file + unit generation, health probe, final output (status / logs /
`ssh -L` web command / cloud-firewall reminder). The two deploy scripts are thin front-ends over it.

### Update & remove lifecycle (both scripts)

- `--update`: rebuild here; transfer only when the stamp changed; rewrite `IDNET_IMAGE_TAG` in the env file;
  `systemctl restart`. The plain deploy is the same, idempotent — re-running it is the update.
- `--remove`: stop/disable unit (+ timers), remove the container, delete unit + env file + staging (`/opt/idnet`);
  `--purge-data` additionally removes the state dir, the config file and the images.

### Coexistence on one host

Server and client deploys use **namespaced host paths** so a VPS can be both the server and a full-tunnel member:

| | server | client |
|---|---|---|
| state dir | `/var/lib/idnet` → `/data` | `/var/lib/idnet-client` → `/root/.config/idnet` |
| env file (0600) | `/etc/idnet/container.env` | `/etc/idnet/client.env` |
| config | PSK / web token | `/etc/idnet/client.json` (0600, root) |
| unit | `idnet-server.service` | `idnet-client.service` |
| web port | 8787 (host loopback) | 8788 (host loopback) |

The server unit name is shared with the removed server binary flow. The client container deploy uses
`idnet-client.service`, distinct from the binary client's `idnet-desktop.service` — the two are mutually exclusive on
one host, and the container deploy detects the binary unit, removes it and prints a "replacing the binary install"
warning. Neither deploy touches the other deploy's paths.

## Server deploy (`scripts/deploy-container.sh`)

### Deployment model

One systemd unit (generated per install; ports baked in):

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

- **Exit-node variant**: the generated run command switches to the compose `exit` profile's shape — host network,
  root, `NET_ADMIN`, `/dev/net/tun`, `net.ipv4.ip_forward=1`, PSK mounted read-only.
- **Podman**: same unit with the podman binary (rootful — the uid mapping must keep the image's `app` user writable
  in `/var/lib/idnet`).

### Data persistence (must survive container removal / reinstall)

- Host directory **`/var/lib/idnet`** → `/data` bind mount. Same location the binary deploy uses for its state, so
  `--purge-data` semantics stay uniform across both flows.
- `chown 1654:1654 /var/lib/idnet` — the image's non-root `app` user (uid 1654) must own it.
- `networks.json` (the networks + **every network's PSK**, the default's included once the prerequisite fix persists
  it), `clients.json` (the client records) and the gateway key (exit variant) all live there. `docker rm -f
  idnet-server` or a full reinstall leaves the directory untouched → **every client keeps working with its existing
  config**.

### Firewall (configured by the script, on by default)

The install opens the ports by default (`--no-firewall` to skip) — a closed port is the #1 "it doesn't work" cause,
so the script does it unconditionally unless told otherwise:

- `ufw` → `allow ${TCP}/tcp`, `allow ${UDP}/udp`; `firewalld` → `--add-port=…/tcp,udp --permanent` + reload; neither
  present → a visible warning.
- The web UI port (8787) is published to the **host loopback only** → never opened in the firewall; reach it via
  `ssh -L` (the final output prints the exact tunnel command).
- `--exit-node`: same ports (host network). `--dns`: additionally `${DNS_PORT}/udp` (foreign names are REFUSED, so
  exposing it is safe — noted in the output).
- Cloud-provider firewalls (Hetzner/AWS/…) are out of scope — the final output reminds the operator to check theirs.

### Auto-update (new version → new image, data untouched)

1. **`--update` (base mechanism)**: `deploy-container.sh <host> --update` rebuilds here, re-transfers only when the
   stamp changed, rewrites `IDNET_IMAGE_TAG` in `/etc/idnet/container.env`, `systemctl restart idnet-server`.
2. **Target-side timer (opt-in `--auto-update`)**: `idnet-server-update.timer` (daily, randomized start) → oneshot
   service running `/opt/idnet/idnet-update.sh`:
   - source = registry (set `--registry REG` at install; deploy pushes there): pull `REG/idnet-server:latest`, read
     its version label, compare with the running stamp;
   - no registry: scan the local image store for an `idnet-server:<stamp>` newer than the running one (a newer image
     can only get there via a re-run of deploy, e.g. from the operator's cron).
   - if newer: update the env file, `systemctl restart`, then prune images older than the last **2** stamps (rollback
     headroom). On any failure it keeps the running image and logs why.
   - **Rollback**: point the env file back at the previous stamp + restart (the previous image is kept until pruned).
- No third-party updater (no watchtower) — the check is ~30 lines of bash in the repo, same dependency-light stance.

### Backups (in-server, web UI) & restore

Backups live in **`src/IdNet.Server`**, not in shell scripts: the server snapshots its own data directory on a
schedule, and the web UI manages everything — **configure** (enabled / interval / retention), **"create now"**, list,
**download**, delete. One implementation serves the binary and the container deploy (same binary); there is no
target-side backup timer or script.

- **What a backup is**: a `tar.gz` of the whole data dir — `networks.json` (**all network PSKs**), `clients.json`,
  `updates.json` + `updates/`, the gateway key, `backups.json` — minus the backup dir itself and stray `*.tmp`
  files. The stores already persist atomically (tmp+rename: `NetworkStore.cs:196-198`, `ClientStore.cs:218-220`,
  `UpdateStore.cs:135-142,272-274`), so a snapshot is always a set of complete files.
- **Prerequisite fix (Core)** — the minted default PSK must be on disk for any backup to save it: `NetworkStore`'s
  ctor inserts the implicit `default` row (PSK included) **in memory only** (`NetworkStore.cs:79-81`) and never
  persists it — a fresh single-network server changes its PSK on every restart until the first web-UI mutation writes
  the file. The ctor must `PersistLocked()` when it inserted the default row and a path is set. Same pass: make
  `KeyPair.Save` atomic (tmp+move, `Identity.cs:27`) so a crash can't leave a torn gateway key in the data dir.
- **`BackupService` (new, `src/IdNet.Server/BackupService.cs`)**:
  - config, persisted in `<data>/backups.json` (atomic tmp+move, same convention as the other stores):
    `{ "enabled": true, "intervalHours": 24, "keep": 14, "directory": "", "entries": [ { "fileName",
    "createdAtUtc", "sizeBytes", "sha256" } ] }` — `directory` empty = `<data>/backups`; entries reconciled against
    the directory at load (a manually deleted file drops out of the list).
  - `CreateAsync()` — single-flight (a second call/`409` while one runs); walks the data dir, writes
    `<dir>/idnet-backup-<YYYY.MM.DD-HHMMSS>.tar.gz.part` (0600), then renames (atomic publish), records size +
    SHA-256, appends the entry, applies retention (oldest beyond `keep` deleted), fires a `completed`/`failed`
    event.
  - scheduler — a background loop (injectable clock for tests) honoring `enabled` + `intervalHours`; `[backup]`
    console lines like the other subsystems.
  - `List()` — directory scan joined with the manifest; `Delete(fileName)` — exact manifest entry only (no
    traversal).
- **`TarGz` writer (new, `src/IdNet.Server/TarGz.cs`)** — a minimal ustar writer (512-byte headers: name, mode 0644,
  size/mtime octal, checksum; directory entries; 512-byte padding; two end blocks) wrapped in `GZipStream`. **No
  `tar` binary dependency** — the single-binary deploy and non-Debian targets keep working. Unit-tested, incl. a
  round-trip through the system `tar` when present (skipped otherwise).
- **API** (`WebOptions` gains `BackupService? Backups = null` — nullable convention of `JoinLinkStore`; admin
  Bearer auth like every other endpoint; shapes follow `knowledge-base/web-api-contract.md`):
  - `GET /api/backups` → `{ "config": { "enabled", "intervalHours", "keep", "directory" }, "backups": [ {
    "fileName", "createdAtUtc", "sizeBytes", "sha256" } ] }`
  - `PATCH /api/backups/config` — `{ "enabled"?, "intervalHours"? (1..8760), "keep"? (1..100) }` → updated config;
    out-of-range → `400`
  - `POST /api/backups` — create now → `201 { "backup": … }`; `409` while one is running
  - `GET /api/backups/{fileName}` — **download**: `application/gzip`, `Content-Disposition: attachment;
    filename="…"`, `Cache-Control: no-store`; unknown → `404`
  - `DELETE /api/backups/{fileName}` → `204`; unknown → `404`
  - SSE: a `backup` event (`{ "status": "completed"|"failed", "fileName": … }`) on `/api/events` — the UI refetches
    on it (same cache-invalidation convention as `presence`).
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

## Client deploy (`scripts/deploy-client-container.sh`)

### Deployment model

One systemd unit (generated per install):

```ini
# /etc/systemd/system/idnet-client.service
[Unit]
Description=idnet client (container, host network)
After=network-online.target docker.service
Requires=docker.service

[Service]
EnvironmentFile=-/etc/idnet/client.env           # IDNET_IMAGE_TAG, IDNET_WEB_TOKEN (0600)
ExecStart=/usr/bin/docker run --rm --init --name idnet-client \
    --network host \
    --device /dev/net/tun \
    --cap-add NET_ADMIN \
    --volume /var/lib/idnet-client:/root/.config/idnet \
    --volume /etc/idnet/client.json:/etc/idnet/node.json:ro,z \
    ${IDNET_EXIT_SYSCTL} \
    idnet:${IDNET_IMAGE_TAG} ${IDNET_CLIENT_ARGS}
ExecStopPost=/usr/bin/docker rm -f idnet-client
ExecStopPost=/usr/bin/docker run --rm --network host --device /dev/net/tun --cap-add NET_ADMIN idnet:${IDNET_IMAGE_TAG} cleanup-routing   # only with --full-tunnel
Restart=always
RestartSec=3

[Install]
WantedBy=multi-user.target
```

- `IDNET_EXIT_SYSCTL` = `--sysctl net.ipv4.ip_forward=1` (with host net this sets the **host** sysctl) only for the
  `--exit-node` variant; the script also persists `/etc/sysctl.d/90-idnet.conf` exactly like install-service-linux.sh:156-159.
- `IDNET_CLIENT_ARGS`: with config → `--config /etc/idnet/node.json --web <port> --web-token ${IDNET_WEB_TOKEN}
  [--full-tunnel] [--exit-node]`; without config → the same minus `--config` plus env `IDNET_NODE_CONFIG=off` (the
  entrypoint change below). The token is referenced in the baked args (systemd env substitution), never in the unit
  file.
- With-config: the config file is bind-mounted read-only at `/etc/idnet/node.json` and the entrypoint's default path
  picks it up — the entrypoint is otherwise untouched.
- The script writes `/etc/modules-load.d/idnet.conf` (`tun`) like the binary flow (install-service-linux.sh:208-210).
- **Privilege class**: host-net + `NET_ADMIN` = full control of the host's networking (can remove the host's
  routes/rules) — the same class the native binary client already holds (`cap_net_admin+ep`), not a new one;
  documented in the final output and the KB.

### Image changes

1. `Dockerfile` (client): `apt-get install … iproute2 iptables` (one line; ~1 MB; enables the DNS redirect and
   exit-node NAT in the client image — harmless for the plain `node` profile); `ARG BUILD_VERSION` +
   `LABEL org.opencontainers.image.version=$BUILD_VERSION` on the final stage.
2. `docker/entrypoint-node.sh`: new first case — `IDNET_NODE_CONFIG` set to `off` (or `none`) →
   `exec /app/idnet-desktop "$@"` (no `--config`). All other behavior, including the compose `node` flow, unchanged.
- **iptables backend**: the container's iptables (Debian, nft backend) writes the host's nftables; a host running
  pure iptables-legacy would not see the DNS chain. Standard distro kernels have both; the failure is a non-fatal
  logged warning (same class as bare metal) — noted in the KB, no mitigation in v1.

### Script args & flow

- args: `<host>`, `--config FILE|URL` (optional), `--full-tunnel`, `--exit-node`, `--web-port PORT` (default 8788),
  `--web-token CODE` (optional — the script generates + pins one when absent), `--firewall`, `--remote-dir DIR`
  (default `/opt/idnet`), `--port N`, `--ssh-opt OPT` (repeatable), `--update`, `--remove [--purge-data]`,
  `-n/--dry-run`, `-h`
- `--config FILE|URL`: a local file is uploaded to `/etc/idnet/client.json`; a **URL is fetched on the operator's
  machine at deploy time** (the one-time link is burned there) and the resulting JSON is what gets uploaded — the
  container always reads a stable host file, so a restart never re-fetches a burned link.
- flow: probe (systemd required; engine detection docker → podman, install docker via apt/dnf when neither is
  present; `/dev/net/tun` present — `modprobe tun` when the node is missing; a non-root ssh user needs passwordless
   sudo, same as the existing flows; if an existing binary `idnet-desktop.service` unit is detected, remove it and
   print a "replacing the binary install" warning) → build the image here (stamp + `latest`) → `save | gzip | ssh load` →
  host dirs + config upload (stdin) + env file + generated unit (+ sysctl persist for exit) → start → **health
  probe** (TCP on the web port via `bash /dev/tcp` over ssh, the server image's no-curl convention, up to ~30 s,
   then a `journalctl -u idnet-client` tail on failure) → final output (status / logs / `ssh -L` web command /
  full-tunnel caveat "internet stays down until an exit node joins" / cloud-firewall reminder that the mesh needs
  **outbound** TCP+UDP to the server).
- Firewall is **opt-in** (`--firewall`, web port only) — mirrors the binary client deploy; the client needs no
  inbound ports beyond the loopback web UI (mesh traffic is outbound + TUN). Differs from the server deploy's
  default-on by design.
- `--update` / `--remove [--purge-data]`: as in the shared lifecycle above; `--remove` never touches the server
  deploy's paths.

### Variants

- **`--full-tunnel`**: the host's default route goes via the TUN (table 200); `cleanup-routing` runs in
  `ExecStopPost`. Caveat: with no exit node in the mesh yet, the host's internet is down (the native behavior —
  "internet stays down until one joins"); the final output prints it; the client falls back to split mode only on
  rule-install failure, not on "no gateway".
- **`--exit-node`**: `net.ipv4.ip_forward=1` persisted on the host + the `IDNET`/`IDFWD` iptables MASQUERADE chains;
  another mesh member can use this node as its exit.

### Out of scope

- `compose.yaml` / the `node` profile (unchanged).
- The in-app in-band self-update (web UI → `/api/update/apply`): it re-execs the container's binary, but the image
  is restored on the next container start — the deploy script is the container update path. Documented as a caveat,
  no code change.
- Auto-update timer / registry flow (server-only; revisit on request — re-running the script is the update in v1).
- Non-Linux targets (the container host is Linux, like every other flow).

## Changes by component

### 1. `scripts/lib/deploy-common.sh` (new)

The shared foundation as a library, sourced (not executed) by both deploy scripts: probe (systemd, engine detect +
install), `rsh`, image build (stamp + latest) + `save | gzip | ssh load` transfer, env file + unit generation,
health probe, final-output assembly. shellcheck-clean.

### 2. `scripts/deploy-container.sh` (new)

- args: `<host>`, `--tcp/--udp/--web-port`, `--exit-node`, `--dns`, `--psk-file`, `--web-token` (via stdin),
  `--registry REG`, `--auto-update`, `--no-backup`, `--no-firewall`, `--update`, `--remove [--purge-data]`,
  `--restore FILE`, `-n/--dry-run`, `-h`
- flow: probe → build image here (stamp + latest) → `save | gzip | ssh load` → data dir (mkdir + chown 1654) → env
  file + unit (+ the update timer with `--auto-update`; the in-server backup config is seeded in `<data>/backups.json`
  — `enabled: false` when `--no-backup` is passed) → firewall → start → wait for the image's healthcheck to go
  `healthy` (or TCP probe fallback) → final output (status / logs / web tunnel commands / cloud-firewall reminder)

### 3. `scripts/deploy-client-container.sh` (new)

As in the Client deploy section above.

### 4. Target-side scripts (new, small, installed to `/opt/idnet`)

- `idnet-update.sh` — auto-update check (registry pull or local-store scan → env bump → restart → prune)
- `idnet-restore` — in-place restore (stop, safety copy, extract, chown, start)
- units: `idnet-server.service` (generated per install), `idnet-server-update.{service,timer}` (only with
  `--auto-update`)

### 5. `Dockerfile.server`

- `LABEL org.opencontainers.image.version=$BUILD_VERSION` (the update check reads it from a pulled image).

### 6. Client image

- `Dockerfile`: `iptables` added to the apt line; `ARG BUILD_VERSION` + version label on the final stage.
- `docker/entrypoint-node.sh`: `IDNET_NODE_CONFIG=off|none` → start without `--config` (pass-through of args).

### 7. Server — the in-server backup feature (`src/IdNet.Server` + `src/IdNet.Core`; works for binary AND container deploys)

- `src/IdNet.Core/NetworkStore.cs` — persist the ctor-inserted `default` row (see the prerequisite fix above); test:
  fresh store, no file → `networks.json` appears with the default row carrying the supplied PSK; an existing file
  with the row is left untouched. `src/IdNet.Core/Identity.cs` — atomic `KeyPair.Save` (tmp+move).
- `src/IdNet.Server/TarGz.cs` (new) — minimal ustar+gzip writer; tests: header layout + checksum, octal size,
  padding, directory entries, gzip round-trip, extraction via the system `tar` when available (skip otherwise).
- `src/IdNet.Server/BackupService.cs` (new) — config store, single-flight `CreateAsync`, scheduler (injectable
  clock), retention, `List`/`Delete`, events; tests on a temp data dir: create → entry + valid archive; retention
  trims the oldest; scheduler fires on the injected clock only when enabled; config validation bounds; the backup
  dir and `*.tmp` files are excluded; manifest reconciles with the directory.
- `src/IdNet.Server/Web/WebServer.cs` — `WebOptions` gains `BackupService? Backups = null` (existing tests stay
  green — the `/api/backups*` routes answer 503 "backups not wired", same convention as the update store); the five
  endpoints above + the `backup` SSE event bridge.
- `src/IdNet.Server/Web/static/` — the admin UI's Backups section (`index.html` + `app.js`): config form + Save,
  Create now, table with Download/Delete, SSE refresh.
- `src/IdNet.Server/Program.cs` — construct the service on the data dir, wire it into `WebOptions`, start the
  scheduler under the main CTS, banner line (`backups  : every 24 h, keep 14 → <dir>` / `off`).
- `tests/IdNet.Tests/WebApiTests.cs` — the five endpoints: 401 without token, 400 on bad config, 201 create + 409
  concurrent, download (bytes + `Content-Disposition` + `no-store`), 404 unknown, 204 delete, SSE `backup` event
  shape.

### 8. Docs

- `README.md` — "Run in Docker": the one-command remote container deploy (server and client), alongside the
  binary client deploy; the backups sentence (web UI: configure + download)
- `knowledge-base/containerization.md` — new "Deployed as a systemd service" section: unit, env file, data dir,
   update / rollback, restore, podman notes; plus a "Deployed client (host network)" section: the unit, the
  host paths, the iptables note, update/rollback, removal, podman-rootful note, the mutual exclusion with the binary
  flow, and the caveat that the in-app in-band update is **not** the container update path (it re-execs the
  container binary; the image — and thus the next container start — is untouched until the deploy script re-runs)
- `knowledge-base/web-api-contract.md` — the backup endpoints + the `backup` SSE event (the C# side is a concrete
  `BackupService` in the Server project — no new Core interface, same nullable-WebOptions convention as
  `JoinLinkStore`)
- `knowledge-base/deploy-run.md` — the step-by-step container variants (server, incl. "download a backup from the
   web UI"; client: config from the server web UI → `deploy-client-container.sh host --config file
   --full-tunnel` → `ssh -L` into the web UI)
- `plans/README.md` — Features table row

## Compatibility / migration

- **Server**: the binary deploy path is gone (the server is container-only): the deployed unit is the container's
  `idnet-server.service` with data in `/var/lib/idnet`. Hosts with an old binary install should stop and remove the
  binary unit + `/usr/local/bin/idnet-server` first, then run `deploy-container.sh host` pointing at the same data
  dir — client records and networks carry over, so clients keep working.
- **Client**: the binary deploy script (`deploy-desktop.sh`) is untouched; the container deploy warns when it
  replaces a binary install. The in-app in-band self-update (web UI → `/api/update/apply`) is **not** the container
  update path (it re-execs the container's binary; the image is restored on the next container start) — documented
  caveat, no code change; re-running the deploy script is the container update path.
- `compose.yaml` is untouched (local flow, named volume) — the deployed services use plain `run` with bind mounts.
  The local container flow is unaffected.

## Phases (each independently verifiable; `dotnet build -c Release && dotnet test -c Release` for the server C# phases, `shellcheck` on every script)

Server track:

1. **Server — backup prerequisites**: `NetworkStore` default-row persistence + atomic `KeyPair.Save` (+ tests).
2. **Server — `TarGz` + `BackupService`** (+ unit tests).
3. **Server — API + UI**: the five endpoints, the SSE `backup` event, `WebApiTests`, the admin-UI Backups section,
   `Program.cs` wiring + banner.
4. **Shared — script lib + images**: `scripts/lib/deploy-common.sh`; `Dockerfile.server` LABEL; client `Dockerfile`
   `iptables` + label; `entrypoint-node.sh` `off` mode. Verify: image builds; `docker run idnet:latest iptables
   --version`; a container started with `IDNET_NODE_CONFIG=off --web 8788` runs idle with the web UI up; the compose
   `node` flow still works; shellcheck green.
5. **Server — build + transfer + engine install**: on a fresh Ubuntu VM (and aarch64 build-arch check).
6. **Server — service + data dir**: unit + env file + `/var/lib/idnet` (chown 1654) + web token + PSK (exit variant);
   start, health, add a client through the tunnel, files (incl. `backups/`) land in the host dir; `docker rm -f` +
   restart → data intact.
7. **Server — firewall default-on**, incl. `--exit-node` and `--dns` port variants.
8. **Server — update**: `--update` round-trip with a bumped stamp; `--auto-update` timer via registry and via local
   store; rollback to the previous stamp.
9. **Server — restore**: `--restore` over ssh + in-place `idnet-restore`; end-to-end: download a backup from the web
   UI → restore → clients reconnect.

Client track (independent of phases 5–9 once 1–4 land):

10. **Client — install**: host dirs, config upload (file + URL-burn variants), env file, generated unit (all four
    shapes: ±config × ±full-tunnel, + exit variant), start, health probe, final output. Verify against a live
    server: state `connected`, web UI through `ssh -L`, state dir in the host dir.
11. **Client — lifecycle**: `--update` round-trip with a bumped stamp (transfer skipped when the stamp is equal),
    `--remove` / `--remove --purge-data`, the `cleanup-routing` `ExecStopPost` after a killed full-tunnel run,
    exit-node sysctl + NAT chains.
12. **Client — live E2E (Linux VM, full tunnel)**: deploy with `--config --full-tunnel`; from a **host** process
    (no container): `ip route show table 200` shows `default dev idnetX`, egress probe exits through the mesh exit
    node; DNS policy active → `IDNET_DNS` chain on the host, removed on stop; restart the container → profiles
    intact, reconnects.

Wrap-up:

13. **Docs** + plan registration.

## Decisions (made for this plan — adjust before implementing)

1. **Plain `docker run` under systemd, not compose/quadlet** (both deploys): one service = one unit = clean
   restart/journal semantics; compose stays for local use; quadlet remains a documented alternative for podman hosts.
2. **Engine install**: the script installs docker when no engine is present (apt/dnf); podman is used only if already
   installed (rootful for the client host-net flow).
3. **Data in host bind mounts** (`/var/lib/idnet` server; `/var/lib/idnet-client` client) — that is the point of the
   requirement; the named volumes stay compose-local.
4. **Client paths are namespaced** (`/etc/idnet/client.{env,json}`) so the server and client containers can coexist
   on one host.
5. **Unit names**: the server unit is shared with the removed server binary flow; the client container deploy uses
   `idnet-client.service`, distinct from the binary client's `idnet-desktop.service` — the two are mutually exclusive
   on one host; the container deploy detects and removes the binary unit, printing a "replacing the binary install"
   warning.
6. **Firewall**: server default-on (`--no-firewall` opts out — a closed port is the #1 "it doesn't work" cause);
    client opt-in (`--firewall`, web port only) — it needs no inbound ports beyond the loopback web UI.
   Deliberately different by design.
7. **No third-party updater** (no watchtower): in-repo `idnet-update.sh` (registry pull or newer local image) +
   systemd timer.
8. **Auto-update scope**: server gets the opt-in timer/registry; client v1 = re-run the deploy script (revisit on
   request).
9. **Backups live in the server**, not in a target-side timer/script (the requirement: configure + download from the
   web UI) — one implementation serves the binary and the container deploy alike; defaults: enabled, every 24 h, keep
   14, directory `<data>/backups` (inside the data dir → persists with it; a custom absolute dir is configurable from
   the UI).
10. **Managed ustar+gzip writer** instead of shelling out to `tar` — keeps the single-binary promise (no
    target-`tar` dependency); round-trip tested against the system `tar` where present.
11. **Persisting the minted default PSK at first boot** (the `NetworkStore` ctor fix) is in scope — it is the
    precondition for a backup to capture the default network's PSK; behavior change is only for fresh single-network
    deployments (`networks.json` appears at first boot instead of at the first web-UI mutation).
12. **A join-link URL is burned at deploy time on the operator's machine** (fetched locally, then the JSON is
    uploaded) — the container reads a stable file, so burned-link restart crash-loops are impossible.
13. **Host-net is the only mode for the client deploy** (the bridge `node` profile stays for containerized mesh
    nodes). This is what makes "VPN for the host" work at all.
14. **`iptables` in the base client image** (not a separate variant image): small size cost, enables DNS redirect +
    exit-node NAT everywhere the client image runs.
15. **In-band in-app self-update is out of scope for the client container** (documented caveat only): re-running the
    deploy script is the container update path; no C# change.
16. **Privilege class**: host-net + `NET_ADMIN` = full control of the host's networking — the same class the native
    binary client already holds (`cap_net_admin+ep`), not a new one.
17. **iptables backend**: the container's iptables (Debian, nft backend) writes the host's nftables; a pure
    iptables-legacy host would not see the DNS chain — non-fatal logged warning (same class as bare metal), no
    mitigation in v1.
18. **Full-tunnel host dependency**: with `--full-tunnel` and no exit node in the mesh yet, the host's internet is
    down (the native behavior — "internet stays down until one joins"); the final output prints the caveat; the
    client falls back to split mode only on rule-install failure, not on "no gateway".
