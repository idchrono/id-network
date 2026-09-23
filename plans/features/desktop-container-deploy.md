---
type: feature
status: draft
created: 2026-09-23
---

# Desktop Container Deploy — idnet-desktop runs as a host-network container, installed over SSH in one step

## Summary

The desktop client already runs in a container (compose `node` profile, `Dockerfile`), but only in a bridge
network namespace — the mesh then covers the container's traffic only. The missing form is the "as before"
one: the client container on the user's own Linux machine (workstation/VPS) that tunnels the **whole host** —
`--network host` with TUN, policy routing and iptables acting on the host directly, reproducing the native
binary install (full tunnel, system DNS redirect, web UI on the host's `127.0.0.1:8788`).

**Goal**: `scripts/deploy-desktop-container.sh <host>` does the whole trip over SSH, modeled on the server
container deploy (plans/features/container-deploy.md) and the existing client deploy scripts' conventions —
builds the version-stamped `idnet` client image locally, transfers it via `docker save | gzip | ssh docker
load` (engine auto-installed if missing), runs the client as a **systemd service** driving a plain
`docker run --network host --device /dev/net/tun --cap-add NET_ADMIN`, keeps client state in a **host
directory** (survives container removal), optionally uploads the client config, opens the firewall on request,
and supports in-place `--update` and `--remove [--purge-data]`.

**Image prerequisite**: the client image gains `iptables` — today it ships only `iproute2`, so the system DNS
redirect (`DnsRedirect`) and exit-node NAT (`ExitNode.SetupNat`) cannot work in the client container.

## Context

- Analysis (2026-09-23): in host-net mode the container shares the host's network namespace, so TUN creation,
  `ip route/rule` policy routing, `iptables` chains, `SO_MARK`/`SO_BINDTODEVICE` all act on the host exactly as
  the native binary does; the web UI lands on the host loopback; the tray and deep links are the only native
  extras lost (headless-safe). Nothing in the C# code blocks containerization — everything is `ip`/`iptables`
  shell-outs + TUN, all Linux-only paths that fail gracefully.
- Gap: `Dockerfile` (client) installs only `iproute2` (line 30). `src/IdNet.Core/DnsRedirect.cs:73` and
  `src/IdNet.Core/ExitNode.cs:23` shell out to `iptables` → without it, server-controlled DNS redirect and
  exit-node MASQUERADE are dead in the client image (non-fatal warnings, tunnel stays up).
- Server-side model: plans/features/container-deploy.md — image transfer (not registry), one systemd unit per
  container, env file carrying the image tag + pinned web token, data in a host directory, `--update` = stamp
  bump + restart, probe/rsh/dry-run structure taken from the existing `scripts/deploy-*.sh`.
- Binary client flow (the behavioral reference): `scripts/deploy-desktop.sh` + `scripts/install-service.sh
  desktop` — unit `idnet-desktop.service`, root, `KillSignal=SIGINT`, `cleanup-routing` in `ExecStopPost` for
  full-tunnel (install-service.sh:179-180), `tun` module load (install-service.sh:208-210), `ip_forward` sysctl
  persist for exit-node (install-service.sh:156-159), web UI 8788 on loopback.
- Client state dir: `~/.config/idnet/` — `profiles.json`, `stats.json`, `ctl.sock` (ProfileStore.cs:66,
  StatsStore.cs:115, InstanceSocket.cs:34) → `/root/.config/idnet` in the container (the compose `node` profile
  already bind-mounts exactly this path).
- Entry point: `docker/entrypoint-node.sh` currently **always** forces `--config` (and exits 1 without one) —
  it cannot start a no-config, web-UI-driven instance, which `deploy-desktop.sh` supports.
- The compose `node` profile stays as-is (bridge mesh-node use case); this plan adds the deployed host-net
  variant as a plain `docker run` under systemd — the same split the server plan made between compose (local)
  and the deployed service.

## Scope

In:

- `Dockerfile` (client): add `iptables` to the apt line; `LABEL org.opencontainers.image.version=$BUILD_VERSION`
  (final stage — the update check reads it, same convention as the server plan).
- `docker/entrypoint-node.sh`: `IDNET_NODE_CONFIG=off` → start without `--config` (pass-through of args), so a
  no-config, web-UI-driven instance is possible.
- `scripts/deploy-desktop-container.sh` (new): install / update / remove over SSH.
- Docs: `knowledge-base/containerization.md` (new "Deployed desktop client (host network)" section),
  `README.md` (one-line in the deploy section), `knowledge-base/deploy-run.md` (step-by-step variant).
- `plans/README.md` Features row.

Out:

- `compose.yaml` / the `node` profile (unchanged).
- The in-app in-band self-update (web UI → `/api/update/apply`): it re-execs the container's binary, but the
  image is restored on the next container start — the deploy script is the container update path. Documented as
  a caveat, no code change.
- Auto-update timer / registry flow (the server plan has an opt-in; revisit on request — re-running the script
  is the update in v1).
- Non-Linux targets (the container host is Linux, like every other flow).
- Sharing helpers with `deploy-container.sh` (server plan, still open): this plan follows its documented
  conventions; extracting a shared probe/transfer lib is a follow-up if both land.

## Acceptance Criteria

- [ ] The client image contains `iptables` (`docker run idnet:latest iptables --version` works) and carries the
      `org.opencontainers.image.version` label; the `node` profile flow is unchanged (`dotnet build -c Release &&
      dotnet test -c Release` green — no C# changes; `docker/entrypoint-node.sh` passes shellcheck).
- [ ] `scripts/deploy-desktop-container.sh <host> --config FILE` installs end to end: engine detected/installed,
      stamped image transferred, unit starts the container with `--network host --device /dev/net/tun
      --cap-add NET_ADMIN`, and the container reaches `state: connected` (verified via the web UI `/api/state`
      with the pinned token through an `ssh -L` tunnel).
- [ ] With `--full-tunnel`, the **host's** traffic (a process outside any container) routes through the mesh:
      `ip route show table 200` on the host shows `default dev idnetX`, and an egress probe from the host
      confirms the mesh exit path.
- [ ] With an active server DNS policy, the `IDNET_DNS` iptables chain exists on the **host** (the client image
      now has `iptables`); on teardown it is removed (log: "system dns redirect … remove", no "could not").
- [ ] Client state survives container removal: `docker rm -f idnet-desktop` + restart → profiles intact (host
      dir bind at `/var/lib/idnet-desktop`).
- [ ] `--web-token` (or the script-generated one) is pinned in a 0600 env file and survives updates; the web UI
      answers on the host's `127.0.0.1:<port>` only.
- [ ] Re-running the script with a newer stamp updates in place (transfer only on stamp change, env tag bump,
      `systemctl restart idnet-desktop`); `--remove` uninstalls unit + container + staging, and with
      `--purge-data` also the state dir, config file and images; host routing/DNS state is clean afterwards.
- [ ] `--exit-node` variant: `net.ipv4.ip_forward=1` persisted on the host, the `IDNET`/`IDFWD` iptables chains
      exist, another mesh member can use this node as its exit.
- [ ] shellcheck passes on the new script; `--dry-run` prints the full command plan without touching anything.

## Approach

### Deployment model

Mirrors the server plan, client-side specifics:

- **Image transfer, not a registry**: build `idnet:<stamp>` + `idnet:latest` here (the target's arch, the
  `BUILD_VERSION` convention from `scripts/build.sh`), then `docker save | gzip | ssh … docker load`.
- **One systemd unit drives the container** (`/etc/systemd/system/idnet-desktop.service`, generated per
  install; the same unit name as the binary flow — mutually exclusive on one host, uniform
  `systemctl status idnet-desktop`):

  ```ini
  [Unit]
  Description=idnet desktop client (container, host network)
  After=network-online.target docker.service
  Requires=docker.service

  [Service]
  EnvironmentFile=-/etc/idnet/desktop.env          # IDNET_IMAGE_TAG, IDNET_WEB_TOKEN (0600)
  ExecStart=/usr/bin/docker run --rm --init --name idnet-desktop \
      --network host \
      --device /dev/net/tun \
      --cap-add NET_ADMIN \
      --volume /var/lib/idnet-desktop:/root/.config/idnet \
      --volume /etc/idnet/desktop.json:/etc/idnet/node.json:ro,z \
      ${IDNET_EXIT_SYSCTL} \
      idnet:${IDNET_IMAGE_TAG} ${IDNET_CLIENT_ARGS}
  ExecStopPost=/usr/bin/docker rm -f idnet-desktop
  ExecStopPost=/usr/bin/docker run --rm --network host --device /dev/net/tun --cap-add NET_ADMIN idnet:${IDNET_IMAGE_TAG} cleanup-routing   # only with --full-tunnel
  Restart=always
  RestartSec=3

  [Install]
  WantedBy=multi-user.target
  ```

  - `--rm`: the container is ephemeral — the state is the host directory, not the container or a named volume.
  - `EnvironmentFile` carries the image tag + pinned web token: an **update only rewrites the env file and
    `systemctl restart`s** — no unit edit, no `daemon-reload`. The token is referenced as
    `--web-token ${IDNET_WEB_TOKEN}` in the baked args (systemd env substitution), never in the unit file.
  - `IDNET_EXIT_SYSCTL` = `--sysctl net.ipv4.ip_forward=1` (with host net this sets the **host** sysctl) only
    for the `--exit-node` variant; the script also persists `/etc/sysctl.d/90-idnet.conf` exactly like
    install-service.sh:156-159.
  - `IDNET_CLIENT_ARGS`: with config → `--config /etc/idnet/node.json --web <port> --web-token ${IDNET_WEB_TOKEN}
    [--full-tunnel] [--exit-node]`; without config → the same minus `--config` plus env
    `IDNET_NODE_CONFIG=off` (the entrypoint change above).
  - With-config: the config file is bind-mounted read-only at `/etc/idnet/node.json` and the entrypoint's
    default path picks it up — the entrypoint is otherwise untouched.
  - The script writes `/etc/modules-load.d/idnet.conf` (`tun`) like the binary flow (install-service.sh:208-210).
- **Podman**: same unit with the podman binary; must be **rootful** (host net + `NET_ADMIN` + NAT); the unit's
  binary path and `Requires=` adapt to the detected engine (server plan convention).

### Data & secrets (host paths)

| data | where | notes |
|---|---|---|
| client config (device key + network PSK) | `/etc/idnet/desktop.json` (0600, root) | uploaded over ssh stdin, never in argv/logs; read-only mount into the container |
| client state (profiles.json, stats.json, ctl.sock) | `/var/lib/idnet-desktop` → `/root/.config/idnet` | survives `docker rm -f` / reinstall |
| image tag + web token | `/etc/idnet/desktop.env` (0600) | the only file an update rewrites |
| staging (engine scripts, nothing persistent) | `/opt/idnet` | removed by `--remove` |

Deliberately distinct from the server deploy's `/var/lib/idnet` + `/etc/idnet/container.env` so **server and
client containers can coexist on one host** (a VPS that is both the server and a full-tunnel member).

### `scripts/deploy-desktop-container.sh` (new)

Structure follows the probe / `rsh` / dry-run conventions of `deploy-desktop.sh` / `deploy-client-exit.sh` and
the flow of the server plan:

- args: `<host>`, `--config FILE|URL` (optional), `--full-tunnel`, `--exit-node`, `--web-port PORT` (default
  8788), `--web-token CODE` (optional — the script generates + pins one when absent), `--firewall`,
  `--remote-dir DIR` (default `/opt/idnet`), `--port N`, `--ssh-opt OPT` (repeatable), `--update`,
  `--remove [--purge-data]`, `-n/--dry-run`, `-h`
- `--config FILE|URL`: a local file is uploaded to `/etc/idnet/desktop.json`; a **URL is fetched on the
  operator's machine at deploy time** (the one-time link is burned there) and the resulting JSON is what gets
  uploaded — the container always reads a stable host file, so a restart never re-fetches a burned link.
- flow: probe (systemd required; engine detection docker → podman, install docker via apt/dnf when neither is
  present; `/dev/net/tun` present — `modprobe tun` when the node is missing; a non-root ssh user needs
  passwordless sudo, same as the existing flows; if an existing non-container `idnet-desktop` unit is detected,
  print a "replacing the binary install" warning) → build the image here (stamp + `latest`) →
  `save | gzip | ssh load` → host dirs + config upload (stdin) + env file + generated unit (+ sysctl persist
  for exit) → start → **health probe** (TCP on the web port via `bash /dev/tcp` over ssh, the server image's
  no-curl convention, up to ~30 s, then a `journalctl -u idnet-desktop` tail on failure) → final output
  (status / logs / `ssh -L` web command / full-tunnel caveat "internet stays down until an exit node joins" /
  cloud-firewall reminder that the mesh needs **outbound** TCP+UDP to the server).
- `--update`: rebuild; transfer only when the stamp changed; rewrite `IDNET_IMAGE_TAG` in
  `/etc/idnet/desktop.env`; `systemctl restart idnet-desktop`.
- `--remove`: stop/disable the unit, `docker rm -f idnet-desktop`, delete the unit, `/etc/idnet/desktop.env`,
  the sysctl file, the modules-load file and `/opt/idnet`; `--purge-data` additionally removes
  `/var/lib/idnet-desktop`, `/etc/idnet/desktop.json` and the `idnet:<stamp>`/`idnet:latest` images. (It never
  touches the server deploy's paths.)
- secrets: config file and web token travel over ssh stdin only (existing convention); the token is pinned in
  the 0600 env file and printed once at install when generated.

### Image changes

1. `Dockerfile` (client): `apt-get install … iproute2 iptables` (one line; ~1 MB; enables the DNS redirect and
   exit-node NAT in the client image — harmless for the plain `node` profile); `ARG BUILD_VERSION` +
   `LABEL org.opencontainers.image.version=$BUILD_VERSION` on the final stage.
2. `docker/entrypoint-node.sh`: new first case — `IDNET_NODE_CONFIG` set to `off` (or `none`) →
   `exec /app/idnet-desktop "$@"` (no `--config`). All other behavior, including the compose `node` flow,
   unchanged.

### Docs

- `knowledge-base/containerization.md` — "Deployed desktop client (host network)" section: the unit, the host
  paths, the iptables note, update/rollback, removal, podman-rootful note, the mutual exclusion with the
  binary flow, and the caveat that the in-app in-band update is **not** the container update path (it re-execs
  the container binary; the image — and thus the next container start — is untouched until the deploy script
  re-runs).
- `README.md` — the one-command remote container deploy next to the binary client deploy.
- `knowledge-base/deploy-run.md` — the step-by-step container-client variant (config from the server web UI →
  `deploy-desktop-container.sh host --config file --full-tunnel` → `ssh -L` into the web UI).
- `plans/README.md` — Features table row.

## Phases (each independently verifiable; shellcheck on every script, `dotnet build -c Release && dotnet test -c Release` stays green throughout — no C# changes)

1. **Image**: `iptables` + version label in `Dockerfile`; entrypoint `off` mode. Verify: image builds;
   `docker run idnet:latest iptables --version`; a container started with `IDNET_NODE_CONFIG=off --web 8788`
   runs idle with the web UI up; the compose `node` flow still works.
2. **Script — probe + build + transfer**: args/usage, probe (systemd, engine detect + install, `/dev/net/tun`),
   local image build (stamp + latest), `save | gzip | ssh load` on a fresh Ubuntu VM (and an aarch64
   build-arch check).
3. **Script — install**: host dirs, config upload (file + URL-burn variants), env file, generated unit (all
   four shapes: ±config × ±full-tunnel, + exit variant), start, health probe, final output. Verify against a
   live server: state `connected`, web UI through `ssh -L`, state dir in the host dir.
4. **Script — lifecycle**: `--update` round-trip with a bumped stamp (transfer skipped when the stamp is
   equal), `--remove` / `--remove --purge-data`, the `cleanup-routing` `ExecStopPost` after a killed
   full-tunnel run, exit-node sysctl + NAT chains.
5. **Live E2E (Linux VM, full tunnel)**: deploy with `--config --full-tunnel`; from a **host** process (no
   container): `ip route show table 200` shows `default dev idnetX`, egress probe exits through the mesh exit
   node; DNS policy active → `IDNET_DNS` chain on the host, removed on stop; restart the container → profiles
   intact, reconnects.
6. **Docs** + plan registration.

## Risks & Open Questions (decisions made for this plan — adjust before implementing)

1. **Host-net is the only mode for this deploy** (the bridge `node` profile stays for containerized mesh
   nodes). This is what makes "VPN for the host" work at all.
2. **`iptables` in the base client image** (not a separate variant image): small size cost, enables DNS
   redirect + exit-node NAT everywhere the client image runs.
3. **Unit name `idnet-desktop.service` is shared with the binary flow** — mutually exclusive on one host,
   uniform `systemctl` (same decision as the server plan's). The deploy warns when it replaces a binary
   install; the binary deploy script is untouched.
4. **Client paths are namespaced** (`/var/lib/idnet-desktop`, `/etc/idnet/desktop.env`,
   `/etc/idnet/desktop.json`) so the server deploy (`/var/lib/idnet`, `/etc/idnet/container.env`) can coexist
   on the same host.
5. **A join-link URL is burned at deploy time on the operator's machine** (fetched locally, then the JSON is
   uploaded) — the container reads a stable file, so burned-link restart crash-loops are impossible.
6. **In-band in-app self-update is out of scope** (documented caveat only): re-running the deploy script is the
   container update path; no C# change.
7. **Firewall opt-in** (`--firewall`, web port only) — mirrors the binary client deploy; the client needs no
   inbound ports beyond the loopback web UI (mesh traffic is outbound + TUN). Differs from the server
   deploy's default-on by design.
8. **No auto-update timer in v1** — the server plan's opt-in timer/registry is not replicated; re-run is the
   update.
9. **Engine install**: docker is installed via apt/dnf when no engine is present; podman is used only when
   already installed and must be rootful (host net + NET_ADMIN + NAT).
10. **Privilege class**: host-net + `NET_ADMIN` = full control of the host's networking (can remove the host's
    routes/rules). This is the same class the native binary client already holds (`cap_net_admin+ep`), not a
    new one — documented in the final output and the KB section.
11. **iptables backend**: the container's iptables (Debian, nft backend) writes the host's nftables; a host
    running pure iptables-legacy would not see the DNS chain. Standard distro kernels have both; the failure is
    a non-fatal logged warning (same class as bare metal) — noted in the KB, no mitigation in v1.
12. **Full-tunnel host dependency**: with `--full-tunnel` and no exit node in the mesh yet, the host's
    internet is down (the native behavior — "internet stays down until one joins"). The final output prints the
    caveat; the client falls back to split mode only on rule-install failure, not on "no gateway".
