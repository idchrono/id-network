# IdNet Plans

## Rules

- An item (feature / task / bug) lives in `plans/<kind>/` while it is open and is listed in the matching table below.
- When an item is done:
  1. Mark it in its file: `## Status: Completed (<date> — <commit/PR>)`.
  2. Move the file to `plans/archive/<kind>/` with `git mv` (so history keeps the rename, not delete+add).
  3. Remove the item from its table below and add a row to the Archive table.
- Archived files are frozen — no further edits except history corrections.

## Features

| Feature | Description | Blockers |
|---------|-------------|----------|
| [LAN Access Through Exit Node](features/exit-node-lan-access.md) | Let mesh devices reach the physical LAN behind an exit node (e.g. a VM running `idnet-client-linux --exit-node`): manual subnet declaration, `LanSubnets` directory propagation, subnet-aware `PickExitPeer` (rule → advertised subnet → selection) and into-tunnel subnet rules for the LOCAL-default base. v1 = Linux desktop full tunnel; split-mode routes and other platforms deferred to v2. | None — additive optional protocol fields; precedence agreed with Per-Domain Rules Take Precedence |
| [Captured Domains Grouping](features/captured-domains-grouping.md) | The "Captured domains" panel groups captured names by registrable domain (PSL-based eTLD+1, embedded list with last-two-labels fallback); checking a family adds ONE parent-domain rule covering all its subdomains at once. Web UI only — CLI and routing.json shape untouched; resolves the v2 open question from Domain Capture Mode. | None — additive over implemented capture mode; PSL snapshot needs occasional refresh (degrades gracefully) |
| [Per-Domain Rules Take Precedence Over Gateway Selection](features/rules-override-gateway-pick.md) | Matched per-domain exit rules apply regardless of the node selected on the Connection page — selection becomes the fallback for unmatched traffic instead of an absolute override (inverts "a real pick dominates everything"). New `RuleGatewaysFor` core hook + LocalExitRouter unsuppression; no protocol/server changes. | None — combined order with LAN Access Through Exit Node agreed (rule → advertised subnet → selection) |
| [Per-Client DNS Egress Modes](features/client-dns-modes.md) | Per-profile choice of where foreign-name lookups go: direct DoH from the client's own IP (new default), tunnel DoH through the mesh, or today's gateway-served path — driven by the existing local resolver + system-DNS redirection with `ForwardMode.Doh`, so no protocol/server changes and old builds keep the gateway-steering path. v1 = all desktops (Linux SO_MARK escape, macOS/Windows provider host routes; redirection seams exist since 1ac6da5); Android follow-up revives `TunDnsResponder`. | None — Local Exit Node interaction resolved in the plan (tunnel-doh adds provider routes in LOCAL-default) |

## Tasks

| Task | Description | Blockers |
|------|-------------|----------|

## Bugs

| Bug | Description | Blockers |
|-----|-------------|----------|

## Archive

| Item | Kind | Completed |
|------|------|-----------|
| [Container Deploy](archive/features/container-deploy.md) | feature | 2026-09-24 (034e97c) |
| [Join Links](archive/features/join-links.md) | feature | 2026-09-21 (0e1c325) |
| [Auto Server Address](archive/features/auto-server-address.md) | feature | 2026-09-22 (d0ecd15) |
| [DNS Improvements](archive/tasks/dns-improvements.md) | task | 2026-09-21 (c2e472d) |
| [DNS-over-HTTPS](archive/features/dns-over-https.md) | feature | 2026-09-21 (5245094) |
| [Android DNS-over-HTTPS](archive/tasks/android-dns-over-https.md) | task | 2026-09-22 (c34e51f) |
| [Server-Controlled DNS](archive/features/server-controlled-dns.md) | feature | 2026-09-23 (1801df0) |
| [Chain Connection](archive/features/chain-connection.md) | feature | 2026-09-23 (cc924cb) |
| [DNS Port 53 Bind Failure](archive/bugs/dns-port-53-bind-failure.md) | bug | 2026-09-24 (0244dff) |
| [Remove Online Client Updates](archive/tasks/remove-online-client-updates.md) | task | 2026-09-24 (284f97b) |
| [Static IP Lease](archive/features/static-ip-lease.md) | feature | 2026-09-24 (b6be180) |
| [Android Connection Settings Refactor](archive/features/android-connection-settings-refactor.md) | feature | 2026-09-24 (d6c86b8) |
| [Android Chain Connection](archive/features/android-chain-connection.md) | feature | 2026-09-24 (2315fe5, d6c86b8) |
| [Remove Containerization](archive/tasks/remove-containerization.md) | task | 2026-09-25 (cf5cc8b) |
| [Extended Mode](archive/features/extended-mode.md) | feature | 2026-09-24 (4cbe8ae) |
| [In-Session Auto-Reconnect](archive/features/auto-reconnect.md) | feature | 2026-09-25 (923bde4) |
| [Client Exit-Node Selection](archive/features/client-exit-node-selection.md) | feature | 2026-09-25 (f639c64, 83338ba) |
| [Mesh Inter-Device Access](archive/features/mesh-inter-device-access.md) | feature | 2026-09-25 (b751d00; manual device checks remain as deployment-time verification) |
| [Client Web UI: NavBar + Page Split](archive/features/client-web-navbar.md) | feature | 2026-09-26 (d8cce2a) |
| [macOS Client](archive/features/macos-client.md) | feature | 2026-09-26 (817b6c5) |
| [Windows Client](archive/features/windows-client.md) | feature | 2026-09-30 (8ba7033) |
| [Per-Domain Exit-Node Routing](archive/features/exit-node-domain-rules.md) | feature | 2026-10-02 (4f3e0b5, 8c2ecbe, e9f0c7b) |
| [Local Exit Node](archive/features/local-exit-node.md) | feature | 2026-10-04 (08694ca; follow-up fix 1bdb01a) |
| [Desktop Platform Parity](archive/features/desktop-platform-parity.md) | feature | 2026-10-04 (1ac6da5) |
| [Domain Capture Mode](archive/features/exit-node-domain-capture.md) | feature | 2026-10-05 (f26f671) |
| [Gateway DNS via DoH](archive/features/gateway-doh-dns.md) | feature | 2026-10-06 (0661aab) |
