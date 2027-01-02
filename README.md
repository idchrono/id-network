# idnet — Home Lab Network

**idnet** is a self-hosted **Home Lab Network**: one private, encrypted network that ties together everything you run —
home servers, NAS boxes, Raspberry Pis, workstations, laptops and phones — wherever they are. Every device gets a stable
overlay address — an IPv4 in `100.64.0.0/16` plus a unique-local IPv6 — and a name like `nas.default.idnet`, talks to
the others directly (or through the relay when NAT gets in the way), and you manage the whole thing from one small
server you run yourself.

No third-party control plane, no accounts, no subscriptions: the coordination server, the relay and the admin UI are a
single binary on a host you own. Written in C# / .NET 10; clients for Linux, macOS, Windows, Android and
OpenWrt routers.

```
   laptop ─┐                                     ┌─ home-server / NAS
           │    encrypted UDP (direct or relayed) │
   phone ──┼────────────────► server ◄────────────┼─ office-pc
           │         control: TCP/JSON            │
      idnet client                        idnet-server
  (TUN + encrypted sessions)   (directory, NAT traversal, relay, web admin)
```

## What you get

- **One flat private network.** Every member reaches every other member by overlay IP or DNS name — SSH, RDP, SMB,
  web UIs, any TCP or UDP — with no port forwarding on your router.
- **End-to-end encryption.** X25519 + ChaCha20-Poly1305 sessions between devices; the server relays frames it cannot
  read.
- **NAT traversal with relay fallback.** Devices learn their public endpoints from the server and connect directly;
  when no direct path exists, traffic falls back through the server relay automatically. A TCP data-link transport
  covers networks that block UDP.
- **Per-device identity and revocation.** Devices are added in the web admin UI through a one-time join link (QR code
  for phones) and can be revoked individually.
- **Internet exit on a host you choose.** The server hosts a built-in exit: its embedded node always claims the
  gateway role and, once you approve it in the web UI, NATs the mesh's internet traffic out the server — no third
  host needed. Any Linux or macOS member can also opt in (`--exit-node`), so a laptop on hotel Wi-Fi sends its
  traffic through your own host. Review the trust note: an exit — the server included — sees the traffic it NATs.
- **Traffic rules.** One ordered rules table — `app`, `domain` and `ip` rows sending matching traffic to an exit node,
  straight out this device's own connection, or refusing it; first match wins, and the **Default** catches the rest.
- **A router brings the home LAN into the mesh.** The OpenWrt client joins as an ordinary member and full-tunnels the
  router's LAN — the LAN's devices reach the mesh through it, and a FORWARD leak guard holds the line.
- **Client-side DNS.** Every session answers the `<name>.default.idnet` zone from the mesh directory and forwards
  foreign names through this device's own detected DNS servers — system-DNS redirection is armed for the session, so
  the machine's own lookups reach that resolver. Nothing to configure.
