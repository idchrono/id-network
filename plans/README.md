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
| [OpenWrt Client](features/openwrt-client.md) | Standalone OpenWrt client (`idnet-openwrt`) that joins the mesh, creates a TUN interface and integrates natively with OpenWrt's networking stack (UCI, netifd, dnsmasq, procd). Written in C (or Rust) — no .NET runtime on router hardware; only the `IdNet.Core` protocol logic is reused as reference. | None |
| [Mesh Inter-Device Access](features/mesh-inter-device-access.md) | Enable seamless SSH/RDP/arbitrary TCP access between mesh peers via overlay IP and `*.idnet` DNS on Desktop and Android. Includes peer list UI, CLI, and optional per-peer access control. No protocol changes — leverages existing P2P transport. | None |
| [Hybrid Tunnel Gate + DNS Fallback](features/hybrid-tunnel-gate-dns-fallback.md) | 10s connect timeout so the network only switches to the tunnel when it works; runtime DNS health-check (60s) with automatic fallback to system DNS and auto-restore on both Droid and Desktop. | None |
 | [Windows Client](features/windows-client.md) | Headless `IdNet.WinClient` (`idnet-win.exe`) with the Linux client's base logic — profiles, join links, connect/disconnect, exit-node selection, embedded web UI, single instance, deep links — on a Wintun adapter with `netsh`/P-Invoke routing. No GUI, no extended mode. Built on the shared `IdNet.Client.Core`. | None — `IdNet.Client.Core` + `IClientPlatform` now exist (macos-client); exit-node NAT on Windows may be refused initially |

## Tasks

| Task | Description | Blockers |
|------|-------------|----------|
| [Rename Client Projects](tasks/rename-client-projects.md) | `IdNet.Client` → `IdNet.LinuxClient` (binary `idnet-desktop` → `idnet-linux`) and `IdNet.Droid` → `IdNet.DroidClient` (project/namespace only — package id and APK name untouched). **The `IdNet.Client.Core` extraction half is done** (2026-09-26, macos-client) — what remains is the renames and their build/deploy/doc fallout. | None |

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
