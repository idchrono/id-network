---
type: task
status: completed
created: 2026-09-24
---

# Remove containerization — server and client deploy as standalone binaries again

## Status: Completed (2026-09-25 — cf5cc8b)

## Summary

Full removal of containerization from the repo: delete the two images, the compose file, the client
entrypoint, the `container.sh` wrapper and both container deploy scripts, and **restore the
standalone-binary server deployment** (removed in `61b8dbd` when the server went container-only) so the
server is distributed again as a self-contained binary under systemd — the same model the Linux client
already has (`deploy-desktop.sh` + `install-service-linux.sh desktop`). Hosts that run the container deploys
today get an in-place migration (data preserved, web token reused).

## Context

- Containerization entered in two waves: the `container-deploy` feature (archived, `034e97c`) added
  `Dockerfile` (client `idnet`), `Dockerfile.server` (server `idnet-server`), `compose.yaml`,
  `docker/entrypoint-node.sh`, `scripts/container.sh` (engine wrapper + Docker Hub push), and the
  one-SSH container deploys `scripts/deploy-container.sh` (server) + `scripts/deploy-client-container.sh`
  (client) on the shared `scripts/lib/deploy-common.sh`.
- Since `61b8dbd` ("Make the server container-only") the server has **no binary deployment path**:
  `scripts/deploy-server.sh` (408 lines), `scripts/run-server.sh`, the `server` role of
  `scripts/install-service-linux.sh` and the `idnet-server` artifact of `scripts/build.sh` were deleted. All
  four survive in git history (`git show 61b8dbd^:scripts/…`) and are the base for the restore.
- The client keeps a complete binary flow (`scripts/deploy-desktop.sh`, `scripts/deploy-client-exit.sh`,
  `install-service-linux.sh desktop`) — its container form is pure redundancy.
- Server C# is flag-driven with `IDNET_*` env fallbacks introduced for the container form
  (`src/IdNet.Server/Program.cs`). **Decision: keep them** — generic configuration, flags always win;
  only the container-pointing comments/usage text change.
- In-server backups (added by container-deploy) "serve the binary and the container deploy alike" — they
  stay; the container deploy's restore path (`--restore` + target-side `idnet-restore`) needs a binary-side
  equivalent.
- No CI exists (no `.github/`), so nothing to clean there. Docker Hub images `idchrono/idnet` +
  `idchrono/idnet-server` exist externally (pushed via `container.sh build --push`).
- **Live hosts exist** with the container deploys installed: server = unit `idnet-server.service`
  (ExecStart → `docker run`, state `/var/lib/idnet`, env file `/etc/idnet/container.env` with the pinned
  web token, optional `idnet-server-update.timer`); client = `idnet-client.service` (state
  `/var/lib/idnet-client` → `/root/.config/idnet`, config `/etc/idnet/client.json`).
- Coordination: the still-open task `plans/tasks/rename-client-projects.md` references several of the
  files deleted here (Dockerfile, entrypoint, container.sh, deploy-client-container.sh) and must be
  updated in the same change set.

## Scope

**In:**

- Restored binary server deploy: `idnet-server` artifact in `scripts/build.sh`, `server` role in
  `scripts/install-service-linux.sh`, new `scripts/deploy-server.sh` (SSH deploy: probe, build, rsync, systemd
  unit, firewall, `--restore`, `--remove`, dry-run).
- Deletion of all container artifacts (list in the Approach).
- Migration hooks: the new `deploy-server.sh` replaces a running container **server** install in place;
  the desktop flow (`deploy-desktop.sh` / `install-service-linux.sh desktop`) replaces a running container
  **client** install in place.
- Docs: `README.md`, knowledge-base (delete `containerization.md`, rewrite the container-first parts of
  `deploy-run.md`, fix `index.md`, `README.md`, `server.md`), a `log.md` entry, and the update of the open
  `plans/tasks/rename-client-projects.md`.

**Out:**

