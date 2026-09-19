# idnet — a lightweight self-hosted mesh VPN (Tailscale-alike)

A minimal, dependency-light overlay network that joins several devices into one (or several) private
IPv4 mesh(es) (`100.64.0.0/16` per network), with end-to-end encryption and NAT traversal via a small
self-hosted coordination + relay server, plus an embedded web admin UI and a DNS-by-name zone.
Written in C# / .NET 10 for Linux nodes (plus Android and desktop clients).

```
   laptop ─┐                                   ┌─ home-server
           │   encrypted UDP (direct or relay) │
   phone ──┼──────────────► VPS ◄──────────────┼─ office-pc
           │        control: TCP/JSON          │
        node agent                      coordination server
     (TUN + Noise session)           (registry, whoami, punch hints, relay, web UI)
```

## How it works

- **Identity.** Each node has a long-term X25519 static keypair. Its `NodeId` is the first 16 bytes of SHA-256(pubkey).
  For devices added through the web UI the keypair is **minted by the server** ("Add device") and handed over once in
  the generated config (`nodeKeyHex`); legacy devices use a keypair generated locally on first connect.
- **Control plane** (node ↔ server): length-prefixed JSON over TCP — registration, peer directory updates, hole-punch hints.
  Joining requires the **network's PSK**: the node MACs its identity with it (`Membership`), so only key-holders can enter
  and each join is bound to one identity. For web-UI devices the server additionally checks the record (not revoked,
  pubkey matches) — that is what makes **per-device revocation** possible.
- **Data plane** (node ↔ node): UDP datagrams with a fixed envelope `[magic|type|srcId16|dstId16|body]`. One socket multiplexes all peers, and the server can relay any frame verbatim by `dstId` — no special relay message type.
- **Session setup**: an XK-like authenticated key exchange (`Handshake`) over X25519 + ChaCha20-Poly1305. The initiator already knows the responder's static (from the directory); mutual authentication falls out of a transcript-bound tag requiring both statics, with forward secrecy from ephemerals. Transport frames carry an explicit counter bound into the AEAD plus a 64-frame sliding-window replay guard (`CipherState`).
- **Endpoint discovery & traversal**: each node asks the server "who am I?" (STUN-like) to learn its public UDP endpoint; the server records it and broadcasts reachable addresses so peers connect directly. When no direct path exists, frames fall back through the server relay automatically.

## Layout

| project | role |
|---|---|
| `src/IdNet.Core`   | crypto (Noise-like handshake, AEAD frames), wire framing, identity, TUN (`LinuxTun` + test-only `LoopbackTun`), control DTOs, `CoordinationServer`, `MeshNode` agent engine, `ClientStore` (clients.json) |
| `src/IdNet.Server` | **the server** binary `idnet-server` — coordination+relay, embedded web admin UI (add/revoke clients), multi-network store, optional DNS + exit node. Runs standalone or as a container. |
| `src/IdNet.Desktop`| **the Linux client** binary `idnet-desktop` — one process: profiles + embedded local web UI (token-guarded, 127.0.0.1) + optional tray icon; the same binary runs headless as a service from a single `--config FILE` (the web-UI one-time config, or a legacy config with just server+ports+PSK → local keypair). |
| `src/IdNet.Mac`    | macOS client: utun TUN + local web UI, also a headless launchd service. |
| `src/IdNet.Droid`  | Android client reusing Core as-is (`VpnService`, socket protection, deferred-TUN bootstrap). Outside the solution — needs the android workload; see its README and [knowledge-base/android-client.md](knowledge-base/android-client.md). |

Two container images: `Dockerfile` (client `idnet`, contains `idnet-desktop`) and `Dockerfile.server` (server `idnet-server`, non-root, `/data` volume).

## Build & test

```bash
dotnet build -c Release
dotnet test  -c Release        # handshake/cipher unit tests + in-process two-node end-to-end over UDP/TCP
```

The integration test boots a server and two agents entirely in-process (loopback TUNs, real localhost UDP/TCP) and asserts an encrypted packet is delivered both directly and via forced relay.

## Run — server (VPS with a public IP)

The server is **`idnet-server`** (a separate binary from the client). It needs **no shared PSK up front** — web-UI
clients are minted in its admin UI, and a private PSK is generated for the legacy `default` network if none is supplied.

```bash
# standalone binary (from scripts/build.sh, or: dotnet run --project src/IdNet.Server -c Release --)
idnet-server --web                      # control+data :7443, admin UI http://127.0.0.1:8787/
# opens TCP :7443 (control) and UDP :7443 (data/relay). Open both in the firewall.
# optional: --psk-hex/--psk-file (default network's shared PSK) · --dns / --dns-port (DNS zone) · --exit-node
# prints: web ui : http://127.0.0.1:8787/   admin token: 3f…   (printed once at startup)
```

