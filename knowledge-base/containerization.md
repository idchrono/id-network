# Containerization (Docker / Podman)

idnet ships a `Dockerfile` and a `compose.yaml`, so both roles — coordination server and mesh node — can run in containers with **either Docker or Podman** (same image, same compose file). The wrapper `scripts/container.sh` auto-detects the engine and keeps PSK handling identical to the host scripts.

## Image

Multi-stage build: publish with `dotnet/sdk`, then a slim runtime layer (`mcr.microsoft.com/dotnet/runtime`) containing only `/app/idnet` plus **iproute2** (the CLI shells out to `ip` for TUN addressing/routes) and **iptables + procps** (used only by `serve --exit-node`). Framework-dependent publish — the .NET 10 runtime comes from the base image, so no self-contained blob. The version stamp (`YYYY.MM.DD.HHMMSS`) is passed in via `--build-arg BUILD_VERSION`, same convention as `scripts/build.sh`.

The PSK is **never baked into an image**: `.dockerignore` excludes `idnet-psk*.hex`/`*.psk`, and compose bind-mounts it read-only at `/etc/idnet/psk.hex` (the CLI's `IDNET_PSK_FILE` env var points there by default).

## Quick start — wrapper script

```bash
./scripts/container.sh build                                  # -> idnet:latest  ($IDNET_IMAGE_TAG / --tag)
# VPS: coordination server; first run auto-generates ./idnet-psk.hex (chmod 600), like run-server.sh
./scripts/container.sh serve --tcp 7443 --udp 7443            # add --exit-node for the gateway variant
# mesh member: copy idnet-psk.hex here first (or export IDNET_PSK_HEX); never auto-generated on join
./scripts/container.sh join --server vps.example.com
./scripts/container.sh logs        # ps / down also available
```

Engine selection: `$CONTAINER_ENGINE`, else `docker`, else `podman`. Compose invocation falls back through `<engine> compose` → `${ENGINE}-compose` → `docker-compose`. PSK rules mirror the host scripts exactly (`IDNET_PSK_HEX` wins; a hex env var is materialized into the PSK file for the bind-mount).

Both roles accept `--verbose` for diagnostics on the console (the wrapper doesn't pass it through — for a raw `docker run`/compose override, append `--verbose` to the service command): `serve` logs per-connection and UDP counter lines (`udp: rx=… relayed=… dropped=…`), `up` logs every data-plane frame with the endpoint it was learned on (`udp: recv/send <type> … @ <endpoint>`, `via direct/candidate/relay`). That output is the primary tool for debugging "the node connects but traffic doesn't flow" — see the co-location pitfall below.

## Raw compose — profiles

One image, three roles selected by profile:

| profile | service | what it does | privileges |
|---|---|---|---|
| `server` | `server` | coordination + relay (`serve`) | none — just publishes TCP/UDP 7443 |
| `exit`   | `exit-node-server` | server **and** internet exit gateway (`serve --exit-node`) | host network, `NET_ADMIN`, `/dev/net/tun`, `net.ipv4.ip_forward=1` |
| `node`   | `node` | join the mesh (`up`), TUN inside the container | `NET_ADMIN`, `/dev/net/tun` |

```bash
docker compose --profile server up -d                       # or: podman-compose …
IDNET_SERVER=vps.example.com docker compose --profile node up -d
```

Compose variables (all optional except as noted): `IDNET_PSK_HOST_FILE` (host PSK path, default `./idnet-psk.hex`), `IDNET_TCP_PORT`/`IDNET_UDP_PORT` (server publishing), `IDNET_SERVER` (**required** for the node profile — host of the coordination server), `IDNET_NODE_TCP_PORT`/`IDNET_NODE_UDP_PORT`, `IDNET_IMAGE_TAG`.

## How TUN-in-a-container behaves

The node creates its TUN device inside the **container's network namespace**: the mesh interface, the `100.64.0.0/16` route (and any full-tunnel policy routing) exist only there and vanish with the container — nothing on the host is touched. Consequences:

- Only traffic originating in that container goes through the mesh; other processes on the host are unaffected.
- Sibling containers join the same mesh view by sharing the node's namespace:

  ```yaml
  services:
    app:
      network_mode: "service:node"   # shares idnet0 + routes with the node container
  ```

- The peer label shown in the mesh is the container hostname — by default the container's short id (Docker sets it that way); set `hostname:` on the service to give it a nice name.
- Direct peer-to-peer paths work whenever peers can exchange UDP directly; behind docker NAT they typically fall back to server relay — which is exactly what the relay exists for.

## Co-located server & node containers: reach the server by container name

When the server and a node run in containers **on the same host**, the node must reach the server **through the shared docker network** (server container's IP, or its compose service name) — not through a host-published port. The reason is docker NAT:

- The server learns each node's data-plane endpoint from the **observed source address** of its UDP (`WhoAmI` probes, relayed frames).
- A container talking to a **host** address (e.g. the bridge gateway `172.17.0.1` with a published port) has its source rewritten by docker's masquerade rules to the host bridge IP. The server then records the node's endpoint as `172.17.0.1:<ephemeral>` — an address where nothing on the host is listening.
- Result: control plane is fine (registration, presence, directory all work), but the node-to-node data plane **never flows** — every first handshake frame is aimed at that dead endpoint, and relay can't save it either (the server relays to the same recorded endpoint). Symptom with `--verbose`: `udp: send HsInit to <peer> via candidate 172.17.0.1:<port>`.

The fix is addressing, not firewalling:

```bash
# same compose project — all services share the project network; "server" is a DNS name:
IDNET_SERVER=server docker compose --profile node up -d        # note: container port 7443, not the host-published one

# or with raw docker, on a shared user-defined network, by the server container's IP:
docker network create idnet
docker run -d --network idnet … idnet serve --tcp 7443 --udp 7443
docker run -d --network idnet --device /dev/net/tun --cap-add NET_ADMIN … \
    idnet up --server <server-container-ip> --tcp-port 7443 --udp-port 7443
```

A node reaching the server container directly is L2-delivered on the bridge with no host in the path, so the server records the node's true container IP and direct paths between co-located nodes work. (A pair where at least one node has a clean directory entry self-heals: its first direct frame teaches the other side the real address from the source field. A pair where **both** entries are poisoned stays dead — fix the addressing and restart the node containers.)

The usual deployment is unaffected: nodes on other machines reach the VPS server by its public IP, and the server records their public endpoints as intended.

## Exit node in a container

`serve --exit-node` needs its NAT/forwarding to cover real traffic, so that service runs with `network_mode: host`, `CAP_NET_ADMIN`, `/dev/net/tun` and `sysctl net.ipv4.ip_forward=1`. Notes:

- With podman use a **rootful** connection (`sudo podman …`) — rootless network namespaces cannot MASQUERADE the outside world.
- Debian's iptables is the nft backend; the host kernel needs `ip_tables`/`iptable_nat` modules (present on standard distro kernels). Failures are non-fatal warnings, same as on bare metal.
- Host networking means ports 7443 bind directly on the host — no compose port mapping applies to that profile.

## Persistence & lifecycle

| data | where | how it survives |
|---|---|---|
| network PSK | `./idnet-psk.hex` (host) → `/etc/idnet/psk.hex:ro,z` | host file; the `z` label relabels for SELinux so podman works too |
| node identity keypair | named volume `idnet-node-data` → `/data/key.json` | container recreate/update keeps mesh identity (and its overlay IP lease history) |
| gateway identity keypair | named volume `idnet-gateway-data` → `/data/gateway-key.json` | same, for the exit-node profile |

The image runs as root but relies only on capabilities granted per-container (`NET_ADMIN` where needed); no privileged containers and no host mounts beyond the PSK. On stop, SIGTERM kills the process without graceful teardown — harmless: the kernel destroys the TUN with its namespace (host-run full-tunnel rules are a non-issue here since they live in that same netns).

**Server restart with `restart: unless-stopped` nodes.** The server's IP allocation counter is in memory: when it comes back, re-registering nodes are handed *new* overlay IPs. The node agent reconnects on its own, and the `up` CLI now detects the reassigned `OverlayIp` and re-applies the kernel wiring (new address added, route replaced, old address kept for stale directories) — verified in containers: after a server-container restart both nodes re-registered within a second, logged `overlay IP reassigned`, and data kept flowing under the new addresses.

## Podman specifics

- `scripts/container.sh` works unchanged (`CONTAINER_ENGINE=podman` to force it); compose goes through `podman-compose` or podman's built-in `compose` command.
- SELinux: the PSK bind-mount carries `,z`, so no manual `chcon` is needed; named volumes are labeled automatically.
- Rootless podman and `/dev/net/tun`: access to the tun device from a rootless user session depends on udev permissions (`crw-rw-rw-` works out of the box; otherwise run node/exit with `sudo podman`). The plain `server` profile has no such requirement.
- For systemd-managed containers, quadlet units can wrap the same compose services (or reuse `install-service.sh` for a host-run binary instead).

## What was smoke-tested

With Docker 29 on Linux, using the compose-equivalent `docker run` invocations (no compose plugin in the test environment, so `compose.yaml` itself was not executed here — its services were reproduced one-to-one):

- **Image build** — multi-stage, both roles, version-stamped.
- **Control plane in containers** — `serve` in one container (published TCP/UDP), two `up` nodes with `--cap-add NET_ADMIN --device /dev/net/tun`: registration, overlay-IP assignment (`mesh up: idnet0 = 100.64.x.y/16`), `route 100.64.0.0/16 dev idnet0` inside each container's netns, live join/leave announcements on every member, hostname labels (container hostname by default — set `hostname:` on the service to name it).
- **Data plane in containers** — with `--verbose` on both sides: full XK handshake over UDP and encrypted Data frames **in both directions** between two node containers on the shared bridge (direct path; the server's `relayed` counter stayed at 0, as expected when the direct path works). A UDP listener attached to a node's netns (`docker run --net=container:<node>`) confirmed packets are injected into the receiving container's stack.
- **Server restart** — restarting the server container: both nodes re-registered on their own, got reassigned overlay IPs, the CLI re-applied the kernel wiring, and traffic kept flowing (see Persistence & lifecycle).
- **Co-location pitfall** — reproduced and root-caused (see above): nodes reaching the server through a host-published port get their endpoints recorded as the host bridge IP; node-to-node data then doesn't flow. Addressing via the shared docker network resolves it.

The data plane is additionally covered by the repo's in-process integration tests (`dotnet test`), including forced-relay delivery. The `exit` profile (host-network NAT) was **not** run in this environment — it mutates host forwarding/iptables state.
