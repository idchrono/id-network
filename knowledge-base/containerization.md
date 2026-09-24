---
type: Guide
title: Containerization (Docker / Podman)
description: Docker and Podman deployment: two images, compose profiles, TUN-in-container semantics, exit-node setup, and the deployed systemd service (server + client over SSH).
tags: [docker, podman, deployment, containers, systemd]
status: stable
generated: { by: agent/llama-cpp-gmk-96/Qwen3.8-27B-UD-Q8_K_XL, at: 2026-09-24T00:00:00Z }
---

# Containerization (Docker / Podman)

The server is **container-only** — this is its only supported deployment form (the standalone server binary and its
deploy scripts were removed). idnet ships **two images** — `Dockerfile` (the client `idnet`, contains
`idnet-desktop`) and `Dockerfile.server` (the server `idnet-server`) — published to Docker Hub as
`idchrono/idnet` and `idchrono/idnet-server`. A `compose.yaml` lets the server and mesh nodes run in containers
with **either Docker or Podman** (same compose file). The wrapper `scripts/container.sh` auto-detects the engine;
pass `--push` to `build` to push stamped images to the Hub. The server needs **no shared secret** to admit clients: they are added in its web UI (each
gets a server-minted node key); the `node` profile joins from the device's **one-time join link** (or a config file) —
the link carries the node key + network PSK — and only the exit gateway mounts the default network's PSK (it registers
into that network).

## Images

**`idnet-server`** (`Dockerfile.server`, from `mcr.microsoft.com/dotnet/aspnet` — the server embeds the ASP.NET Core
web UI). Published to Docker Hub as `idchrono/idnet-server`; `scripts/container.sh build --push` pushes it, and the
deployed service (`scripts/deploy-container.sh`, below) builds + transfers it via `docker save | ssh load` (no
registry needed):
- **non-root** (`app`, uid 1654) — the plain server binds 7443/8787 (>1024) and writes `/data`, so no host privileges
  are implied.
- Data in a **`/data` volume** (`networks.json`, `clients.json`); `VOLUME /data`.
- Defaults via env (flags still win): `IDNET_DATA_DIR=/data`, `IDNET_WEB=1`. The web UI's bind address is fixed by
  the server — **127.0.0.1**, plus the exit gateway's **overlay IP** with `--exit-node` (mesh members only) — and
  is not configurable (`--web-host` / `IDNET_WEB_HOST` are gone). Both compose server profiles run host-networked,
  so that address is a host address: loopback for `server`, loopback + the overlay IP on the gateway TUN for `exit`.
- **Server address** (stamped into new client configs and join links, plan auto-server-address): auto-detected —
  both compose server profiles run host-networked, so the http echo and the observed client UDP source both see
  the real WAN IP; pin the address with `IDNET_PUBLIC_IP` when auto-detection cannot work (CGNAT, no egress).
- **Healthcheck**: TCP probe of `127.0.0.1:7443` (`bash /dev/tcp`), no extra tooling.
- `iproute2`/`iptables`/`procps` are installed only for the `--exit-node` variant (embedded gateway TUN + NAT); harmless
  otherwise.

