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
| [Extended Mode](features/extended-mode.md) | Per-app and per-domain mesh routing: select specific applications and domain zones to route through the idnet mesh while all other traffic remains untouched. Replaces/augments current Proxy Mode with nftables-based process marking and DNS interception. | None |
| [Container Deploy](features/container-deploy.md) | One-SSH install of the **server and the desktop client** as containers on a shared script foundation (`scripts/lib/deploy-common.sh`: stamped images, `docker save\|ssh load` transfer, engine auto-install, one systemd unit per container, host-dir state, env file, `--update`/`--remove [--purge-data]`): the server adds in-web-UI backups (schedule/retention/create now/download, restore via script), opt-in auto-update timer (registry or newer local image) and default-on firewall; the client runs as a **host-network** container (`--device /dev/net/tun --cap-add NET_ADMIN`, `iptables` in the image, optional config upload from file or join-link URL, `--full-tunnel`/`--exit-node`), with namespaced host paths so server and client coexist on one host. | None |
| [OpenWrt Client](features/openwrt-client.md) | Standalone OpenWrt client (`idnet-openwrt`) that joins the mesh, creates a TUN interface and integrates natively with OpenWrt's networking stack (UCI, netifd, dnsmasq, procd). Written in C (or Rust) — no .NET runtime on router hardware; only the `IdNet.Core` protocol logic is reused as reference. | None |
| [Android Chain Connection](features/android-chain-connection.md) | Port chain connection (2-hop nested tunnel) to IdNet.Droid: hop 0 uses VpnService, hop 1 uses LoopbackTun routed through hop 0. Moves full-tunnel and apps settings to global connection UI on MainActivity. Adds chain editing. Removes proxy mode entirely. | Android single-VpnService constraint |
| [In-Session Auto-Reconnect](features/auto-reconnect.md) | Detect in-session tunnel death (silent TUN pump exit, overlay IP reassignment) in IdNet.Droid and IdNet.Desktop and re-establish the connection with the same profile/chain: bounded retries (10 attempts, 1s→30s backoff) then a visible "press Connect" error. In-session only — no auto-connect after process death. | None |
| [Mesh Inter-Device Access](features/mesh-inter-device-access.md) | Enable seamless SSH/RDP/arbitrary TCP access between mesh peers via overlay IP and `*.idnet` DNS on Desktop and Android. Includes peer list UI, CLI, and optional per-peer access control. No protocol changes — leverages existing P2P transport. | None |

## Tasks

| Task | Description | Blockers |
|------|-------------|----------|

## Bugs

| Bug | Description | Blockers |
|-----|-------------|----------|

## Archive

| Item | Kind | Completed |
|------|------|-----------|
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
