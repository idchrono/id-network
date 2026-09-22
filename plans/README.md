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

## Tasks

| Task | Description | Blockers |
|------|-------------|----------|
| [Android DNS-over-HTTPS](tasks/android-dns-over-https.md) | Port the desktop DoH feature (plan dns-over-https) to IdNet.Droid: the phone's resolver is pointed at 127.0.0.1 and answered on the VPN tunnel fd (Core TunDnsResponder + TunIp codec), foreign names over DohClient with a direct/tunnel egress route (VpnService.Protect seam), pre-resolved provider host pinned in the responder as the recursion guard, plain-UDP fallback, profile fields + edit UI + connect validation. | None |

## Bugs

| Bug | Description | Blockers |
|-----|-------------|----------|
| _(none yet)_ | | |

## Archive

| Item | Kind | Completed |
|------|------|-----------|
| [DNS Improvements](archive/tasks/dns-improvements.md) | task | 2026-09-21 (c2e472d) |
| [DNS-over-HTTPS](archive/features/dns-over-https.md) | feature | 2026-09-21 (5245094) |