**`idnet`** (`Dockerfile`, from `mcr.microsoft.com/dotnet/runtime`). Published to Docker Hub as `idchrono/idnet`: the `idnet-desktop` binary run headless, joined
via the entrypoint (`docker/entrypoint-node.sh`). `IDNET_NODE_CONFIG` is either a **one-time join link URL** (fetched
at startup — which burns the link; the deployed-client deploy instead fetches it on the operator's machine at deploy
time and uploads the resulting JSON, so a restart never re-fetches) or a container config-file path (default
`/etc/idnet/node.json`, the file compose mounts). `IDNET_NODE_CONFIG=off` starts `idnet-desktop` **without**
`--config` — a web-UI-driven, not-yet-joined instance (the deployed client's no-config mode). The entrypoint also
passes `cleanup-routing` straight to `idnet-desktop` (the deployed client's `ExecStopPost` crash recovery) and
execs any other unrecognized argument (`docker run idnet iptables …`) for debug access. Runs as **root inside the
container** because TUN creation and `ip`
calls need `CAP_NET_ADMIN`, which is granted per-container (compose), so no host privileges are implied. `iproute2`
+ `iptables` in the image (DNS redirect, exit-node NAT — they shell out to it; on a pure iptables-legacy host the
nft chains would be invisible, logged as a non-fatal warning).

Secrets are **never baked into an image**: `.dockerignore` excludes `idnet-psk*.hex`/`*.psk`. The exit profile
bind-mounts the default network's PSK read-only at `/etc/idnet/psk.hex`; the `node` profile bind-mounts the host file
named by `IDNET_NODE_CONFIG_FILE` (default `./idnet-node.json`) at `/etc/idnet/node.json`. The version stamp
(`YYYY.MM.DD.HHMMSS`) is passed via `--build-arg BUILD_VERSION`, same convention as `scripts/build.sh`.

## Quick start — wrapper script

```bash
./scripts/container.sh build [--push]                         # -> idnet-server:latest + idnet:latest  (--server/--client for one; --push to Docker Hub)
# VPS: coordination server + web UI (non-root, /data volume):
./scripts/container.sh serve --tcp 7443 --udp 7443            # add --exit-node for the gateway variant
#   admin code: ./scripts/container.sh logs  — then add clients in the web UI (http://127.0.0.1:8787)
# mesh member in a container — from a config file on the host (the join page's "Download config (.json)"):
IDNET_NODE_CONFIG_FILE=./idnet-node.json docker compose --profile node up -d
# …or from the one-time join link when the container can reach the web UI
# (IDNET_NODE_CONFIG='http://<web-ui>/join/AbC…' IDNET_NODE_CONFIG_FILE=/dev/null). On the VPS the web UI is on
# the host's loopback (server profile) or the gateway's overlay IP (exit profile), so a co-located node container
# uses the file flow.
./scripts/container.sh logs        # ps / down also available
```

Engine selection: `$CONTAINER_ENGINE`, else `docker`, else `podman`. Compose invocation falls back through
`<engine> compose` → `${ENGINE}-compose` → `docker-compose`. The plain server profile needs no PSK; only
`--exit-node` does (`IDNET_PSK_HEX` is honored; for the exit gateway it is materialized into the PSK file for the
bind-mount).

The server accepts `--verbose` for diagnostics (append it to a raw `docker run`/compose command): it logs
per-connection and UDP counter lines (`udp: rx=… relayed=… dropped=…`). The client logs event-based `[diag]`
lines (handshakes, reconnects, a per-minute UDP counter) to its ring buffer — visible in the container's stderr
and in its web UI log panel; per-packet send/recv lines are intentionally not logged (they would flood it). That
output is the primary tool for debugging "the node connects but traffic doesn't flow" — see the co-location
pitfall below.

## Compose profiles

Two images, three roles selected by profile:

| profile | image | what it does | privileges |
|---|---|---|---|
| `server` | `idnet-server` | coordination + relay + web UI; data in the `/data` volume | none — non-root; host networking: control/data on the host ports, web UI on the host loopback only |
| `exit`   | `idnet-server` | server **and** internet exit gateway (`--exit-node`) | host network, `NET_ADMIN`, `/dev/net/tun`, `net.ipv4.ip_forward=1`; default-network PSK mounted; web UI on the host loopback + the gateway's overlay IP (mesh-only) |
| `node`   | `idnet`        | mesh node = `idnet-desktop` headless from the web-UI **join link** (or a config file), TUN in the container's netns | `NET_ADMIN`, `/dev/net/tun` |

```bash
docker compose --profile server up -d                       # or: podman-compose …
# node profile — from the one-time join link (no host file needed):
IDNET_NODE_CONFIG='http://<server>:8787/join/AbC…' IDNET_NODE_CONFIG_FILE=/dev/null docker compose --profile node up -d
# …or from a config file on the host (the join page's "Download config (.json)"; default path ./idnet-node.json):
docker compose --profile node up -d
```

Compose variables (all optional except as noted): `IDNET_IMAGE_TAG`, `IDNET_TCP_PORT`/`IDNET_UDP_PORT` (server bind
ports — host networking, no published ports), `IDNET_WEB_PORT` (default 8787; the host-loopback bind port of the web
UI in the `server` profile), `IDNET_WEB_TOKEN` (else a code is generated and printed to the logs), `IDNET_NODE_CONFIG` (the node's one-time **join link URL** or a container config-file path, default
`/etc/idnet/node.json`; `node` profile — a `http://`/`https://` value is fetched inside the container at startup,
which burns the link), `IDNET_NODE_CONFIG_FILE` (host file bind-mounted at `/etc/idnet/node.json` for the file flow,
default `./idnet-node.json`; set it to `/dev/null` when joining from a link so no host file is needed),
`IDNET_PSK_HOST_FILE` (host PSK path, default `./idnet-psk.hex`; exit profile only).

New clients are **not** a profile: add them in the server's web UI and run `idnet-desktop --config FILE|URL` on the
device — either on the host, or in your own container (build `idnet`, mount the config / pass the link,
`--device /dev/net/tun --cap-add NET_ADMIN`). The `node` profile is the containerized form of the same thing.

## How TUN-in-a-container behaves

The node creates its TUN device inside the **container's network namespace**: the mesh interface, the overlay route
(and any full-tunnel policy routing) exist only there and vanish with the container — nothing on the host is touched.
Consequences:

- Only traffic originating in that container goes through the mesh; other processes on the host are unaffected.
- Sibling containers join the same mesh view by sharing the node's namespace:

  ```yaml
  services:
    app:
      network_mode: "service:node"   # shares idnet0 + routes with the node container
  ```

- The peer label shown in the mesh is the config's `name` (the web-UI device name, sent in `Register.Hostname`);
  set `hostname:` on the service for the container's own name.
- Direct peer-to-peer paths work whenever peers can exchange UDP directly; behind docker NAT they typically fall back to
  server relay — which is exactly what the relay exists for.

## Co-located server & node containers: point the node at the host's bridge IP

Both compose server profiles run **host-networked**, so a server on the same host as a node container is reachable at
the host's docker bridge IP (default `172.17.0.1`) — not via a published port (there are none) and not via a service
name (a host-net service is not on the project network). Point the node's config there:

```bash
# node.json's "server" = the host's bridge IP (172.17.0.1 on the default bridge), port 7443:
IDNET_NODE_CONFIG_FILE=./idnet-node.json docker compose --profile node up -d
```

(For a one-time **join link** the container must reach the web UI itself — on a VPS that is the host's loopback,
so a co-located node container uses the file flow above instead.)

Why this works even though it is a "host" address: the server learns each node's data-plane endpoint from the
**observed source address** of its UDP, and container→host traffic is L2-delivered on the bridge **without** NAT — the
server records the node's true container IP, so relay and direct paths work. (The old pitfall — a node reaching a
**host-published** port had its source masqueraded to the bridge gateway, producing a dead recorded endpoint and a
silent data-plane — no longer applies to the documented compose flow, because the server publishes no ports.)

The usual deployment is unaffected: nodes on other machines reach the VPS server by its public IP, and the server
records their public endpoints as intended.

## Exit node in a container

`--exit-node` needs its NAT/forwarding to cover real traffic, so that service runs with `network_mode: host`,
`CAP_NET_ADMIN`, `/dev/net/tun` and **root** (`user: root` — the image default is non-root). The host itself must
have `net.ipv4.ip_forward=1` (e.g. `/etc/sysctl.d/90-idnet.conf`) — container-level sysctls are rejected in the host
network namespace. It registers into the **default network** with that network's PSK (mount it or export
`IDNET_PSK_HEX`). Notes:

