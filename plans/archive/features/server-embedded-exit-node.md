---
type: feature
status: completed
created: 2026-10-16
updated: 2026-10-16
---

# Server Embedded Exit Node (+ single-network refactor)

## Status: Completed (2026-10-16 — e962635)

## Summary

Make the coordination server itself the mesh's internet exit node, **always on**, so a full-tunnel mesh needs no separately connected exit machine — and collapse the server to **exactly one network** (`default`), removing multi-network support entirely. The server already runs an embedded self-node (`SelfMeshNode` — a real `MeshNode` inside `idnet-server`); this feature adds a second embedded node in the **exit role** (`AdvertiseGateway=true`), launched unconditionally at startup, serving mesh DNS (`GatewayDns`) on its overlay IP:53. No flags, no toggles, no per-network anything. External exit nodes keep working in parallel — the embedded one is just another gateway in the directory.

## Context

- **Decision record** (find-a-way, 2026-10-16; amended same day): option A — embedded exit node; **always enabled** (no toggle — clarification 1); mesh-DNS in v1; **exactly one network** (`default`) — and the multi-network support is **removed in this same plan** (clarification 2); trust-model change accepted and documented.
- **Why the server decrypts (and only what it decrypts).** The data plane is end-to-end encrypted: a full-tunnel client encrypts non-mesh packets to the gateway's session keys. Only the gateway's private key can open them, and opening is the essence of the exit role (NAT/MASQUERADE forwards them onto the internet). The exit is a trust point by definition — the previous external exit client saw exactly the same plaintext. Moving the role into the server process therefore changes "the server never decrypts traffic" to "the server decrypts the network's exit traffic". Peer-to-peer traffic stays end-to-end: the server still only relays ciphertext and holds no peer session keys — it gains its own node identity (the exit node's keys), not anyone else's.
- **History — this existed before.** `f1a6e45` (2026-10-04, "drop the built-in exit-node mode") removed an earlier built-in gateway: auto-created `exit-node` client + `MeshNode` with loopback endpoints, `GatewayIface.Configure` host shape, `ExitNode.SetupNat()`, `--exit-node`/`IDNET_EXIT_NODE`/`--gateway-key` flags, and a web UI that additionally bound the gateway's overlay IP (`WebOptions.Host`). The removal was an architecture direction ("internet exit is a client duty"), not a bug fix. This plan deliberately reverses it with different terms: always-on without flags or UI coupling, loopback-only web UI, and the multi-network layer (which post-dates the old design) collapses too. Salvage is selective (identity/TUN/NAT/host-shape patterns), not a revert.
- **History — mesh DNS was also removed server-side.** `cf34d97` ("Remove DNS forwarding from server and clients") dropped the production `dnsEndpoint` wiring; the `CoordinationServer` plumbing (`_dnsEndpoint`, `GatewayPresenceChanged`, `SendDnsPolicy`, the `OnSelectGateway` fallback deriving `gw.OverlayIp:53` from the registry) survived and is what the tests wire (`tests/IdNet.Tests/ControlClient.cs:165`). "Mesh-DNS in v1" means: move `GatewayDns` into Core and re-wire the endpoint push in `Program.cs` — now simpler, since there is no network dimension left.
- **Why a real node and nothing cheaper:** see the decryption paragraph — a "server NATs it directly" shortcut would require a protocol redesign making the server a decryption endpoint, which is precisely an embedded node.
- Key sources: `src/IdNet.Server/SelfNode.cs` (`SelfMeshNode` — the structural template), `src/IdNet.Core/Net/ExitNode.cs:17` (`SetupNat` — unchanged, reused as-is), `src/IdNet.Client.Core/Tunnel/Engine.cs:1195-1222` (the client exit-node recipe: NAT, `GatewayDns` construction + degrade path, IP-reassignment discipline), `src/IdNet.Core/Coordination/CoordinationServer.cs:520-536, 640-658` (gateway flag, `GatewayPresenceChanged`, `OnSelectGateway` fallback), `src/IdNet.Core/Coordination/Registry.cs` (management contracts to strip), `src/IdNet.Core/Coordination/NetworkStore.cs` (networks.json), `src/IdNet.Server/Program.cs:95-115, 197-240`, `src/IdNet.Server/Web/{NetworksEndpoints,ClientsEndpoints,WebServer}.cs`.

## Scope

**Included**
- A second embedded `MeshNode` (device `exit-node`, own persisted keypair, own TUN) inside `idnet-server`, always launched at startup, advertising the gateway role and the DNS capability in the (single) `default` network.
- Host shape + NAT on the server host (address, overlay-subnet route, `ip_forward=1`, MASQUERADE/FORWARD idempotent chains) — install-only, never removed.
- Mesh DNS served by the embedded node on its overlay IP:53 (`*.idnet` from its directory view, foreign names via DoH), plus the network-wide DNS endpoint push restored.
- **Single-network refactor:** remove network creation/rename/deletion (`INetworkAdmin`, `/api/networks` writes, network management UI), collapse per-network partitioning in `CoordinationServer`/`ClientStore`/`JoinLinks`/management contracts to single-network shapes; wire-compatibility pins `Register.Network`/`ClientConfig.Network` to `default` and refuses anything else with a clear reason.
- Read-only exit/self status surfacing in the admin web UI.
- Knowledge-base updates (server, node-agent, security-and-limitations, deploy-run, web-api-contract, troubleshooting skill).

**Excluded**
- Any runtime control over the embedded exit (it cannot be disabled — accepted; a deployment that wants a blind server runs an external exit on some host and simply does not use the embedded one for full tunnel — the embedded node still exists).
- Windows/macOS servers: the server is Linux-only (TUN + iptables).
- Web UI loopback-only binding: not relaxed.
- NAT teardown: chains and `ip_forward` stay installed.
- Client-side changes beyond none-needed: `ClientConfig.Network` and the `<name>.default.idnet` zone stay as-is; existing default-network clients reconnect without re-importing.

## Acceptance Criteria

- [x] The server hosts exactly one network: `default` (`100.64.0.0/16`). Network create/rename/delete are gone from the API and the web UI; `GetNetworks`-style plural surface is gone.
- [x] A `Register` with a network id other than `default` is refused with a clear reason ("single-network server — re-import a config from the server web ui"); an existing `default`-network client reconnects with no re-import.
- [x] An old `networks.json` (with created networks) or a restored old backup loads without crashing: the `default` row's PSK is used, created rows are ignored, and a logged warning says how many were dropped.
- [x] The embedded exit node registers at every server start (alongside the self-node): `PeerEntry.Gateway=true` + `Dns` capability in the directory; journal logs the join and the exit line.
- [ ] The host gets address + overlay-subnet route + `ip_forward=1` + idempotent `IDNET`/`IDFWD` chains at startup; no new public ports (loopback data-link; `:53` rides the tunnel). — **live-host check (seams + install script only in CI)**
- [x] A full-tunnel client with no exit preference sends non-mesh traffic through the embedded exit: client → server public socket → relay → loopback data-link → embedded node → TUN → MASQUERADE → WAN; return traffic re-enters via conntrack.
- [x] Mesh DNS works out of the box: consumer `gateway`/`tunnel-doh` modes resolve `*.idnet` from the embedded node's directory and forward foreign names via DoH; when the exit node is degraded (or DNS disabled by a bind failure) consumers fall back to local DoH (`DnsPolicy(null)` push, no dangling endpoint).
- [x] External exit nodes remain fully functional and selectable alongside the embedded one (UI dropdown, `select-gateway`, per-domain rules unchanged).
- [x] Every failure path (no `/dev/net/tun`, refused join, registration timeout, NAT/iptables failure, `:53` bind failure) degrades gracefully: logged `[exit-node]` reason, coordination and self-node keep running; a DNS bind failure stops advertising DNS but keeps exit egress.
- [x] After a server restart the exit node re-registers and gets its previous overlay IP back (lease persistence seeds the allocator); NAT re-applies at boot (`sysctl.d` + `SetupNat` at startup).
- [x] Revoking the `exit-node` device record evicts the live session and the mesh loses its exit until the record is re-added (recovery re-uses the persisted keypair — same node id and IP); documented.
- [x] Tests cover: single-network refusal + old-store tolerance, embedded exit bootstrap (tun-factory seam, no host routing in CI), directory advertisement, DNS capability + degrade-on-bind-failure, restart re-registration, and an end-to-end full-tunnel-via-relay egress flow with a scripted DoH client.
- [x] `install-service-linux.sh server` persists `net.ipv4.ip_forward=1` (`/etc/sysctl.d/`) so a reboot restores forwarding; docs updated.

## Implementation Result

**Status:** completed · **Date:** 2026-10-16 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Single-network core: contracts, CoordinationServer, stores, endpoints | done | `INetworkAdmin` deleted; all management contracts de-networked; `CoordinationServer` one `Net` (+`GatewayEndpointFor`, non-default register refusal); single-network stores with old-file tolerance; flat `/api/clients` routes; 45 files, wire pins kept |
| 2 | Server web UI: remove network management, flat client routes | done | UI sources de-networked (`api/clients` flat routes, no network surface), static trio regenerated via `ui-build.sh` — resumed after one agent death mid-edit |
| 3 | Move GatewayDns (and the DoH resolve primitive) into IdNet.Core | done | `src/IdNet.Core/Dns/GatewayDns.cs` + `DohProviders.cs` as git renames; `GatewayDnsSettings` thin wrapper; zero logic change |
| 4 | Embedded exit node: identity, TUN, NAT, mesh DNS | done | `EmbeddedExitNode` (`SelfMeshNode`-mirroring, never-fatal, always-on), `GatewayIface` restored, `ExitNode.SetupNat`, `GatewayDns` on overlay:53 with bind-failure degrade, IP-reassignment discipline, `<data>/exit-node-key.json` 0600; 10 new tests; stealth pinned (plain node — relay opens/seals, stealth client reaches it over the relay) |
| 5 | Wire the exit: launch, status, DNS endpoint push | done | Unconditional launch in `Program.cs`; `GET /api/server/mesh` + `exit` view + UI status card; `dnsEndpoint` resolver through `GatewayEndpointFor` + `GatewayPresenceChanged → SendDnsPolicy` push; integration egress + `*.idnet` scripted-DoH tests; `--doh-url`/env override |
| 6 | Deploy scripts + knowledge base | done | `sysctl.d/90-idnet.conf` ip_forward persistence (+ modules-load for the two TUNs); deploy scripts re-storied; KB updated via the skill (server, node-agent, security-and-limitations, web-api-contract, deploy-run, exit-routing pages, index/README, log.md records the `f1a6e45`/`cf34d97` reversal) |

**Changed areas:** `IdNet.Core/Coordination` (contracts + server + stores + join links de-networked), `IdNet.Core/Dns` (+GatewayDns/DohProviders), `IdNet.Server` (+EmbeddedExitNode, +GatewayIface, Program wiring, mesh status + UI, web routes), `IdNet.Client.Core` (Engine consumers of the moved DNS classes), `scripts/*`, `knowledge-base/*`, tests suite-wide (24+ suites updated, new `EmbeddedExitNodeTests`).

**Verification:** `dotnet build IdNet.slnx` 0 errors; `dotnet test IdNet.slnx` 1014/1014 green (baseline 1026 → −26 deleted multi-network suites, +14 new). Known noise: a few pre-existing timing-sensitive integration tests flake occasionally under parallel load (a different test each run, each passes in isolation — observed on `Session_Recovers_After_Peer_Restart`, `DnsCaptureIntegrationTests`, `StaleEndpointRecoveryTests`).

**Manual checks remaining:** live VPS deployment — `[mesh] + exit-node joined` + exit line in the journal; real TUN/NAT (`ip_forward`, `IDNET`/`IDFWD` chains) present; full-tunnel client's egress IP == the server's public IP; browser check of the admin UI (no network management, flat devices, exit status card); live mesh DNS through the tunnel; reboot persistence (sysctl + lease IP + NAT re-apply); revocation recovery of the `exit-node` record (same node id/IP).

## Approach

Two streams, in dependency order: **Stream 1** collapses the coordination surface to one network (the exit node then lands on the simpler shape), **Stream 2** adds the always-on embedded exit.

### Stream 1 — single-network refactor

**1.1 Management contracts (`src/IdNet.Core/Coordination/Registry.cs`)**
- Delete `INetworkAdmin`; `INetworkRegistry` loses `GetNetworks`/`FindNetwork` → `GetDevices()`; `IClientAdmin` loses the `networkId` parameter (`CreateClient(name, stealth, serverHost)`, `GetClients()`, `RevokeClient(clientId)`); `IDeviceDirectory.TryResolve(deviceName, ...)`; `IDnsPolicyBroadcaster.SendDnsPolicy(endpoint)`.
- `DeviceEvent`, `ClientRecord`, `ClientStatus` lose `NetworkId` (management-plane records only — not wire messages).
- `InMemoryNetworkRegistry`: single-network shape (keep as the tests' executable contract; `AddNetwork`/`RemoveNetwork` mutators go).

**1.2 CoordinationServer (`src/IdNet.Core/Coordination/CoordinationServer.cs`)**
- Collapse the per-network `Net` partitioning to one instance: one member registry, one relay set, one stealth box, one presence reaper. `SendToNetwork` → `SendToAll`; `EvictMember(networkId, nodeId)` → `EvictMember(nodeId)`; `GatewayPresenceChanged` becomes a plain event; `_dnsEndpoint` becomes a plain resolver (no network id).
- Registration: `reg.Network` must equal `NetworkInfo.DefaultNetworkId` — anything else refused with a clear reason (the wire field stays: existing default clients byte-identical).
- Extract the `OnSelectGateway` endpoint-fallback body (derive `gw.OverlayIp:53` from the gateway member) into a shared `GatewayEndpointFor()` helper — Step 2.3 uses it.

**1.3 Stores**
- `NetworkStore` (`networks.json`) → single-network store: the `default` row's PSK (+ fixed subnet `100.64.0.0/16`); on load, created-network rows are **ignored** with a logged count (old data and restored old backups never crash the new build).
- `ClientStore` (`clients.json`): rows lose the `network` field on write (old files load — extra JSON fields deserialize-tolerated); records keyed by `clientId` alone; `CreateClient`/`GetClients`/`RevokeClient`/`FindByNodeId`/`SetAssignedIp`/`GetAssignedIps` lose the network dimension.
- `JoinLinks`: `Pending` loses `NetworkId` (configs minted for `default` only).

**1.4 Server web (`src/IdNet.Server/Web/`)**
- Delete `NetworksEndpoints.cs`; un-nest `ClientsEndpoints.cs` routes (`/api/clients`, `POST /api/clients`, `DELETE /api/clients/{clientId}`); `WebOptions` drops `INetworkAdmin Admin`.
- UI (`src/IdNet.Server/Web/ui/`): remove the network management surface (creation/rename/delete + network switcher); the devices area re-routes to the flat client endpoints. Rebuild both UIs via `scripts/ui-build.sh`; commit the regenerated static trio with the source change.

**1.5 Program.cs + client side**
- `Program.cs`: drop the `multiNet` labels, the per-network console block and the networks plural surface; `--networks` stays as the (single) store path flag; the PSK echo line stays.
- Client side: no functional change — `ClientConfig.Network`/`Register.Network`/zone suffix/`MeshPresence.NetworkId` (wire) stay; old default-network clients reconnect unchanged.

### Stream 2 — the embedded exit node (always on)

**2.1 Move `GatewayDns` into `IdNet.Core`**
- `src/IdNet.Client.Core/Tunnel/GatewayDns.cs` → `src/IdNet.Core/Dns/GatewayDns.cs`, namespace `IdNet.Client.Tunnel` → `IdNet.Core.Dns`. Dependencies already Core (`DnsServer`, `DohClient`, `DohStats`, `MeshDeviceDirectory`, `MeshPeer`) — mechanical.
- The provider resolution primitive (`GatewayDnsSettings.Resolve`) moves into Core so the client Engine and the server resolve through one place; `GatewayDnsSettings` stays in Client.Core as the client's storage wrapper. Update references (`Engine.cs`, `GatewayDohDnsTests`).

**2.2 The embedded exit node**
New `src/IdNet.Server/EmbeddedExitNode.cs`, structurally mirroring `SelfMeshNode` (`Launch` + background `RunAsync` + `State` holder + never-fatal degradation + idempotent `DisposeAsync`), launched unconditionally from `Program.cs` after `server.Start()` alongside the self-node:
- **Identity** — `ClientStore.EnsureClient("exit-node", ...)` (the generic existing-keypair primitive kept after `f1a6e45`) with the keypair persisted in `<data>/exit-node-key.json` (0600 atomic write, `SelfIdentity` pattern — inside the data dir so backups carry it); name-collision suffix retry like the self-node's. Revocation recovery re-runs `EnsureClient` with the persisted keypair (same node id and IP, no key-file deletion).
- **Node** — `MeshNode` with loopback `ServerControlTcp`/`ServerUdp`, `Transport: DataTransport.Tcp` (relay-only data-link over loopback — the self-node's decision; its endpoint must never be direct-targetable, and loopback candidates are already skipped by peers), `AdvertiseGateway: true`, `ServeDns: true`, `FullTunnel: false` (never a default route/DNS from here — the blackholing guard), `Name: "exit-node"`. Stealth follows the network's config (the old design ran `Stealth: true`; reconcile with per-network stealth during implementation — the node holds the network PSK either way).
- **TUN** — `LinuxTun("idnetE%d")` (distinct prefix: client `idnet%d`, self-node `idnetS%d`).
- **Host shape** — restore `src/IdNet.Server/Net/GatewayIface.cs` from `f1a6e45~1` (git history): address + aggregate overlay-subnet route only — the `NetConfig.ConfigureInterface` contract.
- **NAT** — `ExitNode.SetupNat()` after the overlay IP is up; iptables failure → logged warning, exit egress non-functional but the node stays registered (diagnosable).
- **Mesh DNS** — construct `GatewayDns(provider, () => node.GetPeers(), NetworkInfo.DefaultNetworkId, diag, self: () => (name, ip))` like `Engine.cs:1210`; bind to the overlay IP; bind failure → degrade: `SetServeDns(false)` + re-register (directory reflects `Dns=false`) while keeping exit egress. Provider: the default preset, overridable via `--doh-url`/env (no UI).
- **IP reassignment** — watch `node.OverlayIp` (the client Engine's discipline): re-apply host shape, re-bind `GatewayDns`, re-register so the directory endpoint stays truthful.

**2.3 Status + DNS endpoint push**
- Status: extend `GET /api/server/mesh` (and its UI card) with the exit node's `SelfNodeState`-style view (`state`/`overlayIp`/`reason`) — **read-only**; no control surface exists.
- DNS push: wire `dnsEndpoint: () => exitUp && dnsServing ? new DnsEndpoint(exitIp, 53) : null` (or resolve through `GatewayEndpointFor` — prefer this: one source of truth) and subscribe the (now plain) `GatewayPresenceChanged` event to push `DnsPolicy` network-wide — the wiring `server.md` describes. Gateway leave → `DnsPolicy(null)` push → consumers drop mesh DNS and fall back to local DoH.

**2.4 Deploy + docs**
- `scripts/install-service-linux.sh server`: persist `net.ipv4.ip_forward=1` in `/etc/sysctl.d/90-idnet.conf` (the exit variant's old mechanism) so reboot restores forwarding regardless of anything else.
- `scripts/deploy-server.sh`: no exit flags anymore; the unit already grants `CAP_NET_ADMIN` + `/dev/net/tun`; mention that the server IS the exit out of the box.
- Knowledge base (via the knowledge-base skill at commit): `server/server.md` (embedded exit section; single-network story replacing the multi-network paragraphs), `core/node-agent.md` (amend "internet exit is a client duty"), `core/security-and-limitations.md` (the server decrypts the network's exit traffic — trust-model change), `server/web-api-contract.md` (flat client routes, networks area removed, `/api/server/mesh` exit fields), `guides/deploy-run.md` (one-SSH story: no separate exit host; single network; upgrade note for created networks), `.agents/skills/troubleshooting/SKILL.md` (FM6/failure-mode notes for the built-in exit), the project README's rows.

### Tests

- **New** `tests/IdNet.Tests/EmbeddedExitNodeTests.cs` (mirror `SelfNodeTests` + its tun-factory seam so CI never touches host routing): bootstrap up/degraded paths, directory advertisement (`Gateway=true`, `Dns` bit), NAT seam, DNS bind-failure degrade (capability withdrawn, exit kept), restart re-registration, idempotent dispose.
- **Extend** `tests/IdNet.Tests/DnsPolicyTests.cs`: the network-wide endpoint resolver wired to an embedded gateway — push on join/leave/rebind (existing patterns cover the wire side).
- **Extend** `tests/IdNet.Tests/IntegrationTests.cs`: full-tunnel client (no preference) + embedded exit over relayed loopback — non-mesh egress end-to-end (mirror `Full_Tunnel_Stealth_Client_Reach_Stealth_Gateway_Via_Relay` with the embedded node as the gateway), plus a `*.idnet` query answered from the embedded node's zone with a scripted DoH client.
- **Extend** network-store/registration tests: single-network refusal (non-default `Register.Network`), old-`networks.json` tolerance (created rows dropped with a warning), old-`clients.json` tolerance.
- **Update** web-API tests: flat client routes; the networks area's read/write tests removed; the mesh-status test gains the exit fields.

### Before / After

```mermaid
flowchart LR
  subgraph BEFORE["сегодня: exit = внешний клиент, много сетей"]
    C1[full-tunnel клиент] -->|encrypted| SRV1["сервер<br/>coordination + relay<br/>сети: default + созданные"] -.relay.-> GW1[exit-клиент<br/>на другом VPS] --> INET1[интернет]
  end
  subgraph AFTER["после: сервер сам = exit, одна сеть"]
    C2[full-tunnel клиент] -->|encrypted| SRV2["сервер<br/>coordination + relay +<br/>exit-node (встроен, всегда)"]
    SRV2 -->|TUN → MASQUERADE| INET2[интернет]
  end
```

Exit-трафик: клиент → публичный UDP/TCP сервера → relay → loopback data-link → встроенный exit-node → TUN → MASQUERADE → WAN; ответ — через conntrack обратно. DNS `*.idnet` отвечает встроенный node на `overlay-IP:53` (трафик :53 идет через туннель — новых открытых портов нет).

## Alternatives Considered

- **Headless `idnet-client-linux --exit-node` on the same VPS (zero code).** Works today, but it is a permanent second daemon with its own identity/config/TUN to mint, distribute, update and monitor — exactly the "подключать извне" operational burden the user wants gone. Loses to the embedded node on UX and maintenance; kept as the fallback if the trust-model change is ever rejected.
- **Server-side NAT without a node (relay recognizes exit frames and forwards them).** Impossible without breaking end-to-end encryption: the relay sees ciphertext and holds no session keys. Making the server a decryption endpoint is a protocol redesign that effectively IS an embedded node. Rejected.
- **Restore `f1a6e45~1` verbatim.** The old mode was flag-coupled (`--exit-node`/`--gateway-key`), bound the admin UI onto the gateway IP (`WebOptions.Host`) and pre-dated multi-network. Rejected in that form — the need returned with different terms (always-on without flags, loopback-only UI, single network); the host-shape/NAT/identity primitives are salvaged selectively.
- **Self-node takes the gateway role itself (one node, one identity).** The mesh UI listener depends on that node (rebind races, admin-UI flicker) and mixes two lifecycles in one identity. A separate `exit-node` identity isolates the failure domains and keeps the admin surface stable. Rejected; a consolidation candidate later if stability proves out.
- **Keep multi-network, embed the exit only in `default`.** The originally-recorded scope — superseded by the user's clarification: the single network IS the product; keeping the multi-network layer would mean maintaining two topologies for a feature the deployment never uses. Rejected (removal is in scope, Stream 1).
- **Wire-breaking removal (drop `Register.Network` entirely).** Breaks every existing client (every config carries the field). The pinned-to-`default` refusal keeps old default clients working. Rejected.

## Risks & Open Questions

- **Deliberate reversal of `f1a6e45` + removal of the multi-network layer.** The strongest risk is not technical: recent commits decided "internet exit is a client duty" and built per-network hosting on top. This plan re-decides both with the user — record the reversal in `knowledge-base/log.md` and the feature docs so the next reader does not re-litigate it.
- **Compatibility break for created-network deployments.** Clients joined to a created network (own PSK) stop connecting: their MACs verify against a PSK the server no longer hosts. Recovery = re-import a config from the server web UI (the refusal reason says so). Old `networks.json`/`clients.json`/backups must load without crashing (dropped rows warned, not fatal) — pinned in the ACs and tests.
- **Trust model.** The server decrypts the network's exit traffic (and sees DNS queries) — unconditionally now, not toggle-dependent. Accepted by the user; stated in `security-and-limitations.md` ("the server never decrypts traffic" → "except the network's exit traffic").
- **Stealth reconciliation.** The old gateway ran `Stealth: true`; stealth is per-network today and the network may have it off. The node must always be able to open (or plainly receive) members' frames — verify the relay path's open/re-seal semantics for a plain-on-loopback gateway under a stealth network during implementation before pinning the Options shape.
- **Throughput on the VPS.** Exit traffic transits the server twice (public in → relay → loopback data-link out) with an extra encrypt/decrypt per frame versus a remote gateway. Bandwidth on the public NIC is unchanged (one transit either way); CPU per frame roughly doubles — and it is now always-on. Note it in deploy-run (VPS sizing).
- **Revocation coupling.** Revoking the `exit-node` (or `idnet-server`) device record evicts the live session and takes the exit (or mesh admin) down until the record is re-added — recovery re-uses the persisted keypair (same node id/IP, no restart needed for the record itself). Documented consequence.
- **No open questions.** All decision-record items are settled; the stealth-semantics check is an implementation-time verification, not an open product question.
