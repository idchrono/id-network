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
| [Container Deploy](features/container-deploy.md) | One-SSH install of the server as a container: `deploy-container.sh` builds the version-stamped image, transfers it via `docker save\|ssh load` (engine auto-installed if missing), runs it as a systemd service with data in the host dir `/var/lib/idnet` (survives container removal), opens firewall ports by default, and sets up auto-update (systemd timer, registry or newer local image). Backups become a server feature in the web UI (configure schedule/retention, create now, download the archive), with restore via the deploy script. | None |
| [Chain Connection](features/chain-connection.md) | Nested TUN chain of 2 profiles + full removal of proxy mode: client connects to Server-A normally, then brings up a second tunnel through the first; all app traffic exits via the last link. Socks5Proxy deleted, ProxyMode/ProxyPort fields removed. | Mark space coordination with Extended Mode; profile deletion policy for chain members |
| [Desktop Container Deploy](features/desktop-container-deploy.md) | One-SSH install of the desktop client as a **host-network** container (VPN for the whole host, "as before"): the client image gains `iptables` (DNS redirect + exit-node NAT), `deploy-desktop-container.sh` builds the stamped image, transfers it via `docker save\|ssh load`, and runs it under systemd as `docker run --network host --device /dev/net/tun --cap-add NET_ADMIN` with state in a host dir, optional config upload, `--full-tunnel`/`--exit-node`, firewall, `--update`/`--remove`. | None |
| [OpenWrt Client](features/openwrt-client.md) | Standalone OpenWrt client (`idnet-openwrt`) that joins the mesh, creates a TUN interface and integrates natively with OpenWrt's networking stack (UCI, netifd, dnsmasq, procd). Written in C (or Rust) — no .NET runtime on router hardware; only the `IdNet.Core` protocol logic is reused as reference. | None |

## Tasks

| Task | Description | Blockers |
|------|-------------|----------|
| _(none open)_ | | |

## Bugs

| Bug | Description | Blockers |
|-----|-------------|----------|
| _(none yet)_ | | |

## Archive

| Item | Kind | Completed |
|------|------|-----------|
| [Join Links](archive/features/join-links.md) | feature | 2026-09-21 (0e1c325) |
| [Auto Server Address](archive/features/auto-server-address.md) | feature | 2026-09-22 (d0ecd15) |
| [DNS Improvements](archive/tasks/dns-improvements.md) | task | 2026-09-21 (c2e472d) |
| [DNS-over-HTTPS](archive/features/dns-over-https.md) | feature | 2026-09-21 (5245094) |
| [Android DNS-over-HTTPS](archive/tasks/android-dns-over-https.md) | task | 2026-09-22 (c34e51f) |
| [Server-Controlled DNS](archive/features/server-controlled-dns.md) | feature | 2026-09-23 (1801df0) |
