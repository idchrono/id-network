---
type: feature
status: draft
created: 2026-09-28
---

# LAN Access Through Exit Node (Subnet Router)

## Summary

Let mesh devices reach the physical local network behind an exit node — e.g. a VM running `idnet-client-linux --exit-node` that sits on a home/office LAN, so other devices connected to the IdNet.Server network can access its NAS/printers/servers by IP. v1 covers full-tunnel Linux desktop clients and manual subnet declaration on the gateway side; it adds the "subnet router" half of inter-device access explicitly excluded from `mesh-inter-device-access.md`.

## Context

- **Gateway side already works.** An exit node forwards any decrypted packet out its physical interfaces: `OnData` writes every received IP packet to the local TUN without a destination filter (`src/IdNet.Core/Mesh/MeshNode.cs:670`), and `ExitNode.SetupNat()` enables ip_forward + MASQUERADE/FORWARD for overlay sources toward any destination (`src/IdNet.Core/Net/ExitNode.cs:18-32`). Return traffic is handled by conntrack — no configuration on the LAN side.
- **Full-tunnel clients already send everything into the TUN.** `SetupFullTunnel` installs a default route via the TUN in policy table 200 (`src/IdNet.Core/Net/NetConfig.cs:51-75`), and non-overlay destinations are routed through the selected exit peer in `OnTunPacketAsync` → `PickExitPeer()` (`MeshNode.cs:361-428`). So a single-gateway mesh can reach an exit node's LAN today, as a side effect of full-tunnel mode.
- **Gap 1 — no subnet advertisement.** `Register`/`PeerEntry` carry only the `Gateway` flag (`src/IdNet.Core/Protocol/Control.cs:52-62`, :93-102); nothing tells peers which physical networks a gateway can reach, so clients cannot route per-subnet and UIs cannot display it.
- **Gap 2 — one exit peer for all foreign traffic.** `PickExitPeer()` (`MeshNode.cs:421-428`) picks preferred → anchored → first available; with several gateways in the mesh (e.g. VM-A exposing LAN A, VM-B providing internet), a packet for LAN B may be handed to VM-A and blackholed there.
- **Trust model:** `AuthMac` covers only network id + node id + pubkey (`Membership.ComputeMacForNetwork`, Control.cs:142) — advertised subnets would be unverified claims, the same trust level as the existing `Gateway` flag.
- Related plans: `mesh-inter-device-access.md` (overlay-to-overlay access; LAN-to-LAN explicitly excluded there), archived `client-exit-node-selection.md`.

## Scope

**Included (v1):**
- Manual subnet declaration on the exit node: a list of reachable LAN CIDRs in client connection settings (web UI + config/CLI, persisted like LocalSubnets in `src/IdNet.Client.Core/Storage/RoutingSettings.cs`); sent at registration when the exit-node role is active.
- Protocol: optional `Subnets` field on `Register` and `PeerEntry`; server relays it through the peer directory (`CoordinationServer`, `src/IdNet.Core/Coordination/CoordinationServer.cs`). Old clients/servers ignore unknown JSON fields — mixed-version meshes degrade to today's behavior.
- Destination-aware exit selection for full-tunnel Linux clients: in `OnTunPacketAsync`, before falling back to the generic pick, route a foreign destination through a gateway that advertises its CIDR (longest prefix wins); no advertisement → current behavior unchanged.
- UI/CLI: advertised subnets shown per peer (web UI peers panel + `/api/peers` payload; `idnet-client-linux peers` output); settings field for own LANs when exit-node is enabled.
- Integration tests: full-tunnel client reaches a declared subnet through the gateway; two-gateway mesh routes each subnet to its advertiser.

**Excluded:**
- Split-mode route installation on clients (v2 — needs per-subnet `route via <overlay-ip>` in split mode).
- macOS and Android clients (Linux desktop first, decided 2026-09-28).
- Auto-detection of subnets from the gateway's interfaces (manual list only; Tailscale-style autodetect later if needed).
- DNS names inside remote LANs: resolution still goes through the selected gateway's resolver — works only for names resolvable from that network; mDNS/LLMNR do not traverse the tunnel. Documented limitation, no code.
- Per-subnet access control (existing per-peer rules apply to peer-addressed traffic only).
- IPv6.