Or as a container (non-root, data persisted in a volume, web UI mapped to the host's loopback):

```bash
./scripts/container.sh build --server   # -> idnet-server:latest
./scripts/container.sh serve            # add --exit-node for the gateway variant
# admin code: ./scripts/container.sh logs ; add clients in the web UI
```

## Add a client (the web UI)

Open `http://127.0.0.1:8787/` (or SSH-tunnel in) with the printed admin token, pick a network, **"Add device"**:
enter a name (+ optional DNS resolvers, server host, stealth). The server mints the device's X25519 node key, stores
the record in `clients.json`, and shows a **one-time config** (copy / download / QR for Android) carrying `nodeKeyHex`
(the device's private key) + the network PSK + connection params. That file **is the credential** — deliver it over a
private channel and never log it. "Revoke" later disables that exact device and drops its live session.

## Run — node (Linux, needs root or CAP_NET_ADMIN for TUN)

Primary flow — with the config file from the web UI (it carries the key + PSK, so nothing else to distribute):

```bash
sudo idnet-desktop --config office-phone.json --web off
# then just use normal IPs, e.g. ping another member's 100.64.x.y address.
```

The client registers with the server, gets an overlay IP, and runs `ip addr add … dev idnetN`, `ip link set … up`,
`ip route replace 100.64.0.0/16`. Ctrl+C leaves the mesh.

Legacy flow — a local keypair + the shared default-network PSK (old deployments keep working): a config with just
server + ports + the PSK (no `nodeKeyHex`) does the job — the keypair is created locally on first join:

```bash
sudo ./scripts/join-mesh.sh --server vps.example.com   # resolves the PSK, writes a one-off config, runs idnet-desktop
```

Or write that config by hand (same shape, no `nodeKeyHex`) and run `idnet-desktop --config FILE`.

Each member is labelled by its **device name** (config `name`, or hostname for legacy). On join the client prints every already-connected device, and joins/leaves are announced live on the server and all clients:

```
mesh up: idnet0 = 100.64.0.3/16. Ctrl+C to leave.
connected devices (2):
  alice-laptop             100.64.0.1
  bob-pc                   100.64.0.2

[mesh] + carol-phone joined  (100.64.0.4)     # later — on every member's console too
```

## Run — desktop client (Linux desktop or headless service)

**`idnet-desktop`** is the Linux mesh client in one process: profiles, a local web UI and (on a desktop
session) a tray icon. It speaks the same web-UI config files as everything else:

```bash
# interactive: no arguments -> empty profile list; add profiles from a web-UI config file, pick one, Connect
idnet-desktop
# web ui : http://127.0.0.1:8788/?token=<printed at startup>

# or straight from a config (what a service does):
idnet-desktop --config office.json        # imports the profile AND auto-connects; --full-tunnel works too

# headless: no DISPLAY/WAYLAND_DISPLAY -> the tray is skipped automatically; --no-tray forces it off
```

The web UI (bound to **127.0.0.1**, token printed at startup — `--web-token` to pin, `--web off` to disable,
`--web-host` to expose) has: connection card (profile + full-tunnel switch + connect/disconnect), profile manager
(import a web-UI config, rename, delete — identity fields come from the config only), live device list, log tail.
Profiles live in `~/.config/idnet/profiles.json` (mode 600) — a profile is a credential (node key + network PSK).
Needs root or `CAP_NET_ADMIN` (`setcap cap_net_admin+ep artifacts/idnet-desktop`); as a systemd service, root.
Details: [knowledge-base/desktop-client.md](./knowledge-base/desktop-client.md).

## Multiple networks on one server

One server can host **several independent meshes** — each with its own PSK, device list and overlay subnet. The
`default` network is `100.64.0.0/16` (the legacy single-PSK deployment); each created network (via the web UI) gets its
own `/24` in `100.65.0.0/16`:

```
# network    : 'default' — Default  subnet=100.64.0.0/16
# network    : 'work'    — Work     subnet=100.65.1.0/24
```

A client joins the network named in its config (or `--network <id>`). Networks are isolated server-side: peer directory,
join/leave broadcasts, punch hints and relay never cross networks, and one keypair may join one network per server.
Details: [knowledge-base/deploy-run.md](./knowledge-base/deploy-run.md).

## Web management UI

`idnet-server --web` embeds an admin UI — networks CRUD, a **clients table** (name, online/offline/revoked, overlay IP,
version, last seen, created) with **Add device** / **Revoke**, and a live presence feed (SSE):

```bash
idnet-server --web 8787
# web ui    : http://127.0.0.1:8787/   admin token: 3f…   (printed once at startup)
```

Bound to **127.0.0.1 by default**; the printed token guards the API (pin it with `--web-token` or env `IDNET_WEB_TOKEN`).
Exposing it on another interface (`--web-host`) is a deliberate operator choice — the token is the only guard.
API contract: [knowledge-base/web-api-contract.md](./knowledge-base/web-api-contract.md).

## DNS by name

`--dns` (UDP :53, needs root) or `--dns-port PORT` runs an embedded DNS server for the `idnet.` zone —
`<name>.<network>.idnet` resolves to the member's overlay IP. The name is the device name from its config (the web UI's
"Add device"), sanitized to a DNS label; if two devices in one network share a name the later one gets a short node-id
suffix, so both stay resolvable. Offline members are NXDOMAIN (their IP lease may already be reused).

```
$ dig +short @vps.example.com office-phone.work.idnet
100.65.1.4
```

Point a client's resolver at the VPS (system resolver, or `up --dns <vps>` which routes those queries through the tunnel
to an exit node). Foreign names get REFUSED, so a resolver stack that lists the idnet server first simply falls through
to the next nameserver — there is no upstream forwarding.