- **Operator tooling.** A web dashboard (traffic and host metrics), searchable logs on the server and every client, a
  connectivity doctor, backups, and self-update — clients and the server itself — from the built-in official update
  feed (the project's GitHub Releases, a signed manifest verified against a built-in release key).

## How it works

- **Identity.** Each device has a long-term X25519 keypair minted by the server ("Add device") and handed over exactly
  once through a single-use, 10-minute join link. Its node id is the first 16 bytes of SHA-256(pubkey).
- **Client ↔ server sessions.** Every connection to the server starts with a Noise IK handshake
  (`Noise_IK_25519_ChaChaPoly_SHA256`, Elligator2-hidden ephemerals) that proves the device's key to the server's own
  key (`serverPubHex` in the config). Joining requires an unrevoked device record on the server — there is no shared
  network secret. Control, UDP and data-link traffic are sealed under that device's own session keys, rekeyed every
  5 minutes; anything unauthenticated is dropped without a reply. Spec: [PROTOCOL.md](knowledge-base/core/PROTOCOL.md).
- **Control plane** (device ↔ server): length-prefixed JSON inside the session — registration and the peer directory.
- **Data plane** (device ↔ device): UDP datagrams with a fixed envelope `[magic|type|srcId16|dstId16|body]`; one socket
  multiplexes every peer, and the server opens each frame with the sender's session and re-seals it for the
  destination by its id.
- **Sessions.** An XK-like authenticated key exchange with forward secrecy; transport frames carry an explicit counter
  bound into the AEAD plus a sliding-window replay guard.
- **Exit.** The server's embedded member (`server`) is the built-in exit — it always claims the gateway role and NATs out the server once you approve its device record in Devices. Exits can equally run as explicit opt-in members (`idnet-client-linux --exit-node`, NAT out that host); with no approved gateway, full-tunnel members keep their traffic inside the mesh.

Details: [architecture](knowledge-base/core/architecture.md), [crypto and handshake](knowledge-base/core/crypto-and-handshake.md),
[wire protocol](knowledge-base/core/wire-protocol.md).

## Components

| project | role |
|---|---|
| `src/IdNet.Core` | protocol, crypto, the `MeshNode` engine, coordination server, DNS, OS networking (TUN, routing, NAT, DNS redirection) |
| `src/IdNet.Server` | **`idnet-server`** — coordination + relay, embedded web admin UI, embedded mesh node as the built-in internet exit (effective once approved in Devices), dashboard, backups, self-update from GitHub Releases (Linux, systemd) |
| `src/IdNet.Storage` | SQLite persistence for logs and metrics (server and desktop clients) |
| `src/IdNet.Client.Core` | the OS-neutral client: profiles, tunnel `Engine`, traffic rules, CLI, local web UI; every OS difference sits behind `IClientPlatform` |
| `src/IdNet.Client.Linux` | **`idnet-client-linux`** — `/dev/net/tun`, `ip` policy routing, iptables, per-app routing (cgroup v2), exit-node role |
| `src/IdNet.Client.Mac` | **`idnet-client-mac`** — `utun`, `ifconfig`/`route`, pf (DNS redirect, exit NAT), launchd service |
| `src/IdNet.Client.Windows` | **`idnet-client-win.exe`** — Wintun, IP Helper routing, LocalSystem service |
| `src/IdNet.Client.Droid` | Android app — a WebView shell over the shared client stack (built separately; needs the .NET Android workload) |
| `src/IdNet.Client.OpenWrt` | **`idnet-client-openwrt`** — the OpenWrt 24.10+ router client (arm64, musl): TUN full tunnel for the home LAN, MASQUERADE + FORWARD leak guard, dnsmasq DNS chain, procd/UCI service |
| `packages/ui` | **`@idnet/ui`** — the shared web-UI kit (primitives, design tokens, Storybook stories) behind the server admin and the client SPA |
| `tests/` | ten per-product xUnit test projects — one per product project, shared test infrastructure linked from `tests/Testing/` (unit, contract, golden-vector and in-process end-to-end tests) |
| `tools/IdNet.ReleaseManifest` | build-side signer of the official update feed's `manifest.json` (`.github/workflows/release.yml`) — referenced by its test project only, never shipped |

All binaries are self-contained single files — no .NET install is needed on the target.

## Install

Install or update idnet on Linux, macOS, Windows, a Linux server or OpenWrt with one copyable command per platform —
see [INSTALL.md](INSTALL.md). Prefer a manual download? The
[releases page](https://github.com/idchrono/id-network/releases/latest) carries every stable build (Android APK
included); the script commands follow the latest stable release.

## Quick start

### 1. Build and test

```bash
dotnet build IdNet.slnx -c Release
dotnet test  IdNet.slnx -c Release
./scripts/build.sh     # -> artifacts/: idnet-server, idnet-client-linux, idnet-client-mac, idnet-client-win.exe, idnet-client-openwrt-arm64 (+ idnet-client-android.apk with the toolchain)
```

### 2. Deploy the server

Any Linux host reachable from the internet works — a small VPS is the usual choice. Install the latest stable release
with [INSTALL.md](INSTALL.md)'s server one-liner (installer flags pass through after `sh -s --`):

```bash
curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install-server.sh | sudo sh
# optional default-deny host firewall (run open-firewall.sh on the target over ssh stdin, as root or
# as a user with passwordless sudo — the script elevates each firewall call itself):
ssh root@vps 'sh -s -- --tcp 7443 --udp 7443' < scripts/open-firewall.sh
```

The service runs as root, confined by its unit (only `CAP_NET_ADMIN`, `NoNewPrivileges`, `ProtectSystem=full` with the
binary's directory as the one writable system path). New releases install from the admin web UI's **Server updates**
card on the Maintenance tab — one confirmed press downloads, verifies and swaps the binary, and systemd restarts it;
clients update from GitHub Releases by themselves. A server installed before that runs as `idnet`: re-run the one-liner
once with `sudo sh -s -- --force` plus the flags it was installed with. A local build deploys by hand —
`./scripts/build.sh --release --out release`, copy `release/idnet-server` to the host and run
`sudo ./idnet-server install-service --force` there; re-running `install-service` updates the binary in place and keeps
the data directory, the unit and the token env file.

Open **TCP and UDP 7443** (control and data) in your cloud provider's firewall. The admin UI listens on
`127.0.0.1:8787` by default (the bind is a Web UI setting) — reach it over SSH:

```bash
ssh -L 8787:127.0.0.1:8787 root@vps    # then open http://127.0.0.1:8787/
```

Full guide, including host hardening, backups, updates and publishing client releases:
[deploy and run](knowledge-base/guides/deploy-run.md).

### 3. Add devices

In the admin UI, **Add device** → enter a name. The server mints the device's key and shows a **one-time join link**
with a QR code (single-use, valid 10 minutes — the link is the credential). Then on the device:

| platform | join |
|---|---|
| Android | scan the QR → **Open in idnet app** → Connect (or paste the link in the app's settings) |
| Linux | `sudo idnet-client-linux --config '<link>'` — or open the link and press **Open in idnet app** after `scripts/url-scheme.sh` |
| macOS | `sudo ./idnet-client-mac --config '<link>'` (Apple Silicon; remove the quarantine attribute first) |
| Windows | `idnet-client-win.exe --config "<link>"` from an elevated terminal |
| OpenWrt | on the router's root shell: `idnet-client-openwrt --config '<link>'` — or the [INSTALL.md](INSTALL.md) one-liner with `--join '<link>'` |

Each desktop client runs a local web UI at `http://127.0.0.1:8788/` (token printed at startup) for connection,
traffic rules, devices, logs and diagnostics. To install or update a client (or the server) as a service, use the one
command per platform in [INSTALL.md](INSTALL.md) — it checks the download against the release manifest's SHA-256 and
runs the binary's own installer. The underlying verbs are `idnet-client-linux install-service`,
`idnet-client-mac install-service`, `idnet-client-win.exe install-service` and `idnet-client-openwrt install-service`
(add `--join '<link>'` on a first install); `uninstall-service [--purge-data]` removes it.

**Revoke** in the admin UI disconnects a device and refuses it from then on.

## Web UI development (demo mode)

The two web UIs — the server admin (`src/IdNet.Server/Web/ui`) and the shared client SPA
(`src/IdNet.Client.Core/Web/ui`, embedded in the desktop clients and the Android shell) — are built from one kit,
`packages/ui` (`@idnet/ui`: primitives, design tokens, Storybook stories). Both have a **dev-only fixture backend**, so
any screen can be worked on without a server, a tunnel or a device:

```bash
npm ci                                                                       # once, at the repo root (Node 20+)
npm run dev:demo --workspace @idnet/client-ui -- --port 5201 --strictPort   # → http://localhost:5201/?token=demo
npm run dev:demo --workspace @idnet/server-ui -- --port 5202 --strictPort   # → http://localhost:5202/, sign in with "demo"
```

The demo sets `IDNET_UI_DEMO=1`; the fixture plugin (`demo/plugin.ts` + `demo/fixtures.ts` in each workspace) answers
`/api/*` from deterministic data, and the server demo also serves the public `/join/{token}` + `/status` pages.
Nothing under `demo/` is ever loaded by a build or the test suite. Server states are switchable —
`IDNET_UI_DEMO_DEVICES=none`, `IDNET_UI_DEMO_SECURITY=off|pending|on`, `IDNET_UI_DEMO_LOGS=none`,
`IDNET_UI_DEMO_BACKUPS=none|unavailable|encrypted`, `IDNET_UI_DEMO_BIND=restart|failed`, `IDNET_UI_DEMO_TRUST=env`,
`IDNET_UI_DEMO_TEMP=none`, `IDNET_UI_DEMO_EXIT=on|pending|degraded`, `IDNET_UI_DEMO_TLS=on|off|expired`,
`IDNET_UI_DEMO_SERVERUPDATE=current|available|error|unavailable|updating`; client states via
`IDNET_UI_DEMO_PLATFORM=android9`, `IDNET_UI_DEMO_PROFILES=none`, `IDNET_UI_DEMO_EXITNODE=1|degraded`,
`IDNET_UI_DEMO_AUTOUPDATE=on|off|pinned`, `IDNET_UI_DEMO_LEAKGUARD=on`, `IDNET_UI_DEMO_LOST=guard|plain`,
`IDNET_UI_DEMO_TEMP=none`, `IDNET_UI_DEMO_TRACE=ok|mismatch|unreachable`, `IDNET_UI_DEMO_RESET=ok|leftovers`,
`IDNET_UI_DEMO_BOOT=unavailable`, `IDNET_UI_DEMO_APPROWS=on` — each demo plugin's header comment is the full list.

- **Storybook** — `npm run storybook` (port 6006) is the primitive catalogue: every component has a story, and the page
  composites live in each app's `storybook/` folder (`Server/Composites` renders the six server surfaces from the same
  fixtures).
- **Visual check** — `node scripts/ui-visual-check.mjs` (client) and `node scripts/ui-visual-check-server.mjs` (server)
  capture the screens at 1440 and 390 from the running demo into `.tmp/docs/design/146-control-center/` and
  `.tmp/docs/design/155-server-control-center/` — task scratch under the ignored `.tmp/`, never committed.
- **Bundles** — `scripts/ui-build.sh` regenerates the committed single-file pages
  (`src/IdNet.Server/Web/static/{index,join}.html` and the client's `static/index.html`); it keeps
  `src/IdNet.Server/Web/static/favicon.ico` in place itself.
- **Tests** — `npm run test --workspace @idnet/client-ui` and `npm run test --workspace @idnet/server-ui`.

The UI rules the project holds to: every interface is composed of Storybook primitives, a primitive that does not match
is rewritten rather than wrapped, and styles come from primitives — no page-level stylesheet.

## Using the network

```bash
ssh user@nas.default.idnet      # by name (any connected session resolves the zone)
ping 100.64.0.7                 # or by overlay IP, always
idnet-client-linux peers        # every member's name, IP and status
```

- **Traffic rules** (per machine): one ordered rules table — `app`, `domain` and `ip` rows sending matching traffic to
  an exit node, straight out this device's own connection, or refusing it; first match wins, and the **Default**
  catches everything else. Every connection is a full tunnel. See
  [full tunnel](knowledge-base/features/exit-routing/full-tunnel.md) and
  [routing settings](knowledge-base/features/exit-routing/routing-settings.md).
- **Exit nodes**: gateways carry what the table leaves unmatched — the server's built-in exit once approved in Devices, plus any external `idnet-client-linux --config <link> --exit-node` host you trust. Steer apps or domains to
  a specific one. See [exit-node domain routing](knowledge-base/features/exit-routing/exit-node-domain-routing.md).
- **DNS**: every connected session answers `*.idnet` from the mesh directory and forwards foreign names through this
  device's own detected DNS servers, with system-DNS redirection armed for the session — there is nothing to configure.
  See [client DNS egress](knowledge-base/features/system-dns/client-dns-modes.md).
- **Unconditional peer access**: every member reaches every other member on every port — no per-peer rule layer and no
  port forwarding to configure. See
  [accessing peers](knowledge-base/guides/mesh-access.md).

## Security notes

- Every device has its own server-minted key and can be revoked; there is no shared network secret, so a leaked or
  revoked config exposes only that one device. The server's own key (`server-key.json`) is in every backup — treat
  backups as secret, and serve join links over TLS. Details and residual risks:
  [security and limitations](knowledge-base/core/security-and-limitations.md).
- There are no server-enforced ACLs between members yet — every member can reach every other member on every port (reachability is unconditional).
- An exit node — the server's built-in exit included — sees the plaintext of the internet traffic it NATs; use exits you control, and revoke the server's gateway approval for a coordination-only deployment.
- Hole punching is best-effort — symmetric NATs rely on the relay. The overlay is dual-stack, but the LAN-facing
  halves stay IPv4: the mesh's IPv6 reaches members' overlay addresses, not the LANs behind them.
- The handshake is custom and unit-tested but has not had an external security audit.

Full assessment: [security model and limitations](knowledge-base/core/security-and-limitations.md).

## Documentation

Everything else lives in the [knowledge base](knowledge-base/README.md) — see its [index](knowledge-base/index.md) for
the server, each client platform, traffic rules, DNS, updates, observability and the deployment guides.