- With podman use a **rootful** connection (`sudo podman …`) — rootless network namespaces cannot MASQUERADE the outside
  world.
- Debian's iptables is the nft backend; the host kernel needs `ip_tables`/`iptable_nat` modules (present on standard
  distro kernels). Failures are non-fatal warnings, same as on bare metal.
- Host networking means ports 7443 bind directly on the host — no compose port mapping applies to that profile.

## Deployed as a systemd service (server, over SSH)

`scripts/deploy-container.sh <host>` (plan container-deploy) is the one-SSH install of the deployed server —
the compose profiles above stay the LOCAL flow; the deployed service is a plain `docker run` under one generated
systemd unit, easy to audit:

- **Unit**: `/etc/systemd/system/idnet-server.service` — `docker run --rm --init --name idnet-server`,
  `Restart=always`, `RestartSec=3`, `ExecStopPost=docker rm -f`. The container is ephemeral; the state is the host
  dir **`/var/lib/idnet`** (mounted at `/data`, chown 1654) — `docker rm -f` + restart, a reinstall or an update
  never touches it, and every client keeps working.
- **Env file**: `/etc/idnet/container.env` (0600) carries `IDNET_IMAGE_TAG` (the stamp) + the pinned
  `IDNET_WEB_TOKEN` (and `IDNET_REGISTRY` with `--registry`). The unit reads it via `EnvironmentFile` and systemd
  substitutes the tag/token in `ExecStart` — secrets never appear in the unit file, argv or logs (ssh stdin only).
  A re-deploy without `--web-token` keeps the running container's token, then the env file's.
