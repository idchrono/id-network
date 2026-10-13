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
| [Client Self-Updates via Server Download Endpoint](features/client-auto-update.md) | Hybrid auto update: deploy-server.sh uploads all client artifacts to a server downloads dir (last 3 versions kept), served on a new public `/downloads` port (default 8789, static files only); version + per-artifact SHA-256 announced over the authenticated control channel (`registered.update`, optional field — old builds interop unchanged); clients check after registration, manual **Update** button or opt-in `autoUpdate` downloads/verifies/replaces/restarts (Linux/macOS/Windows; Android APK via PackageInstaller in phase 3). Re-introduces the capability removed by remove-online-client-updates with a different delivery model. | None — decisions confirmed: variant C, separate port, N=3 retention, Android deferred to phase 3 |
| [Publish Client Releases from the Admin Web UI](features/release-upload-web-ui.md) | Replace deploy-server.sh's rsync+jq publish step with an upload surface in the loopback admin UI: PUT artifacts + transactional publish (server-side SHA-256, manifest merge, prune to 3, rollback via DELETE), mutable catalog holder so announcements hot-reload without restart; build stays local, `--no-clients` becomes the script default. | **Implemented** 2026-10-11 (uncommitted — see plan's Implementation Result); open = manual browser check (ssh -L upload/publish/delete flow) + live registration announcement after publish |
| [Per-Client DNS Egress Modes](features/client-dns-modes.md) | Machine-wide choice (Routing → DNS, `routing.json`) of where foreign-name lookups go: direct DoH from the client's own IP (new default), tunnel DoH through the mesh, or today's gateway-served path — driven by the existing local resolver + system-DNS redirection with `ForwardMode.Doh`, so no protocol/server changes and old builds keep the gateway-steering path. v1 = all desktops (Linux SO_MARK escape, macOS/Windows provider host routes; redirection seams exist since 1ac6da5); Android follow-up revives `TunDnsResponder`. **Implemented** in `24f9267` + `31626ef`, settings moved out of profiles 2026-10-08; open = manual per-platform WAN/teardown checks. | None — remaining work is manual verification on Linux, macOS, Windows |

## Tasks

| Task | Description | Blockers |
|------|-------------|----------|
| [Server Web UI → React](tasks/server-web-ui-react.md) | Port the server's embedded web control plane (admin SPA, join page, downloads index) to Vite + React single-file builds committed into `Web/static` (client-migration pattern); C# drops its two template-substitution renderers; vendored qr.js replaced by npm qrcode. | Manual loopback parity + join/downloads browser checks pending (plan AC 4-6); changes uncommitted. Multi-entry caveat resolved (per-page builds). Stale-dist guard still deferred until CI exists |


## Bugs

| Bug | Description | Blockers |
|-----|-------------|----------|
| [Windows: per-domain exit rules silently inert (DNS observation dead)](bugs/windows-exit-rules-dns-observation.md) | Windows rules never steer because the IP→domain map is never fed: resolver can't bind :53 (ICS holds it), upstream capture ignores DHCP-assigned DNS, ifindex→registry mapping depends on absent `InterfaceIdx` values, and only one adapter is overridden while dnscache queries all in parallel. Fix: robust adapter mapping, DHCP capture, all-adapter override, loopback-marker bind fallback, inert-state diagnostics. | Implemented 2026-10-13 (uncommitted) — live verification on incident host irbis remains: DHCP capture, multi-adapter override/restore, bind chain + no dnscache loop, marker cleanup, A/B/A egress check |
| [Stale endpoint after peer restart deadlocks the handshake](bugs/stale-endpoint-handshake-deadlock.md) | After a member restarts, peers HsInit-loop at its stale NAT port forever: no relay fallback while any candidate exists and no endpoint-refresh propagation outside join snapshots. Fix: dual-copy handshake retries (candidate + relay) after N failures; server broadcasts PunchHint on observed-endpoint change. | **Implemented** 2026-10-13 (uncommitted — see plan's Implementation Result); open = live check on the incident pair (AC5, curl desktop from ubuntu-dev post-restart) |
| [Local mesh resolver answers NXDOMAIN for the node's own name](bugs/resolver-self-name-nxdomain.md) | The client-side `*.idnet` zone is built from the peer list only, so a desktop cannot resolve its own `<name>.<network>.idnet`; fix by consulting an optional self-provider in MeshDeviceDirectory wired at both client zone construction sites (Engine local resolver + GatewayDns). | **Implemented** 2026-10-12 (uncommitted — see plan's Implementation Result); open = manual browser check on a real connected desktop |

## Archive

| Item | Kind | Completed |
|------|------|-----------|
| [LAN Access Through Exit Node](archive/features/exit-node-lan-access.md) | feature | 2026-10-07 (c6d3cf2) |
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
| [Captured Domains Grouping](archive/features/captured-domains-grouping.md) | feature | 2026-10-06 (d669148; Linux suite verified same day, 680/680) |
| [Per-Domain Rules Take Precedence Over Gateway Selection](archive/features/rules-override-gateway-pick.md) | feature | 2026-10-07 (8bd0e01, merged via 3e3801f; live A/B/A verified on the production mesh same day) |
| [Client Web UI → React](archive/tasks/client-web-ui-react.md) | task | 2026-10-08 (f41c5fb sources, 352b099 atomic swap + scripts/ui-build.sh; live-tunnel scenarios deferred to deployment-time verification) |
