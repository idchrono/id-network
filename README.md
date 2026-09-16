# idnet — a lightweight self-hosted mesh VPN (Tailscale-alike)

A minimal, dependency-light overlay network that joins several devices into one (or several) private
IPv4 mesh(es) (`100.64.0.0/16` per network), with end-to-end encryption and NAT traversal via a small
self-hosted coordination + relay server, plus an embedded web admin UI and a DNS-by-name zone.
Written in C# / .NET 10 for Linux nodes.

```
   laptop ─┐                                   ┌─ home-server
           │   encrypted UDP (direct or relay) │
   phone ──┼──────────────► VPS ◄──────────────┼─ office-pc
           │        control: TCP/JSON          │
        node agent                        coordination server
     (TUN + Noise session)            (registry, whoami, punch hints, relay)
```

## How it works

- **Identity.** Each node has a long-term X25519 static keypair. Its `NodeId` is the first 16 bytes of SHA-256(pubkey).
- **Control plane** (node ↔ server): length-prefixed JSON over TCP — registration, peer directory updates, hole-punch hints. Joining requires a shared network PSK: the node MACs its identity with it (`Membership`), so only key-holders can enter and each join is bound to one identity.
- **Data plane** (node ↔ node): UDP datagrams with a fixed envelope `[magic|type|srcId16|dstId16|body]`. One socket multiplexes all peers, and the server can relay any frame verbatim by `dstId` — no special relay message type.
- **Session setup**: an XK-like authenticated key exchange (`Handshake`) over X25519 + ChaCha20-Poly1305. The initiator already knows the responder's static (from the directory); mutual authentication falls out of a transcript-bound tag requiring both statics, with forward secrecy from ephemerals. Transport frames carry an explicit counter bound into the AEAD plus a 64-frame sliding-window replay guard (`CipherState`).
- **Endpoint discovery & traversal**: each node asks the server "who am I?" (STUN-like) to learn its public UDP endpoint; the server records it and broadcasts reachable addresses so peers connect directly. When no direct path exists, frames fall back through the server relay automatically.

## Layout

| project | role |
|---|---|
| `src/IdNet.Core`   | crypto (Noise-like handshake, AEAD frames), wire framing, identity, TUN (`LinuxTun` + test-only `LoopbackTun`), control DTOs, `CoordinationServer`, `MeshNode` agent engine |
| `src/IdNet.Cli`    | single CLI binary for BOTH roles — subcommand selects it: `serve` (coordination+relay server) / `init` / `up` (join the mesh, create TUN). Linux only. |
| `src/IdNet.Droid`  | Android client reusing Core as-is (`VpnService`, socket protection, deferred-TUN bootstrap). Outside the solution — needs the android workload; see its README and [knowledge-base/android-client.md](knowledge-base/android-client.md). |

## Build & test

```bash
dotnet build -c Release
dotnet test  -c Release        # handshake/cipher unit tests + in-process two-node end-to-end over UDP/TCP
```

The integration test boots a server and two agents entirely in-process (loopback TUNs, real localhost UDP/TCP) and asserts an encrypted packet is delivered both directly and via forced relay.

## Run — server (VPS with a public IP)

```bash
# generate a strong shared network secret once:
openssl rand -hex 32 > /etc/idnet-psk.hex

dotnet run --project src/IdNet.Cli -c Release -- \
    serve --tcp 7443 --udp 7443 --psk-file /etc/idnet-psk.hex
# opens TCP :7443 (control) and UDP :7443 (data/relay). Open both in the firewall.
# optional: --networks file.json (multi-network) · --web [PORT] (admin UI) · --dns / --dns-port (DNS zone)
```

## Run — node (Linux, needs root or CAP_NET_ADMIN for TUN)

```bash
export IDNET_PSK_FILE=/etc/idnet-psk.hex      # same secret as the server
dotnet run --project src/IdNet.Cli -c Release -- init                 # create this host's keypair
sudo dotnet run --project src/IdNet.Cli -c Release -- up --server vps.example.com

# then just use normal IPs, e.g. ping another member's 100.64.x.y address.
```

