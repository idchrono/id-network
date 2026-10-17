# idnet — a lightweight self-hosted mesh VPN (Tailscale-alike)

A minimal, dependency-light overlay network that joins several devices into one (or several) private
IPv4 mesh(es) (`100.64.0.0/16` per network), with end-to-end encryption and NAT traversal via a small
self-hosted coordination + relay server, plus an embedded web admin UI. DNS is per-client: every client
answers the `<name>.<network>.idnet` zone from its own local resolver, and each machine picks one of two
foreign-name modes — DoH straight out its own connection, or untouched system DNS (the default) — see [DNS](#dns).
Written in C# / .NET 10 for Linux nodes (plus Linux, macOS and Android clients).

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
  The keypair is **minted by the server** ("Add device") and handed over exactly once, through the one-time join link
  (the config behind `…/join/<token>/config` carries `nodeKeyHex`) — there is no local-keypair flow (the removed legacy form).
- **Control plane** (node ↔ server): length-prefixed JSON over TCP — registration, peer directory updates, hole-punch hints.
  Joining requires the **network's PSK**: the node MACs its identity with it, network-bound (`Membership`), so only
  key-holders can enter and each join is bound to one identity in one network. The server also requires the
  **per-client record** for every join (not revoked, pubkey matches, on every network) — that is what makes
  **per-device revocation** possible.
- **Data plane** (node ↔ node): UDP datagrams with a fixed envelope `[magic|type|srcId16|dstId16|body]`. One socket multiplexes all peers, and the server can relay any frame verbatim by `dstId` — no special relay message type.
- **Session setup**: an XK-like authenticated key exchange (`Handshake`) over X25519 + ChaCha20-Poly1305. The initiator already knows the responder's static (from the directory); mutual authentication falls out of a transcript-bound tag requiring both statics, with forward secrecy from ephemerals. Transport frames carry an explicit counter bound into the AEAD plus a 64-frame sliding-window replay guard (`CipherState`).
- **Endpoint discovery & traversal**: each node asks the server "who am I?" (STUN-like) to learn its public UDP endpoint; the server records it and broadcasts reachable addresses so peers connect directly. When no direct path exists, frames fall back through the server relay automatically.

## Layout

| project | role |
|---|---|
| `src/IdNet.Core`   | crypto (Noise-like handshake, AEAD frames), wire framing, identity, TUN (`LinuxTun` + test-only `LoopbackTun`), control DTOs, `CoordinationServer`, `MeshNode` agent engine, `ClientStore` (clients.json) |
| `src/IdNet.Server` | **the server** — coordination+relay, embedded web admin UI (add/revoke clients), multi-network store. The standalone `idnet-server` binary runs as a systemd service (`scripts/install-service-linux.sh server`, or one-SSH via `scripts/deploy-server.sh`). It never joins the mesh — internet exit is a client role. |
| `src/IdNet.Client.Core` | **the client application, OS-neutral** — profiles, the tunnel `Engine`, stats, per-peer access rules, the one-shot CLI and the embedded local web UI + SPA. Everything that differs per OS sits behind one seam, `IClientPlatform`, so the desktop clients cannot drift apart. |
| `src/IdNet.Client.Linux` | **the Linux client** binary `idnet-client-linux` — `IdNet.Client.Core` plus the Linux layer: `/dev/net/tun`, `ip`/iptables routing, exit-node NAT. Every connection is full tunnel (all traffic via the mesh's advertised exit node). `idnet://` deep link + single instance. |
| `src/IdNet.Client.Mac` | **the macOS client** binary `idnet-client-mac` — the same core plus the Darwin layer: a `utun` TUN, `ifconfig`/`route` routing (full tunnel = the /1 default split), the pf DNS redirect + local loopback resolver (two client DNS modes), launchd service mode. No exit-node role (refused with a reason in the UI). See [knowledge-base/clients/macos-client.md](knowledge-base/clients/macos-client.md). |
| `src/IdNet.Client.Droid`  | Android client reusing Core as-is (`VpnService`, socket protection, deferred-TUN bootstrap). Outside the solution — needs the android workload; see its README and [knowledge-base/clients/android-client.md](knowledge-base/clients/android-client.md). |

All of them are self-contained single-file binaries (`scripts/build.sh`; the macOS one cross-compiles for
osx-arm64 from any host) — no .NET install needed on the target.

## Build & test

```bash
dotnet build -c Release
dotnet test  -c Release        # handshake/cipher unit tests + in-process two-node end-to-end over UDP/TCP
```

The integration test boots a server and two agents entirely in-process (loopback TUNs, real localhost UDP/TCP) and asserts an encrypted packet is delivered both directly and via forced relay.

## Run — server (VPS with a public IP)

The server is the standalone **`idnet-server`** binary, installed as a systemd service. The web UI binds 127.0.0.1
loopback only and never a public or mesh interface (admin access from outside goes through `ssh -L`). It needs
**no shared PSK up front** — clients are minted in its admin UI, and a private PSK is generated for the implicit
`default` network if none is supplied. DNS is a client-side choice (see [DNS](#dns)) — the server serves none.

```bash
./scripts/build.sh                        # -> artifacts/idnet-server (+ idnet-client-linux, idnet-client-mac, + Android APK)
sudo ./scripts/install-service-linux.sh server  # systemd unit; control+data :7443, web UI http://127.0.0.1:8787/
# opens TCP :7443 (control) and UDP :7443 (data). Open both in the firewall.
# (--psk-file PATH supplies the default network's PSK; internet exit is a CLIENT role — see below.)
# admin code: journalctl -u idnet-server | grep 'admin code' — then add clients in the web UI
```

Or from any dev machine, one SSH command does build → transfer → unit → firewall: `./scripts/deploy-server.sh vps`
(see [Helper scripts](#helper-scripts-recommended)). Full guide:
[knowledge-base/guides/deploy-run.md](./knowledge-base/guides/deploy-run.md).

## Add a client (the web UI)

Open `http://127.0.0.1:8787/` (or SSH-tunnel in) with the printed admin token, pick a network, **"Add device"**:
enter a name. The device's **server address is auto-detected by the server** (IP-echo
probe, then the observed client UDP source) and shown read-only in the dialog — pin it with `--public-ip` /
`IDNET_PUBLIC_IP` when auto-detection cannot work (CGNAT, no egress). The server mints the device's X25519 node key,
stores the record in `clients.json`, and shows a **one-time join link** — `http://<server>:<web-port>/join/<token>` —
with a **QR code** of it and a live expiry countdown. The link is the credential (it hands over the device's
private key):
128-bit random token, **single-use** (the first import burns it), **valid 10 minutes**, never persisted or logged.
The admin UI never shows the key itself — only the link.

Get a device on:

- **a phone** — scan the QR (camera → browser → join page → **"Open in idnet app"** → profile imported, press Connect),
  or copy the link into the app's **⚙ Settings → Paste**;
- **a Linux desktop** — open the link in a browser and hit "Open in idnet app" (after `scripts/url-scheme.sh`, the
  running instance imports it live), or headless: `idnet-client-linux --config <link>`;
- **a Mac** — `sudo idnet-client-mac --config <link>` (the client fetches the config over HTTP and burns the link), or
  the join page's "Download config (.json)" as the file fallback, then manage it in the client's web UI;
- **headless** — `--config <link>` on either desktop binary; install it as a service with
  `install-service-linux.sh desktop` (systemd) or `install-service-macos.sh` (launchd).

"Revoke" later disables that exact device (and any unspent join link of it). An expired/used link is gone — revoke the
device and add it again. The old raw-config response no longer exists; file/JSON import stays as an offline fallback.

## Run — node (Linux, needs root or CAP_NET_ADMIN for TUN)

Primary flow — from the web UI's one-time join link (it carries the key + PSK, so nothing else to distribute):

```bash
sudo idnet-client-linux --config 'http://vps.example.com:8787/join/AbC…' --web off
# --config takes the link (http/https) or a saved config FILE; the link burns on fetch.
# then just use normal IPs, e.g. ping another member's 100.64.x.y address.
```

The client registers with the server, gets an overlay IP, and runs `ip addr add … dev idnetN`, `ip link set … up`,
`ip route replace 100.64.0.0/16`. Ctrl+C leaves the mesh.

There is no other join flow: the config must carry `nodeKeyHex` + `clientId` + `network` (the removed legacy form —
just server + ports + PSK — is refused by both `ClientConfig.Parse` and the server). Old devices are re-minted through
the web UI (**Add device**) and re-imported from the fresh link.

Each member is labelled by its **device name** (the config's `name`). On join the client prints every already-connected device, and joins/leaves are announced live on the server and all clients:

```
mesh up: idnet0 = 100.64.0.3/16. Ctrl+C to leave.
connected devices (2):
  alice-laptop             100.64.0.1
  bob-pc                   100.64.0.2

[mesh] + carol-phone joined  (100.64.0.4)     # later — on every member's console too
```

## Run — desktop client (Linux desktop or headless service)

**`idnet-client-linux`** is the Linux mesh client in one process: profiles and a local web UI. It speaks the same web-UI config files as everything else:

```bash
# interactive: no arguments -> empty profile list; add profiles from a join link (or a config file), pick one, Connect
idnet-client-linux
# web ui : http://127.0.0.1:8788/?token=<printed at startup>

# or straight from a one-time join link (what a service does) — fetches + burns it, imports, auto-connects:
idnet-client-linux --config 'http://vps.example.com:8787/join/AbC…'   # every connection is full tunnel
# (…or from a saved config FILE: --config office.json)
```

**Deep link + single instance.** Run `scripts/url-scheme.sh` once and the join page's "Open in idnet app" button
(`idnet://join?url=…`) opens the client: a fresh instance imports + connects (like `--config URL`); if an instance is
already running the URL is handed to it over `~/.config/idnet/ctl.sock` and the fresh process exits (the running
instance imports into its profile list — it never yanks a live session; the import shows up in its web UI's log tail).
A second instance without a URL exits with a clear "already running" error instead of a TUN/port clash.

The web UI (bound to **127.0.0.1**, token printed at startup — `--web-token` to pin, `--web off` to disable,
`--web-host` to expose) has: connection card (profile + connect/disconnect; every connection is full tunnel), profile manager
(import a join link or a config file, rename, delete — identity fields come from the config only), live device list,
log tail. Profiles live in `~/.config/idnet/profiles.json` (mode 600) — a profile is a credential (node key + network PSK).
Needs root or `CAP_NET_ADMIN` (`setcap cap_net_admin+ep artifacts/idnet-client-linux`); as a systemd service, root.
Details: [knowledge-base/clients/desktop-client.md](./knowledge-base/clients/desktop-client.md).

## Run — macOS client

**`idnet-client-mac`** is the same client on Darwin: profiles, the local web UI and the same connect flow, with a
`utun` TUN instead of `/dev/net/tun` and `ifconfig`/`route` instead of `ip`. It needs **root** (creating a utun,
editing routes, writing `/etc/resolver`), Apple Silicon (`osx-arm64`), and no toolchain to build — it
cross-compiles from any host.

```bash
./scripts/build.sh                                  # -> artifacts/idnet-client-mac (+ the Linux binaries)
scp artifacts/idnet-client-mac mac:~ && ssh mac
xattr -d com.apple.quarantine ~/idnet-client-mac           # Gatekeeper: the binary is unsigned
sudo ./idnet-client-mac --config 'http://vps.example.com:8787/join/AbC…'   # join link (single-use) or a config FILE
# web ui : http://127.0.0.1:8788/?token=<printed at startup>

# or unattended, as a root launchd LaunchDaemon (RunAtLoad + KeepAlive, logs in /var/log/idnet-client-mac.*.log):
sudo scripts/install-service-macos.sh --config /etc/idnet/office.json
sudo scripts/install-service-macos.sh --remove
```

Same web UI, same API, same profile files (`~/.config/idnet/`, `/var/root/.config/idnet` under launchd) as the
Linux client — it is literally the same code above the OS layer. What macOS does differently, and what it cannot
do, in full: [knowledge-base/clients/macos-client.md](knowledge-base/clients/macos-client.md).

- **Full tunnel** works. macOS has no `fwmark`, so instead of policy routing it installs the classic
  `0.0.0.0/1` + `128.0.0.0/1` pair via the utun plus a host route that keeps the client's own traffic to the
  server on the physical interface. `localSubnets` stay on the LAN as usual.
- **DNS**: in `direct-doh` mode a marker block in `/etc/pf.conf` redirects apps' loopback-bound DNS through the
  client's local resolver (removed on disconnect) — so `*.idnet` resolves system-wide and foreign names go over DoH.
  In the default `system` mode the system's DNS path is untouched and mesh names are reached by overlay IP only.
- **Not available**: `--exit-node` (no iptables MASQUERADE) — it is refused with a reason shown in the web UI's
  state payload (`platform.exitNodeReason`) instead of silently doing nothing.
- **No `idnet://` deep link** (it needs a `.app` bundle) and no menu-bar item — use `--config URL` or the join
  page's "Download config (.json)".

## Multiple networks on one server

One server can host **several independent meshes** — each with its own PSK, device list and overlay subnet. The
`default` network is `100.64.0.0/16` (the implicit base network, undeletable); each
created network (via the web UI) gets its own `/24` in `100.65.0.0/16`:

```
# network    : 'default' — Default  subnet=100.64.0.0/16
# network    : 'work'    — Work     subnet=100.65.1.0/24
```

A client joins the network named in its config. Networks are isolated server-side: peer directory,
join/leave broadcasts, punch hints and relay never cross networks, and one keypair may join one network per server.
Details: [knowledge-base/guides/deploy-run.md](./knowledge-base/guides/deploy-run.md).

## Web management UI

The server runs the admin UI **on by default** — networks CRUD, a **clients table** (name, online/offline/revoked,
overlay IP, version, last seen, created) with **Add device** / **Revoke**, and a live presence feed (SSE):

```bash
journalctl -u idnet-server | grep 'web ui'    # web ui : http://127.0.0.1:8787/   admin token: 3f…   (printed once at startup)
```

Bound to **127.0.0.1 by default**; the printed token guards the API (pin it with `--web-token` or env `IDNET_WEB_TOKEN`).
Exposing it on another interface (`--web-host`) is a deliberate operator choice — the token is the only guard.
API contract: [knowledge-base/server/web-api-contract.md](./knowledge-base/server/web-api-contract.md).

## DNS (two client modes)

There is **no server-side or exit-node DNS**: the coordination server never serves or advertises DNS, and an exit
node is just a NAT gateway. Every client resolves the mesh zone itself and picks — machine-wide on the desktops,
per device on Android — what happens to **foreign** names:

- **The zone.** A connected desktop runs a loopback resolver (`127.0.0.1:15353`) answering
  `<name>.<network>.idnet` from the live peer directory (the name is the device name from its config, sanitized to a
  DNS label; a name collision gets a short node-id suffix so both stay resolvable). Android's direct-doh mode answers
  the same zone on the tunnel fd via its in-tunnel DNS responder.

```
$ dig +short @127.0.0.1 -p 15353 office-pc.work.idnet   # a desktop's zone resolver — one loopback port, every session
100.65.1.4
```

### Client DNS modes (machine-wide)

Every full-tunnel desktop client (Linux, macOS, Windows) picks — once for the whole machine, the same for every
profile — where its **foreign-name** lookups go. `*.idnet` always resolves from the mesh directory through the
client's loopback resolver:

| mode | foreign names | what sees what |
|---|---|---|
| `system` **(default)** | the OS resolvers' own plain :53, as ordinary traffic: through the exit node (NATed out) in full tunnel, direct in LOCAL-default, a LAN resolver stays on the LAN through the bypass | the OS resolver (whoever it is) — idnet observes nothing |
| `direct-doh` | the local resolver → DoH straight out this machine's own connection | the provider sees this machine's IP; the ISP sees TLS to the provider only |

In `direct-doh` the provider host is resolved **once at connect, before the tunnel exists**, then pinned (refreshed
every 30 min over DoH itself) — it is never looked up through the resolver that is waiting on it. There is **no
plain-UDP fallback**: a provider outage is SERVFAIL for foreign names until it recovers (visible as DoH errors on the
Connection card), while zone names and system mode never touch the provider. **Every DoH failure degrades to
`system` for that session** — a provider the pre-resolve could not reach, a resolver that cannot bind, or a
redirection that will not install after its retries — with a loud log line; names keep resolving as ordinary tunnel
traffic and reconnecting retries direct-doh.

Set it in the web UI's **Connection → DNS** card (**DNS for foreign names** + the **DoH provider**: Cloudflare /
Google / AdGuard or any https URL, shown only for direct-doh); it applies on the next connect. It is machine-local
state (`~/.config/idnet/routing.json`, next to the LAN-bypass subnets), not part of a profile: DNS egress shapes every
connection this device makes and has no server-side meaning. In `direct-doh` system DNS is redirected through the
local resolver (Linux IDNETDNS chain, macOS pf anchor, Windows adapter-DNS override — the resolver then sits on
loopback:53). On macOS and Windows direct-doh installs a host route per pinned provider IP — so *all* traffic to that
address (e.g. a browser's own DoH to the same Cloudflare IP) leaves outside the tunnel; Linux escapes per socket
(SO_MARK). Machines that never configured a mode read as `system` — the safe default that touches nothing; an
install from the brief per-profile era (2026-10) keeps its active profile's explicit choice through a one-time
migration into routing.json. Android carries the same two modes per device (⚙ Settings: a "Resolve names over DoH"
checkbox with the provider picker), answered by a DNS responder inside the tunnel (protected DoH sockets, provider
pinned before the VPN comes up). Details:
[knowledge-base/features/system-dns/client-dns-modes.md](knowledge-base/features/system-dns/client-dns-modes.md).

**Compatibility with old builds.** A new client talking to an old server ignores the server's legacy DNS-policy
frames (unknown control-frame types are skipped, never fatal). Old clients against a new server keep resolving names:
the old `gateway`/steering mode gates on a Dns capability the directory no longer carries, the gate fails, and their
:53 flows through the tunnel as ordinary NATed traffic to their resolvers — they only lose the DoH-at-exit they used
to get; the old `tunnel-doh` mode is unaffected (its DoH rides the client's own tunnel). A `routing.json` (or Android
setting) that still stores a removed mode name reads as `system`, and the next save rewrites it; the settings API
rejects the removed names with a 400 (`use direct-doh or system`).

## Helper scripts (recommended)

```bash
# Build the standalone binaries (self-contained single-file, no .NET needed on target):
./scripts/build.sh                       # -> artifacts/idnet-server + idnet-client-linux + idnet-client-mac  (+ idnet-android.apk if toolchain present)
# pin the version with --version V or $BUILD_VERSION.

# Server on the VPS — one SSH command: build here, rsync over, install the systemd unit there:
./scripts/deploy-server.sh vps           # add --exit-node for the gateway variant; --firewall to open the ports
```

To run either role as a **systemd service** locally (Debian/Ubuntu) instead of in the foreground, `install-service-linux.sh`
installs the binary and writes/enables a unit (add `-n/--dry-run` to preview; re-running updates in place):

```bash
sudo ./scripts/install-service-linux.sh server                              # idnet-server.service (coordination + relay + web UI)
sudo ./scripts/install-service-linux.sh desktop --config /etc/idnet/office.json   # idnet-client-linux.service (the mesh client, headless)
# sudo ./scripts/install-service-linux.sh <role> --remove                   # stop/disable/remove the unit
# on macOS: sudo ./scripts/install-service-macos.sh --config FILE|URL  # network.idnet.mac LaunchDaemon (--remove to undo)
```

The published binaries need **no .NET install** on the target; run them directly, e.g.
`artifacts/idnet-client-linux --config FILE|URL`. A web-UI client carries its own key + PSK in the config, so nothing else
is distributed. All scripts accept `-h`.

For step-by-step deployment (build → server → web UI → join → verify), see
[knowledge-base/guides/deploy-run.md](./knowledge-base/guides/deploy-run.md).

## Exit node & full tunnel

Internet exit is a **client** role: any host you trust runs the Linux client with `--exit-node` and advertises itself as the mesh's gateway (the coordination server never joins the mesh):

```bash
# egress VPS: an exit-role client (runs root, /dev/net/tun, ip_forward=1) — from its one-time join link (or a config FILE):
sudo idnet-client-linux --config 'http://vps.example.com:8787/join/AbC…' --exit-node

# any other member sends everything through it by default (needs root/CAP_NET_ADMIN):
sudo idnet-client-linux --config 'http://vps.example.com:8787/join/XyZ…'
```

How it works & caveats:
- The gateway just advertises a flag in the directory; when a full-tunnel member sends traffic to any non-mesh destination, `MeshNode` routes it over that peer's encrypted session. With `--exit-node`, forwarding + MASQUERADE are enabled automatically at startup (`net.ipv4.ip_forward=1` is persisted in `/etc/sysctl.d/90-idnet.conf`).
- Full tunnel installs policy routing (a default route in table 200 via the TUN, plus an `fwmark` rule so idnet's **own** control/data-plane traffic escapes to the real gateway instead of looping). It never overwrites your main default; teardown runs on Ctrl+C and as a systemd `ExecStopPost`. Recover manually with `idnet-client-linux cleanup-routing`.
- The exit node sees the plaintext of tunneled internet traffic (it NATs it) — only trust gateways you control. DNS is
  a client-side choice: the exit node serves no DNS — in the default `system` mode foreign lookups ride the tunnel as
  ordinary traffic and are NATed out like everything else; `direct-doh` resolves them over DoH from the client itself
  ([client DNS modes](#client-dns-modes-machine-wide)). Experimental: validated at the app layer, not against every NAT/firewall setup.

### Multiple exit nodes

Run more than one exit — e.g. one on a Russian VPS, one on EU/US:

```bash
# second / third exit nodes: the same client, with --exit-node (each on its own VPS, root/CAP_NET_ADMIN)
sudo idnet-client-linux --config gw-ru.json --exit-node
sudo idnet-client-linux --config gw-eu.json --exit-node
```

Unmatched full-tunnel traffic goes through the **first advertised gateway** in the directory
(`MeshNode.PickExitPeer`); clients can steer specific domains to other exits with per-domain routing rules
(`idnet-client-linux exit-rules`, or the web UI) and pick a preferred exit at runtime. Extra exits show up
in the client UIs' device list (badged `exit`) but carry no traffic while another gateway is first for unmatched traffic.

## Accessing mesh peers (SSH / RDP / any TCP or UDP)

Members of a network reach each other directly — flat L3, no port forwarding, nothing to configure. Every member has
an overlay IP and a DNS name `<name>.<network>.idnet` answered by each client's own local resolver from the live peer
directory ([DNS](#dns)) — resolvable system-wide when the client's DNS mode is `direct-doh`; in the default `system`
mode reach peers by overlay IP (a desktop's loopback resolver still answers if you query it directly):

```bash
$ ssh user@office-pc.work.idnet        # from any connected member — split or full tunnel
$ ping office-phone.work.idnet         # …or use the overlay IP directly: 100.65.1.4
```

Where to find a peer's addresses: the desktop web UI lists every peer under **Devices** (name, overlay IP, DNS name,
online status) with copy buttons for the IP / DNS name / SSH command; `idnet-client-linux peers` prints the same table in
a terminal (`--web-token T` or `$IDNET_WEB_TOKEN`, default port 8788); on Android it is the **Peers…** button.

### Per-peer access rules (optional safety layer)

For multi-user meshes, each client can allow/block direct traffic to a peer — optionally restricted to destination
ports:

```bash
idnet-client-linux access-rules add <nodeId> block              # drop ALL direct traffic from this machine to that peer
idnet-client-linux access-rules add <nodeId> allow --ports 22   # …except SSH (a port rule beats the wildcard)
idnet-client-linux access-rules list                            # what is in effect right now
```

Rules live on the **sending** machine (`~/.config/idnet/access-rules.json`, mode 600), apply to direct peer-to-peer
traffic only — full-tunnel exit routing is unaffected — and are enforced silently: a blocked packet simply never
arrives (no ICMP back). A running instance hot-reloads the file within ~150 ms, so CLI edits take effect without a
reconnect. The desktop web UI manages rules under **Devices → Access rules** with a per-peer block/unblock toggle; on
Android each peer row in **Peers…** has one too (rules persist in app storage). Matching: most specific rule wins — an
explicit port range beats a wildcard, and at equal specificity Block beats Allow. No matching rule = allowed, so a
single-user mesh behaves exactly as before this feature. This is defense in depth, not a security boundary — it is the
sender's own policy (details + troubleshooting: [knowledge-base/guides/mesh-access.md](./knowledge-base/guides/mesh-access.md)).

## Security notes & current limitations (MVP)

- **Per-device identity + revocation (all clients).** Every device is bound to a server-minted node key; "Revoke"
  refuses that device's (re)registration and drops its live session. The **network PSK** remains the root
  authorization + stealth secret for its network, but it alone no longer admits a device — every join also needs an
  unrevoked record (the removed legacy unrecorded flow is gone). There are still no server-enforced ACLs *between*
  members — every member of a network can reach every other; per-peer allow/block exists as an optional, sender-side
  safety layer on each client ([Accessing mesh peers](#accessing-mesh-peers-ssh--rdp--any-tcp-or-udp)). Path forward:
  Ed25519 device certs signed by the network CA + server-enforced access rules.
- A node's public endpoint comes from its observed UDP source address; an on-path attacker could try to poison it. Mitigations (not implemented): verify endpoints with a signed echo, or pin via control channel.
- **IPv4 only**; hole-punching is best-effort (simultaneous open) and symmetric-NAT cases rely on relay — no full ICE yet.
- The handshake was designed from first principles for this project; it has unit tests for mutual auth / tamper rejection but has not had an external security audit.

Full assessment: [knowledge-base/core/security-and-limitations.md](./knowledge-base/core/security-and-limitations.md).

## Roadmap ideas

Per-device certs & ACLs · endpoint verification via control channel · IPv6 · real hole-punching (port prediction) ·
DERP-style multi-relay with failover · HTTPS web UI + per-device tokens + audit log · a Windows client (Wintun)
on the shared `IdNet.Client.Core` · exit-node/extended-mode equivalents for macOS.