## Helper scripts (recommended)

`scripts/build.sh`, `run-server.sh`, `join-mesh.sh`, `container.sh`, `install-service.sh` and `deploy-server.sh`
wrap the binaries with build + secret handling:

```bash
# Build standalone, dependency-free binaries (self-contained single-file .NET runtime bundled). Linux only.
./scripts/build.sh                       # -> artifacts/idnet-server + artifacts/idnet-desktop  (+ artifacts/idnet-android.apk if toolchain present)
# pin the version with --version V or $BUILD_VERSION.

# on the VPS — builds, runs the server in the foreground (web UI on):
./scripts/run-server.sh --tcp 7443 --udp 7443

# legacy mesh member (shared PSK flow — copy idnet-psk.hex from the server, or export IDNET_PSK_HEX):
./scripts/join-mesh.sh --server vps.example.com            # uses sudo for the TUN device
```

To run any role as a **systemd service** on Debian/Ubuntu instead of in the foreground, `install-service.sh` installs
the binary and writes/enables a unit (add `-n/--dry-run` to preview; re-running updates in place):

```bash
sudo ./scripts/install-service.sh server                       # idnet-server.service (VPS)
sudo ./scripts/install-service.sh desktop --config /etc/idnet/office.json   # idnet-desktop.service (the mesh client, headless)
# sudo ./scripts/install-service.sh <role> --remove            # stop/disable/remove the unit
```

To install the server **on a remote VPS from your machine** in one step, `deploy-server.sh` does the whole trip over
SSH — no container involved: it builds the standalone binary, syncs it (and the installer) to the target, installs a
systemd unit, uploads a PSK via ssh stdin when you have one (the server itself needs none — clients are added in its
web UI) and starts it:

```bash
./scripts/deploy-server.sh vps                          # ssh alias or user@host
./scripts/deploy-server.sh vps --exit-node --firewall
./scripts/deploy-server.sh vps --remove                 # uninstall (--purge-data to delete the PSK/state too)
```

The published binaries need **no .NET install** on the target; run them directly, e.g. `artifacts/idnet-server --web` or
`artifacts/idnet-desktop --config FILE`. A web-UI client carries its own key + PSK in the config, so nothing else is
distributed. All scripts accept `-h`.

For step-by-step deployment (build → server → web UI → config → join → verify), see
[knowledge-base/deploy-run.md](./knowledge-base/deploy-run.md).

## Run in Docker / Podman

Two images, driven by compose profiles and a wrapper that auto-detects the engine (`$CONTAINER_ENGINE`, else docker,
else podman):

```bash
./scripts/container.sh build                # -> idnet-server:latest + idnet:latest  (--server/--client for one)
./scripts/container.sh serve --tcp 7443 --udp 7443     # VPS server (web UI on host loopback); --exit-node for the gateway
./scripts/container.sh join --server vps.example.com   # LEGACY shared-PSK node (writes a config file); TUN in the container
```

| profile | image | what it does | privileges |
|---|---|---|---|
| `server` | `idnet-server` | coordination + relay + web UI; data in the `/data` volume | none — non-root, publishes TCP/UDP 7443 + web on 127.0.0.1 |
| `exit`   | `idnet-server` | server **and** internet exit gateway | host network, `NET_ADMIN`, `/dev/net/tun`, `ip_forward=1` |
| `node`   | `idnet`        | mesh node = `idnet-desktop` headless from a config file (legacy PSK flow), TUN in the container's netns | `NET_ADMIN`, `/dev/net/tun` |