`up` registers with the server, gets an overlay IP, and runs `ip addr add … dev idnetN`, `ip link set … up`, `ip route replace 100.64.0.0/16`. Ctrl+C leaves the mesh.

Each member is labelled by its **device hostname**. On join the client prints every already-connected device, and joins/leaves are announced live on the server and all clients:

```
mesh up: idnet0 = 100.64.0.3/16. Ctrl+C to leave.
connected devices (2):
  alice-laptop             100.64.0.1
  bob-pc                   100.64.0.2

[mesh] + carol-phone joined  (100.64.0.4)     # later — on every member's console too
```

## Multiple networks on one server

One server can host **several independent meshes** — each with its own PSK, device list and overlay subnet. Clients that don't name a network stay on the implicit `default` network (`100.64.0.0/16`, the legacy single-PSK deployment); each created network gets its own `/24` in `100.65.0.0/16`:

```bash
# VPS: --psk is the "default" network's key; the JSON file holds the rest (created via the web UI)
idnet serve --tcp 7443 --udp 7443 --psk-file /etc/idnet/psk.hex --networks /etc/idnet/networks.json
# network    : 'default' — Default  subnet=100.64.0.0/16
# network    : 'work'    — Work     subnet=100.65.1.0/24

# a client picks its network from its config (web-UI generated) or explicitly:
idnet up --server vps.example.com --network work
idnet gen-config --server vps.example.com --network work --name office-phone -o office-phone.json
```

Networks are isolated server-side: peer directory, join/leave broadcasts, punch hints and relay never cross networks, and one keypair may join one network per server. Details: [knowledge-base/deploy-run.md](./knowledge-base/deploy-run.md).

## Web management UI

`serve --web` embeds an admin UI — networks CRUD, live device table, and "Add device" (generates a ready client config with the network's PSK, for download or Android QR):

```bash
idnet serve … --web 8787
# web ui    : http://127.0.0.1:8787/   admin token: 3f…   (printed once at startup)
```

Bound to **127.0.0.1 by default**; the printed token guards the API (pin it with `--web-token` or env `IDNET_WEB_TOKEN`). Exposing it on another interface (`--web-host`) is a deliberate operator choice — the token is the only guard.

## DNS by name

`serve --dns` (UDP :53, needs root) or `serve --dns-port PORT` runs an embedded DNS server for the `idnet.` zone — `<name>.<network>.idnet` resolves to the member's overlay IP. The name is the device name from its config (`gen-config --name` / the web UI's "Add device"), sanitized to a DNS label; if two devices in one network share a name the later one gets a short node-id suffix, so both stay resolvable. Offline members are NXDOMAIN (their IP lease may already be reused).

```
$ dig +short @vps.example.com office-phone.work.idnet
100.65.1.4
```

Point a client's resolver at the VPS (system resolver, or `up --dns <vps>` which routes those queries through the tunnel to an exit node). Foreign names get REFUSED, so a resolver stack that lists the idnet server first simply falls through to the next nameserver — there is no upstream forwarding.

## Helper scripts (recommended)

`scripts/build.sh`, `run-server.sh`, `join-mesh.sh` and `install-service.sh` wrap the CLIs with build + PSK handling:

```bash
# Build ONE standalone, dependency-free binary (self-contained single-file .NET runtime bundled). Linux only.
./scripts/build.sh                       # -> artifacts/idnet   (version stamped inside; YYYY.MM.DD.HHMMSS)
# pin the version with --version V or $BUILD_VERSION.

# on the VPS — builds, auto-generates ./idnet-psk.hex if absent, runs in foreground:
./scripts/run-server.sh --tcp 7443 --udp 7443

# copy idnet-psk.hex from the server to this host (or export IDNET_PSK_HEX), then join:
./scripts/join-mesh.sh --server vps.example.com            # uses sudo for the TUN device
```

To run it as a **systemd service** on Debian/Ubuntu instead of in the foreground, `install-service.sh` installs the binary and writes/enables a unit (add `-n/--dry-run` to preview; re-running updates in place):

```bash
sudo ./scripts/install-service.sh server                       # idnet-server.service (VPS)
sudo ./scripts/install-service.sh client --server vps.example.com   # idnet-node.service (mesh member)
# sudo ./scripts/install-service.sh <role> --remove            # stop/disable/remove the unit
```

