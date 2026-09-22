---
type: Guide
title: Containerization (Docker / Podman)
description: Docker and Podman deployment with two images, compose profiles, TUN-in-container semantics, and exit-node setup.
tags: [docker, podman, deployment, containers]
status: stable
generated: { by: agent/qwen3.8, at: 2026-09-23T00:00:00Z }
---

# Containerization (Docker / Podman)

The server is **container-only** — this is its only supported deployment form (the standalone server binary and its
deploy scripts were removed). idnet ships **two images** — `Dockerfile` (the client `idnet`, contains
`idnet-desktop`) and `Dockerfile.server` (the server `idnet-server`) — plus a `compose.yaml`, so the server and mesh
nodes can run in containers with **either Docker or Podman** (same compose file). The wrapper `scripts/container.sh`
auto-detects the engine. The server needs **no shared secret** to admit clients: they are added in its web UI (each
gets a server-minted node key); the `node` profile joins from the device's **one-time join link** (or a config file) —
the link carries the node key + network PSK — and only the exit gateway mounts the default network's PSK (it registers
into that network).

## Images

**`idnet-server`** (`Dockerfile.server`, from `mcr.microsoft.com/dotnet/aspnet` — the server embeds the ASP.NET Core
web UI):
- **non-root** (`app`, uid 1654) — the plain server binds 7443/8787 (>1024) and writes `/data`, so no host privileges
  are implied. The exit-node compose profile overrides to root at runtime.
- Data in a **`/data` volume** (`networks.json`, `clients.json`); `VOLUME /data`.
- Defaults via env (flags still win): `IDNET_DATA_DIR=/data`, `IDNET_WEB=1`. The web **host** is not defaulted in the
  image: the compose `server` (bridge) profile sets `IDNET_WEB_HOST=0.0.0.0` so its published loopback port reaches
  the container, while the `exit` (host-net) profile leaves it unset — the web UI then binds to the exit gateway's
  **overlay IP** (mesh-only; never on the public IP). An empty `IDNET_WEB_HOST` is treated as unset.
- **Server address** (stamped into new client configs and join links, plan auto-server-address): auto-detected — in
  the bridge-networked `server` profile the observed UDP source is the container/bridge IP (filtered as private), so
  the **http echo path** is the one that works; pin the address with `IDNET_PUBLIC_IP` when auto-detection cannot
  work (CGNAT, no egress). The `exit` profile runs host-networked, where both http and observed sources see the
  real WAN IP.
- **Healthcheck**: TCP probe of `127.0.0.1:7443` (`bash /dev/tcp`), no extra tooling.
- `iproute2`/`iptables`/`procps` are installed only for the `--exit-node` variant (embedded gateway TUN + NAT); harmless
  otherwise.

**`idnet`** (`Dockerfile`, from `mcr.microsoft.com/dotnet/runtime`): the `idnet-desktop` binary run headless, joined
via the entrypoint (`docker/entrypoint-node.sh`): `IDNET_NODE_CONFIG` is either a **one-time join link URL** (fetched
inside the container at startup — which burns the link) or a container config-file path (default
`/etc/idnet/node.json`, the file compose mounts). Runs as **root inside the container** because TUN creation and `ip`
calls need `CAP_NET_ADMIN`, which is granted per-container (compose), so no host privileges are implied. `iproute2`
for TUN addressing/routes.

Secrets are **never baked into an image**: `.dockerignore` excludes `idnet-psk*.hex`/`*.psk`. The exit profile
bind-mounts the default network's PSK read-only at `/etc/idnet/psk.hex`; the `node` profile bind-mounts the host file
named by `IDNET_NODE_CONFIG_FILE` (default `./idnet-node.json`) at `/etc/idnet/node.json`. The version stamp
(`YYYY.MM.DD.HHMMSS`) is passed via `--build-arg BUILD_VERSION`, same convention as `scripts/build.sh`.

## Quick start — wrapper script

