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
| [Mesh Inter-Device Access](features/mesh-inter-device-access.md) | Enable seamless SSH/RDP/arbitrary TCP access between mesh peers via overlay IP and `*.idnet` DNS on Desktop and Android. Includes peer list UI, CLI, and optional per-peer access control. No protocol changes — leverages existing P2P transport. | None |
| [LAN Access Through Exit Node](features/exit-node-lan-access.md) | Let mesh devices reach the physical LAN behind an exit node (e.g. a VM running `idnet-client-linux --exit-node`): manual subnet declaration, directory propagation, destination-aware exit selection for full-tunnel Linux clients. v1 = Linux desktop + full tunnel only; split-mode routes and other platforms deferred to v2. | None — additive optional protocol fields; single-gateway path already works via full tunnel today |
| [Per-Domain Exit-Node Routing](features/exit-node-domain-rules.md) | Route internet traffic through different exit-nodes by destination domain: persisted default exit-node + ordered regex rules in `routing.json` (hot-reloaded, web UI + CLI), enforced via an IP→domain map fed by an opt-in local DNS forwarding resolver. v1 = Linux desktop; no protocol/server changes. | Coordinate `OnTunPacketAsync` selection precedence with LAN Access Through Exit Node when it lands; decide rules-present vs explicit flag for enabling DNS observation before implementation |
| [Domain Capture Mode](features/exit-node-domain-capture.md) | The iterative "run app → see its domains → add rules" loop: observe-only mode that enables DNS observation with zero rules, a full session capture registry (counts + timestamps, persisted to `captured-domains.json`), and one-shot bulk rule creation from it via web UI checkboxes and CLI. Builds on Per-Domain Exit-Node Routing; pick path untouched, no protocol/server changes. | None — additive over the implemented domain-rules plumbing; v2 subdomain-family grouping now tracked as Captured Domains Grouping |
| [Captured Domains Grouping](features/captured-domains-grouping.md) | The "Captured domains" panel groups captured names by registrable domain (PSL-based eTLD+1, embedded list with last-two-labels fallback); checking a family adds ONE parent-domain rule covering all its subdomains at once. Web UI only — CLI and routing.json shape untouched; resolves the v2 open question from Domain Capture Mode. | None — additive over implemented capture mode; PSL snapshot needs occasional refresh (degrades gracefully) |
| [Local Exit Node](features/local-exit-node.md) | "Local" as a first-class exit-node choice in Routing rules/default AND the Connection picker: domains mapped to local — and, when the default is local, all unmapped traffic — leave via this machine's own internet through per-destination policy routing driven by the DNS observation map. v1 = Linux desktop (+ macOS phase 2); no protocol/server changes. | Confirm semantics before implementation: a local DEFAULT means ALL unmapped traffic exits this machine (inverts "every connection is full tunnel") |
| [Per-Domain Rules Take Precedence Over Gateway Selection](features/rules-override-gateway-pick.md) | Matched per-domain exit rules apply regardless of the node selected on the Connection page — selection becomes the fallback for unmatched traffic instead of an absolute override (inverts "a real pick dominates everything"). New `RuleGatewaysFor` core hook + LocalExitRouter unsuppression; no protocol/server changes. | Coordinate destination-aware precedence with LAN Access Through Exit Node when it lands |
| [Desktop Platform Parity](features/desktop-platform-parity.md) | Bring the macOS + Windows clients to behavioral parity with Linux: per-destination local-exit routing and system-DNS redirection on Windows (adapter DNS override, no kernel code), exit-node role via managed pf NAT block on macOS. Windows exit-node role stays refused by name (WFP driver = v2). No protocol/server changes — platform seam only. | None — capability flips are platform-code-only; Engine/LocalExitRouter already drive everything platform-agnostically |
| [Per-Client DNS Egress Modes](features/client-dns-modes.md) | Per-profile choice of where foreign-name lookups go: direct DoH from the client's own IP (new default), tunnel DoH through the mesh, or today's gateway-served path — driven by the existing local resolver + system-DNS redirection with `ForwardMode.Doh`, so no protocol/server changes and old builds keep the gateway-steering path. v1 = Linux desktop; Android/macos/Windows follow-ups. | Coordinate EnsureLocalDns redirect conditions with Desktop Platform Parity when it lands; verify dnsMode=gateway interaction with Local Exit Node LOCAL-default |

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
| [Client Web UI: NavBar + Page Split](archive/features/client-web-navbar.md) | feature | 2026-09-26 (d8cce2a) |
| [macOS Client](archive/features/macos-client.md) | feature | 2026-09-26 (817b6c5) |
| [Windows Client](archive/features/windows-client.md) | feature | 2026-09-30 (8ba7033) |
| [Gateway DNS via DoH](archive/features/gateway-doh-dns.md) | feature | 2026-10-06 (0661aab) |