- C# behavior changes: the `IDNET_*` env fallbacks stay (decision above); no protocol changes.
- Unpublishing the Docker Hub images — external, manual follow-up.
- Uninstalling the docker/podman engine on migrated hosts — operator's choice, documented only.
- The compose `node` use case (containerized mesh node) gets no replacement — the binary client
  (`deploy-desktop.sh`) is the documented path for that.

## Acceptance Criteria

- [ ] `Dockerfile`, `Dockerfile.server`, `docker/`, `compose.yaml`, `.dockerignore`, `scripts/container.sh`,
      `scripts/deploy-container.sh`, `scripts/deploy-client-container.sh`, `scripts/lib/deploy-common.sh`
      are deleted via `git rm` (history keeps clean deletes).
- [ ] `scripts/build.sh` publishes both `artifacts/idnet-server` and `artifacts/idnet-desktop`
      (self-contained single file, version stamped via `InformationalVersion`).
- [ ] `scripts/install-service-linux.sh server` works: dry-run output sane, on a systemd VM the unit runs
      (web UI on loopback, a client joins, state in `/var/lib/idnet`), `--exit-node` variant works,
      `--remove [--purge-data]` clean.
- [ ] `scripts/deploy-server.sh <host>` installs the binary server over SSH end-to-end (probe → build →
      rsync → unit → optional firewall → health probe → final output); `--remove` works.
- [ ] **Migration (server):** on a host with the container deploy, `deploy-server.sh` detects the
      container-driven unit, stops it, removes the container (+ update timer), reuses `/var/lib/idnet`
      and the pinned web token from `/etc/idnet/container.env`, installs the binary unit; existing clients
      keep working without re-joining.
- [ ] **Migration (client):** `deploy-desktop.sh`/`install-service-linux.sh desktop` on a host with
      `idnet-client.service` stops/removes the container install, migrates `/var/lib/idnet-client` →
      `/root/.config/idnet` (when the target is empty), reuses `/etc/idnet/client.json` as `--config`.
- [ ] `dotnet build -c Release && dotnet test -c Release` green; `shellcheck` clean on every script.
- [ ] Repo grep: no live reference to `docker`/`compose`/`container.sh`/`Dockerfile`/`deploy-container`
      outside `plans/archive/` and `knowledge-base/log.md` history entries.
- [ ] Docs consistent: README quick-starts use the binary flow, `knowledge-base/containerization.md`
      gone, no dead links, new `log.md` entry, `plans/tasks/rename-client-projects.md` updated,
      `plans/README.md` row present.

## Approach

### 1. Restore the binary server deploy

Base: `git show 61b8dbd^:scripts/build.sh`, `…:scripts/install-service-linux.sh`, `…:scripts/deploy-server.sh`
(pre-containerization state), adapted to the current codebase:

- **`scripts/build.sh`** — re-add `SERVER_PROJ="src/IdNet.Server/IdNet.Server.csproj"` and
  `publish_one "$SERVER_PROJ" idnet-server` (the existing `publish_one` already fits); rewrite the
  "server is container-only" usage/help lines to "builds both".
- **`scripts/install-service-linux.sh`** — restore the `server` role from history (unit
  `idnet-server.service`, data dir `/var/lib/idnet`, web 8787 default, `--tcp/--udp/--psk-file/
  --exit-node/--web*/--run-as`, `KillSignal=SIGINT`, `tun` module-load for the exit variant).
  Deltas vs history:
  - drop `--dns-upstream`/`--dns-forward` (DNS is web-UI-only since `server-controlled-dns`);
  - PSK file becomes **optional** — the current server mints a private PSK for the default network when
    none is supplied (`Program.cs` `MintPrivatePsk`), which the plain container server relied on; the old
    installer hard-required the file;
  - ownership: plain server keeps the history's `idnet` system user, `--exit-node` runs root (TUN + NAT);
    the installer `chown`s an existing `/var/lib/idnet` to the service user (container data dirs are
    uid-1654- or root-owned — this is also the migration step).
