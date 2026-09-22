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
| [Join Links](features/join-links.md) | One-time add-device links (unique token, 10-min TTL, single-use) with a QR code in the server web UI; clients import the profile from the link (deep link / `--config URL`) instead of a JSON file. | None |
| [Auto Server Address](features/auto-server-address.md) | The client config's "server" address is the server's auto-detected WAN IP (pin → HTTP echo → observed UDP source, Host-header fallback); the editable "server host" field is removed from the add-device modal and shown read-only. | None |
| [Server-Controlled DNS](features/server-controlled-dns.md) | DNS becomes a server-side concern: the VPS's built-in resolver serves the mesh (foreign names via a DoH provider configured in the server web UI) and clients get the endpoint from the server at registration — DNS/DoH settings are removed from desktop & Android profiles, and desktop system DNS is redirected automatically. | None |
| [Container Deploy](features/container-deploy.md) | One-SSH install of the server as a container: `deploy-container.sh` builds the version-stamped image, transfers it via `docker save\|ssh load` (engine auto-installed if missing), runs it as a systemd service with data in the host dir `/var/lib/idnet` (survives container removal), opens firewall ports by default, and sets up auto-update (systemd timer, registry or newer local image). Backups become a server feature in the web UI (configure schedule/retention, create now, download the archive), with restore via the deploy script. | None |
| [Chain Connection](features/chain-connection.md) | Nested TUN chain of 2 profiles + full removal of proxy mode: client connects to Server-A normally, then brings up a second tunnel through the first; all app traffic exits via the last link. Socks5Proxy deleted, ProxyMode/ProxyPort fields removed. | Mark space coordination with Extended Mode; profile deletion policy for chain members |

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
| [DNS Improvements](archive/tasks/dns-improvements.md) | task | 2026-09-21 (c2e472d) |
| [DNS-over-HTTPS](archive/features/dns-over-https.md) | feature | 2026-09-21 (5245094) |
| [Android DNS-over-HTTPS](archive/tasks/android-dns-over-https.md) | task | 2026-09-22 (c34e51f) |
