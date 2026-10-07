---
type: feature
status: completed
created: 2026-09-28
updated: 2026-10-07
completed: 2026-10-07 (c6d3cf2)
---

# LAN Access Through Exit Node (Subnet Router)

## Summary

Let mesh devices reach the physical local network behind an exit node — e.g. a VM running `idnet-client-linux --exit-node` that sits on a home/office LAN, so other devices connected to the IdNet.Server network can access its NAS/printers/servers by IP. v1 covers Linux desktop clients in full-tunnel mode (both the TUN-default and the LOCAL-default base of Local Exit Node) and manual subnet declaration on the gateway side; it adds the "subnet router" half of inter-device access explicitly excluded from `mesh-inter-device-access.md`.

## Context

- **Gateway side already works.** An exit node forwards any decrypted packet out its physical interfaces: `OnData` writes every received IP packet to the local TUN without a destination filter (`src/IdNet.Core/Mesh/MeshNode.cs:731-770`), and `ExitNode.SetupNat()` enables ip_forward + MASQUERADE/FORWARD for overlay sources toward any destination (`src/IdNet.Core/Net/ExitNode.cs:17-32`). Return traffic is handled by conntrack — no configuration on the LAN side.
- **Full-tunnel clients already send everything into the TUN — in TUN-default mode.** `SetupFullTunnel` installs a catch-all rule into policy table 200 (`src/IdNet.Core/Net/NetConfig.cs:51-75`), and non-overlay destinations are routed through an exit peer in `OnTunPacketAsync` → `PickExitPeer(ip)` (`MeshNode.cs:376-430`). So a single-gateway mesh can reach an exit node's LAN today, as a side effect of full-tunnel mode.
- **`PickExitPeer` is already destination-aware.** It takes the destination IP and resolves matched-rule gateways (`Options.RuleGatewaysFor`, rules-override-gateway-pick, `8bd0e01`) → preferred gateway → policy candidates (`Options.GatewayCandidatesFor`, plan exit-node-domain-rules) → anchored → first available (`MeshNode.cs:474-493`). Subnet-based selection must plug into this resolution, not sit beside it as a second selector.
- **Gap 1 — no subnet advertisement.** `Register`/`PeerEntry` carry only the `Gateway` and `Dns` flags (`src/IdNet.Core/Protocol/Control.cs:52-62`, :94-104); the server mirrors them on its `Member` record (`src/IdNet.Core/Coordination/CoordinationServer.cs:124`, :334-336, :587). Nothing tells peers which physical networks a gateway can reach, so clients cannot route per-subnet and UIs cannot display it.
- **Gap 2 — the gateway pick ignores reachability.** With several gateways in the mesh (e.g. VM-A exposing LAN A, VM-B providing internet), a packet for LAN A follows the preferred gateway (or the first available) and is blackholed if that is VM-B. A preferred gateway currently short-circuits everything below it in `PickExitPeer` (only a matched domain rule outranks it).
- **Gap 3 — LOCAL-default never reaches the mesh.** When the effective default is "this device (own internet)", `LocalExitRouter` removes the catch-all rule (`src/IdNet.Client.Core/Tunnel/LocalExitRouter.cs:62-100`) and only per-IP `/32` into-tunnel rules (`NetConfig.AddTunnelRoute`, `NetConfig.cs:140`) enter the TUN — the router's own per-domain ones, plus pinned DoH-provider routes owned by `DohProviderRoutes` in `tunnel-doh` mode (plan client-dns-modes, `24f9267`). Packets for an advertised LAN leave via the physical interface and never reach `MeshNode`.
- **Trust model:** `AuthMac` covers only network id + node id + pubkey (`Membership.ComputeMacForNetwork`, `Control.cs:144`) — advertised subnets would be unverified claims, the same trust level as the existing `Gateway` flag.
- **Protocol tolerance:** `ControlMessage.Json` (`Control.cs:155`) does not reject unmapped members, so an optional new field is ignored by old builds in both directions.
- **DNS since client-dns-modes (`24f9267`).** Full-tunnel desktop clients now default to `direct-doh`: all system :53 is redirected to the session's loopback resolver, which answers `*.idnet` from the directory and sends every other name over DoH to a public provider. Only `gateway` mode still sends :53 into the tunnel — steered to the selected gateway's resolver, which itself forwards foreign names over DoH (gateway-doh-dns), not to the gateway's LAN resolver. `LocalExitRouter` now also takes an `excluded` predicate (pinned provider IPs) and raises `ModeChanged` after a base switch.
- Related plans: `mesh-inter-device-access.md` (overlay-to-overlay access; LAN-to-LAN explicitly excluded there), archived `rules-override-gateway-pick.md` (landed in `8bd0e01` — its rule loop now tops the same `PickExitPeer` resolution; precedence agreed below), open `client-dns-modes.md` (DNS front door + provider routes, see above), archived `client-exit-node-selection.md`, `exit-node-domain-rules.md`, `local-exit-node.md`.

