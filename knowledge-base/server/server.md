---
type: Component
title: Coordination server (CoordinationServer)
description: VPS coordination server with registry, IP allocation, registration, UDP + TCP data-link relay, web admin UI (also served on the mesh via an always-on embedded self-node), an always-on embedded exit node (internet egress + mesh DNS), and data-dir backups.
tags: [server, coordination, registry, backups, exit-node]
status: stable
generated: { by: agent/opencode, at: 2026-10-16T10:00:00Z }
---

# Coordination server (`CoordinationServer`)

Runs on the VPS. Its jobs: keep the member directory, hand out overlay IPs, help nodes discover endpoints, relay encrypted frames as a fallback, and (via the host) run the web admin UI. It also runs two **embedded mesh nodes**: the self-node (admin UI on the mesh) and the always-on **exit node** — the mesh's internet exit, which necessarily *decrypts the network's exit traffic* (and only that; see below). Source: `src/IdNet.Core/Coordination/CoordinationServer.cs`, driven by the **`idnet-server`** binary (`src/IdNet.Server/Program.cs`).

> **Single network (current):** the server hosts **exactly one** network — the implicit `default` (`100.64.0.0/16`, PSK persisted in `<data>/networks.json`). Network create/rename/delete are gone (`INetworkAdmin` deleted; `/api/networks*` answer 404/405), client routes are flat (`/api/clients`, [web-api-contract.md](web-api-contract.md)), and a `Register` naming anything but `default` is refused with `single-network server — re-import a config from the server web ui (network '…' is not hosted)`. An old `networks.json` with created rows still loads: the `default` row's PSK is used and the created rows are ignored with a logged warning (`networks file: ignored N created network row(s) …`) — restored old backups never crash the new build, but clients of a created network must re-import a config from the web UI (their PSK is no longer hosted). Everything below describes this one network's shape.

> **Clients** are managed through the web UI (`--web`) and stored in `<data>/clients.json` (`ClientStore`, `Registry.cs` `IClientAdmin`): each record is a server-minted node key (fingerprint `nodeIdHex` + `pubKeyHex`, no secrets in the file). Registration admits a recorded node only if the record is not revoked, the pubkey matches, and the MAC verifies against **the network's PSK** (the config the UI generated carries that PSK). There is no per-client secret — the node key is the identity, the network PSK is the shared authorization + stealth key (stealth stays a property of the shared PSK: one `StealthBox` per server). **Every** join requires a record: an unrecorded keypair (or a register without a `Network` field — the removed legacy form) is refused everywhere. See [wire-protocol.md](../core/wire-protocol.md) and [web-api-contract.md](web-api-contract.md).

## Lifecycle & ports

```csharp
var store    = new NetworkStore(path /*null = in-memory*/, defaultPsk);
var network  = store.Snapshot();                    // exactly one hosted network: 'default'
var clients  = new ClientStore(clientsPath, network.Psk, tcpPort, udpPort);
var server   = new CoordinationServer(network, tcpPort /*0=ephemeral*/, udpPort, clients.FindByNodeId,
                                      dnsEndpoint: () => exitNode?.NodeIdHex is { } id ? server.GatewayEndpointFor(id) : null);
server.GatewayPresenceChanged += () =>
    server.SendDnsPolicy(dnsEndpoint?.Invoke());    // network-wide push on gateway join/leave (plain event, no network id)
server.Start();                 // binds TCP listener + starts accept loop and UDP relay loop
selfMesh = SelfMeshNode.Launch(...);   // always-on embedded self-node (admin UI on the mesh)
exitNode = EmbeddedExitNode.Launch(...); // always-on embedded exit node — the mesh's internet exit + mesh DNS
// ... server.TcpPort / server.UdpPort expose the actual bound ports ...
await exitNode.DisposeAsync();  // the exit leaves the mesh first (clean PeerLeft), then the rest
await server.DisposeAsync();    // cancels loops, stops listeners
```

