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
| [Static IP Lease](features/static-ip-lease.md) | Persist overlay IP assignments in `clients.json` keyed by `nodeIdHex` so clients keep the same mesh IP across server restarts and long disconnections. | None |
| [Android Chain Connection](features/android-chain-connection.md) | Port chain connection (2-hop nested tunnel) to IdNet.Droid: hop 0 uses VpnService, hop 1 uses LoopbackTun routed through hop 0. Moves full-tunnel and apps settings to global connection UI on MainActivity. Adds chain editing. Removes proxy mode entirely. | Android single-VpnService constraint |
| [Android Connection Settings Refactor](features/android-connection-settings-refactor.md) | Move full-tunnel and apps settings from per-profile editing to global connection settings on the main screen; remove these fields from Profile model; add chain editing in ProfileSettingsActivity. | None |

## Tasks

| Task | Description | Blockers |
|------|-------------|----------|
| [Remove Online Client Updates](tasks/remove-online-client-updates.md) | Полное удаление устаревшего in-band обновления клиентов: UpdateStore, протокольные сообщения, web UI, клиентская загрузка (Desktop/Android), тесты. | Проверить использование Register.Platform и AppVersion.Compare вне update-кода |

## Bugs

| Bug | Description | Blockers |
|-----|-------------|----------|
| [DNS Port 53 Bind Failure](bugs/dns-port-53-bind-failure.md) | Server DNS listener fails permanently on unprivileged starts because default port is 53; needs auto-fallback or safe default. | None |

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
| [Chain Connection](archive/features/chain-connection.md) | feature | 2026-09-23 (cc924cb) |