## Scope

**Included (v1):**
- Manual subnet declaration on the exit node: a list of reachable LAN CIDRs in device-local routing settings (web UI + CLI, persisted next to LocalSubnets in `src/IdNet.Client.Core/Storage/RoutingSettings.cs`); sent at registration only while the exit-node role is active.
- Protocol: optional `LanSubnets` field on `Register` and `PeerEntry` (named to avoid confusion with `Registered.Subnet`, the overlay CIDR); server stores it on `Member` and relays it through every directory broadcast. Old clients/servers ignore it — mixed-version meshes degrade to today's behavior.
- Destination-aware exit selection inside `PickExitPeer`: a foreign destination inside a CIDR advertised by a live gateway goes to that gateway (longest prefix wins); no advertisement → current behavior unchanged.
- LOCAL-default base: `LocalExitRouter` installs into-tunnel rules for advertised CIDRs so remote-LAN traffic enters the TUN.
- UI/CLI: advertised subnets shown per peer (web UI peers panel + `/api/peers` payload; `idnet-client-linux peers` output); settings field for own LANs when exit-node is enabled.
- Integration tests: full-tunnel client reaches a declared subnet through the gateway; two-gateway mesh routes each subnet to its advertiser; LOCAL-default routes the subnet into the tunnel.

**Excluded:**
- Split-mode route installation on clients (v2 — needs per-subnet `route via <overlay-ip>` in split mode).
- macOS, Windows and Android clients (Linux desktop first, decided 2026-09-28). Core changes must stay null-safe; platform route methods for CIDRs get `PlatformNotSupported`/no-op stubs where needed.
- Auto-detection of subnets from the gateway's interfaces (manual list only; Tailscale-style autodetect later if needed).
- DNS names inside remote LANs: not resolvable in v1 in any DNS mode — `direct-doh`/`tunnel-doh` (the default) send foreign names to a public DoH provider, and `gateway` mode reaches the gateway's mesh resolver, which also forwards over DoH rather than to its LAN's DNS server. Querying a LAN DNS server by IP doesn't work either: the redirection (DoH modes) or the steering rule (`gateway`) captures every :53. mDNS/LLMNR do not traverse the tunnel. Users address LAN hosts by IP. Documented limitation, no code; split DNS (per-suffix forwarding to an advertising gateway) is a follow-up.
- Per-subnet access control (existing per-peer rules apply to peer-addressed traffic only).
- IPv6.

## Status: Completed (2026-10-07 — c6d3cf2)

## Acceptance Criteria

- [ ] Exit node with `--exit-node` and a declared LAN CIDR advertises it: other clients see the subnet in `/api/peers`, CLI output, and their local directory after (re)registration. A non-exit node never advertises, even with a saved list.
- [ ] Full-tunnel Linux client reaches an IP inside the gateway's declared LAN end-to-end (ping + TCP), with no manual routes on either side; return traffic works via MASQUERADE/conntrack.
- [ ] With two gateways advertising different subnets, a full-tunnel client sends each subnet's traffic to its advertiser — **even when a different gateway is explicitly selected** — while internet traffic still follows the selected/default gateway.
- [ ] With the effective default "this device (own internet)" (LOCAL-default), an advertised subnet is still reached through its gateway; the into-tunnel rules appear/disappear as the gateway joins/leaves and are removed on disconnect and by `cleanup-routing`.
- [ ] No advertisement for a destination → behavior identical to today.
- [ ] Old clients and old servers interoperate: new field ignored in both directions; no registration failures or protocol errors on mixed versions.
- [ ] Declared subnets are validated as IPv4 CIDRs at save time (web UI + CLI); invalid values rejected with a clear error.
- [ ] Integration tests cover two-gateway selection, single-subnet reachability and LOCAL-default routing; full test suite green.