New clients are **not** `node` containers: you add them in the server's web UI and run `idnet-desktop --config FILE` on
the device (host or its own container). The web UI is published to the **host's loopback only** — reach it there or tunnel in.
Image details, the co-located-server pitfall and podman caveats: [knowledge-base/containerization.md](./knowledge-base/containerization.md).

## Exit node & full tunnel

The simplest setup makes **the server itself** the internet exit — one process does coordination + egress:

```bash
# VPS: coordination server that also advertises as the gateway (root needed; enables forwarding+NAT)
sudo idnet-server --tcp 7443 --udp 7443 --exit-node

# any member: send everything through it (needs root/CAP_NET_ADMIN)
sudo idnet-desktop --config office-phone.json --full-tunnel
```

How it works & caveats:
- The gateway just advertises a flag in the directory; when a full-tunnel member sends traffic to any non-mesh destination, `MeshNode` routes it over that peer's encrypted session. With `--exit-node`, an embedded gateway node (own identity + TUN) registers with its own server and reaches remote members through relay — forwarding + MASQUERADE are enabled automatically at startup (`install-service.sh server --exit-node` also persists them).
- Full tunnel installs policy routing (a default route in table 200 via the TUN, plus an `fwmark` rule so idnet's **own** control/data-plane traffic escapes to the real gateway instead of looping). It never overwrites your main default; teardown runs on Ctrl+C and as a systemd `ExecStopPost`. Recover manually with `idnet-desktop cleanup-routing`.
- The exit node sees the plaintext of tunneled internet traffic (it NATs it) — only trust gateways you control. DNS: `--dns IP` (or the `dns` array in a client config / Android profile) routes those resolvers through the tunnel to the exit node — on Android both split and full tunnel; on Linux you still resolve via the local system resolver unless you route it yourself. Experimental: validated at the app layer, not against every NAT/firewall setup.

### Multiple exit nodes & routing by domain zone

Run more than one exit — e.g. one on a Russian VPS, one on EU/US — and steer traffic per destination:

```bash
# second / third exit nodes: the same client, with --exit-node (each on its own VPS, root/CAP_NET_ADMIN)
sudo idnet-desktop --config gw-ru.json --exit-node
sudo idnet-desktop --config gw-eu.json --exit-node
```

Then, in the **server web UI** (per network, the "Exit routing" card) or `PUT /api/networks/{id}/routing`, set:

- a **default exit** — where everything unmatched goes, and
- ordered **rules** — `zone` (e.g. `ru`) or `domain` (e.g. `mail.example.com`) → an exit; **first match wins**.

Example: zone `ru` → `gw-ru`, default `gw-eu`. Full-tunnel members then route each destination by the domain it
resolves to: the client passively watches the DNS already riding the tunnel (it intercepts nothing), learns
`IP → domain`, and picks the exit a rule assigned to that domain. If the chosen exit is down or missing, traffic
fails over to the default (then to any live exit) from the very next packet. Policy edits are pushed live to
connected devices — no reconnect. With no policy set, the first advertised exit carries everything (the legacy
single-exit behavior). What the observer cannot see (DoH/DoT to :443) simply takes the default exit.

## Security notes & current limitations (MVP)

- **Per-device identity + revocation (web-UI clients).** Devices added in the UI are bound to a server-minted node key;
  "Revoke" refuses that device's (re)registration and drops its live session. The **network PSK** remains the root
  authorization + stealth secret for its network (a leaked PSK still grants join capability for the default network's
  legacy flow and is required for legacy devices), and there are still no ACLs *between* members — every member of a
  network can reach every other. Path forward: Ed25519 device certs signed by the network CA + access rules.
- A node's public endpoint comes from its observed UDP source address; an on-path attacker could try to poison it. Mitigations (not implemented): verify endpoints with a signed echo, or pin via control channel.
- **IPv4 only**; hole-punching is best-effort (simultaneous open) and symmetric-NAT cases rely on relay — no full ICE yet.
- The handshake was designed from first principles for this project; it has unit tests for mutual auth / tamper rejection but has not had an external security audit.

Full assessment: [knowledge-base/security-and-limitations.md](./knowledge-base/security-and-limitations.md).

## Roadmap ideas

Per-device certs & ACLs · endpoint verification via control channel · IPv6 · real hole-punching (port prediction) ·
DERP-style multi-relay with failover · HTTPS web UI + per-device tokens + audit log · cross-platform TUN (macOS/Windows).