The `dnsEndpoint` resolver stamps `Registered.Dns` at (re)registration — the endpoint (gateway overlay IP + port)
is derived through **`GatewayEndpointFor`** keyed on the embedded exit node's id (the ONE derivation shared with
`OnSelectGateway`'s per-client fallback) and exists only while that gateway is registered; `GatewayPresenceChanged`
(a plain event now — there is no network dimension) fires when that state flips so the binary can push a
`DnsPolicy` network-wide. A DNS bind-failure degrade on the exit node re-registers it without the capability, which
resolves the endpoint to null the same way. Details: [web-api-contract.md](web-api-contract.md) and
[deploy-run.md](../guides/deploy-run.md) (DNS section).

**Per-client exit-node preference.** A client may send a `select-gateway` control message with its preferred
exit-node's node id (or null to clear); the server stores it on that member (`Member.PreferredGatewayNodeId`) and
answers **that one client** with a fresh `DnsPolicy` pointing at the chosen gateway's overlay IP — so each full-tunnel
client can route traffic *and* DNS through whichever exit-node it picked, while every other member keeps the
network-wide endpoint. The server stays stateless beyond that single field: no per-client routing happens here (the
server never sees data-plane packets), and an unknown/cleared preference falls back to `dnsEndpoint`. See
[node-agent.md](../core/node-agent.md) for the client side of the switch.