The published binary needs **no .NET install** on the target; run it directly with a subcommand, e.g. `artifacts/idnet serve …` or `… up --server HOST`. The client never auto-generates a secret — it must match the mesh. All scripts accept `-h`.

For step-by-step deployment with these standalone artifacts (distribute → PSK → server + firewall → join → verify), see [knowledge-base/deploy-run.md](./knowledge-base/deploy-run.md).

## Run in Docker / Podman

One image for both roles, driven by compose profiles and a wrapper that auto-detects the engine (`$CONTAINER_ENGINE`, else docker, else podman):

```bash
./scripts/container.sh build                              # -> idnet:latest (docker or podman)
./scripts/container.sh serve --tcp 7443 --udp 7443        # VPS; auto-generates ./idnet-psk.hex on first run
# copy the server's idnet-psk.hex to this host (or export IDNET_PSK_HEX), then:
./scripts/container.sh join --server vps.example.com      # TUN lives inside the container
```

The node's mesh interface exists in its container's network namespace — sibling containers share it with `network_mode: "service:node"`. A gateway variant (`serve --exit-node`) runs on host network. One gotcha: when server and node containers share a host, the node must reach the server by container name/IP on the shared docker network (`IDNET_SERVER=server`), not via a host-published port — docker NAT otherwise poisons the endpoint the server records for the node and node-to-node traffic never flows. Image, PSK handling, this pitfall and podman caveats: [knowledge-base/containerization.md](./knowledge-base/containerization.md).

## Exit node & full tunnel

The simplest setup makes **the server itself** the internet exit — one process does coordination + egress:

```bash
# VPS: coordination server that also advertises as the gateway (root needed; enables forwarding+NAT)
sudo idnet serve --tcp 7443 --udp 7443 --psk-file /etc/idnet/psk.hex --exit-node

# any member: send everything through it (needs root/CAP_NET_ADMIN)
sudo idnet up --server vps.example.com --full-tunnel
```

Alternatively a separate member can offer egress with `up --as-gateway` on any host that forwards+NATs.
How it works & caveats:
- The gateway just advertises a flag in the directory; when a full-tunnel member sends traffic to any non-mesh destination, `MeshNode` routes it over that peer's encrypted session. With `serve --exit-node`, an embedded gateway node (own identity + TUN) registers with its own server and reaches remote members through relay — forwarding + MASQUERADE are enabled automatically at startup (`install-service.sh server --exit-node` also persists them). A separate `up --as-gateway` host must forward + NAT itself.
- Full tunnel installs policy routing (a default route in table 200 via the TUN, plus an `fwmark` rule so idnet's **own** control/data-plane traffic escapes to the real gateway instead of looping). It never overwrites your main default; teardown runs on Ctrl+C and as a systemd `ExecStopPost`. Recover manually with `idnet cleanup-routing`.
- The exit node sees the plaintext of tunneled internet traffic (it NATs it) — only trust gateways you control. DNS: `--dns IP` (or the `dns` array in a client config / Android profile) routes those resolvers through the tunnel to the exit node — on Android both split and full tunnel; on Linux you still resolve via the local system resolver unless you route it yourself. Experimental: validated at the app layer, not against every NAT/firewall setup.

## Security notes & current limitations (MVP)

- Membership is gated by a shared **PSK**, not per-device certificates — anyone with the PSK can join, and there are no ACLs between members yet. Path forward: Ed25519 device certs signed by the network CA + access rules in the directory.
- A node's public endpoint comes from its observed UDP source address; an on-path attacker could try to poison it. Mitigations (not implemented): verify endpoints with a signed echo, or pin via control channel.
- **IPv4 only**; hole-punching is best-effort (simultaneous open) and symmetric-NAT cases rely on relay — no full ICE yet.
- The handshake was designed from first principles for this project; it has unit tests for mutual auth / tamper rejection but has not had an external security audit.

## Roadmap ideas

Per-device certs & ACLs · IPv6 · real hole-punching (port prediction) · DERP-style multi-relay with failover · config file + systemd service · cross-platform TUN (macOS/Windows).