- **`scripts/deploy-server.sh`** (new, modeled on the old one + `deploy-client-exit.sh` conventions):
  - args: `<host>`, `--tcp/--udp`, `--exit-node`, `--psk-file`, `--web-token` (ssh stdin only),
    `--firewall`, `--remote-dir` (default `/opt/idnet`), `--port`, `--ssh-opt`, `--restore FILE`,
    `-n/--dry-run`, `--remove [--purge-data]`;
  - dropped vs history: `--publish-updates` (online client updates removed, `284f97b`) and `--dns-*`
    (web-UI-only);
  - flow: probe (systemd, arch → RID, sudo resolution) → build here (`build.sh -r $rid`) → rsync binary +
    installer → **legacy container check**: if `/etc/systemd/system/idnet-server.service` exists and its
    `ExecStart` references docker/podman → stop/disable it (+ `idnet-server-update.timer`), `rm -f` the
    container, read `IDNET_WEB_TOKEN` from `/etc/idnet/container.env` (reuse unless `--web-token` given),
    remove the env file → install the binary unit → health probe (TCP on the web port, `bash /dev/tcp`
    over ssh) → final output (status / logs / `ssh -L` web command / firewall reminder);
  - `--restore FILE` (restores the removed container-deploy `idnet-restore`): stop the unit → safety-copy
    the data dir to `/var/lib/idnet.pre-restore-<stamp>` → extract the web-UI backup tar.gz → chown →
    start; the archive travels over ssh stdin;
  - `--remove`: stop/disable the binary unit, remove binary + staging; best-effort cleanup of any
    leftover container install (unit, container, env file, timer); `--purge-data` also removes
    `/etc/idnet` and `/var/lib/idnet`.

### 2. Delete the container artifacts (`git rm`)

`Dockerfile`, `Dockerfile.server`, `docker/entrypoint-node.sh` (+ `docker/`), `compose.yaml`,
`.dockerignore`, `scripts/container.sh`, `scripts/deploy-container.sh`,
`scripts/deploy-client-container.sh`, `scripts/lib/deploy-common.sh` (+ `scripts/lib/`).

### 3. Client migration hook

`scripts/deploy-desktop.sh` (with the `install-service-linux.sh desktop` role as the target-side piece): detect
the legacy container client deploy — unit `idnet-client.service` whose `ExecStart` runs docker/podman →
stop/disable it, `rm -f` the container, remove the unit + `/etc/idnet/client.env`; migrate state
(`/var/lib/idnet-client` → `/root/.config/idnet`, only when the target is empty); reuse
`/etc/idnet/client.json` as the `--config FILE`; print a "replacing the container client install" note.
(Symmetric to what the container client deploy did for the binary unit.)

### 4. Code — comments only

- `src/IdNet.Server/Program.cs` — usage text (lines 34–36) and comments (47, 78, 85, 90, 247, 364):
  "container form / see Dockerfile.server / compose.yaml" → "service installs / manual runs". The env
  fallbacks themselves are **kept** (decision).
- `src/IdNet.Core/Tun.cs:104` — drop the "a container must run with `--cap-add=NET_ADMIN`" hint from the
  EPERM message (plain "need root or CAP_NET_ADMIN").
- No other C# changes: backup-related "plan container-deploy" comments (`BackupService.cs`, `TarGz.cs`,
  `WebServer.cs`, `NetworkStore.cs`, `app.js`) are historical origin notes for a feature that stays; the
  `PublicAddress.cs` non-public-IP filter (Docker-bridge example in comments) is still correct.

### 5. Docs

- **`README.md`** — delete the "Run in Docker / Podman" section (~242–282); rewrite the
  "server is container-only" statements (37, 41, 54–70) and the quick-starts (61–65, 176, 214–223,
  267–299) to the binary flow: `scripts/build.sh` → `scripts/deploy-server.sh vps` (or
  `scripts/install-service-linux.sh server` locally); the exit section: the gateway is the server binary with
  `--exit-node`; line 90 "headless / Docker / a Mac" → "headless / a Mac".
