---
okf_version: "0.2"
---

# idnet Knowledge Base

Technical documentation for **idnet**, a lightweight self-hosted mesh VPN written in C# / .NET 10.

## Core — mesh engine & protocol (`core/`)

* [System architecture](core/architecture.md) — High-level system overview, two-plane design (UDP data plane or the optional TCP data-link), threading model, overlay addressing
* [Node agent (MeshNode)](core/node-agent.md) — Core mesh engine owning TUN, encrypted sessions, packet forwarding, path selection with relay fallback, UDP or relay-only TCP data-link transport, control-heartbeat RTT measurement
* [Cryptography & handshake](core/crypto-and-handshake.md) — Primitives and XK-like authenticated key exchange, transport frames, replay protection
* [Wire protocol](core/wire-protocol.md) — UDP data-plane envelope, TCP data-link carrier and TCP control-plane framing with all message types and membership MAC
* [Wire protocol (v1) normative spec](core/PROTOCOL.md) — Byte-level specification for second implementations, pinned by golden test vectors
* [Security model & limitations](core/security-and-limitations.md) — Trust model, what the data plane protects, known limitations, roadmap

## Server (`server/`)

* [Coordination server](server/server.md) — VPS coordination server with registry, IP allocation, registration, UDP + TCP data-link relay, web admin UI (loopback + a mesh listener on the embedded exit node's overlay IP; light/dark theme, phone/tablet layouts on the shared responsive layer), an always-on embedded exit node (the server's ONE mesh member: the mesh's internet exit; it serves no DNS), single `default` network, data-dir backups
* [Web management API contract](server/web-api-contract.md) — REST/SSE JSON shapes for the server web UI, flat client CRUD (single network; networks area removed), join links, backups, the embedded node's merged `/api/server/mesh` status

## Clients (`clients/`)

* [Linux desktop client](clients/desktop-client.md) — Profiles, embedded web UI (selector-store React SPA: card layout, apply badges + reconnect banner, `#/<page>` tabs, Vitest/ESLint workflow, `npm run dev:demo` fixtures; responsive compact/medium zones with ☰ page menu, card tables, sheet modals and touch sizing), service mode, connections in one machine-wide route mode (Full tunnel — app groups, domain rules, unmatched-traffic target — / Mesh only select + `route-mode` CLI; Linux `ip rule` slots 96/97/98), the Routing page's Traffic rules sub-tab (app groups + domain rules, one Save), UDP/TCP data-plane transport selector + `--transport`, runtime exit-node selection, per-app routing by app group (systemd scopes on cgroup v2, a group's own exit node via SNAT source-port slots, "this device" apps direct with mesh + advertised LANs kept, `run` helper), client DNS modes (zone-only resolver + optional DoH forwarding), connection-hero ping badge (heartbeat RTT)
* [macOS client](clients/macos-client.md) — The same client on Darwin: utun TUN, ifconfig/route full tunnel (/1 default split + escape route), three pf marker blocks (DNS redirection, exit-node NAT, app-direct reflection), traffic-rule app groups by socket-owner lookup (PCB list → pid → bundle id or executable path → the group's exit node; "this device" implemented but disabled pending macOS 26 verification), launchd service; shares `IdNet.Client.Core` with the Linux client and can run as an exit node (pf NAT)
* [Windows client](clients/windows-client.md) — The same client on Windows: Wintun TUN (pre-signed driver via wintun.dll), IP Helper API full tunnel (/1 split + server escape, LUID from the open handle), LocalSystem service mode, `idnet://` registry scheme; cross-builds from any host as plain net10.0
* [Android client](clients/android-client.md) — .NET for Android = WebView shell over the shared Client.Core stack: SPA served via request interception under a virtual origin (no HTTP listener), events over a JS bridge (SSE-through-interception is buffered), `AndroidPlatform : IClientPlatform` on VpnService driven by Engine, migrated JSON stores, in-tunnel DNS modes with a loopback-rejecting-device carrier ladder, app groups baked as VPN membership (target "this device" = only the tunnel apps, otherwise every app but the "this device" groups) + a group's own exit node through the Android 10+ owner-uid lookup, APK updates behind capability seams, one-time join-link flow

## Feature: exit routing (`features/exit-routing/`)

* [Route modes](features/exit-routing/route-modes.md) — Two route modes in routing.json `RouteMode` (full | mesh) chosen in the Connection page's "Routing mode" select or the `route-mode` CLI. Full tunnel applies one rule order — app groups (each with ONE gateway: an exit node, this device, or not chosen) → domain rules → the unmatched-traffic target (auto | node | this device, `ExitNodes.Default`); per-platform matrix (Linux cgroup v2 / v1, macOS, Windows, Android 10+ / 8–9), Linux `ip rule` slots 96/97/98 + SNAT source-port slots per exit node, Android VPN membership + owner-uid lookup, macOS owner lookup (PCB list → pid) + app mode with pf reflection (`PfAppDirect`, `LocalEgress`; disabled pending verification), keyless inference from `FullTunnel`, unknown stored values (incl. the removed apps/domains modes) → mesh, the Android mesh fallback for target "this device" without a tunnel app, engine `RulesApply` gating + the per-flow app hook, the Routing → Traffic rules sub-tab (one Save)
* [Exit-node domain routing](features/exit-routing/exit-node-domain-routing.md) — Per-domain regex rules applied in Full tunnel (after the app groups, whose gateway outranks them) steer egress across gateways, unmatched traffic to the persisted target (missing = auto); hot-reloaded, DoH-fed DNS observation on all three desktop platforms
* [Domain capture mode (observe-only)](features/exit-routing/domain-capture-mode.md) — Observe DNS with zero exit rules, record every DoH-resolved domain per session, bulk-create rules from what was captured (Full-tunnel sessions only)
* [Local exit node (direct internet)](features/exit-routing/local-exit-node.md) — "local" as a first-class exit choice: per-destination kernel routing sends matching domains out this machine's own internet instead of the mesh (every Full-tunnel session; target "this device" = LOCAL-default base, unset default = auto)
* [Mesh-only mode ("Mesh only" route mode)](features/exit-routing/mesh-only-mode.md) — The Mesh only route mode (formerly the "Full tunnel" checkbox off), also what an unknown stored route mode reads as and what Android runs for target "this device" when no app group uses the tunnel: zero host footprint, peers reachable by overlay IP only; stored exit rules, app groups, DNS mode and observation ignored; applied at the next connect, refused together with the exit-node role
* [LAN access through an exit node](features/exit-routing/lan-subnet-access.md) — reach the physical LAN behind a gateway: manual CIDR declaration, `LanSubnets` directory propagation, subnet-aware pick (an advertised LAN outranks an app group's node) + into-tunnel rules for LOCAL-default, and the Linux "this device" apps' advertised-LAN rules in either base (v1 Linux full tunnel)
* [Routing settings store (routing.json)](features/exit-routing/routing-settings.md) — Machine-local routing file: LAN-bypass subnets, the client DNS mode + DoH provider choice, the `RouteMode` (full | mesh; keyless inference from `FullTunnel`, unknown → mesh, the `FullTunnel:false` mirror), the udp/tcp data-plane transport, the exit-node block (`Default` = the Full-tunnel target, `AppGroups` = the app groups of Android packages / Linux desktop-ids with ONE gateway each and an 8-node limit; the top-level `AllowedApps` = their tunnel-app mirror, migrated into one group), watcher-hot-reloaded into live sessions
* [macOS exit-node NAT (pf)](features/exit-routing/pf-nat.md) — Marker block in /etc/pf.conf: NATs the overlay space out the WAN + passes its flows — the pf twin of Linux' MASQUERADE; known issue: its nat line is appended after Apple's filter anchor (not fixed)

## Feature: system-DNS redirection (`features/system-dns/`)

* [System-DNS redirection (IDNETDNS, Linux)](features/system-dns/dns-redirect.md) — Named iptables nat chain redirecting the host's DNS to the local resolver while `direct-doh` is active, with mark + overlay loop avoidance
* [macOS system-DNS redirection (pf)](features/system-dns/pf-dns-redirect.md) — One pf rdr rule in a managed /etc/pf.conf block, installed while `direct-doh` is active (no sender exclusions needed — the resolver's only egress is DoH)
* [Windows adapter-DNS override](features/system-dns/win-dns-override.md) — Every UP DNS-carrying adapter's list pointed at the resolver's actual loopback address via powershell `Set-DnsClientServerAddress`, installed while `direct-doh` is active; per-adapter snapshot/restore + state-file crash recovery (upstream capture is retired)
* [Client DNS modes](features/system-dns/client-dns-modes.md) — Machine-wide `direct-doh` / `system` choice (the web UI's **DNS** page, stored in routing.json; default `system`): zone-only `*.idnet` resolver always up, DoH foreign-name forwarding + system-DNS redirect + provider pinning only in `direct-doh`, degrade-to-system on failure; the old tunnel-doh/gateway names read as `system`

## Feature: client updates (`features/client-updates/`)

* [Public downloads endpoint (server artifact hosting)](features/client-updates/downloads-endpoint.md) — the server's one public HTTP surface: static-only /downloads app on its own port (default 8789), manifest + versioned artifacts, releases published/rolled back through the admin web UI (the /api/downloads write routes → ReleasePublisher) with hot catalog reload and last-3 retention
* [Client self-update & auto update](features/client-updates/client-self-update.md) — check → download → verify against the authenticated announcement hash → atomic replace per platform → restart; manual Update button vs opt-in autoUpdate (default off), desired-state reconnect across every restart + within-lifetime self-heal of transient connect failures, Android APK prompt flow
* [Windows service self-update restart follow-up](features/client-updates/windows-service-self-update-restart-followup.md) — live 2026-10-18 verification: install and the `(1066, specific 1)` self-stop now work, but SCM recovery needs `sc failureflag idnet-client-win 1` because `FAILURE_ACTIONS_ON_NONCRASH_FAILURES` was false

## Feature: port forwarding (`features/port-forwarding/`)

* [Port forwards (Firewall page — mesh → LAN relay)](features/port-forwarding/port-forwarding.md) — one listen port relayed by a userspace Core component to one LAN target, bound on the overlay IP (mesh-scoped, `100.64.0.0/10` source check), apply-at-connect + live reconcile + overlay-IP rebind, `port-forwards.json` storage with hot reload, shared validation truth across web API/CLI/UI/Android

## Feature: logging (`features/logging/`)

* [File logging + incident analysis](features/logging/file-logging.md) — leveled logging (`debug < info < warn < error`, `--log-level` / `IDNET_LOG_LEVEL`, default debug during trial operation, console mirror info+) on a Serilog engine: async UTC-dated daily files, canonical `[ISO ms] [level] message` line format, 7-day retention, 256 MiB daily cap, never blocks callers — wired into the desktop client (`AppLog`, `<config dir>/logs/idnet-YYYYMMDD.log`) and server (`ServerLog`, stdout mirror + `<data>/logs/server-YYYYMMDD.log`); per-side `GET /api/logs` query endpoints (facet filters q/qnot/re/ci/levels, newest-first cursor paging via QueryBackward) plus `GET /api/logs/download` filtered attachments, SSE log frames `{line, level, tsUtc}`, one shared LogConsole component embedded in both SPAs' Logs views alongside the client's clickable ±50-line incident modal with a copy block

## Feature: SOCKS5 proxy (`features/socks-proxy/`)

* [Proxy on the mesh IP (SOCKS5 + HTTP)](features/socks-proxy/socks-proxy.md) — server-side SOCKS5 (CONNECT, RFC 1928/1929) and HTTP forward proxies (Basic auth, CONNECT + absolute-form), independent toggles bound to the embedded exit node's overlay IP (mesh-only), public-internet-only egress filter, per-device allow-list, shared PBKDF2-hashed credentials, connection limits and lockout, hot-reloaded config via `GET/PUT /api/proxy` and the admin UI Proxy tab; depends on inbound source-IP anti-spoofing for device-gate integrity

## Feature: diagnostics (`features/diagnostics/`)

* [Diagnostics ("doctor")](features/diagnostics/diagnostics-doctor.md) — Layered connectivity check runner inside the running client: engine (`DiagRunner`/`DiagSuite`, gate-skip propagation, timeouts), eight checks v1 (server → control plane → mesh-DNS/DoH → TUN/routing → peer path → egress → FM-heuristics), `POST /api/diag/run` + SSE progress, SPA "Diagnostics" page and `<binary> doctor [--json]` CLI passthrough

## Guides — deployment & usage (`guides/`)

* [Deploy and run](guides/deploy-run.md) — End-to-end deployment guide: binary server deploy (`deploy-server.sh` / `install-service-linux.sh server`, one-SSH; the server IS the mesh's internet exit out of the box — embedded exit node, `ip_forward` persisted, VPS sizing), the target's root-or-passwordless-sudo pre-flight (the Fedora `NOPASSWD` fix), client join, verification, revocation, UDP vs TCP data-plane transport, setting the log level (`IDNET_LOG_LEVEL` / `--log-level`; trial-operation default debug and the switch to info), backups/restore, update/rollback, client systemd service (incl. migrating the legacy container deploys in place)
* [Accessing mesh peers & per-peer access rules](guides/mesh-access.md) — SSH/RDP between members: DNS names vs overlay IPs (incl. the server's own admin UI on its overlay IP), split vs full-tunnel behavior, allow/block rule semantics + storage/hot-reload per platform, troubleshooting
* [Android test device](guides/android-test-device.md) — Emulator (AVD, hardware acceleration, `10.0.2.2` host loopback) or real phone (USB / wireless adb, OEM toggles) for checks and tests: toolchain, APK build + `adb install`, camera-less join via `adb shell am start -d "idnet://join?url=…"` (+ `adb reverse` on a phone), logcat/ip/ping verification, handover/airplane/Doze scenario knobs, troubleshooting
* [Incident log analysis](guides/incident-log-analysis.md) — operator workflow across both web UIs: find a warn/error in the client Logs page → click for the ±50-line incident window → copy its `from=`/`to=` block into the server admin UI's Logs tab paste box (single ISO timestamp = ±30 min fallback); shared search console on both sides — level facets, contains/exclude + ci/re filters, preset windows, match highlight with n-m navigation, newest-first load-older paging, follow toggle (server), filtered `.log` downloads; UTC everywhere, daily files + 7-day retention on both sides
