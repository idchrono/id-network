---
okf_version: "0.2"
---

# idnet Knowledge Base

Technical documentation for **idnet**, a lightweight self-hosted mesh VPN written in C# / .NET 10.

## Architecture & Core

* [System architecture](architecture.md) — High-level system overview, two-plane design, threading model, overlay addressing
* [Node agent (MeshNode)](node-agent.md) — Core mesh engine owning TUN, encrypted sessions, packet forwarding, path selection with relay fallback
* [Cryptography & handshake](crypto-and-handshake.md) — Primitives and XK-like authenticated key exchange, transport frames, replay protection
* [Wire protocol](wire-protocol.md) — UDP data-plane envelope and TCP control-plane framing with all message types and membership MAC
* [Wire protocol (v1) normative spec](PROTOCOL.md) — Byte-level specification for second implementations, pinned by golden test vectors

## Components

* [Coordination server](server.md) — VPS coordination server with registry, IP allocation, registration, relay, web admin UI, embedded DNS, data-dir backups
* [Linux desktop client](desktop-client.md) — Profiles, embedded web UI, service mode, full-tunnel connections (all traffic via the mesh's advertised exit node), runtime exit-node selection, local DNS resolver
* [macOS client](macos-client.md) — The same client on Darwin: utun TUN, ifconfig/route full tunnel (/1 default split + escape route), `/etc/resolver` mesh DNS, launchd service; shares `IdNet.Client.Core` with the Linux client and refuses the exit-node role by name
* [Windows client](windows-client.md) — The same client on Windows: Wintun TUN (pre-signed driver via wintun.dll), IP Helper API full tunnel (/1 split + server escape, LUID from the open handle), LocalSystem service mode, `idnet://` registry scheme; cross-builds from any host as plain net10.0
* [Android client](android-client.md) — .NET for Android client with platform-specific TUN, exit-node selection, server-controlled DNS via in-place VpnService rebuilds, in-session auto-reconnect with dead-on-arrival detection and a TUN liveness self-test, one-time join-link flow

## Routing & DNS (desktop clients)

* [Exit-node domain routing](exit-node-domain-routing.md) — Per-domain regex rules + default steer full-tunnel egress across gateways; hot-reloaded, DNS observation on all three desktop platforms
* [Domain capture mode (observe-only)](domain-capture-mode.md) — Observe DNS with zero exit rules, record every resolved domain per session, bulk-create rules from what was captured
* [Local exit node (direct internet)](local-exit-node.md) — "local" as a first-class exit choice: per-destination kernel routing sends matching domains out this machine's own internet instead of the mesh
* [Routing settings store (routing.json)](routing-settings.md) — Machine-local routing file: LAN-bypass subnets + exit-node block, watcher-hot-reloaded into live sessions
* [System-DNS redirection (IDNETDNS, Linux)](dns-redirect.md) — Named iptables nat chain redirecting the host's DNS to the local resolver, with mark + overlay loop avoidance
* [macOS system-DNS redirection (pf)](pf-dns-redirect.md) — One pf rdr rule in a managed /etc/pf.conf block; loop avoidance by sender (dedicated 127.0.0.2 forward source), stub-resolver hosts only
* [Windows adapter-DNS override](win-dns-override.md) — Default-route adapter's DNS list pointed at this host via one iphlpapi call; exact snapshot/restore + state-file crash recovery, no kernel mode
* [macOS exit-node NAT (pf)](pf-nat.md) — Marker block in /etc/pf.conf: NATs the overlay space out the WAN + passes its flows — the pf twin of Linux' MASQUERADE

## Usage

* [Accessing mesh peers & per-peer access rules](mesh-access.md) — SSH/RDP between members: DNS names vs overlay IPs, split vs full-tunnel behavior, allow/block rule semantics + storage/hot-reload per platform, troubleshooting

## API & Contracts

* [Web management API contract](web-api-contract.md) — REST/SSE JSON shapes for the server web UI, client CRUD, join links, DNS-by-name

## Operations & Deployment

* [Deploy and run](deploy-run.md) — End-to-end deployment guide: binary server deploy (`deploy-server.sh` / `install-service-linux.sh server`, one-SSH), client join, verification, revocation, backups/restore, update/rollback, client systemd service (incl. migrating the legacy container deploys in place)

## Security

* [Security model & limitations](security-and-limitations.md) — Trust model, what the data plane protects, known limitations, roadmap