- **`knowledge-base/containerization.md`** — delete (`git rm`).
- **`knowledge-base/deploy-run.md`** — rewrite the container-first parts: TL;DR flow; section 2
  (start the server) → binary deploy (`deploy-server.sh` / `install-service-linux.sh server`); update/rollback
  → re-run the deploy script (version stamp in `InformationalVersion`, not an image tag); backups/restore
  → `deploy-server.sh --restore`; delete the "Run the client as a systemd container service" section (the
  binary client service section remains).
- **`knowledge-base/index.md`** — drop the Containerization entry, update the deploy-run description.
- **`knowledge-base/README.md`** — repo layout: remove the Dockerfile/compose/container.sh lines;
  quick-start → binary flow.
- **`knowledge-base/server.md`** — the `ObservedUdp` docker-NAT note (56) → generic wording without the
  containerization.md link; restore reference (114–118) → `deploy-server.sh --restore`.
- **`knowledge-base/web-api-contract.md`** — "(plan container-deploy)" origin notes: keep.
- **`knowledge-base/log.md`** — new entry: containerization removed, binary server deploy restored,
  migration paths.
- **`plans/tasks/rename-client-projects.md`** (open) — drop the Dockerfile / `docker/entrypoint-node.sh` /
  compose / `container.sh` / `deploy-client-container.sh` references from Scope/Approach and delete the
  acceptance criterion "Container image builds and runs" (those files no longer exist).

### 6. External follow-ups (manual, outside the repo — listed in the final summary, not executed)

- Docker Hub: delete the `idchrono/idnet` and `idchrono/idnet-server` repos/tags.
- Migrated hosts: optionally uninstall the docker/podman engine and prune leftover images.

## Risks & Open Questions

- **Unit-name collision at migration:** the container and binary deploys share `idnet-server.service`
  (and the client container's `idnet-client.service` vs the binary's `idnet-desktop.service`) — the deploy
  must classify the installed unit by inspecting `ExecStart` (docker/podman vs binary) before acting.
- **Open rename task:** `plans/tasks/rename-client-projects.md` references the deleted files; it must be
  updated in the same change set or it goes stale (it is not a blocker — it only renames the client
  projects, whose binary flow is untouched).
- **Data ownership at migration:** container data dirs are uid-1654- (server image) or root-owned
  (client); the binary service user (`idnet`/root) needs ownership → installer chowns; verify in the E2E.
- **Web-token continuity:** the container deploy pins `IDNET_WEB_TOKEN` in `/etc/idnet/container.env`;
  the migration reuses it (fallback: a fresh code printed to the journal — acceptable, reuse is the goal).
- **Auto-update parity:** the container deploy had an opt-in update timer; the binary has no equivalent —
  re-running `deploy-server.sh` is the update. Documented, accepted.
- **Already-deployed hosts:** the repo deletion does not affect installed hosts (scripts are staged under
  `/opt/idnet`); the old container deploy scripts stay on the host until `--remove` is run — noted in the
  KB migration section.

## Phases (each independently verifiable)

1. **Restore the binary server deploy** — `build.sh` + `install-service-linux.sh server` role +
   `deploy-server.sh` (incl. container replacement + `--restore`). Verify: `build.sh` emits both
   binaries; `install-service-linux.sh server -n` dry-run sane; `deploy-server.sh -n` dry-run sane;
   shellcheck clean.
2. **Client migration hook** — legacy `idnet-client.service` detection in the desktop flow. Verify:
   dry-run against a target with a container client unit.
3. **Delete the container artifacts** — `git rm` the nine files/dirs. Verify: grep sweep (no live
   references), `dotnet build -c Release && dotnet test -c Release` green.
4. **Docs** — README, KB (delete `containerization.md`, rewrite `deploy-run.md`, fix `index.md`,
   `README.md`, `server.md`), `log.md` entry, `rename-client-projects` plan update, `plans/README.md` row.
   Verify: no dead links; grep sweep clean outside `plans/archive/`.
5. **E2E migration (systemd Linux VM)** — install the container deploys (from the pre-removal branch),
   run the binary deploys: service replaced in place, data intact, existing clients reconnect without
   re-joining; `--restore` round-trip (web-UI backup → restore → identical state); `--remove` /
   `--remove --purge-data` clean; shellcheck + full test suite.
