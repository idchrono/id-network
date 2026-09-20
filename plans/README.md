# IdNet Plans

## Features

| Feature | Description | Blockers |
|---------|-------------|----------|
| [Extended Mode](features/extended-mode.md) | Per-app and per-domain mesh routing: select specific applications and domain zones to route through the idnet mesh while all other traffic remains untouched. Replaces/augments current Proxy Mode with nftables-based process marking and DNS interception. | None |
| [Join Links](features/join-links.md) | One-time add-device links (unique token, 10-min TTL, single-use) with a QR code in the server web UI; clients import the profile from the link (deep link / `--config URL`) instead of a JSON file. | None |
| [Auto Server Address](features/auto-server-address.md) | The client config's "server" address is the server's auto-detected WAN IP (pin → HTTP echo → observed UDP source, Host-header fallback); the editable "server host" field is removed from the add-device modal and shown read-only. | None |

## Tasks

| Task | Description | Blockers |
|------|-------------|----------|
| [DNS Improvements](tasks/dns-improvements.md) | Remaining DNS quality items: response TTL caching, negative caching, EDNS(0), cache cleanup perf, metrics, configurable timeouts, retry/backoff | None |

## Bugs

| Bug | Description | Blockers |
|-----|-------------|----------|
| _(none yet)_ | | |