- **Image transfer, not a registry, is the default**: build locally with the `YYYY.MM.DD.HHMMSS` stamp
  (`$BUILD_VERSION`), `docker save | gzip | ssh docker load`; `:latest` follows the stamp. The transfer is
  idempotent — it runs only when the target's env tag differs or the stamped image is missing there. `--registry
  REG` additionally pushes `REG/idnet-server:<stamp>` + `:latest`.
- **Host setup**: data dir + `chown 1654`; firewall ports opened by default (ufw/firewalld; `--no-firewall` to
  skip — the web port is NEVER opened, loopback only); a legacy binary install (`idnet-server.service` +
  `/usr/local/bin/idnet-server`) is detected and removed. `--exit-node` additionally: `/dev/net/tun` (mknod +
  `/etc/modules-load.d/idnet.conf`), `net.ipv4.ip_forward=1` persisted, the network PSK file (`/etc/idnet/psk.hex`,
  0600, `--psk-file` or generated) and the unit's root/`NET_ADMIN`/host-net shape. The PLAIN server has no PSK file
  at all — it mints its own into `<data>/networks.json` (a 0600 root file would be unreadable to uid 1654).
- **Backups**: the server's in-web-UI feature (schedule/retention, Create now, Download) — archives are
  sha-256-listed tar.gz credential dumps of `/var/lib/idnet` in `<data>/backups/` (0600). Restore:
  `deploy-container.sh <host> --restore FILE` (ssh stdin → `/opt/idnet/idnet-restore`: stop → safety-copy the data
  dir to `/var/lib/idnet.pre-restore-<stamp>` → extract → start; restoring an older backup is supported).
- **Update / rollback**: re-run the script (new stamp) — transfer only when it differs, env tag rewrite, restart.
  Rollback = re-run with the older stamp (the image is still in the local store). `--auto-update` installs
  `/opt/idnet/idnet-update.sh` + a daily randomized `idnet-server-update.timer`: registry pull (when `--registry`)
  or local-store scan → env tag bump → restart → prune to the two newest stamps; any failure keeps the running
  image (reason in the journal).
- **Removal**: `--remove` (unit + container + env file + staging) / `--remove --purge-data` (+ data dir, PSK,
  images).
- **Podman**: the deploy auto-detects the engine (docker → podman → installs docker via apt/dnf/yum); podman needs
  no change for the plain server (non-root). The `--exit-node` variant needs a **rootful** podman (same NAT
  requirement as the compose `exit` profile).

## Deployed client (host network)

`scripts/deploy-client-container.sh <host>` installs the `idnet` client image under
`/etc/systemd/system/idnet-client.service` on the user's own Linux machine — the container form of the binary
`install-service.sh` flow (which stays untouched):

- **Shape**: `docker run --rm --init --name idnet-client --network host --device /dev/net/tun --cap-add NET_ADMIN`
  (+ `--sysctl net.ipv4.ip_forward=1` + `--exit-node` for the exit variant; `ExecStopPost=… cleanup-routing` for
  `--full-tunnel`), `Restart=always`. Host networking means TUN creation, policy routing, the DNS redirect and
  exit-node NAT all act on the **host** exactly like the native binary — the whole host is tunneled, not just the
  container's netns.
- **Host paths** (coexist with the server deploy's): state `/var/lib/idnet-client` → `/root/.config/idnet`
  (profiles/stats/socket); config `/etc/idnet/client.json` (0600, uploaded over ssh stdin from a local file or a
  **join-link URL fetched on the operator's machine at deploy time** — the one-time link is burned there, so a
  container restart never re-fetches it) bind-mounted read-only at `/etc/idnet/node.json`; env file
  `/etc/idnet/client.env` (0600: `IDNET_IMAGE_TAG` + `IDNET_WEB_TOKEN`); web UI on the host's `127.0.0.1:8788`.
  Without a config the unit adds `-e IDNET_NODE_CONFIG=off` (the entrypoint starts `idnet-desktop` without
  `--config` — a web-UI-driven, not-yet-joined instance).
- **Privilege class**: host-net + `NET_ADMIN` = full control of the host's networking (it can remove the host's
  routes/rules) — the same class the native binary client already holds (`cap_net_admin+ep`), not a new one.
- **iptables in the image**: the client image ships `iptables` (nft backend) for the DNS redirect and exit-node
  MASQUERADE, which shell out to it. A host running pure iptables-legacy would not see the nft chains — standard
  distro kernels have both; the failure is a non-fatal logged warning (same class as bare metal).
- **Update / rollback / removal**: same lifecycle as the server deploy (re-run = update; rollback = re-run the
  older stamp; `--remove [--purge-data]` never touches the server deploy's paths). The **in-app in-band
  self-update is not the container update path**: it re-execs the container's binary, and the image is restored on
  the next container start — only the deploy script changes the image.
- **Podman**: rootful for `--exit-node` (NAT); the plain node works rootless when `/dev/net/tun` is accessible
  (same as the compose `node` profile).

## Persistence & lifecycle

| data | where | how it survives |
|---|---|---|
| server data (networks.json, clients.json) | named volume `idnet-data` → `/data` | container recreate/update keeps networks **and** the client records (their configs stay valid) |
| node profiles (`node` profile) | named volume `idnet-node-data` → `/root/.config/idnet` | container recreate/update keeps the profile list (the node key itself lives in the mounted config) |
| gateway identity keypair | named volume `idnet-gateway-data` → `/data/gateway-key.json` | same, for the exit profile |
| default-network PSK | `./idnet-psk.hex` (host) → `/etc/idnet/psk.hex:ro,z` | host file; the `z` label relabels for SELinux so podman works too |

The server image runs as `app` (non-root) by default; only the `exit` profile runs root. On stop, SIGTERM kills the
process without graceful teardown — harmless for the node (the kernel destroys the TUN with its namespace); the server
simply re-registers its members on the next start.

**Server restart.** Live membership and the IP-allocation counter are in memory: when the server comes back, re-registering
nodes re-register automatically. `clients.json`/`networks.json` persist in the volume, so client records and networks
survive — a web-UI client reconnects with the same config, and its (re)registration is admitted from the persisted
record.

## Podman specifics

- `scripts/container.sh` works unchanged (`CONTAINER_ENGINE=podman` to force it); compose goes through `podman-compose`
  or podman's built-in `compose` command.
- SELinux: the PSK bind-mount carries `,z`, so no manual `chcon` is needed; named volumes are labeled automatically.
- Rootless podman and `/dev/net/tun`: access to the tun device from a rootless user session depends on udev permissions
  (`crw-rw-rw-` works out of the box; otherwise run node/exit with `sudo podman`). The plain `server` profile is
  non-root and has no such requirement.
- For systemd-managed containers, quadlet units can wrap the same compose services.

## What was smoke-tested

With Docker on Linux, using `docker run` invocations equivalent to the compose services:

- **Server image** — non-root, data in `/data`, web UI on the published loopback port, admin code in `docker logs`,
  401 without the token, **Add device → 201** with a one-time join link, `clients.json` + `networks.json` persist across a
  container restart, healthcheck `healthy`.
- **Client data plane** — two `idnet` nodes with `--cap-add NET_ADMIN --device /dev/net/tun`: registration, overlay-IP
  assignment, full XK handshake over UDP and encrypted Data frames in both directions (direct path), plus the in-process
  integration tests (`dotnet test`) covering forced-relay delivery.
- **Join link in the container** (plan join-links) — a node started with
  `IDNET_NODE_CONFIG=<join link>` (compose and raw `docker run`) fetches the config in-container, joins the mesh, and
  the link 404s on any second fetch (single-use); the file flow (mount via `IDNET_NODE_CONFIG_FILE`) is unchanged.
- **Server restart** — nodes re-registered on their own and traffic kept flowing (see Persistence & lifecycle).
- **Co-location pitfall** — reproduced and root-caused (see above): nodes reaching the server through a host-published
  port get their endpoints recorded as the host bridge IP; node-to-node data then doesn't flow. Addressing via the shared
  docker network resolves it.

The `exit` profile (host-network NAT) was **not** run in this environment — it mutates host forwarding/iptables state.