## Acceptance Criteria

- [ ] Exit node with `--exit-node` and a declared LAN CIDR advertises it: other clients see the subnet in `/api/peers`, CLI output, and their local directory after (re)registration.
- [ ] Full-tunnel Linux client reaches an IP inside the gateway's declared LAN end-to-end (ping + TCP), with no manual routes on either side; return traffic works via MASQUERADE/conntrack.
- [ ] With two gateways advertising different subnets, a full-tunnel client sends each subnet's traffic to its advertiser while internet traffic still follows the preferred-gateway selection.
- [ ] No advertisement for a destination → behavior identical to today (generic `PickExitPeer`).
- [ ] Old clients and old servers interoperate: new field ignored in both directions; no registration failures or protocol errors on mixed versions.
- [ ] Declared subnets are validated as IPv4 CIDRs at save time (web UI + CLI); invalid values rejected with a clear error.
- [ ] Integration tests cover two-gateway selection and single-subnet reachability; full test suite green.

## Approach

1. **Protocol** (`src/IdNet.Core/Protocol/Control.cs`): add `string[]? Subnets` (JSON-ignored when null) to `Register` and `PeerEntry`. No MAC change — subnets are not part of the membership identity.
2. **Server relay** (`CoordinationServer`): store per-node subnets with the peer record, include them in `Registered.Peers`, `PeerJoined`, and directory refreshes; no new message types (avoids KnownTypes churn).
3. **Client settings + registration** (`IdNet.Client.Core/Storage/RoutingSettings.cs`, web UI under the exit-node section of connection settings): persist the LAN list; pass it into `MeshNode.Options` → `Register.Subnets`; only sent when the exit role is on, else omitted (a non-exit node advertising subnets would be misleading).
4. **Destination-aware selection** (`src/IdNet.Core/Mesh/MeshNode.cs`): keep a `_subnetRoutes: list of (Cidr, nodeIdHex)` built from peer directory updates; in `OnTunPacketAsync`, for foreign destinations first match the longest advertised prefix among gateways and send there; fall back to `PickExitPeer()` as today. Rebuild on UpsertPeer / PeerLeft events.
5. **UI/CLI**: extend peers panel + `/api/peers` payload with subnets; CLI table column; settings field (comma-separated CIDRs, like LocalSubnets).
6. **Tests** (`tests/IdNet.Tests`): extend the two-node integration fixture — gateway node registers with Subnets, full-tunnel client sends a packet to that subnet, assert it is delivered to the gateway's TUN side; second test: two gateways, per-subnet routing assertion.

## Risks & Open Questions

- **Overlapping advertisements:** two gateways claiming overlapping CIDRs — longest prefix wins, exact ties are undefined (first in directory order). Document + possibly warn in UI when overlap is detected.
- **Local subnet collision on the client side:** if a full-tunnel client's own LAN equals a remote advertised subnet, its `localSubnets` bypass rule keeps traffic local and it will not reach the mesh copy — same documented limitation as split mode; no fix in v1.
- **Unverified claims (security):** any exit node can advertise arbitrary CIDRs; destination-aware selection trusts the directory. Acceptable under the current trust model (same as `Gateway` flag); server-side validation or per-subnet ACLs are out of scope.
- **DNS for remote-LAN names:** only resolvable via the gateway's upstream resolver configuration; mDNS/LLMNR won't work through the tunnel — users must use IPs or configure DNS on the VM side (knowledge-base doc).
- **Misdeclared CIDRs:** manual declaration sidesteps autodetect edge cases, but a wrong CIDR silently blackholes traffic for that prefix in multi-gateway meshes. Mitigation: UI shows which gateway claims each subnet; keep declarations minimal.