- **TCP** (control + [data-links](#tcp-data-links)): `AcceptLoopAsync` accepts a connection per node and hands it to a fire-and-forget `HandleControlAsync`; a connection whose first frame is a `data-link` hello becomes that node's data-link instead of a control session (same port, no extra listener).
- **UDP** (data/relay + whoami): one `UdpLoopAsync`.
Both default to port `7443` in `idnet-server`; open both protocols in the firewall.
- **TCP** (public downloads, optional): a second Kestrel app (`DownloadsServer`) bound to all interfaces on its own port — `--dl [PORT]` / `IDNET_DL=1` + `IDNET_DL_PORT`, default **8789**, off unless enabled for manual runs. It serves ONLY `/downloads/*` (client artifacts, published from the admin UI through the `/api/downloads` write routes) and is the server's ONE public HTTP surface by design: no admin route can reach it, while the web UI stays loopback-only. The same catalog also feeds each `Registered.Update` self-update announcement (re-read per registration from the mutable `DownloadsState` holder — a publish switches what clients hear without a restart); the Downloads card on the loopback plane reads the catalog and IS the publish/rollback surface. Details: [downloads endpoint](../features/client-updates/downloads-endpoint.md).

## Web UI (generated single-file pages)

The admin SPA (`/`), the join page and the downloads index are **React 19 + TypeScript + Vite single-file builds** —
sources in `src/IdNet.Server/Web/ui/`, generated trio committed into `src/IdNet.Server/Web/static/{index,join,downloads}.html`
(JS+CSS inlined by `vite-plugin-singlefile`) and embedded flat via `EmbeddedUi`. C# no longer substitutes templates:
the join route serves its bytes verbatim after the dead-link 404 check (the page reads its token client-side from
`location.pathname`), and the downloads index is a static shell that renders live `/downloads/manifest.json` in the
browser. **Rebuild**: `scripts/ui-build.sh` (Node.js 20+; builds BOTH the server and the client UI) — dotnet builds never
invoke Node, so commit the regenerated files together with any `Web/ui` change or binaries keep shipping the old UI.

## Embedded self-node (`SelfMeshNode`)

The server **always** joins its own mesh (plan `server-mesh-web-ui`, phase 1 — server-side only; there is no flag to
turn it off). It runs a regular [node-agent](../core/node-agent.md) inside the `idnet-server` process against its own
`CoordinationServer` over loopback, so every peer can reach the admin UI at **`http://<server-overlay-ip>:8787`** —
the same routes and token gate as on loopback ([mesh-access](../guides/mesh-access.md)).

- **Identity.** `<data>/server-node.json` (`SelfNode.cs`, mode 0600) holds the self-node's X25519 node key + client id:
  credential material, its only home on disk. First run mints a device record named `idnet-server` in the **default**
  network through the same `ClientStore.CreateClient` path as any UI-added device (an active name-holder forces one
  retry as `idnet-server-<8hex>`; whichever name wins is persisted, so restarts keep it). The loader never overwrites a
  corrupt file — remove it to re-register.
- **Transport.** Relay-only **tcp data-link over loopback** (`DataTransport.Tcp`; no UDP plane, WhoAmI probing skipped)
  — the self-node adds **no new ports and needs no firewall changes**. Host shape is address + overlay-subnet route only
  (tun `idnetS%d`, distinct from a same-host client's `idnet%d`) — never a default route or DNS.
- **Mesh listener.** Once registered, a second Kestrel host binds the admin surface to the assigned overlay IP
  (`WebServer.StartMeshListener`); status via [`GET /api/server/mesh`](web-api-contract.md#get-apiservermesh--self-node-status-admin).
- **Revocation consequence.** The `idnet-server` record behaves like any other device: revoking it locks mesh admin —
  the self-node's registration is refused, so no overlay IP and no UI from inside the network. Loopback keeps working
  throughout; recovery = re-add the device **and** delete `<data>/server-node.json`, then restart to mint a fresh
  self-identity (the loader never overwrites credential material).
- **Host requirement.** TUN creation needs `CAP_NET_ADMIN` + `/dev/net/tun`; the unit written by
  `scripts/install-service-linux.sh server` grants both (`AmbientCapabilities=`/`CapabilityBoundingSet=CAP_NET_ADMIN`,
  `DeviceAllow=/dev/net/tun rw`). Anything missing (no tun, refused join, 15 s registration timeout) degrades gracefully:
  a `[mesh-ui] self-node unavailable — <reason>` journal line and coordination untouched.

## Embedded exit node (`EmbeddedExitNode`)

The server **always** joins its own mesh a second time, in the **exit role** (plan server-embedded-exit-node — there
is no flag or toggle; the removal of the earlier flag-coupled built-in gateway in `f1a6e45` was deliberately reversed).
A full [node-agent](../core/node-agent.md) (`MeshNode`) runs inside the `idnet-server` process beside the self-node,
registers as device **`exit-node`** with `Register.Gateway=true`, and makes the server host the mesh's internet exit:
full-tunnel members' non-mesh frames ride client → server public socket → relay → loopback data-link → embedded
node → TUN → MASQUERADE → WAN; return traffic re-enters via conntrack.

- **Identity.** `<data>/exit-node-key.json` (mode 0600 atomic write, the `SelfIdentity` pattern) holds the exit
  node's X25519 private key — credential material, inside the data dir so backups carry it. The record is ensured
  through `ClientStore.EnsureClient` (first run mints a device record named `exit-node`; an active name-holder
  forces one suffixed retry like the self-node's, and the winning name is persisted). The loader never overwrites
  a corrupt file; revocation recovery re-runs `EnsureClient` with the persisted keypair (same node id and IP).
- **Transport.** Relay-only **tcp data-link over loopback** (`DataTransport.Tcp`, like the self-node) — its endpoint
  must never be direct-targetable, and loopback candidates are already skipped by peers. No new ports: `:53` rides
  the tunnel. TUN name pattern `idnetE%d` (distinct from a client's `idnet%d` and the self-node's `idnetS%d`).
- **Host shape + NAT.** `GatewayIface` (`src/IdNet.Server/Net/GatewayIface.cs`) applies the exit variant's address +
  overlay-subnet route only — never a default route or DNS — and `ExitNode.SetupNat()` (idempotent `IDNET`/`IDFWD`
  iptables chains, MASQUERADE over `100.64.0.0/10`) runs after the overlay IP is up. An iptables failure is logged,
  not fatal: exit egress is non-functional but the node stays registered (diagnosable). `ip_forward=1` is persisted
  at install time in `/etc/sysctl.d/90-idnet.conf` (`scripts/install-service-linux.sh server`), so a reboot restores
  forwarding; NAT re-applies at every startup.
- **Mesh DNS.** The node serves `GatewayDns` on its overlay IP:53 — `*.idnet` from its directory view, foreign names
  via DoH (default preset, overridable with `--doh-url`/`IDNET_DOH_URL`; a value that is neither is refused at
  startup). A bind failure (port held, permission) **degrades**: the node re-registers without the DNS capability
  (directory `Dns=false`) while keeping exit egress, and the network-wide `DnsPolicy` resolves to null so consumers
  fall back to local DoH.
- **Stealth.** The node holds the network PSK; under a stealth network the relay path opens/re-seals frames for the
  plain-on-loopback gateway, so it receives members' frames either way (pinned by a test: a stealth client reaches
  the embedded exit over the relay).
- **IP reassignment.** The node watches `MeshNode.OverlayIp` (the client Engine's discipline): a (re)registration
  that assigns a new address re-applies the host shape, re-binds `GatewayDns` and re-registers, so the directory
  endpoint stays truthful. Restart re-registration gets the previous overlay IP back (lease persistence seeds the
  allocator).
- **Status.** Read-only via `GET /api/server/mesh`'s `exit` object (`state`: up/starting/disabled, `overlayIp` while
  up, `reason` when disabled) — [web-api-contract.md](web-api-contract.md). No control surface exists.
- **Never fatal.** Every failure path (no `/dev/net/tun`, refused join, registration timeout, NAT failure, `:53`
  bind failure) logs an `[exit-node]` reason and leaves coordination and the self-node running.
- **Revocation consequence.** Revoking the `exit-node` device record evicts the live session and the mesh loses its
  exit until the record is re-added (recovery re-uses the persisted keypair — same node id and IP).
- **Trust note.** Opening full-tunnel frames is the essence of the exit role: the server now decrypts the network's
  **exit** traffic (and sees DNS queries). Peer-to-peer traffic stays end-to-end — the server holds no peer session
  keys, only its own exit-node identity. [security-and-limitations.md](../core/security-and-limitations.md).

External exit nodes keep working alongside the embedded one — `idnet-client-linux --exit-node` on any host is just
another gateway in the directory (see [node-agent.md](../core/node-agent.md#multiple-exit-nodes--selection)); a
deployment that wants a blind server simply doesn't use the embedded exit for full tunnel (the node still exists).

## Registry

In-memory, guarded by `_gate`:

```csharp
Dictionary<string /*nodeIdHex*/, Member> _members;
class Member { string NodeIdHex, PubKeyHex, OverlayIp; TcpClient? ControlConn; IPEndPoint? ObservedUdp;
               byte[]? DataToken /*fresh per registration*/; DataLink? DataLink /*bound tcp data-link*/; }
uint _nextIp;   // monotonic counter into 100.64.0.0/16
```

`ObservedUdp` is each member's public UDP endpoint as seen by the server (from `WhoAmI`, or from the source of any frame it relays). It is what peers use to reach that member directly, and where relayed frames are forwarded. Because it is *observed*, it only works if the server sees the member's real egress address: a node whose traffic is source-rewritten before reaching the server (e.g. NAT or port-forwarding in front of its host) gets a poisoned entry, and both direct path and relay fail for that node until it connects through an unrewritten path.

## Overlay IP allocation

Sequential from a counter, **seeded from persisted assignments** at startup:
```csharp
// On construction: seed _nextIp past any existing lease so new clients never collide
foreach (var (_, ip) in assignedIps?.Invoke() ?? [])
    if (TryParseOverlay(ip, out var n) && n > _nextIp) _nextIp = n;

uint n = ++_nextIp;                       // first assignment → 100.64.0.1
return $"100.64.{(n >> 8) & 0xFF}.{n & 0xFF}";
```
A re-registering member (same `nodeIdHex`) keeps its previously assigned IP (`AddMemberLocked` only runs for new ids). Freed IPs are **not** recycled in this MVP — the counter is monotonic.

### Static IP lease persistence

After allocating an IP at registration, the server calls `_persistAssignedIp(nodeIdHex, ip)` (wired to `ClientStore.SetAssignedIp`) so the assignment survives restarts and long disconnections. At startup, `assignedIps` (wired to `ClientStore.GetAssignedIps`) seeds the allocator past existing leases. The persistence lives in `<data>/clients.json` alongside the client records.

## Registration flow

1. Node sends `Register{NodeIdHex, PubKeyHex, Hostname, AuthMac, Network}` over TCP (the control stream may be plain or stealth-box sealed under the network's key — the server sniffs the first frame and follows the client's mode).
2. `netId = Network` (REQUIRED — a register without it is refused: `registration without a network is not supported (legacy client) — import a fresh config from the server web ui`). The server then pins the network: **anything other than `default`** is refused (`single-network server — re-import a config from the server web ui (network '…' is not hosted)`). Membership resolution:
   - **Recorded client** (a `clientLookup(NodeIdHex)` record exists — wired from `ClientStore.FindByNodeId`): admit only if the record is **not revoked** (`client revoked (c-…)`), the **pubkey matches** (`key mismatch for client c-…`), and the MAC verifies against **the network's PSK** (`VerifyNetworkMac(net.Psk, …)`; the generated config carries exactly that PSK).
   - **Unrecorded**: reject `unknown client for network 'default' — add it via the web ui`. The legacy unrecorded shared-PSK path is removed.
   Any failure ⇒ a `RegisterRejected{Reason}` is sent and the connection closed (never a silent hang).
3. Create-or-reuse the `Member`, bind its live `ControlConn`.
4. Reply `Registered{AssignedIp, Peers[], …, DataToken}` — a snapshot of everyone *except* the newcomer, plus a fresh 32-byte data-link token (hex) that replaces the previous registration's (omitted when data-links are disabled — see [TCP data-links](#tcp-data-links)).
5. Broadcast `PeerJoined` to all other members so their directories stay fresh.

On TCP disconnect (`HandleControlAsync` finally), the member is removed and `PeerLeft` is broadcast. **Revoke** (web UI) marks the record revoked, evicts the live session the same way (`EvictMember`), and makes the next (re)registration hit step 2's revoked branch — the config stops working.

## Backups (data-dir snapshot, web-UI managed)

`idnet-server` wires a **`BackupService`** (`src/IdNet.Server/Backup/BackupService.cs`) over the data dir. A backup is a
single **tar.gz snapshot** of the whole credential-bearing data dir — `networks.json` (incl. the `default` network's
PSK), `clients.json`, the embedded nodes' key files (`server-node.json`, `exit-node-key.json`), and the `backups.json`
manifest —
**minus the backup directory itself** (so a snapshot never nests its predecessors). It is a **full credential
dump**: restoring it is restoring the entire server's identity, so the download is Bearer-gated and served
`no-store`. The tar is written by the dependency-free **`TarGz`** writer (`src/IdNet.Server/Backup/TarGz.cs`, ustar
records, deterministic member order, no external `tar` binary).

The **web UI is the only control surface** (there is no CLI backup command): configure (enabled / interval in
hours 1–8760 / retention 1–100 / optional target dir), **Create now**, and download/delete archives. Endpoints
(`GET/PATCH /api/backups[/config]`, `POST /api/backups`, `GET/DELETE /api/backups/{fileName}`) — see
[web-api-contract.md](web-api-contract.md). Behavior:

- Settings persist to `<data>/backups.json` before the response; a scheduler loop creates a snapshot every
  `IntervalHours` while enabled (re-reading the config every 60 s while disabled) and prunes to the newest `Keep`.
- The **manifest** (`backups.json`) rows carry `fileName` / `createdAtUtc` / `sizeBytes` / `sha256` and are
  **reconciled against the directory on load** — an archive deleted out-of-band (or a dir restored from an older
  backup) is reflected, not trusted blindly. Archives are newest-first in the listing.
- A write in progress goes to `<name>.part` (never looks like a finished archive) and is renamed into place on
  success; `running` in the config response is true while a snapshot is in flight (the UI keeps its button off).
- The `Completed` event (result + optional error) drives the web UI's SSE toast; the UI refetches
  `GET /api/backups` after.

**Restore is a deploy-side operation, not a server API**: `scripts/deploy-server.sh <host> --restore FILE`
uploads the archive over ssh stdin — stop the unit, **safety-copy** the data dir to `/var/lib/idnet.pre-restore-<stamp>`,
extract the archive into it, fix ownership (the service user from the installed unit), start. Restoring an *older*
backup is supported (it is just a newer copy of an older state). See [deploy-run.md](../guides/deploy-run.md).


## UDP loop: whoami + relay

```csharp
switch (env.Type) {
  case WhoAmI:   reply WhoAmIResp(EncodeEndpoint(remote)); RecordObserved(srcId, remote); break;
  default:       // any peer-directed frame → record sender, then forward verbatim to dstId's endpoint
                 if (dstId.Length == 16) { RecordObserved(env.SrcId, remote); RelayTo(dstId, datagram); }
}
```

`RelayTo` looks up `FindByNodeId(dstId)` and hands the original datagram to `Deliver(target, datagram)`: the target's [data-link](#tcp-data-links) when one is bound (non-blocking enqueue), else `_udp.Send(datagram, target.ObservedUdp)`. If the destination has neither, the frame is dropped (it will be re-sent once endpoints propagate). Because relay also reveals the sender's address, `RecordObserved` runs on every relayed frame too.

### Endpoint propagation
When a member's observed UDP endpoint becomes newly known or changes, `RecordObserved` **re-broadcasts** its directory entry as `PeerJoined`. That is how peers learn reachable addresses and can switch from relay to direct — no extra message type needed. When the endpoint changed from a previously KNOWN one (not a first observation), it additionally fans out exactly ONE `PunchHint{FromNodeIdHex, Endpoints=[observed]}` to the network's members with live control connections — never self-directed; the in-lock "changed" comparison is the dedupe, so steady-state WhoAmI probes stay silent. Clients append the hint's endpoints and opportunistically re-handshake, which un-sticks peers blackholing a stale candidate after a member restarts (plan stale-endpoint-handshake-deadlock).

### Stealth (the shared PSK)
With anti-DPI stealth enabled, control TCP and UDP datagrams are sealed (see [PROTOCOL.md](../core/PROTOCOL.md)). The server does not know which key sealed an incoming datagram (a sealed envelope carries no network id), so `TryParseAnyNetwork` tries the plain magic first, then the hosted network's `StealthBox` — an AEAD open under the wrong key is cryptographically negligible. There is exactly one box (keyed from the shared network PSK), so the cost is O(1) per datagram. This is why stealth is a property of the shared PSK, not of individual clients: every client of the network shares its PSK, so a peer can open another peer's sealed datagram.

## TCP data-links

Plan tcp-data-transport: a node running the **tcp** transport carries all its data-plane frames over a second TCP connection to the control port instead of UDP; the server relays them exactly like UDP datagrams. Wire format and refusal rules: [PROTOCOL.md](../core/PROTOCOL.md#tcp-data-link-optional-data-plane-transport); client side: [node-agent.md](../core/node-agent.md#data-plane-transport-udp--tcp-data-link).

- **Capability.** `OnRegister` mints `Member.DataToken` (32 random bytes) on every registration and sends it lowercase-hex in `Registered.DataToken`. The ctor's `enableDataLink` (default `true`) = `false` reproduces a pre-feature server: no token, every hello refused — clients then stay on UDP.
- **Accept** (`AcceptDataLinkAsync`). A `DataLinkHello` is honoured only as the FIRST frame of a connection (after any other frame → close). The node is looked up by its id in the (single) member store and the token compared with `CryptographicOperations.FixedTimeEquals` against the current registration's; unknown node / mismatch / non-hex / disabled → diag `data-link: … refused — …` and close (no reply). Success → `DataLinkAccepted` written through the connection's mode-aware stream (sealed when the hello was), then the connection leaves the control loop.
- **Bind** (`DataLinkLoopAsync`). The link replaces (and closes) any previous link of that member and clears `ObservedUdp`; when an endpoint was known, `PeerJoined` is re-broadcast so peers drop the stale UDP address. The member's `DataLink` object owns a bounded `Channel` (1024 frames, `DropOldest`) and a single writer task (`DataLinkFraming.WriteAsync` on the raw socket) — enqueue never blocks, so a stalled consumer only loses its OWN oldest frames and never stalls relay to other members.
- **Read loop.** Raw `DataLinkFraming.ReadAsync` frames; each refreshes `LastSeenUtc`; `TryParseAnyNetwork` (plain or any network's stealth box); a `srcId` other than the bound node → dropped (anti-spoof); `WhoAmI` ignored; everything else → `RelayTo` + `AccountExitTraffic`, i.e. the UDP default branch incl. the same-network check. EOF / protocol error / reset → unbind (only if still the current link).
- **Teardown.** `RemoveMember` (leave, presence reap, revoke/eviction) and `DisposeAsync` close the member's link.
- **Visibility.** The per-minute stats diag gains `data-link: rx=… relayed=… dropped=…` (dropped also counts queue overflow); `MemberSnapshot.Transport` and the web API's `DeviceStatus.Transport` read `tcp` while a link is bound, else `udp` — the admin UI shows a `tcp` badge ([web-api-contract.md](web-api-contract.md#get-apinetworksidclients--configured-clients-iclientadmingetclients--live-presence)).
- **Load.** Every tcp node's traffic, exit traffic included, transits the server, with one extra TCP connection per tcp node — size VPS bandwidth/CPU accordingly ([deploy-run.md](../guides/deploy-run.md#tcp-data-plane-transport)).

## Hole-punch signaling (`OnPunchRequest`)
A node sends `PunchRequest{ToNodeIdHex}`; the server forwards a `PunchHint` (carrying the requester's observed endpoints) to the target's control connection, so both sides can attempt simultaneous direct UDP toward each other. This is best-effort signaling only — there is no full ICE/port-prediction state machine yet ([security-and-limitations.md](../core/security-and-limitations.md)). `RecordObserved`'s endpoint-change fan-out (see Endpoint propagation) is a second, automatic producer of the same hint type; no client ever sends `PunchRequest`.

## Concurrency & robustness notes
- Registry mutations take `_gate`; broadcasts (`SafeSendAsync`) swallow per-peer send failures (a vanished peer is cleaned up by its own read loop).
- The server holds no peer session keys — relayed bytes between members are opaque ciphertext. Its embedded exit node holds its OWN identity and necessarily opens the network's exit traffic (see [security-and-limitations.md](../core/security-and-limitations.md)).
- **Single instance; the member directory is in-memory**: the hosted network's PSK persists in
  `networks.json` across restarts (and is covered by [backups](#backups-data-dir-snapshot-web-ui-managed)),
  but the live member directory, leases and punch hints do not — a restart forces all nodes to re-register and
  re-handshake.

## Presence notifications (`PresenceChanged`)

The server raises `event Action<MeshPresence>` on genuine membership transitions: `Joined=true` when a member is **first admitted** (not on reconnects), `false` when its control connection drops (`RemoveMember`). A `MeshPresence(NodeIdHex, Name, OverlayIp, Joined)` carries the member's **device name** as `Name`. `idnet-server` subscribes and prints `[mesh] + <name> joined (<ip>)` / `[mesh] - <name> left`, falling back to a short node id when no name is known. This is separate from directory/endpoint broadcasts: `RecordObserved` rebroadcasts `PeerJoined` purely to propagate addresses, which does **not** fire this event — so each join is announced exactly once.

## Device naming & the initial roster

A member's display name is its **device name** — the `name` from its web-UI config (sent in `Register.Hostname`) — stored on the server's `Member` and carried in every directory entry (`PeerEntry.Hostname`). It becomes the DNS label `<name>.default.idnet` (normalized, collisions suffixed with a short node id). When a node registers, the `Registered.Peers` snapshot lists all already-connected members (with names + overlay IPs), so a joining client can show the full current roster.