## Approach

1. **Protocol** (`src/IdNet.Core/Protocol/Control.cs`): add `List<string>? LanSubnets` (JSON-ignored when null) to `Register` and `PeerEntry`. No MAC change — subnets are not part of the membership identity.
2. **Server relay** (`CoordinationServer.cs`): add `LanSubnets` to `Member` next to `IsGateway`/`ServesDns`; set it on (re)registration (:334-336, :393) as `reg.Gateway ? reg.LanSubnets : null` — same authority rule as `ServesDns`; emit it in the `PeerEntry` projection (:587), which feeds `Registered.Peers`, `PeerJoined` and directory refreshes. No new message types (avoids KnownTypes churn). Drop malformed entries server-side (not IPv4 CIDR) rather than rejecting the registration.
3. **Client settings + registration** (`RoutingSettings.cs`, `Web/RoutingEndpoints.cs`, web UI exit-node section): persist `advertisedSubnets` beside `localSubnets` in the same file (device-local, hot-reloaded); validate as IPv4 CIDRs on save. Pass the list into `MeshNode.Options` from `Engine` (`src/IdNet.Client.Core/Tunnel/Engine.cs:452`, next to `AdvertiseGateway: p.ExitNode`) → `Register.LanSubnets`, only when `AdvertiseGateway` is on. A settings change while connected takes effect on the next (re)registration (v1; live re-advertise is a follow-up).
4. **Destination-aware selection** (`src/IdNet.Core/Mesh/MeshNode.cs`): keep `Peer.LanSubnets` (parsed CIDRs) from directory updates and a snapshot `_subnetRoutes: (network, prefixLen, nodeIdHex)[]` sorted by prefix length descending, rebuilt on UpsertPeer / PeerLeft / gateway flag change. In `PickExitPeer(destinationIp)`, when the destination is non-null and not overlay space, take the longest matching prefix whose node passes `TryGetAdvertisedGateway`; a dead/demoted advertiser falls through. Exact-prefix ties: first in directory order (stable sort by node id for determinism). **Precedence** (agreed with `rules-override-gateway-pick.md`):
   1. matched per-domain rule (explicit user intent);
   2. advertised subnet (the only gateway that can reach the address);
   3. preferred gateway → anchored → first available (today's fallback).

   rules-override-gateway-pick has landed (8bd0e01): insert the subnet check between its rule loop and the preferred gateway — final order matched rule → advertised subnet → selection, per the agreed precedence. The DNS-steering branch (`MeshNode.cs:390-397`) is unaffected: it calls `PickExitPeer()` without a destination. Expose `IReadOnlyList<(string Cidr, string NodeIdHex)> AdvertisedSubnetRoutes` (and a `Changed` event or a polled version stamp) for the client layer. The subnet check goes after the `destinationIp is not null` rule loop only — the DNS-steering call and `ActiveGatewayNodeId` (`MeshNode.cs:538`) pass no destination and stay unaffected.
5. **LOCAL-default routing** (`LocalExitRouter.cs`, `IClientPlatform`, `NetConfig.cs`): add CIDR-capable `AddTunnelSubnet(string cidr)` / `RemoveTunnelSubnet(string cidr)` to `IClientPlatform` (Linux: `ip rule add to <cidr> priority PrioTunnel lookup 200`, delete-then-add like `AddTunnelRoute`; other platforms: stub per Scope). In `ApplyLocked`, when `_isLocalMode` (and no real pick is active), the desired tunnel-subnet set = all CIDRs from `AdvertisedSubnetRoutes`; in TUN-default mode the set is empty (the catch-all already covers them). Diff-apply via `ApplySet`, mirror the set into the existing state file so `cleanup-routing` removes leftovers, remove on `Dispose`. Re-run `Apply()` on mesh directory changes (new trigger next to map/policy/preferred changes). Keep the subnet set separate from the per-IP sets: the `excluded` predicate (DoH provider IPs) applies to `/32`s only, and `ModeChanged` must still fire only after all sets converged. Note the user's own `localSubnets` bypass rules (priority 98) still win over these — see Risks. **Linux priority-100 hazard:** `Install/RemoveGlobalTunnelDefault` delete the catch-all with `ip rule del priority 100` and no selector, which removes the *first* rule at that priority — possibly a subnet rule. Either give subnet rules their own slot (e.g. 99, still above the catch-all) or make the catch-all deletion selective; add a test for a LOCAL→TUN→LOCAL switch with subnets applied.
6. **UI/CLI**: add `lanSubnets` to `MeshPeer` (`src/IdNet.Core/Protocol/Control.cs:114`, built in `MeshNode.GetPeers` at `MeshNode.cs:355`) → `/api/peers` (`Web/PeersEndpoints.cs`, `PeerView` at `App/DesktopApp.cs:142`) → peers panel column + `Cli/PeersCommand.cs` table column; settings field (comma-separated CIDRs, like LocalSubnets) shown when exit-node is enabled. Show an overlap warning in the peers panel when two gateways claim overlapping prefixes.
7. **Tests** (`tests/IdNet.Tests`): protocol round-trip with/without the field (old-build JSON); `PickExitPeer` unit tests — longest prefix, dead advertiser fallthrough, subnet beats preferred, no match → today's order; extend the two-node integration fixture — gateway registers with `LanSubnets`, full-tunnel client sends a packet to that subnet, assert it is delivered to the gateway's TUN; two gateways, per-subnet routing assertion; `LocalExitRouter` test with a fake platform asserting tunnel-subnet add/remove across mode switch and directory change.
8. **Docs**: knowledge-base entry via the `knowledge-base` skill (subnet router setup on the VM, DNS limitation, local-subnet collision, overlap behavior); update `plans/README.md` row on completion.

## Risks & Open Questions

- **Precedence vs per-domain rules:** a domain rule pointing to gateway X for a name that resolves into a LAN advertised by gateway Y sends the traffic to X and blackholes it. Accepted — rules are explicit intent; documented. Revisit if users hit it.
- **Overlapping advertisements:** two gateways claiming overlapping CIDRs — longest prefix wins, exact ties fall to directory order. Documented + UI warning.
- **Local subnet collision on the client side:** if a client's own `localSubnets` overlaps a remote advertised subnet, the bypass rule (priority 98) keeps traffic local and it will not reach the mesh copy — same documented limitation as split mode; no fix in v1.
- **Unverified claims (security):** any exit node can advertise arbitrary CIDRs, including `0.0.0.0/1`-style ranges that would hijack internet traffic past the preferred gateway. Mitigation in v1: the server and client reject prefixes shorter than /8 and the overlay space; otherwise acceptable under the current trust model (same as `Gateway` flag); per-subnet ACLs out of scope.
- **LOCAL-default rule churn:** directory flaps re-apply ip rules; diff-apply keeps it to the delta. Failed adds stay out of "applied" and retry on the next change (existing `ApplySet` contract).
- **DNS for remote-LAN names:** not resolvable in v1 (see Scope → Excluded) — since client-dns-modes no client path reaches the gateway's LAN resolver, and :53 to a LAN DNS server IP is captured locally. Users must use IPs (knowledge-base doc). Follow-up candidate: gateways advertise a search suffix with their subnets and the client's local resolver forwards that suffix to the advertising gateway.
- **Misdeclared CIDRs:** manual declaration sidesteps autodetect edge cases, but a wrong CIDR silently blackholes traffic for that prefix (now in single-gateway meshes too, since an advertised subnet beats the preferred gateway). Mitigation: UI shows which gateway claims each subnet; keep declarations minimal.
- **Settings change while connected:** v1 needs a reconnect for a gateway's own list to propagate. Open: re-send `Register` on change (server already handles re-registration) — decide during implementation.
