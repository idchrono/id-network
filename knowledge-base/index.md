---
okf_version: "0.2"
---

# idnet Knowledge Base

Concept documentation for **idnet**, a self-hosted **Home Lab Network** written in C# / .NET 10 — one private, end-to-end encrypted network for every device of a home lab. Start with the [README](README.md) for the overview and layout, and [glossary](glossary.md) for the canonical terms.

## Core — mesh engine & protocol (`core/`)

* [System architecture](core/architecture.md) — High-level system overview: server and client roles, components, the control and data planes, threading model, and overlay addressing.
* [Node agent (MeshNode)](core/node-agent.md) — Core mesh engine: TUN ownership, encrypted peer sessions, relay-first packet forwarding with the LAN-direct lane, keepalive and rekey, exit-node selection and full-tunnel routing.
* [Cryptography & handshake](core/crypto-and-handshake.md) — Primitives, the peer ↔ peer XK handshake, the client ↔ server Noise IK session with Elligator2, transport frames, replay protection and known gaps.
* [Wire protocol](core/wire-protocol.md) — UDP data-plane envelope, TCP data-link carrier and TCP control-plane framing: message types, fields, admission and relay semantics.
* [Wire protocol (v1) normative spec](core/PROTOCOL.md) — Byte-level wire-protocol specification for second implementations, pinned by golden test vectors: the client ↔ server session layer and the inner relay envelope.
* [Security model & limitations](core/security-and-limitations.md) — Trust model, what the data plane and session layer protect, residual risks, known limitations and gaps still open.
* [Secrets at rest and in logs](core/secrets-at-rest.md) — Rules for credentials on disk and in logs: atomic 0600 secret writes, 0700 state directories, load-time self-heal, redacted join URLs, argv-token warnings and the Android join confirmation gate.

## Server (`server/`)

* [Coordination server (CoordinationServer)](server/server.md) — Coordination server: registry, overlay address allocation, registration, UDP and TCP data-link relay, embedded mesh node as the built-in internet exit, web admin, SQLite logging/metrics, data-dir backups and self-update.
* [Web management API contract](server/web-api-contract.md) — REST/SSE JSON shapes of the server web UI: authentication and TOTP sessions, clients and join links, backups, server updates, settings, logs, dashboard, events and temporary files.

## Clients (`clients/`)

* [Linux desktop client (idnet-client-linux)](clients/desktop-client.md) — Linux desktop client: one profile per device, embedded web UI, service mode, full-tunnel connections over UDP or TCP, runtime exit-node selection, per-app routing, local DNS egress, diagnostic tools and terminal commands.
* [macOS client (idnet-client-mac)](clients/macos-client.md) — macOS client on the shared client core: utun TUN, routing, session resolver on loopback:53 with the active network service's DNS pointed at it, runtime pf anchors for leak guard and exit-node NAT, per-app routing by socket owner, local relay and launchd service.
* [Windows client (idnet-client-win)](clients/windows-client.md) — Windows client on the shared client core: Wintun TUN, IP Helper full-tunnel routing, adapter-DNS override, LocalSystem service mode and the shared web UI.
* [Android client (IdNet.Client.Droid)](clients/android-client.md) — Android client: WebView shell over the shared client core, VpnService platform, app rules as tunnel membership, in-tunnel fixed DNS egress, blob-download bridge and join-link flow.
* [OpenWrt client (idnet-client-openwrt)](clients/openwrt-client.md) — OpenWrt router client: joins as an ordinary member and full-tunnels its home LAN, with MASQUERADE and a FORWARD leak guard, dnsmasq upstream chain, procd/UCI lifecycle, embedded web UI and self-contained arm64 build.

## Feature: client web UI (`features/client-web-ui/`)

* [Client web UI control-center shell](features/client-web-ui/control-center-shell.md) — The shared client SPA shell: Connection, Traffic, Devices and Diagnostics views, the Connection control-center layout, the inline Updates panel with desktop auto-update, shared UI primitives and the visual-check workflow.

## Feature: server web UI (`features/server-web-ui/`)

* [Server web UI Control Center](features/server-web-ui/control-center.md) — The admin SPA and public join page: composition from shared UI primitives, the admin tabs, demo mode with state switches and the visual check.
* [Server self-update (the Server updates card)](features/server-web-ui/server-self-update.md) — The server updates itself from the official update feed: signed-manifest check, verified download, atomic binary replacement and orderly shutdown into systemd's restart.

## Feature: exit routing (`features/exit-routing/`)

* [Full tunnel (the only connection shape)](features/exit-routing/full-tunnel.md) — Every desktop connection is a full tunnel: the ordered routing rules table with app, domain and IP rows and gateway/local/block actions, plus the per-platform mechanics that carry traffic.
* [Exit-node domain routing (per-domain rules in the table)](features/exit-routing/exit-node-domain-routing.md) — Domain regex rows in the routing table steer egress to different gateways, block a domain or send it direct by destination name; table order is priority and rows hot-reload.
* [Leak guard (OS internet block while the tunnel is the intended path)](features/exit-routing/leak-guard.md) — OS kill switch that blocks plain internet egress while a full-tunnel connection is desired, with LAN and tunnel exemptions, per-destination carve-outs, crash survival and the doctor layer.
* [Local exit node (direct-internet gateway)](features/exit-routing/local-exit-node.md) — The `local` action: per-destination kernel routing sends matching traffic out this machine's internet, with LAN bypass rows, DNS-driven domain rows and a grace window for departed mappings.
* [Routing settings store (routing.json)](features/exit-routing/routing-settings.md) — Machine-local routing settings: the ordered rule table and default target, per-row switches, transport, LAN-direct lane and leak-guard opt-in, hot-reloaded into live sessions.
* [macOS exit-node NAT (pf)](features/exit-routing/pf-nat.md) — macOS exit-node role: NAT and stateful pass rules in the runtime pf anchor `com.apple/000.idnet-nat`, with IPv6 support on a v6 WAN and ip forwarding.

