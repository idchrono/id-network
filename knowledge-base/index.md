---
okf_version: "0.2"
---

# idnet Knowledge Base

Technical documentation for **idnet**, a self-hosted **Home Lab Network** written in C# / .NET 10 — one private, end-to-end encrypted network for every device of a home lab. Start with the [README](README.md) for the overview and source layout.

## Core — mesh engine & protocol (`core/`)

* [System architecture](core/architecture.md) — High-level system overview: server and client binaries, components, two-plane design (UDP or TCP data-link data plane), threading model, overlay addressing.
* [Node agent (MeshNode)](core/node-agent.md) — Core mesh engine (MeshNode) owning TUN, encrypted sessions, packet forwarding over the relay-first data plane (with the LAN-direct lane for same-subnet peers) and control-heartbeat RTT.
* [Cryptography & handshake](core/crypto-and-handshake.md) — Primitives, the peer ↔ peer XK-like key exchange, the client ↔ server Noise IK session (Elligator2, session ciphers, rekey), transport frames, replay protection.
* [Wire protocol](core/wire-protocol.md) — UDP data-plane envelope, TCP data-link carrier and TCP control-plane framing with all message types and fields, all carried inside the per-client Noise IK session to the server.
* [Wire protocol (v1) normative spec](core/PROTOCOL.md) — Byte-level wire protocol specification for second implementations, pinned by golden test vectors — the client ↔ server session layer (Noise IK, session-sealed control / UDP / data-link) and the inner relay envelope.
* [Security model & limitations](core/security-and-limitations.md) — Trust model, what the client ↔ server session layer and the data plane protect, residual risks, known limitations, and roadmap.
* [Secrets at rest and in logs](core/secrets-at-rest.md) — One atomic 0600 secret writer (`ServiceFiles.WriteSecretFile`), 0700 state dirs, load-time self-heal, redacted join-URL errors, argv-token warnings, and the Android join confirmation gate (#211).

## Server (`server/`)

* [Coordination server (CoordinationServer)](server/server.md) — VPS coordination server: registry, IP allocation, registration, UDP + TCP data-link relay, web admin UI (React on the shared `@idnet/ui` primitives) with Dashboard, the embedded mesh node as the mesh's built-in internet exit (gateway claim always advertised, effective once approved in Devices — #334), SQLite logging/metrics and data-dir backups.

## Clients (`clients/`)

* [Linux desktop client (idnet-client-linux)](clients/desktop-client.md) — Linux desktop client: profiles, embedded React web UI (every primitive from the shared `@idnet/ui` kit; canonical wordings "this device (direct)" / "auto (first available)" / "exit node" / "Sign in", the action-first Connection/Routing hierarchy, plan #74, the four-tab shell — Connection · Traffic · Devices · Diagnostics, plan #124 — and the layout-grid contract — rows-grid rows, grid toolbars, modal-footer order, `--s1…--s6` rhythm with the raw-px sweep, plan #125), service mode, full-tunnel connections over UDP or TCP, runtime exit-node selection, per-app routing by app assignment (cgroup v2), the local DNS resolver, the confirm-gated Diagnostics → Network settings reset (the CLI `cleanup-routing` drain as one web action, #337), and managing the running client from the terminal (`status` / `connect` / `disconnect`, 0600 web-token file).
* [macOS client (idnet-client-mac)](clients/macos-client.md) — macOS client on the shared Client.Core: utun TUN, ifconfig/route routing, the session resolver on loopback:53 with the active network service's DNS pointed at it (snapshotted to dns-override.json, restored on teardown/crash, proven through the system resolver), runtime pf anchors (leak guard, exit-node NAT; the app-direct pair and the retired DNS rdr anchor are cleanup-only), per-app routing by socket-owner lookup, userspace termination relay for "this device", launchd service (#322).
* [Windows client (idnet-client-win)](clients/windows-client.md) — Windows client built on the shared IdNet.Client.Core — Wintun TUN, IP Helper API full-tunnel routing (/1 split + server escape), LocalSystem service mode, and the same web UI as the Linux/macOS clients.
* [Android client (IdNet.Client.Droid)](clients/android-client.md) — .NET for Android client: a WebView shell over the shared Client.Core stack (SPA via request interception, no HTTP listener), VpnService platform, app rules as tunnel membership, in-tunnel DNS modes, the `/__idnet/dl-*` chunked blob-download bridge (web `downloadBlob` seam → chunked intercepted GETs → SAF save dialog + a plain-http(s) DownloadListener fallback) and the join-link flow.

## Feature: client web UI (`features/client-web-ui/`)

* [Client web UI control-center shell](features/client-web-ui/control-center-shell.md) — Six-view shared SPA after #144: two-column Connection, Profiles/DNS pages, an always-visible inline Updates panel with the desktop auto-update switch (#183), Traffic without Capture/Advertised LANs, and the @idnet/ui primitives/stories behind it.

## Feature: server web UI (`features/server-web-ui/`)

* [Server web UI Control Center](features/server-web-ui/control-center.md) — The admin SPA and the public join/downloads pages after #155: PageShell/PageHeader/Panel/SummaryStrip composition per tab, no page stylesheet (guard test), the demo mode with its state switches, and the committed visual check.

## Feature: exit routing (`features/exit-routing/`)

* [Full tunnel (the only connection shape)](features/exit-routing/full-tunnel.md) — Every desktop connection is a full tunnel: the ONE ordered rules table (app/domain/ip rows, gateway/local/block actions, first match wins, `local` rows pinned first, the `Default` catching the rest), with the per-platform mechanics that carry an app's gateway; the retired routing.json `RouteMode` key loads as absent and vanishes on the next save.
* [Exit-node domain routing (per-domain rules in the table)](features/exit-routing/exit-node-domain-routing.md) — Domain regex rows in the one routing table: steer egress to different gateways, block a domain, or send it direct by destination name; the table's order is the priority, rows hot-reload into the live session.
* [Leak guard (OS internet block while the tunnel is the intended path)](features/exit-routing/leak-guard.md) — OS kill switch: while a full-tunnel connect desire stands the OS blocks plain internet egress (LAN and INPUT open, tunnel exempt) — desktop firewall blocks (iptables/pf/WFP) + Android's blocking-VpnService stub holding the default route between sessions; armed at the Connect press, released only by Disconnect or an off-tunnel target switch, survives crashes (Android: not process death); leak-guard doctor layer first, hero says LAN-only.
* [Domain capture mode (observe-only DNS + bulk rules)](features/exit-routing/domain-capture-mode.md) — Turn on DNS observation with zero domain rows, record every resolved domain for the session, and add `domain` rows to the routing table in one shot from what was captured.
* [Local exit node (direct-internet gateway)](features/exit-routing/local-exit-node.md) — The `local` action — per-destination kernel routing sends matching traffic out this machine's own internet instead of the mesh; the `ip → local` rows carry the LAN bypass, driven by DNS observation for domain rows.
* [Routing settings store (routing.json)](features/exit-routing/routing-settings.md) — Machine-local routing.json: the ONE ordered rule table (rows + `Default`), the per-row switch, DNS mode, data-plane transport and the LAN-direct lane; hot-reloaded into live sessions.
* [macOS exit-node NAT (pf)](features/exit-routing/pf-nat.md) — macOS exit-node role: one NAT rule plus one stateful pass loaded into the runtime pf anchor com.apple/000.idnet-nat, plus ip forwarding (the pf twin of Linux MASQUERADE).

## Feature: system-DNS redirection (`features/system-dns/`)

* [Client DNS modes (dns-forwarding / system)](features/system-dns/client-dns-modes.md) — The machine-wide client DNS choice: `system` (default, OS resolvers untouched) or `dns-forwarding` (out the machine's own connection through an ordered MIXED forwarder list — DoH presets/URLs, plain IPv4[:port] servers and the live `system` alias expanded at connect (#167), each entry on its own transport — with cache + failover, failures degrade to `system`); the zone-only resolver is always up, and DNS observation counts only a resolved name behind a proven redirect, so an unproven one degrades with the failing layer named (#312; macOS proves through the OS resolver, #322).
* [System-DNS redirection (IDNETDNS nat chain)](features/system-dns/dns-redirect.md) — Named iptables nat chain redirecting the host's own DNS to the local resolver, with mark + overlay loop avoidance.
* [macOS network-service DNS override (system DNS redirection; the pf rdr is retired)](features/system-dns/pf-dns-redirect.md) — The macOS form of system-DNS redirection since #322: the session resolver holds loopback :53 (127.0.0.1, else 127.0.0.2–.9; 127.0.0.53 is mDNSResponder's stub) and the ACTIVE network service's DNS server list is pointed at it through networksetup for the session — snapshotted to dns-override.json before the first change, restored on teardown, on a failed install and by cleanup-routing, re-applied on network changes, and proven by a fresh name resolved through the system resolver. The pf rdr anchor that did this before (#312) is retired; only an older build's leftover is flushed.
* [Windows adapter-DNS override (system DNS redirection)](features/system-dns/win-dns-override.md) — Windows system-DNS redirection: every up DNS-carrying adapter pointed at the resolver's loopback address via Set-DnsClientServerAddress, with a :53 bind-fallback chain, per-adapter snapshot/restore and crash recovery.

## Feature: client updates (`features/client-updates/`)

* [Public downloads endpoint (server artifact hosting)](features/client-updates/downloads-endpoint.md) — The server's one unauthenticated HTTP surface: static-only /downloads/* routes on the web port (loopback host + mesh listener, outside the 2FA gate; no own port since #40) serving client artifacts + manifest.json (shared wire model with clients since plan #28), with releases published and rolled back from the admin UI; the root it announces to clients is the configurable public update source (plan #38).
* [Client and server install (install-service, page bootstraps)](features/client-updates/install-service.md) — The product installs, updates and removes itself: `install-service` / `uninstall-service` on every desktop client and on `idnet-server`, the https-only `/downloads/install.sh|install.ps1|install-server.sh` bootstraps the public page renders (incl. the one-command server install/update of spec #234), exit-node and server forwarding persistence, and the retired shell installers/deploy scripts (specs #215, #234).
* [Client self-update & auto update](features/client-updates/client-self-update.md) — How desktop and Android clients read new versions ONLY from the ONE persisted update source — the connected server's announced downloads root, refreshed by every announcement (it triggers checks + a hash cross-check) — verify against the offer's SHA-256
 and atomically install new builds; two-step manual Update (Download → Install, #237 S1) vs opt-in auto update; artifact hygiene — delete-on-install, the 1 h start sweep, and the temporary-files inventory + Clean on both hosts (Diagnostics → Storage, #237 S2/S3; the server Maintenance card, S4); desired-state reconnect across restarts.
* [Windows service self-update restart follow-up](features/client-updates/windows-service-self-update-restart-followup.md) *(draft)* — Live 2026-10-18 verification of the Windows service self-update restart: install and self-stop work, SCM recovery needed `sc failureflag` (implemented, live retest pending).

## Feature: observability (`features/observability/`)

* [Log storage + incident analysis (client & server)](features/observability/file-logging.md) — Leveled logging on a Serilog engine persisted into SQLite (<data|config>/idnet.db, 7-day retention) on the server and desktop clients, live level control, the /api/logs query/download/clean/archive routes and the shared LogConsole (part of `@idnet/ui` since #66).
* [Diagnostics ("doctor")](features/observability/diagnostics-doctor.md) — Layered connectivity check runner in Client.Core — engine, /api/diag API, SPA "Diagnostics" page and `doctor` CLI passthrough; automates the troubleshooting workflow order inside the running client, and `system-dns-path` judges macOS by the session's own system-path proof (a fresh name through the OS resolver counted by the session resolver) instead of an honest unknown, skipping an exit-node session instead of calling it inert (#312, #322); the checklist's one write action is the Network settings reset card — the shared `cleanup-routing` drain over `POST /api/diag/reset-network`, desktop-only and idle-only (#337).
* [Route trace (Diagnostics → Route trace)](features/observability/route-trace.md) — Request one http(s) URL through the live desktop session and show the path its packets took: the resolver that answered, the kernel layer and table row that decided, the exit node the engine really used (one-shot flow tap) against the prediction from the packet path's own walk, whether the site answered, whether DNS observation is proven, and whether the mapping predates the trace's own lookup (`mappedBefore`); POST /api/diag/trace, SSE trace-progress, a secret-free Markdown report, the SPA sub-tab (#300, #312).

## Feature: port forwarding (`features/port-forwarding/`)

* [Port forwards (Firewall page — mesh → LAN / loopback relay)](features/port-forwarding/port-forwarding.md) *(draft)* — A third Firewall-page rule type on the desktop client — one listen port relayed by a userspace component to one targetIp:port on the host's local network, or to a local-only loopback service such as the client web UI; mesh peers reach LAN devices and local-only services through a connected member without OS NAT.

## Guides — deployment & usage (`guides/`)

* [Deploy and run](guides/deploy-run.md) — End-to-end deployment: server deploy over SSH, VPS hardening, release publishing, client join, verification, revocation, transport and log-level choice, backups, update/rollback.
* [Accessing mesh peers (SSH/RDP) and per-peer access rules](guides/mesh-access.md) — How members reach each other directly — DNS names, overlay IPs (incl. the server's own admin UI on its overlay IP), split vs full-tunnel behavior — plus the optional sender-side allow/block rule layer on desktop and Android.
* [Android test device — emulator or real phone](guides/android-test-device.md) — Set up an Android emulator (AVD) or connect a real phone over USB / wireless adb, build and install the idnet APK, join it to a test mesh without a camera, and verify/diagnose the tunnel from the command line.
* [Incident log analysis (client ↔ server)](guides/incident-log-analysis.md) — Operator post-mortem workflow: find a warn/error in the client Logs console, note its UTC time window, search the same window on the server admin Logs page; the shared search console and where logs are stored.
* [Exposing the web admin publicly (Nginx Proxy Manager)](guides/web-admin-public-exposure.md) — Nginx Proxy Manager in front of the loopback admin (host-network or Docker bridge + hostloop DNAT), SSE settings, trusted-proxy headers, the generated admin token file `<data>/web-token` (0600) and its backup/rotation consequences, hardening and a go-live checklist — plus the upgrade note for the removed built-in TLS (#233).
* [Change risk assessment](guides/change-risk.md) — Classify a change before editing or committing it: risk area from the component map, blast radius by ripgrep, test protection, git churn; the pre-edit / pre-commit rituals replacing the removed GitNexus graph analysis.