```bash
./scripts/container.sh build                                  # -> idnet-server:latest + idnet:latest  (--server/--client for one)
# VPS: coordination server + web UI (non-root, /data volume):
./scripts/container.sh serve --tcp 7443 --udp 7443            # add --exit-node for the gateway variant
#   admin code: ./scripts/container.sh logs  — then add clients in the web UI (http://127.0.0.1:8787)
# mesh member in a container — from the one-time join link (no host file needed):
IDNET_NODE_CONFIG='http://<server>:8787/join/AbC…' IDNET_NODE_CONFIG_FILE=/dev/null docker compose --profile node up -d
# …or from a config file on the host (the join page's "Download config (.json)"):
IDNET_NODE_CONFIG_FILE=./idnet-node.json docker compose --profile node up -d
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
| `server` | `idnet-server` | coordination + relay + web UI; data in the `/data` volume | none — non-root; publishes TCP/UDP 7443 and the web port **on the host's loopback only** |
| `exit`   | `idnet-server` | server **and** internet exit gateway (`--exit-node`) | host network, `NET_ADMIN`, `/dev/net/tun`, `net.ipv4.ip_forward=1`; default-network PSK mounted |
| `node`   | `idnet`        | mesh node = `idnet-desktop` headless from the web-UI **join link** (or a config file), TUN in the container's netns | `NET_ADMIN`, `/dev/net/tun` |

```bash
docker compose --profile server up -d                       # or: podman-compose …
# node profile — from the one-time join link (no host file needed):
IDNET_NODE_CONFIG='http://<server>:8787/join/AbC…' IDNET_NODE_CONFIG_FILE=/dev/null docker compose --profile node up -d
# …or from a config file on the host (the join page's "Download config (.json)"; default path ./idnet-node.json):
docker compose --profile node up -d
```

Compose variables (all optional except as noted): `IDNET_IMAGE_TAG`, `IDNET_TCP_PORT`/`IDNET_UDP_PORT` (server
publishing), `IDNET_WEB_PORT` (default 8787, host-side), `IDNET_WEB_TOKEN` (else a code is generated and printed to the
logs), `IDNET_NODE_CONFIG` (the node's one-time **join link URL** or a container config-file path, default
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

## Co-located server & node containers: reach the server by container name

When the server and a node run in containers **on the same host**, the node must reach the server **through the shared
docker network** (server container's IP, or its compose service name) — not through a host-published port. The reason is
docker NAT:

- The server learns each node's data-plane endpoint from the **observed source address** of its UDP (`WhoAmI` probes,
  relayed frames).
- A container talking to a **host** address (e.g. the bridge gateway `172.17.0.1` with a published port) has its source
  rewritten by docker's masquerade rules to the host bridge IP. The server then records the node's endpoint as
  `172.17.0.1:<ephemeral>` — an address where nothing on the host is listening.
- Result: control plane is fine (registration, presence, directory all work), but the node-to-node data plane **never
  flows** — every first handshake frame is aimed at that dead endpoint, and relay can't save it either (the server
  relays to the same recorded endpoint). Symptom: the node's `[diag]` shows repeated
  `udp: handshake to <peer> went unanswered — re-initiating` while the stats heartbeat's rx counter stays flat.

The fix is addressing, not firewalling:

```bash
# same compose project — all services share the project network; "server" is a DNS name.
# The node's config file points at it ("server": "server", container port 7443 — not the host-published one):
IDNET_NODE_CONFIG_FILE=./idnet-node.json docker compose --profile node up -d
# (…or IDNET_NODE_CONFIG='http://server:8787/join/AbC…' IDNET_NODE_CONFIG_FILE=/dev/null for the link)

# or with raw docker, on a shared user-defined network, by the server container's IP:
docker network create idnet
docker run -d --network idnet … idnet-server
docker run -d --network idnet --device /dev/net/tun --cap-add NET_ADMIN -e IDNET_NODE_CONFIG=node.json … \
    idnet --web off                                     # node.json's "server" = the server container's IP
```

A node reaching the server container directly is L2-delivered on the bridge with no host in the path, so the server
records the node's true container IP and direct paths between co-located nodes work. (A pair where at least one node has
a clean directory entry self-heals: its first direct frame teaches the other side the real address from the source
field. A pair where **both** entries are poisoned stays dead — fix the addressing and restart the node containers.)

The usual deployment is unaffected: nodes on other machines reach the VPS server by its public IP, and the server
records their public endpoints as intended.

## Exit node in a container

`--exit-node` needs its NAT/forwarding to cover real traffic, so that service runs with `network_mode: host`,
`CAP_NET_ADMIN`, `/dev/net/tun` and `sysctl net.ipv4.ip_forward=1`. It registers into the **default network** with that
network's PSK (mount it or export `IDNET_PSK_HEX`). Notes:

- With podman use a **rootful** connection (`sudo podman …`) — rootless network namespaces cannot MASQUERADE the outside
  world.
- Debian's iptables is the nft backend; the host kernel needs `ip_tables`/`iptable_nat` modules (present on standard
  distro kernels). Failures are non-fatal warnings, same as on bare metal.
- Host networking means ports 7443 bind directly on the host — no compose port mapping applies to that profile.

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