## Feature: system-DNS redirection (`features/system-dns/`)

* [Client DNS egress (fixed: forwarding through this device's resolver)](features/system-dns/client-dns-modes.md) — DNS egress is fixed: every non-exit session resolves the mesh zone locally, forwards foreign names through this machine's detected DNS servers, and arms system-DNS redirection for the session; DNS observation counts only a proven redirect.
* [System-DNS redirection (IDNETDNS nat chain)](features/system-dns/dns-redirect.md) — Named iptables nat chain redirecting the host's own DNS to the local resolver, with mark and overlay loop avoidance.
* [macOS network-service DNS override (system DNS redirection)](features/system-dns/pf-dns-redirect.md) — The macOS form of system-DNS redirection: the session resolver holds loopback:53 and the active network service's DNS list is pointed at it for the session, snapshotted, restored and proven through the system resolver.
* [Windows adapter-DNS override (system DNS redirection)](features/system-dns/win-dns-override.md) — Windows system-DNS redirection: every up DNS-carrying adapter points at the resolver's loopback address, with snapshot/restore and crash recovery keyed by interface GUID.

## Feature: client updates (`features/client-updates/`)

* [Official update feed (GitHub Releases)](features/client-updates/official-update-feed.md) — The project's GitHub Releases are the official update feed and the only update source: signed manifest format, release signing, artifact table, release secrets and public-repository requirement.
* [Client and server install (install-service, GitHub bootstraps)](features/client-updates/install-service.md) — Install, update and remove the product on desktop clients, the OpenWrt router client and the server through `install-service`/`uninstall-service` and the static GitHub Release install bootstraps.
* [Client self-update & auto update](features/client-updates/client-self-update.md) — How desktop, Android and OpenWrt clients read new versions from the official feed, verify signature and SHA-256, install atomically, offer manual or opt-in auto update, clean temporary files and restore connections across restarts.

## Feature: observability (`features/observability/`)

* [Log storage + incident analysis (client & server)](features/observability/file-logging.md) — Leveled logging stored in SQLite on the server and desktop clients, live level control, log query/download/clean/archive routes and the shared log console.
* [Diagnostics ("doctor")](features/observability/diagnostics-doctor.md) — Layered connectivity checks inside the running client: engine checks, API, SPA Diagnostics page and `doctor` CLI passthrough, including the confirm-gated Network settings reset action.
* [Route trace (Diagnostics → Route trace)](features/observability/route-trace.md) — Trace one http(s) URL through the live desktop session: resolver, kernel decision, observed exit node against prediction, site answer, DNS observation proof, report and SPA view.
* [Hang watchdog (the client's self-restart monitor)](features/observability/hang-watchdog.md) — Dedicated monitor thread that detects a sustained thread-pool hang, logs the reason and exits the process so the service supervisor restarts the client.

## Guides — deployment & usage (`guides/`)

* [Project infrastructure](guides/infrastructure.md) — Repository map, toolchain pins, build, style gates, test suite, web-UI tooling, CI and release pipelines, update feed, runtime deployment and the rules agents follow.
* [Deploy and run](guides/deploy-run.md) — End-to-end deployment: release via GitHub Actions, server install and operations, backups, client install and join, verification, revocation, transport and log-level choice, hardening and updates.
* [Accessing mesh peers (SSH/RDP)](guides/mesh-access.md) — How members reach each other directly: DNS names, overlay IPs, split versus full-tunnel behavior, the LAN-direct lane and troubleshooting.
* [Android test device — emulator or real phone](guides/android-test-device.md) — Set up an Android emulator or connect a real phone, build and install the APK, join a test mesh without a camera, and verify or diagnose the tunnel from the command line.
* [Incident log analysis (client ↔ server)](guides/incident-log-analysis.md) — Operator post-mortem workflow: find a warn or error in the client Logs console, note its UTC window and search the same window on the server Logs page.
* [Mesh peer join/leave flapping — identify and remedy](guides/mesh-peer-flap.md) — Diagnose peers re-registering every ~60 s, distinguish the mechanisms from presence reaper and dead-link timing, and apply the peer-side remedies.
* [Exposing the web admin publicly (built-in TLS or Nginx Proxy Manager)](guides/web-admin-public-exposure.md) — The two supported public-HTTPS shapes: built-in TLS with the operator's own certificate, or Nginx Proxy Manager in front of the loopback admin, with SSE, trusted proxies, hardening and go-live checklist.
* [Change risk assessment](guides/change-risk.md) — Classify a change before editing or committing: risk area, blast radius, test protection and churn, with pre-edit and pre-commit rituals.
* [Testing the suite — load invariance, hang net, meaningfulness, seeded fuzz and gate-run attribution](guides/testing.md) — How the ten per-product test projects stay honest under load and on time: timeouts, load invariance, collection lanes, meaningfulness rubric, source guards, test-support seams, seeded fuzz harness, load harnesses and flake attribution.
