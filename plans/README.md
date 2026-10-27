# IdNet Plans

## Rules

- An item (feature / task / bug) lives in `plans/<kind>/` while it is open and is listed in the matching table below.
- When an item is done:
  1. Mark it in its file: `## Status: Completed (<date> — <commit/PR>)`.
  2. Move the file to `plans/archive/<kind>/` with `git mv` (so history keeps the rename, not delete+add).
  3. Remove the item from its table below and add a row to the Archive table.
- Archived files are frozen — no further edits except history corrections.

## Features

| Name | Description | Blockers |
|------|-------------|----------|
_None open._

## Tasks

| Name | Description | Blockers |
|------|-------------|----------|
_None open._

## Bugs

| Item | Description | Blockers |
|------|-------------|----------|
| [Android: JNI SIGABRT in WebView request interceptor](bugs/android-webview-interceptor-jni-sigabrt.md) | Native abort from stale/deleted JNI Global in `MainActivity_Interceptor.n_shouldInterceptRequest`; kills the shell and its tunnel; reproduced ×4 incl. idle plain-UI churn. | **Shipping blocker** for the Android release; upstream Mono-bridge corroboration not yet confirmed (search tooling blocked this session) |

## Archive

| Item | Kind | Completed |
|------|------|-----------|
| [Traffic rules: app groups with their own exit node (Rules + Apps sub-tabs merged)](archive/features/traffic-rules-app-groups.md) | feature | 2026-10-27 (63867ac; remaining manual checks remain as deployment-time verification: Droid build with the android workload — the Android edits were never compiled on the authoring host — and the full `dotnet test` on a Linux host, live Linux cgroup v2 host — per-app exit IPs per group, "this device" apps via the new MASQUERADE with the default `rp_filter`, mesh and advertised LANs for them, open connections staying on their node, `cleanup-routing` after `kill -9` — Android 10+ device (per-group nodes, owner-lookup latency, no JNI crash) and Android 8–9 device (node select disabled), browser pass of the Traffic rules sub-tab via `npm run dev:demo` at 400/768/1280 px dark+light) |
| [Connection page: move the Exit Node picker into the Connection card, under Transport](archive/tasks/exit-node-picker-in-connection-card.md) | task | 2026-10-27 (4b9b909; remaining manual checks remain as deployment-time verification: browser pass via `npm run dev:demo` at 400/768/1280/1920 px dark+light incl. the single-column Connection layout at 1920 px, Mesh only → Full round trip keeping the stored target, Android on-device pass of the Exit node line at phone width) |
| [Full tunnel with app and domain rules (App split and Domain routing removed)](archive/features/full-tunnel-app-domain-rules.md) | feature | 2026-10-27 (b652ffd; remaining manual checks remain as deployment-time verification: real Linux per-app/per-target exit IPs incl. a selected app hitting a `local` rule, LAN for selected apps, `ip rule` slots 96–101, live target flip, `kill -9` + `cleanup-routing`; Android build + device (this device + list / empty list → mesh / node target); Windows/macOS Full with this device and a node; upgrade from `apps`/`domains`/garbage/keyless `routing.json`; browser pass of the Connection select, target picker and Routing → Apps) |
| [Routing mode: a combobox instead of radio buttons](archive/tasks/route-mode-combobox.md) | task | 2026-10-27 (c4d5246; remaining manual checks remain as deployment-time verification: browser pass of the Routing mode select via `npm run dev:demo` incl. disabled options, `#route-mode-desc` and phone width, Android system picker with Domain routing greyed out) |
| [Diagnostics ("doctor"): layered check runner in Client.Core, Web UI page + CLI passthrough](archive/features/diagnostics-doctor-page.md) | feature | 2026-10-27 (1e1569f; remaining manual checks remain as deployment-time verification: live-browser Diagnostics page pass dark+light with SSE progress and fail hints, macOS/Windows TUN/routing probes on real hosts, egress echo through a real exit node vs mesh-only skip path) |
| [Route mode selector: Full tunnel / App split / Domain routing / Mesh only](archive/features/route-mode-selector.md) | feature | 2026-10-27 (bda23b8; remaining manual checks remain as deployment-time verification: Droid build with the android workload + on-device App split/Full/Mesh with Domain routing shown disabled, per-mode routing on real Linux/macOS/Windows hosts — Full ignores rules, App split tunnels only the selected apps, Domain routing sends unmatched traffic direct by default, Mesh only — upgrade inference from an old routing.json without `routeMode`, browser pass of the Connection selector and Routing page incl. the empty App split warning) |
| [Linux: per-app tunnel selection (systemd-scope split tunnel)](archive/features/linux-per-app-split-tunnel.md) | feature | 2026-10-27 (dec0cc4; remaining manual checks remain as deployment-time verification: real GNOME/KDE hosts incl. Flatpak + Snap unit names and exit IP per selected app, SNAT/rp_filter accepted by a real exit node, live list edits + next-connect on/off without breaking open connections, domain rules scoped to selected apps with LAN/mesh reachable for all, IPv6 refused for selected apps only, `run` helper from a terminal, clean `ip rule`/iptables/ip6tables after disconnect, `kill -9` + `cleanup-routing` and service restart) |
| [Web UI: mobile & tablet layouts for both SPAs (shared responsive layer)](archive/tasks/mobile-responsive-web-ui.md) | task | 2026-10-26 (4541cdd; remaining manual checks remain as deployment-time verification: Droid build with the android workload (zero warnings; `SetSystemBarsAppearance` int-cast binding), Android on-device pass — insets/cutout, IME over a modal, `font_scale 1.3`, ~400 px CSS width, coarse-pointer sizing, bar icons dark+light — and a visual sign-off of both SPAs at 400/768/1280 px via `npm run dev:demo`) |
| [Android client: embed the shared web UI, unify on IdNet.Client.Core](archive/features/android-web-ui-parity.md) | feature | 2026-10-26 (27b80c1; remaining manual checks remain as deployment-time verification: QR-camera join scan, Wi-Fi↔LTE handover + overnight Doze/battery after the VpnService rebase, visual pass of seven pages dark+light on the physical screen; shipping blocker tracked in bugs/android-webview-interceptor-jni-sigabrt.md) |
| [Log levels cleanup (debug/info/warn/error) on a Serilog engine](archive/tasks/log-levels-serilog.md) | task | 2026-10-24 (b810c7e; remaining manual checks remain as deployment-time verification: Android Debug+Release build and on-device logcat priorities / LogActivity markers, osx/win trimmed publish, live journald without debug + `IDNET_LOG_LEVEL=info` on a systemd unit + UTC-midnight rotation on a non-UTC host, Windows service level via service-args/registry, browser pass of both Logs UIs; follow-up: backup scheduler retries a failing run without back-off) |
| [Log search console (client & server Web UI)](archive/features/log-search-console.md) | feature | 2026-10-24 (5bf817b; remaining manual checks remain as deployment-time verification: browser walkthrough of both consoles at ~1200/1440/1920px dark+light incl. virtualized scroll at 5000 loaded rows, live follow against an appending server, old-client copy block pasting into the new server tab, in-browser download with filters) |
| [Firewall page: Devices block full width](archive/tasks/firewall-devices-full-width.md) | task | 2026-10-24 (3d32064; remaining manual checks remain as deployment-time verification: browser pass of the Firewall tab at ~1200/1440/1920px — Devices full row, Access rules + Port forwards half widths side by side) |
| [Zero build warnings for IdNet.slnx](archive/tasks/fix-build-warnings-zero.md) | task | 2026-10-23 (8dea4ee; no remaining manual checks) |
| [Control channel stealth always on](archive/tasks/control-channel-stealth-always-on.md) | task | 2026-10-23 (5c485e3; remaining manual checks remain as deployment-time verification: live tcpdump showing no plaintext JSON from byte one, mixed mesh against a real old plain binary, systemd unit with deprecated --stealth starting after upgrade)
| [Shrink LinuxTun read buffer to real MTU + pin Workstation GC](archive/tasks/tun-read-buffer-mtu-and-workstation-gc.md) | task | 2026-10-22 (4ca155f; remaining manual checks remain as deployment-time verification: full-tunnel battery on ubuntu-dev — overlay ping `-s 1372` + bulk download with no corruption/fragmentation — and 24 h RSS/latency trend after deploy) |
| [Server HTTP proxy alongside SOCKS5 on the mesh IP](archive/features/server-http-proxy.md) | feature | 2026-10-22 (83577f0; remaining manual checks remain as deployment-time verification: browser pass of the Proxy tab, `curl -x http://<overlay-ip>:3128 --proxy-user u:p` for https and plain-http egress from a mesh peer, 407 without credentials, lockout after five bad logins closing only that listener) |
| [Server SOCKS5 Proxy on the Mesh IP (+ inbound source-IP anti-spoofing)](archive/features/server-socks5-proxy.md) | feature | 2026-10-22 (f26aecb; remaining manual checks remain as deployment-time verification: VPS ss -ltnp, curl --socks5-hostname egress test, lockout trigger, full-tunnel/LAN-access upgrade compat, Proxy tab browser pass) |
| [Startup connect self-heal + server connection traceability](archive/bugs/startup-connect-self-heal-and-server-conn-trace.md) | bug | 2026-10-21 (e6e9351; remaining manual checks remain as deployment-time verification: IDNET_VERBOSE=1 on the VPS unit + journal check across a live connect/disconnect cycle, and post-deploy battery — overlay pings from .249, egress IP-echo via built-in exit, server-restart rejoin incl. desktop-global with no human action, stop >5 min → start ≤30 s) |
| [Full-Width Tab/Page Content in Both Web UIs](archive/tasks/ui-tab-content-width-parity.md) | task | 2026-10-20 (7919c27; remaining manual checks remain as deployment-time verification: browser pass at ≥1280/1440/1920px of server tabs and client pages) |
| [Server Web UI: Tabbed Navigation](archive/features/server-web-ui-tabs.md) | feature | 2026-10-19 (014dc70; remaining manual checks remain as deployment-time verification: browser pass at desktop width for tab switching, backups form save, downloads publish, logs search, add-device modal) |
| [File Logging + Incident Analysis](archive/features/file-logging-incident-analysis.md) | feature | 2026-10-19 (0b2748c; remaining manual checks remain as deployment-time verification: live browser walkthroughs of the client incident modal and server Logs section, multi-day rotation/prune on a real machine, journalctl spot check incl. the five stderr→stdout-moved lines) |
| [Port forwarding in the Firewall page (mesh → LAN relay)](archive/features/port-forwarding.md) | feature | 2026-10-19 (e139d00; live two-device TCP/UDP through a forwarded port, the browser check of the new Firewall card, Android on-device enforcement and the session-lifecycle behaviours (disconnect closes listeners, overlay-IP reassignment rebinds) remain as deployment-time verification) |
| [Exit rules: collapsible groups + mandatory group membership](archive/features/exit-rules-mandatory-groups-collapse.md) | feature | 2026-10-19 (2d38f36; live browser pass of the Routing tab, CLI smoke on a sandboxed profile, and the legacy-ungrouped upgrade-path check remain as deployment-time verification) |
| [Client Web UI: separate "DNS" and "Updates" pages out of Connection](archive/features/web-ui-dns-updates-pages.md) | feature | 2026-10-18 (e7a255a; seven-tab browser pass at wide/narrow widths, `#/dns` + `#/updates` reload & Back/Forward and the live mesh-only DNS warning remain as deployment-time verification) |
| [Windows service: make the self-update restart reliable (graceful self-stop + SCM recovery, no cmd/console)](archive/bugs/windows-service-self-update-restart.md) | bug | 2026-10-18 (983c504; live Update press through teardown + recovery restart, the watchdog's live path, and the recovery self-ensure on a pre-plan install remain as deployment-time verification) |
| [Windows client: a real SCM service (exe dispatches, graceful stop, persistent auto-start)](archive/bugs/windows-client-real-service.md) | bug | 2026-10-18 (6d85acd; remaining manual checks remain as deployment-time verification: live Start-Service, boot persistence, graceful stop, kill→recovery, real-install ACLs/token file; HIGH detect-changes rating on the additive RunAsync seam stands until human review) |
| [Client Web UI: dashboard redesign (de-overload, desktop-only)](archive/tasks/client-web-ui-dashboard-redesign.md) | task | 2026-10-18 (a1d3160; remaining manual checks remain as deployment-time verification — browser pass at 1280/1440/1920px dark+light: two-column grid, sticky connect bar, keyboard/focus on new controls) |
| [Windows service installer: reinstall fails while the service is running (+ installer hardening)](archive/bugs/windows-service-installer-fixes.md) | bug | 2026-10-17 (8980a1a; remaining manual checks remain as deployment-time verification) |
| [Client notices a new version only after reconnecting](archive/bugs/update-push-on-publish.md) | bug | 2026-10-17 (3a3bcc8; live publish→connected-client detection, browser instant-card check and old-build skip diag on real hardware remain as deployment-time verification) |
| [DNS: two modes on every client (direct-doh \| system), mesh-DNS machinery removed](archive/features/dns-two-mode-unification.md) | feature | 2026-10-17 (8b0cbaa; remaining manual checks remain as deployment-time verification: Android on-device VPN+DoH, per-platform WAN captures, Windows busy-:53 degrade, old-gateway-build fallback, live-browser DNS card) |
| [Cleanup dead code and legacy scripts, stabilize the current state](archive/tasks/cleanup-and-stabilize.md) | task | 2026-10-17 (80a1dbb; no remaining manual checks — operator confirmed live-host verification complete) |
| [Windows: per-domain exit rules silently inert (DNS observation dead)](archive/bugs/windows-exit-rules-dns-observation.md) | bug | 2026-10-17 (operator verification on incident host irbis complete; implementation in 1b70af3) |
| [Web UI: ping to the server (control-link RTT in StatusHero)](archive/features/client-web-ui-server-ping.md) | feature | 2026-10-16 (f9e4b66; remaining manual checks remain as deployment-time verification: live-browser badge check against a real server, static/index.html pairing commit) |
| [Client DNS mode `system` (DNS forwarding off)](archive/features/client-dns-system-mode.md) | feature | 2026-10-16 (6d523bf; per-platform system-DNS-untouched + resolution checks, Android build + on-device check, live browser check of the DNS card remain as deployment-time verification) |
| [Auto-restore the tunnel after any client restart (desired connection state)](archive/bugs/client-desired-state-reconnect.md) | bug | 2026-10-16 (71e5e29; live Linux verification remains as deployment-time verification: update-restart reconnect, `kill -9` restart reconnect, disconnect→restart stays idle, `--config FILE` service path, one-time transition reconnect) |
| [One Overlay IP for the Server (merge self-node into the embedded exit node)](archive/tasks/single-server-mesh-identity.md) | task | 2026-10-16 (676a800; remaining manual checks remain as deployment-time verification: live single `exit-node` registration, peer-browser mesh UI at `http://<exit-ip>:8787`, upgraded-deployment boot with the inert `idnet-server`/`server-node.json` leftovers) |
| [Server Embedded Exit Node (+ single-network refactor)](archive/features/server-embedded-exit-node.md) | feature | 2026-10-16 (e962635; live VPS deployment checks remain as deployment-time verification: TUN/NAT, egress IP, browser UI, live mesh DNS, reboot persistence, revocation recovery) |
| [Server Web UI reachable from the mesh](archive/features/server-mesh-web-ui.md) | feature | 2026-10-15 (ea28db2; live peer browser check, VPS ss/capability and no-TUN degradation checks remain as deployment-time verification) |
| [TCP data-plane transport](archive/features/tcp-data-transport.md) | feature | 2026-10-15 (7451970; Android build + device test, live tcp clients on Linux/macOS/Windows (escape route), tcp exit node, admin badge + Connection selector in a browser remain as deployment-time verification) |
| [Client Web UI Improvements](archive/tasks/client-web-ui-improvements.md) | task | 2026-10-15 (70cd157; Web/static/index.html regeneration via scripts/ui-build.sh plus live-browser checks — Profiler, 480 px, light-theme contrast, beforeunload, live reconnect, self-update overlay — remain as deployment-time verification) |
| [Mesh-only connection mode ("Full tunnel" checkbox)](archive/features/mesh-only-mode.md) | feature | 2026-10-14 (f27bec5; per-platform manual mesh-only host verification remains as deployment-time verification) |
| [Access rules: "All nodes" wildcard rule](archive/features/access-rules-all-nodes.md) | feature | 2026-10-14 (8c578d3; live browser check of the modal/ALL NODES row and effective-toggle end-to-end on a two-device mesh remain as deployment-time verification) |
| [DNS codec rejects responses with chained compression pointers](archive/bugs/dns-pointer-chain-parse-failure.md) | bug | 2026-10-14 (38562a3; live client-restart dig check remains as deployment-time verification) |
| [Stale endpoint after peer restart deadlocks the handshake](archive/bugs/stale-endpoint-handshake-deadlock.md) | bug | 2026-10-13 (c47b411; live incident-pair curl remains as deployment-time verification) |
| [Server Web UI → React](archive/tasks/server-web-ui-react.md) | task | 2026-10-12 (3512f3d; loopback parity + join/downloads browser checks remain as deployment-time verification) |
| [Local mesh resolver answers NXDOMAIN for the node's own name](archive/bugs/resolver-self-name-nxdomain.md) | bug | 2026-10-12 (3bbb68b, marked in 787456f; live self-resolution check remains as deployment-time verification) |
| [Publish Client Releases from the Admin Web UI](archive/features/release-upload-web-ui.md) | feature | 2026-10-11 (018ee96; manual upload/publish browser checks remain as deployment-time verification) |
| [Client Self-Updates via Server Download Endpoint](archive/features/client-auto-update.md) | feature | 2026-10-11 (cc26ad3, docs in 4047331) |
| [LAN Access Through Exit Node](archive/features/exit-node-lan-access.md) | feature | 2026-10-07 (c6d3cf2) |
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
| [Mesh Inter-Device Access](archive/features/mesh-inter-device-access.md) | feature | 2026-09-25 (b751d00; manual device checks remain as deployment-time verification) |
| [Client Web UI: NavBar + Page Split](archive/features/client-web-navbar.md) | feature | 2026-09-26 (d8cce2a) |
| [macOS Client](archive/features/macos-client.md) | feature | 2026-09-26 (817b6c5) |
| [Windows Client](archive/features/windows-client.md) | feature | 2026-09-30 (8ba7033) |
| [Per-Domain Exit-Node Routing](archive/features/exit-node-domain-rules.md) | feature | 2026-10-02 (4f3e0b5, 8c2ecbe, e9f0c7b) |
| [Local Exit Node](archive/features/local-exit-node.md) | feature | 2026-10-04 (08694ca; follow-up fix 1bdb01a) |
| [Desktop Platform Parity](archive/features/desktop-platform-parity.md) | feature | 2026-10-04 (1ac6da5) |
| [Domain Capture Mode](archive/features/exit-node-domain-capture.md) | feature | 2026-10-05 (f26f671) |
| [Gateway DNS via DoH](archive/features/gateway-doh-dns.md) | feature | 2026-10-06 (0661aab) |
| [Captured Domains Grouping](archive/features/captured-domains-grouping.md) | feature | 2026-10-06 (d669148; Linux suite verified same day, 680/680) |
| [Per-Domain Rules Take Precedence Over Gateway Selection](archive/features/rules-override-gateway-pick.md) | feature | 2026-10-07 (8bd0e01, merged via 3e3801f; live A/B/A verified on the production mesh same day) |
| [Client Web UI → React](archive/tasks/client-web-ui-react.md) | task | 2026-10-08 (f41c5fb sources, 352b099 atomic swap + scripts/ui-build.sh; live-tunnel scenarios deferred to deployment-time verification) |
| [Per-Client DNS Egress Modes](archive/features/client-dns-modes.md) | feature | 2026-10-08 (24f9267, 31626ef; settings moved out of profiles same day; manual per-platform WAN/teardown checks remain as deployment-time verification) |
