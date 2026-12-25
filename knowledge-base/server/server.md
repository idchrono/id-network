---
type: Component
title: Coordination server (CoordinationServer)
description: 'VPS coordination server: registry, IP allocation, registration, UDP + TCP data-link relay, web admin UI (Overview · Logs · Access · Maintenance), the embedded mesh node as the mesh''s built-in internet exit (always-claimed gateway role, effective on approval), SQLite logging/metrics, data-dir backups and its own self-update from GitHub Releases (it hosts no client downloads since #461).'
tags: [server, coordination, registry, backups, mesh-node]
status: stable
generated: { by: agent/96-qwen4-35b-a3b, at: 2026-12-25T13:38:06Z }
sources:
  - id: spec-457
    resource: https://github.com/idchrono/id-network/issues/457
    title: 'Server UI: an expired replacement card offers a regenerate that always answers 409 — drop the button and point at the device row'
  - id: spec-444
    resource: https://github.com/idchrono/id-network/issues/444
    title: 'Install: install-service and restore report success while the unit crash-loops — check the unit stays running, exit 1 with a journalctl hint'
  - id: spec-438
    resource: https://github.com/idchrono/id-network/issues/438
    title: 'Server: SIGTERM is swallowed while the web UI runs and skips the orderly shutdown without it — handle SIGTERM like Ctrl+C'
  - id: spec-433
    resource: https://github.com/idchrono/id-network/issues/433
    title: 'Coordination: the presence reaper follows the wall clock and the server node never retries its join — monotonic liveness, retried join'
  - id: spec-432
    resource: https://github.com/idchrono/id-network/issues/432
    title: 'Coordination: joins rewrite clients.json under the registry lock and a failed write half-registers a member — persist changes after the bind'
  - id: spec-412
    resource: https://github.com/idchrono/id-network/issues/412
    title: 'Server: a corrupt backups.json stops startup; an unmounted backup dir loses its index — quarantine, re-index, report the dir unavailable (backups.json.corrupt quarantine + re-index on load, out-of-range interval/keep reset to defaults, .idnet-backup-dir marker gating a configured dir, index kept + writes refused while unavailable, GET /api/backups directoryProblem)'
  - id: spec-411
    resource: https://github.com/idchrono/id-network/issues/411
    title: 'Server: an unopenable idnet.db crash-loops the server in ServerLog.Initialize — degrade to ring-only logging with one Warn'
  - id: spec-409
    resource: https://github.com/idchrono/id-network/issues/409
    title: 'A saved bind address the host cannot bind crash-looped the whole server — PUT /api/settings/bind validates the address on save (only loopback, 0.0.0.0, :: with IPv6 or an address this host carries, never the node''s own overlay IP) and a boot that cannot bind falls back to loopback with one Error line and `bindError` instead of exiting'
  - id: spec-461
    resource: https://github.com/idchrono/id-network/issues/461
    title: 'GitHub Releases as the only update source — the server stops hosting client downloads (routes, catalog, publish-release, the public update source, the update announcement and its signing key removed; retired flags/env/settings keys accepted and ignored with a Warn) and updates itself from the Maintenance page'
  - id: server-update-service
    resource: src/IdNet.Server/Updates/ServerUpdateService.cs
    title: The server's own self-update (spec #461) — check of the official feed for server-linux-x64/arm64, the apply gate, verified download, SelfReplace and the ordered shutdown into systemd's restart
  - id: spec-386
    resource: https://github.com/idchrono/id-network/issues/386
    title: 'Install by scripts from GitHub Releases: INSTALL.md and static bootstrap scripts, retire the /downloads page install block'
  - id: spec-334
    resource: https://github.com/idchrono/id-network/issues/334
  - id: spec-329
    resource: https://github.com/idchrono/id-network/issues/329
  - id: spec-315
    resource: https://github.com/idchrono/id-network/issues/315
    title: 'Server safety — no public address from client traffic (sources pin | http | none, one startup Warn), public artifacts only when the catalog lists them, directory rules between the data/downloads/backup dirs (API 400, create 409, boot Warn), the embedded server node cannot be revoked'
  - id: directory-overlap
    resource: src/IdNet.Server/Maintenance/DirectoryOverlap.cs
    title: DirectoryOverlap — IsSameOrAncestor / Overlaps / CheckBackupDir / Describe(dataDir, backupDir) (the #315 directory rules; only the backup-vs-data rule remains since #461)
  - id: public-address
    resource: src/IdNet.Server/Net/PublicAddress.cs
    title: PublicAddress — pin > http echo > none; StartRefreshLoop(ct, warn) logs one startup Warn when the first pass finds nothing (#315)
  - id: spec-313
    resource: https://github.com/idchrono/id-network/issues/313
    title: "Coordination admission: refuse replayed in-window m1s, keep out-of-order control frames non-fatal, cap the data-link trial-open"
  - id: spec-252
    resource: https://github.com/idchrono/id-network/issues/252
    title: "Remove the built-in Let's Encrypt subsystem — the ACME service and its public :443/:80 host, the Access-page tls card and its routes, the --tls-* deploy pins, the tls settings keys and the unit's bind capability are gone; backups still exclude the leftover <data>/tls/ keys"
  - id: spec-237
    resource: https://github.com/idchrono/id-network/issues/237
    title: 'Temporary-files reclamation wired by the #237 S4 slice — TempFilesService + GET /api/temp + POST /api/temp/clean over the crashed .part / abandoned .staging-* / atomic *.tmp classes; the Maintenance page carries the Temporary files card; the client twin shipped with its two-step Download → Install update'
  - id: spec-236
    resource: https://github.com/idchrono/id-network/issues/236
    title: "Server CLI slim-down: fewer flags, Web UI settings, always-on flood guard, no duplicate artifacts (removed flags/env gone per #236; --web renamed --web-port, --public-downloads-url renamed --public-url / IDNET_PUBLIC_URL; log default warn; settings.json gains webHost/publicIpPin/trustProxy/downloadsEnabled/downloadsDir)"
  - id: settings-endpoints
    resource: src/IdNet.Server/Web/SettingsEndpoints.cs
    title: "GET/PUT /api/settings/bind|trust-proxy|public-ip (spec #236) — the three sections of the admin SPA's overview `server access` panel, persisted in <data>/settings.json; bind restart-applied, trust-proxy + public-ip live; env stays the boot-time hard override"
  - id: spec-229
    resource: https://github.com/idchrono/id-network/issues/229
    title: "Server web UI: devices table — click the overlay IP to copy it (drop the separate copy button)"
  - id: spec-213
    resource: https://github.com/idchrono/id-network/issues/213
    title: "Server admission hardening: pre-auth rate limits (flood guard) and a server-approved gateway role (claim && approval, registration echo)"
  - id: issue-212-handshake-hardening
    resource: https://github.com/idchrono/id-network/issues/212
    title: "Coordination and handshake hardening: observe only authenticated sources, bound TAI64N skew, mesh handshake input discipline"
  - id: issue-120-four-tabs
    resource: https://github.com/idchrono/id-network/issues/120
    title: 'Server web UI: collapse 7 admin tabs into 4 (Overview · Logs · Access · Maintenance) + copy diet — TABS / NavBar / default tab / App switch / SSE guards move to four pages; container pages OverviewPage (Dashboard + Devices), AccessPage (2FA then proxies), MaintenancePage (downloads then backups) compose the existing page bodies; one page title per merged page (inner titles demoted to h3), trimmed intros, proxy status auto re-read on tab focus'
  - id: plan-114-one-copyable-downloads-row
    resource: https://github.com/idchrono/id-network/issues/114
    title: 'Server Downloads: one copyable URL row per screen (public downloads link row alone; pinned field echoes nothing) + dev:demo GET /api/downloads/source fixture with announced and pinned variants'
  - id: plan-106-phone-polish
    resource: https://github.com/idchrono/id-network/issues/106
    title: 'Phone-class polish: Devices list pages at 20 with show more + fixed action grid; dev:demo gains the Security-tab and join-page fixtures (both 2FA states, /join/{token}[/status], real joinLink format)'
  - id: plan-103-dedupe-server-ui-copy
    resource: https://github.com/idchrono/id-network/issues/103
    title: "Server web UI dedupe: Backups tooltips say only the action, proxy intro without the moved facts, one devices-tab CTA per state, downloads dir once"
  - id: plan-100-wide-table-actions
    resource: https://github.com/idchrono/id-network/issues/100
    title: 'Web UIs: action columns hidden by horizontal scroll in the 600-1199 px zone — the .rt.wide convention (server #clients marked): compact card conversion up to < 840 px, sticky right-pinned actions column + edge shadow 840–1199.98'
  - id: plan-server-ux-dedupe-round2
    resource: https://github.com/idchrono/id-network/issues/92
    title: "Web UI audit fixes: Proxy tab prints each endpoint twice (status + connection string) and the password-reset sentence once; Downloads/Backups sha cells + the public index share the kit ShaCell; public index phone-width table block; kit coarse-pointer rules cover details > summary and a[download]/a.ghost"
  - id: sha-cell
    resource: packages/ui/src/components/ShaCell.tsx
    title: 'kit ShaCell — the sha-256 cell (16-char prefix + copy the full hash); the admin Downloads/Backups tables pass onCopied (toast on a landed write), the public /downloads/ page lets the button flip itself'
  - id: plan-server-ux-dedupe-glossary
    resource: https://github.com/idchrono/id-network/issues/84
    title: "Server UX 4/4: dedupe texts and columns, one glossary, honest hierarchy (devices table re-cut + expandable row detail, traffic table → Devices + MeshAccessCard → Dashboard, Downloads order + one hint per meaning, Proxy overlay-first line, Backups diff-save, tab order, glossary.ts ADMIN_TOKEN_TERM)"
  - id: glossary
    resource: src/IdNet.Server/Web/ui/src/glossary.ts
    title: one exported constant per user-facing term — ADMIN_TOKEN_TERM ("admin token") feeds the gate subtitle + placeholder, the 401 gate copy and the Security page copy; the file's exception list pins that the server's own log lines / startup banner keep the masked "admin code" wording (no C# is swept)
  - id: devices-page
    resource: src/IdNet.Server/Web/ui/src/components/DevicesPage.tsx
    title: devices tab — SectionHead + ClientsTable + the per-device #traffic table below it (plan #84, moved off the Dashboard; fires one full dashboard-slice load when the slice is empty, no polling here); the MeshAccessCard it used to end with moved to the Dashboard
  - id: plan-server-ux-mesh-tiles
    resource: https://github.com/idchrono/id-network/issues/83
    title: "Server UX 3/4: add what's missing — mesh tiles on the dashboard, device table tools, public page helpers (dashboard mesh-summary strip, devices toolbar + rename + revoked block, header #ver, sparkline null gaps, SSH banner line, favicon)"
  - id: plan-server-ux-actions
    resource: https://github.com/idchrono/id-network/issues/82
    title: "Server UX 2/4: from state to action (waiting-to-join badge, empty-state CTAs, expired-link regenerate, inline pre-validation, in-panel QR regenerate, copyable downloads link, #/logs boot deep link)"
  - id: admin-store
    resource: src/IdNet.Server/Web/ui/src/store.tsx
    title: admin SPA store — activeTab boots "dashboard", or "logs" when the URL hash starts with "#/logs" (a shared filtered link opens the console directly — plan #82)
  - id: plan-server-ux-silent-state-traps
    resource: https://github.com/idchrono/id-network/issues/81
    title: "Server UX 1/4: eliminate silent-state traps (token dead-end, join-link burn, stale data, follow filters, form wipes)"
  - id: clients-table
    resource: src/IdNet.Server/Web/ui/src/components/ClientsTable.tsx
    title: 'clients table — SSE-down 30 s fallback poll (visible tab, one in flight, rows exist) + per-status "stale" marker on store.clientsAt age + "regenerate join link" on every non-revoked row (never-connected: silent re-mint; joined: a confirmed replacement — #197) + plan #82 "waiting to join" badge on never-seen (everConnected==false) rows and the "+ add device" button in the zero-device empty state + plan #83 toolbar (search, online-first sort), the overlay IP copying on click — the address IS the control (#229 kit .copy-plain), full-timestamp title, "traffic" cross-link, "rename" modal, collapsed #clients-revoked details + plan #84 re-cut: six columns name/status/overlay ip/last seen/version/actions, exit traffic + created live in a per-row expandable detail ("details"/"hide details", collapsed by default), revoke toast past tense + #106 client-side page size (first page 20, #clients-page "showing 20 of N" + show more, slice after filter+sort) with a fixed 3-column compact action grid'
  - id: app-shell
    resource: src/IdNet.Server/Web/ui/src/App.tsx
    title: gate subtitle names the token homes (flag/env or the <data> web-token file); auth-status probe keeps UNKNOWN on failure and the token-probe 401 re-probes before claiming rejection (plan #81); the whole auth-status answer lands in the store (plan #83) — header #ver from version, SSE-down indicator reads "live data paused — retrying"; gate + 401 copy composed from ADMIN_TOKEN_TERM (glossary.ts, plan #84)
  - id: plan-client-update-sources
    resource: https://github.com/idchrono/id-network/issues/38
    title: "Client update sources: persisted per-client source list, connected server auto-added, the selected source as the only origin of new versions (desktop + Android)"
  - id: plan-downloads-on-web-port
    resource: https://github.com/idchrono/id-network/issues/40
    title: Client updates 404 behind Nginx Proxy Manager
  - id: plan-per-client-keys
    resource: https://github.com/idchrono/id-network/issues/17
    title: "Per-client keys: replace the network pre-shared key with Noise IK client↔server sessions (import-only profiles)"
  - id: coordination-server
    resource: src/IdNet.Core/Coordination/CoordinationServer.cs
    title: silent IK admission (OnRegister), replay table, UDP session table + trial lookup, relay re-seal, data-link hello by trial, rekey responder; the assigned-IP write-back of a join rides after the member is bound and outside the registry lock, a failed write a throttled Warn (#432)
  - id: client-store
    resource: src/IdNet.Core/Coordination/ClientStore.cs
    title: 'ClientStore — the clients.json records (mint, rename, revoke, gateway approval, join-link rotation); SetAssignedIp is a no-op when the stored address already equals the new one and PersistCount (internal test seam, production never reads it) counts completed writes (#432)'
  - id: server-key-store
    resource: src/IdNet.Core/Coordination/ServerKeyStore.cs
    title: ServerKeyStore.LoadOrMint — <data>/server-key.json (0600, corrupt = startup error, never re-minted)
  - id: network-store
    resource: src/IdNet.Core/Coordination/NetworkStore.cs
    title: NetworkStore — networks.json id / name / subnet only; an older-shaped file is rewritten at boot
  - id: plan-relay-only
    resource: https://github.com/idchrono/id-network/issues/15
    title: 'Data plane: relay-only — remove the direct peer-to-peer path and all code it leaves dead'
  - id: plan-dashboard-swap
    resource: https://github.com/idchrono/id-network/issues/8
    title: 'Server Dashboard: "swap" host card modelled on "memory" (depends on #6)'
  - id: host-metrics-sampler
    resource: src/IdNet.Server/Metrics/HostMetrics.cs
    title: HostMetricsSampler — /proc/stat CPU deltas, one /proc/meminfo read for RAM (MemTotal − MemAvailable) and swap (SwapTotal − SwapFree), /proc/loadavg, DriveInfo disk; per-field nulls, never throws
  - id: host-sample-store
    resource: src/IdNet.Storage/HostSampleStore.cs
    title: HostSampleStore — host_samples (cpu/ram/disk/swap), Latest(), minute Buckets (avg cpu/ram/swap, max cpu), 7-day prune; an outdated table without the swap columns is dropped and recreated on open
  - id: plan-dashboard-traffic-total
    resource: https://github.com/idchrono/id-network/issues/7
    title: 'Server Dashboard: "total" row in the device traffic table'
  - id: plan-dashboard-ranges
    resource: https://github.com/idchrono/id-network/issues/6
    title: 'Server Dashboard: 5 s host sampling, 1/4/12 h ranges with per-minute buckets, incremental visibility-gated refresh'
  - id: plan-remove-compat
    resource: https://github.com/idchrono/id-network/issues/5
    title: Remove all backward-compatibility and migration code
  - id: plan-155
    resource: https://github.com/idchrono/id-network/issues/155
    title: 'Server web UI: Control Center visual rebuild of the admin SPA and public pages — every surface from @idnet/ui primitives, the page stylesheet deleted, demo mode for the mock states'
  - id: admin-ui-pages
    resource: src/IdNet.Server/Web/ui/src/components/OverviewPage.tsx
    title: admin SPA page components (Overview/Logs/Access/Maintenance) — composed from the kit primitives since #155; there is no page stylesheet any more (tokens in packages/ui/src/themes.css, rules in ui.css/responsive.css, guard in page-style-guard.test.ts)
  - id: plan-ui-kit
    resource: https://github.com/idchrono/id-network/issues/52
    title: "Storybook + @idnet/ui shared component kit for both web UIs (npm workspaces, themes/tokens home, Button/Input/Field, pilot migration)"
  - id: plan-nav-tabs-kit
    resource: https://github.com/idchrono/id-network/issues/57
    title: Move the navigation bar and tab strips to @idnet/ui with Storybook stories (kit TabBar, PageMenu moved into the kit, nav CSS consolidated into ui.css)
  - id: idnet-ui-kit
    resource: packages/ui/src/themes.css
    title: '@idnet/ui (source-only workspace), the ONLY home of web-UI primitives since plan #66 — themes.css the one token home (dark :root default, OS light via prefers-color-scheme on :root:not([data-theme]), data-theme pins any subtree, --w-card 480px) + ui.css with every shared rule (flat Badge, frameless Table, client header/.net-head tokens, client toast behaviour) + responsive.css + the primitives + logconsole/ + format.ts'
  - id: plan-ui-unify
    resource: https://github.com/idchrono/id-network/issues/66
    title: "Unify the web-UI primitives in @idnet/ui and Storybook — one component, one look, no client/server duplicates (the admin ModalHost/ActionCard/window.confirm/toasts/gate and the Spark chart are gone; @shared folded into the kit)"
  - id: admin-ui-shell
    resource: packages/ui/src/components/AppHeader.tsx
    title: kit shell both SPAs render — AppHeader (idnet <dim>product</dim> + the #conn / #ver / #logout cluster, ref passing through to <header> for the NavBar ☰ portal) and TokenGate (the one gate; the admin variant carries the requireCode TOTP slot and stays mounted with hidden, like vanilla classList)
  - id: plan-sparkline-kit
    resource: https://github.com/idchrono/id-network/issues/61
    title: "Universal Sparkline chart primitive in @idnet/ui with Storybook stories (kit Sparkline + .sparkline rules in ui.css; the apps' own sparklines not migrated yet)"
  - id: plan-navbar-unify
    resource: https://github.com/idchrono/id-network/issues/60
    title: "Unify the nav strips and PageMenu into one NavBar — single DOM dialect + compact ☰ form, no Client/Server duplicates in Storybook"
  - id: admin-ui-navbar
    resource: src/IdNet.Server/Web/ui/src/components/NavBar.tsx
    title: "admin nav — thin wrapper (#60, git mv from TabBar.tsx) rendering the kit NavBar: canonical nav.tab-bar > button.tab.active[aria-current=page] strip + compact ☰ form (menu footer \"change token\", menuInto portal into App's <header>); still exports TABS, which feeds both representations — ordered by frequency of use since plan #84: Dashboard, Devices, Logs, Proxy, Security, Downloads, Backups"
  - id: responsive-css
    resource: packages/ui/src/responsive.css
    title: shared responsive layer (kit @idnet/ui/responsive.css since plan #66 P0) imported after ui.css by both SPAs — compact/medium zones, touch sizing, sticky compact header, sheets, card tables, the .rt.wide action-table sub-zone (cards < 840 px, actions column pinned + edge shadow 840–1199.98, plan #100); page-menu + compact nav-hiding CSS lives in ui.css (#57)
  - id: admin-ui-demo
    resource: src/IdNet.Server/Web/ui/demo/plugin.ts
    title: dev-only fixture backend for `npm run dev:demo` — #106 added /api/security/* (both 2FA states) + public /join/{token}[/status] page fixtures with seeded live/expired tokens and the real joinLink path format (201 on POST clients)
  - id: embedded-server-node
    resource: src/IdNet.Server/EmbeddedServerNode.cs
    title: EmbeddedServerNode — the server's one embedded mesh member and the mesh's built-in exit (gateway claim always advertised, IDNET/IDFWD NAT for the process lifetime, effective role claim && approval #213, all non-fatal #334)
  - id: issue-189
    resource: https://github.com/idchrono/id-network/issues/189
    title: 'Strip the built-in internet exit: the server''s embedded mesh node loses the gateway role'
  - id: program
    resource: src/IdNet.Server/Program.cs
    title: idnet-server wiring — embedded server-node launch + mesh listener bind/rebind; generated admin code persisted 0600 to <data>/web-token (atomic) + the one Warn naming the path, operator code never on disk (plan #81); startup banner carries the ssh -L tunnel hint line under the web ui line (plan #83); SIGTERM joins SIGINT/SIGQUIT on the one orderly-shutdown CTS, the finally ends with a `stopped.` Info line (#438)
  - id: webserver
    resource: src/IdNet.Server/Web/WebServer.cs
    title: WebServer.StartMeshListener — the mesh admin listener
  - id: serverlog
    resource: src/IdNet.Server/Logging/ServerLog.cs
    title: ServerLog — Debug/Info/Warn/Error, stdout mirror info+, ring + SQLite store at <data>/idnet.db (Serilog engine via ILogStore); LevelSource
  - id: dashboard-endpoint
    resource: src/IdNet.Server/Web/DashboardEndpoint.cs
    title: GET /api/dashboard?range=1h|4h|12h&since= — gauges from HostSampleStore.Latest(), per-minute history from HostSampleStore.Buckets (block omitted when no sample in the window), per-device current/previous-month traffic rows from MetricsStore, names resolved at read time
  - id: traffic-ledger
    resource: src/IdNet.Core/Coordination/TrafficLedger.cs
    title: TrafficLedger — allocation-free per-node byte tap over ALL relayed frames (+ exit subset mirroring _exitTraffic attribution); TakeDelta drains
  - id: metrics-persisters
    resource: src/IdNet.Server/Metrics/TrafficPersister.cs
    title: TrafficPersister (60 s tick + shutdown flush → traffic_monthly, month = local yyyy-MM; failed writes restored to the ledger) and HostMetricsReporter (5 s whole-host sample → host_samples, 7-day prune throttled to once per 60 s)
  - id: dashboard-page
    resource: src/IdNet.Server/Web/ui/src/components/DashboardPage.tsx
    title: Dashboard tab — 1/4/12 h selector, 5 s visibility-gated polling with since= deltas, time-axis sparklines (cache in dashboardCache.ts + store dashboard slice), #dash-swap card after memory ("no swap configured" at total 0); at zero devices the ClientsTable empty state is a "+ add device" CTA (plan #82); mesh-summary strip #dash-devices / #dash-mesh / #dash-uptime above the host grid + sparkline null holes break the line (plan #83); plan #84 moved the per-device traffic table to the Devices tab and the full MeshAccessCard onto this tab — the #dash-mesh tile keeps only the state word (the card states the address once)
  - id: storage
    resource: src/IdNet.Storage/SqliteLogStore.cs
    title: IdNet.Storage — SqliteLogStore / MetricsStore / HostSampleStore sharing <data>/idnet.db in WAL
  - id: plan-125-layout-grid
    resource: https://github.com/idchrono/id-network/issues/125
    title: 'Web UIs: layout-grid alignment of the admin SPA — mesh URL + proxy-once rows as .rows-grid, #clients-page as a centered GridToolbar, tables on the shared td.row-actions track, every modal footer via kit ModalFooter (primary last, error first), raw-px rhythm sweep with an empty allow-list + rule pins'
  - id: issue-192-server-web-host
    resource: https://github.com/idchrono/id-network/issues/192
    title: 'Server web UI: opt-in bind address with deploy and firewall support (the bind later became a settings.json-backed Web UI setting in #236 — the issue itself was filed before the rename)'
---

# Coordination server (`CoordinationServer`)

Runs on the VPS. Its jobs: keep the member directory, hand out overlay IPs, learn each node's public UDP endpoint, relay encrypted data-plane frames between members (the data plane is relay-first — the only bypass is the [#178 LAN-direct lane](../core/PROTOCOL.md#lan-direct-data-plane-plan-178): same-subnet members exchanging bare frames on their shared LAN, which this server never sees), and (via the host) run the web admin UI. It also runs ONE **embedded mesh node** (device `server`, [#189](https://github.com/idchrono/id-network/issues/189)) — the admin UI's overlay host and, since [#334](https://github.com/idchrono/id-network/issues/334), the mesh's **built-in internet exit**: it advertises the gateway claim on every registration and forwards + MASQUERADEs full-tunnel members' traffic out this host, while the effective role stays `claim && approval` ([#213](https://github.com/idchrono/id-network/issues/213)) — the operator approves the `server` device record in Devices, and until then the node is a plain member. External `idnet-client-linux --exit-node` hosts remain supported exits alongside it. DNS is none of the server's business — each client resolves the `idnet.` zone itself ([client DNS modes](../features/system-dns/client-dns-modes.md)). Source: `src/IdNet.Core/Coordination/CoordinationServer.cs`, driven by the **`idnet-server`** binary (`src/IdNet.Server/Program.cs`).

> **Single network (current):** the server hosts **exactly one** network — the implicit `default` (`100.64.0.0/16`; `<data>/networks.json` holds its id / name / subnet only). Network create/rename/delete are gone (`INetworkAdmin` deleted; `/api/networks*` answer 404/405), client routes are flat (`/api/clients`, [web-api-contract.md](web-api-contract.md)), and a `Register` naming anything but `default` is refused silently (log: `single-network server — network '…' is not hosted`). A `networks.json` in any other shape — e.g. one from before per-client keys that still carries the removed network-secret field, or extra created rows — loads and is **rewritten at boot** to the current single row, so no old secret stays on disk; a corrupt file is a startup error and is never overwritten. Everything below describes this one network's shape.

> **Clients** are managed through the web UI (`--web-port`) and stored in `<data>/clients.json` (`ClientStore`, `Registry.cs` `IClientAdmin`): each record is a server-minted node key (fingerprint `nodeIdHex` + `pubKeyHex`, no secrets in the file). Every connection starts with a **Noise IK handshake** that proves the client's node key to the **server static key** (`<data>/server-key.json`, `ServerKeyStore`: minted on first boot with mode 0600, loaded on later boots, a corrupt file is a startup error — never silently re-minted, which would invalidate every config; its public half is logged at startup as `server key : <hex>` and stamped into every minted config as `serverPubHex`). Registration admits a recorded node only if the record exists, is not revoked, its pubkey is the proven key, and the handshake's timestamp is newer than the last accepted one or an unseen stamp inside its 5-minute past window (an already-accepted stamp is a replay); anything else closes the connection silently. There is no shared secret — each client's control, UDP and data-link traffic is sealed under its own session keys ([PROTOCOL.md](../core/PROTOCOL.md#session-layer-client--server)). **Every** join requires a record: an unrecorded keypair is refused. See [wire-protocol.md](../core/wire-protocol.md) and [web-api-contract.md](web-api-contract.md).

## Lifecycle & ports

```csharp
var store     = new NetworkStore(path /*null = in-memory*/);
var network   = store.Snapshot();                   // exactly one hosted network: 'default'
var serverKey = ServerKeyStore.LoadOrMint(serverKeyPath, out var minted); // <data>/server-key.json
var clients   = new ClientStore(clientsPath, serverKey.Public, tcpPort, udpPort); // stamps serverPubHex into minted configs
var server    = new CoordinationServer(network, serverKey, tcpPort /*0=ephemeral*/, udpPort, clients.FindByNodeId);
server.Start();                 // binds TCP listener + starts accept loop and UDP relay loop
serverNode = EmbeddedServerNode.Launch(...); // always-on embedded mesh node — the server's ONE mesh member:
                                             // the overlay IP the web UI's mesh listener binds, plus the built-in exit (gateway claim always on; effective on approval; NAT for the process lifetime)
// ... server.TcpPort / server.UdpPort expose the actual bound ports ...
using var cts = new CancellationTokenSource(); // ONE token for every stop signal (#438)
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); }; // Ctrl+C — SIGINT, SIGQUIT on Unix
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; ServerLog.Info("SIGTERM received — shutting down"); cts.Cancel(); }); // #438 — the client's pattern (ClientHost); Windows too, no OS guard
// the wait wakes on cts, then the finally — the same orderly path for all three signals:
await serverNode.DisposeAsync();  // the node leaves the mesh first (clean PeerLeft), then the rest
await server.DisposeAsync();    // cancels loops, stops listeners
ServerLog.Info("stopped.");     // the orderly path completed (#438) — the last line before ServerLog.Shutdown()'s drain
```

**Orderly shutdown — every stop signal runs it (#438).** SIGTERM is what `kill <pid>`, `systemctl kill` and container runtimes send; before #438 it reached neither shutdown path: with the web UI up, each Kestrel host's `ConsoleLifetime` swallowed it (a `StopApplication()` nobody observes) and the process ran on until the supervisor SIGKILLed it, and without the web UI the runtime's default SIGTERM ended the process at once. In both cases the `finally` never ran — the embedded node never left the mesh (no clean `PeerLeft`), its exit NAT was not torn down, and the traffic counters' final flush and the log drain were skipped. Since #438 the handler cancels the same CTS as Ctrl+C after logging `SIGTERM received — shutting down`, so **SIGINT, SIGQUIT and SIGTERM all run the one orderly path**: the embedded node leaves the mesh first, then the web hosts, the self-update checker, the security service, the coordination server and the traffic persister's final flush, then the `stopped.` Info line and `ServerLog.Shutdown()`'s drain — exit 0. The registration is the client's cross-platform pattern (`PosixSignalRegistration`, as in `ClientHost`), supported on Windows too (console control events), with no OS guard. The unit's `KillSignal=SIGINT` stays — both signals now take the same path. A shutdown that hangs now hangs on SIGTERM too: the supervisor's stop timeout (`TimeoutStopSec = 10`) and SIGKILL end it exactly as they end a hung SIGINT shutdown.

**Per-client exit-node preference.** A client may send a `select-gateway` control message with its preferred
exit-node's node id (or null to clear); the server stores it on that member (`Member.PreferredGatewayNodeId`) so the
preference survives reconnects and shows in the UI. No reply frame is sent and no DNS follows the selection — each
client resolves names per its own fixed [DNS egress](../features/system-dns/client-dns-modes.md) (#352). The server stays stateless
beyond that single field: no per-client routing happens here (the CoordinationServer relays data-plane frames without
inspecting them; the exit role, when approved, runs in the embedded node, not in this relay path). See
[node-agent.md](../core/node-agent.md) for the client side of the switch.

**CLI (slimmed by [#236](https://github.com/idchrono/id-network/issues/236)).** `idnet-server` takes exactly the values that must exist before the process can start:
`--tcp PORT` · `--udp PORT` · `--data DIR` · `--web-port [PORT]` (bare = 8787) · `--log-level LEVEL` (default **warn**) · `--web-totp-reset` · `-h/--help` · `-v/--version`,
plus the `install-service` / `restore` / `uninstall-service` subcommands (`publish-release` was removed by [#461](https://github.com/idchrono/id-network/issues/461): it now answers `unknown command 'publish-release' (clients are added through the web ui, not the CLI)`, exit 2). Every surviving `IDNET_*` env var stays a boot-time hard override over the
persisted setting (installer units depend on them). Gone (unknown first arg → exit 2 + usage): the networks-path flag (the store is always `<data>/networks.json`), the web-bind
flag/env, the public-IP flag, the trust-proxy flag, the flood-guard switch, the downloads enable/dir flags, the built-in TLS deploy pins (`--tls-domain` / `--tls-email` / `--tls-ca-staging`, env `IDNET_TLS_*` — removed with the subsystem in [#252](https://github.com/idchrono/id-network/issues/252)), and the admin-token flag (the code resolves env `IDNET_WEB_TOKEN` >
0600 `<data>/web-token` file > generated — argv is never a token source); renamed: `--web` → `--web-port`. **Retired but tolerated (#461):** `--public-url URL` (its value consumed) and the env vars `IDNET_DL`, `IDNET_DL_DIR`, `IDNET_PUBLIC_URL`, `IDNET_DL_PORT` are accepted and ignored with one startup Warn each — "`<name>` is ignored: the server no longer hosts client downloads — clients update from GitHub Releases (remove it from the unit, or re-run install-service --force)" — so an older unit keeps starting instead of crash-looping. `Program.cs` also runs `SelfReplace.CleanupLeftovers(Environment.ProcessPath)` first thing, deleting a `<binary>.new` a crashed [self-update](../features/server-web-ui/server-self-update.md) left behind.
Everything else moved into Web UI settings persisted in `<data>/settings.json` — see below.

- **TCP** (control + [data-links](#tcp-data-links)): `AcceptLoopAsync` accepts a connection per node and hands it to a fire-and-forget `HandleControlAsync`; a connection whose first frame is a `data-link` hello becomes that node's data-link instead of a control session (same port, no extra listener).
- **UDP** (data/relay + whoami): one `UdpLoopAsync`.
Both default to port `7443` in `idnet-server`; open both protocols in the firewall.
- **Loop resilience** ([#243](https://github.com/idchrono/id-network/issues/243)): the three fire-and-forget loops — the TCP `AcceptLoopAsync`, the UDP `UdpLoopAsync` and the presence reaper `PresenceReaperAsync` — end only on cancel/dispose (the `MeshNode.UdpReceiveLoopAsync` pattern). A transient fault (a socket error, a throwing host callback, a throwing event subscriber on one member's eviction) earns ONE throttled always-on Warn keyed `loop|accept` / `loop|udp-receive` / `loop|udp-body[|<node-id-8>]` / `loop|reaper[|<node-id-8>]` (the #213 per-key throttle with the suppressed-count fold-in); the accept and UDP-receive loops then back off 100 ms and go on, and the reaper guards each member's eviction individually, so one fault skips that member and the sweep continues. The same spec installs the process-global **`task:`** channel: `UnobservedTaskLogging` (`src/IdNet.Core/Logging/UnobservedTaskLogging.cs`) subscribes ONCE at startup — server `Program.cs` (→ `ServerLog`) and client `ClientHost.RunAsync` (→ `AppLog`) — turning every faulted fire-and-forget task into exactly one `task: unobserved task fault — <type>: <message>` Warn before `SetObserved()`, instead of letting it vanish on the finalizer thread.
- **Web admin** (optional, `--web-port [PORT]`, env `IDNET_WEB=1` + `IDNET_WEB_PORT`): Kestrel serving the SPA, REST + SSE and the token/2FA gate. The **bind address is a Web UI setting** ([#236](https://github.com/idchrono/id-network/issues/236)): the primary listener binds `127.0.0.1` unless the `webHost` key in `<data>/settings.json` (written by the bind section of the overview **server access** panel, `GET/PUT /api/settings/bind`) names another IP literal; a Kestrel listener cannot rebind, so a saved value applies at the **next start** and the card reports `restartRequired`; a garbage value reads as unset (one Warn, loopback stands). `PUT` validates the address on save ([#409](https://github.com/idchrono/id-network/issues/409)): beyond any loopback address and `0.0.0.0` it accepts `::` only where IPv6 is available, and any other address only when an interface of this host carries it and it is not the node's own overlay IP (the mesh listener serves that one) — anything else is a `400` leaving the store untouched. A saved non-loopback address the host can no longer bind at boot does not exit the process: one Error line `web bind: cannot listen on <ip>:<port> (<reason>) — serving the admin ui on 127.0.0.1; fix or clear the bind address on the server access card, then restart`, the primary listener falls back to `127.0.0.1` (banner, `ssh -L` hint and beyond-loopback Warn follow the effective host) and `GET /api/settings/bind` reports `bindError` while the saved value is still that failed address; only a failure of the loopback fallback itself (the port is taken) stays fatal (exit 1). Leaving loopback logs one startup Warn: the UI is plain HTTP, so put TLS in front (trust-proxy setting below). The server node's overlay IP is the second listener, and a wildcard primary bind covers it (no second socket — `WebServer.MainCovers`).
- **No public downloads (since [#461](https://github.com/idchrono/id-network/issues/461)).** The server hosted client artifacts at `/downloads/*` on the web host (an index, `manifest.json`, `/{version}/{file}`) with an admin publish/rollback surface and announced that root to clients as their update source; spec #461 removed all of it — the routes, the catalog, `publish-release`, the public update source, the `Registered.Update` announcement and the per-deployment update-signing key. Clients update from the [official update feed](../features/client-updates/official-update-feed.md) (GitHub Releases) only. Every `/downloads/*` path now falls through to the static catch-all and answers `404`, and `/api/downloads/{**rest}` answers `404 "not found"` through an explicit map. The server updates **itself** from the same feed: the Maintenance page's **Server updates** card ([server self-update](../features/server-web-ui/server-self-update.md)).

### Settings persisted by the Web UI (`settings.json`, #236)

`<data>/settings.json` (`SettingsStore`, shared with the desktop clients — one versioned JSON doc, atomic 0600 saves, a corrupt file moved aside to `settings.json.corrupt` rather than bricking boot) carries the settings the Web UI edits; the server's other state keeps its own files (`clients.json`, `security.json`, `backups.json`, `web-token`). Keys: `logLevel`, plus the #236 additions `webHost` (bind, **restart-applied** — validated on save against this host's addresses and the IPv6 availability, and a boot that cannot bind it falls back to loopback with a `bindError`, #409), `publicIpPin`, `trustProxy[]` (all **live**). The retired downloads keys `downloadsEnabled`, `downloadsDir` and `publicDownloadsUrl` (`SettingsStore.RetiredServerKeys`, #461) are `Forget()`-ed at boot, so the next save drops them from the file. Precedence is uniform: **env hard-override > settings > default** — an `IDNET_*` env var set at boot freezes its setting for the process (PUT may still persist; the card names the env source), while a UI write takes effect immediately where the mechanism allows and survives restarts where it doesn't. API: [web-api-contract](web-api-contract.md#get--put-apisettingsbind--admin-bind-address-236).

**Public address (`publicIpPin`).** `PublicAddress` (`src/IdNet.Server/Net/PublicAddress.cs`) holds the WAN address
stamped into new client configs. It has two sources: the pin (env `IDNET_PUBLIC_IP` > `publicIpPin`), then an IP-echo
probe (`http`) at startup and every ~10 min. Client traffic is never a source
([#315](https://github.com/idchrono/id-network/issues/315)): a client datagram's source address is the client's, not
the server's, so `Program.cs` no longer wires `CoordinationServer`'s optional `endpointObserved` callback. With neither source the
address is unknown (`source: none`) and minted configs fall back to the request's `Host` header. When the first refresh
pass ends that way, `StartRefreshLoop` logs exactly one Warn:
`public address: unknown — set the public IP on the Server access card (or IDNET_PUBLIC_IP); new join links fall back to the address you browse from`.
Later passes stay silent. A server without egress internet needs the pin. API:
[`GET /api/server/address`](web-api-contract.md#get-apiserveraddress--the-auto-detected-wan-address-admin).

### Directory rules (#315)

The server works with two dirs: the data dir and the backup dir (`backups.json` `directory`, default
`<data>/backups`). `DirectoryOverlap` (`src/IdNet.Server/Maintenance/DirectoryOverlap.cs`) enforces the one rule
between them — the downloads-dir rules left with the downloads dir in [#461](https://github.com/idchrono/id-network/issues/461):

| Rule | Why |
|---|---|
| The backup dir may not be the data dir or one of its parents. | The archive walk skips the backup dir, so every archive would be empty. |

A backup dir **inside** the data dir stays allowed (the default `<data>/backups` is one). Paths are compared as full
paths with a trailing separator — case-insensitive on Windows, case-sensitive elsewhere; symlinks are not resolved.

- **API.** `PATCH /api/backups/config` answers `400` for a `directory` that breaks the rule. Nothing is saved
  ([contract](web-api-contract.md#patch-apibackupsconfig--save-the-settings)).
- **A value already persisted** (saved before this check) does not stop the boot. `Program.cs` logs one Warn
  `[config] directory overlap: <reason>` (`DirectoryOverlap.Describe(dataDir, backupDir)`), and a path that cannot be
  checked at all logs `[config] directory overlap check skipped: …` instead. Every backup run then fails before it
  writes anything (`POST /api/backups` → `409` `backup dir rejected: <reason>`; a scheduled run logs the failure).

### Server admission hardening (`FloodGuard`, #213)

A token-bucket budget sits in front of the pre-auth surfaces of the coordination ports — every gate answers at the same point where the request would have been processed, and every refusal keeps the pre-#213 silent shape:

| gate | where | default (per source / global) | over budget |
|---|---|---|---|
| new TCP connections | accept loop, before the session object exists | 5/s burst 20 · global 100/s burst 200 | socket closed with **zero bytes written** |
| IK handshakes (m1) | before `ControlSession.Accept` — the m1's DH cost is never paid | 3/s burst 20 | same silent close |
| rekeys | per live session, before the rekey DH work | 2/min burst 4 | silently ignored — the server keeps the session and sends no `rekey-ok`; the client gives up after `RekeyTimeout` (30 s, `rekey-timeout`) and reconnects with a full handshake (#318) |
| UDP trial decryptions | datagrams from endpoints with no known session (one token per unmapped-source datagram, before any AEAD open) | 50/s burst 100 · global 1000/s burst 2000 | dropped, never answered |

The five families of always-on log lines about **unauthenticated** connections (`connection from`, no-first-frame, malformed, handshake failed, closed-before-register, refused handshake/rekey) are additionally throttled per source into 1-minute windows with a `(+N suppressed)` fold-in on the next emitted line; authenticated traffic never logs through the throttle. Buckets refill continuously (classic token bucket, monotonic clock); idle source tables evict after 30 minutes and are size-capped.

**Always on** since [#236](https://github.com/idchrono/id-network/issues/236) — the old `on|off` switch (and `FloodGuardOptions.Enabled`) are gone; the gate is constructed unconditionally in `CoordinationServer`. The rates live in `FloodGuardOptions` (constructor seam `CoordinationServer(…, floodGuard:)`); refusal counters (`AcceptRefused`, `HandshakeRefused`, `RekeyRefused`, `UdpTrialGuarded`) sit on the internal `Flood` test seam. Defaults are home-lab-generous — a router reboot reconnecting a whole family must fit; pin exact numbers with soak evidence before shipping tighter ones. Source: `src/IdNet.Core/Coordination/FloodGuard.cs`.

### Public update source (retired, #461)

Until spec [#461](https://github.com/idchrono/id-network/issues/461) the server announced a downloads root to every
connected client as its update source (`PublicDownloadsSource`: `--public-url` pin > the stored `publicDownloadsUrl` >
the mesh root `http://{overlayIp}:{web}/downloads/`) in `Registered.Update`, pushed changes as `update-notify`, and
stamped its update-signing public key into join configs and registrations. All of that is gone: `CoordinationServer`
never sets `Registered.Update` or `Registered.UpdateSignPublicHex` and never sends `update-notify` (the frames stay in
the protocol, receive-only — [wire protocol](../core/wire-protocol.md)), and the startup banner prints no `updates`
or `downloads` line. The retired inputs are tolerated (see the CLI paragraph above). How an existing deployment moves
over — the last publish through the old server, the one-time `install-server.sh --force`, the leftovers to delete —
is in [deploy-run](../guides/deploy-run.md#moving-to-github-only-updates-spec-461).

## Web UI (generated single-file pages)

The admin SPA (`/`) and the join page are **React 19 + TypeScript + Vite single-file builds** —
sources in `src/IdNet.Server/Web/ui/`, the generated pair committed into `src/IdNet.Server/Web/static/{index,join}.html`
(JS+CSS inlined by `vite-plugin-singlefile`) and embedded flat via `EmbeddedUi`; the dir also carries a static
`favicon.ico` (plan #83) — the flat catch-all serves it at `/favicon.ico` (`image/x-icon` by extension), so browser
tabs show an icon instead of a silent 404 on every open. Since
[#66](https://github.com/idchrono/id-network/issues/66) every reusable part of them renders through
[`@idnet/ui`](../../packages/ui/README.md) (atoms, forms, status, containers, overlays, shell, the LogConsole family and
the `fmtBytes`/`fmtRate`/`relTime` helpers); `ui/src` keeps pages and page-level composition only, and the root
Storybook (`npm run storybook`) exposes one `ui/<Name>` entry per primitive — 44 titles, every state under both
themes. C# no longer substitutes templates:
the join route serves its bytes verbatim for **any** token — dead links included, the page itself probes
`GET /join/<token>/status` (non-consuming) and renders the reason instead of the old bare 404 (plan #81; the route
404s only when join links are not wired) — the page reads its token client-side from `location.pathname` (the public downloads index that used to be the
third page was removed by #461). **Rebuild**: `scripts/ui-build.sh` (Node.js 20+; builds BOTH the server and the client UI) — the two `Web/ui`
apps and `packages/ui` are npm workspaces of the root `package.json` (single root `package-lock.json`; the per-app
lockfiles are gone), so the script runs one `npm ci` at the repo root plus `npm run build --workspace
@idnet/server-ui|@idnet/client-ui`; dotnet builds never invoke Node, so commit the regenerated files together with any
`Web/ui` change or binaries keep shipping the old UI. Known quirk: the committed `join.html` carries
stray double-CR bytes — a Linux rebuild shows a 1-line-per-file CR-only diff there; expected, don't "fix".

**Theme.** The token set lives in `packages/ui/src/themes.css` (`@idnet/ui`, the one home shared with the client SPA
since [#52](https://github.com/idchrono/id-network/issues/52)): colour tokens (`--bg`, `--panel`, `--panel-2`,
`--line`, `--text`, `--dim`, `--accent(-dim)`, `--warn(-dim)`, `--err(-dim)`, `--on-accent`, `--on-err`, `--tx`,
`--backdrop`, `--shadow`) plus the scheme-independent spacing/type/card metrics (`--s1…--s6`, `--fs-sm…--fs-xl`,
`--r-card`) and, since [#66](https://github.com/idchrono/id-network/issues/66) P0, the modal/card width token
`--w-card: 480px` (the client value winning over the server's 460). Dark is the default (`:root`); a `@media (prefers-color-scheme: light)` block on
`:root:not([data-theme])` swaps the colour tokens, so the admin SPA follows the OS setting, and a
`data-theme="light"|"dark"` attribute pins any subtree (the local Storybook's theme switch uses it; the apps set
none). Everything the two SPAs shared now lives in `@idnet/ui/ui.css`, and [#66](https://github.com/idchrono/id-network/issues/66) merged the drifted
pairs into one look there: flat `Badge` (the server's 1 px border is gone), a **frameless** `Table` with `th`/`td` on
spacing tokens and no `th` background (the Devices and Dashboard tables sit inside a `Card page` strip instead),
`.net-head`/`header` on the client token metrics (server `h2` 16 → 15 px, header side padding 18 → 16 px), and the
client toast behaviour for both apps (info hides at 4.2 s, identical repeats fold to `×N`, errors stay until their `×`,
the stack is `aria-live`); the nav strip + compact ☰ menu CSS (#57, unified #60) and the two `.sparkline` rules (#61)
live there too. The entry imports `themes.css` → `ui.css` → `responsive.css` → `style.css` (the LogConsole family brings
its own component-local sheet in through the components), and `style.css` is **page layout only** — since #66 there is
no `button.wide` and no `.card .field` twin, and the surviving same-selector rules are the documented host
margins/gaps (`.sparkline`, `.row-actions button`). Plan [#125](https://github.com/idchrono/id-network/issues/125) added the width scale next to `--w-card`: `--w-field: 560px` caps a stacked form, and the inline-control clamp pair `--w-control-min: 220px` … `--w-control: 340px` bounds inline selects — together with the admin SPA riding the **layout-grid contract** (kit `RowsGrid`/`GridToolbar`/`ModalFooter`, the shared `td.row-actions` track, `--s1…--s6` as the only spacing rhythm, the raw-px rhythm sweep with an empty allow-list in `src/IdNet.Server/Web/ui/src/__tests__/layout-grid-sweep.test.tsx`; the full contract is written once in [desktop-client](../clients/desktop-client.md)). The join-link QR stays a literal white square in both themes
so phones can scan it. The join page imports `themes.css` from its `.tsx` entry (#66 P7), so its
inline sheet keeps layout with **no palette** and follows the OS into light; it uses only the kit atoms it needs
(`CopyButton`, `MonoBlock`, `Text`) and no app stylesheet.

**Honest states (plan [#81](https://github.com/idchrono/id-network/issues/81)).** The SPA is built to say when it is
lying: SSE is still the cache-invalidation freshness source, but while the stream is down the clients table refetches
on its 30 s tick and marks every status cell **stale** until a refetch lands (never "online" on old data); a failing
dashboard/mesh poll keeps the last numbers under a `stale — <reason>` line (`#dash-stale` / `#mesh-stale`); the Logs follow polls the **committed**
filters and shows a dim "tail paused — retrying…" line after two consecutive poll failures (details in
[file-logging](../features/observability/file-logging.md)). Auth copy tells the truth: a `401` with a stored login
session (2FA) reads "session expired — sign in again", with a bare token "token rejected — enter a valid admin
token", a failed `GET /api/auth/status` re-probes on token sign-in and re-renders the gate with the code field, and
the gate hint names the real credential homes (env `IDNET_WEB_TOKEN` or the generated `web-token` file in the data
dir). Destructive/losing actions warn first: the Access page's 2FA section says disabling 2FA signs out every session including
this one, and closing the "device added" card before the device joined asks — the link is the device's only copy.
Inputs survive refreshes: the Backups form re-seeds only while pristine (a dirty form keeps edits until save or an
explicit **discard**), publishing unlocks the upload section again on success, deleting a release disables its
button in flight, and every non-revoked device row offers **regenerate join link** (`POST /api/clients/{id}/join-link`,
[contract](web-api-contract.md#post-apiclientsclientidjoin-link--re-issue-or-replace-a-join-link-81-197-iclientadminrotateclientidentity)):
a never-connected row re-mints silently, a row whose identity was already used (plan
[#197](https://github.com/idchrono/id-network/issues/197)) asks first — the kit `danger` confirm says the current config
stops working immediately, the session drops and the device stays offline until it imports the new link (name and
overlay IP unchanged) — and only the confirmed request carries `{"replace":true}`; the link card that follows repeats the
replacement in a warn line, and when that card's countdown expires it offers no re-issue — its line reads "expired —
regenerate the join link from the device row" and carries no button, because the bodyless re-issue a replaced device
would earn is refused `409` every time (#457). The server's embedded `server` row offers no such action at all.

**From state to action (plan [#82](https://github.com/idchrono/id-network/issues/82)).** Where #81 made the SPA say
what is wrong, #82 puts the next action beside it. A device row the server has **never** seen (`everConnected == false`
since plan #197 — the record never had a registration persist an overlay IP; offline, not revoked) reads **waiting to
join** — a Badge beside the dot instead of the misleading "offline"; the
wording stays honest and never claims the one-time join link still works. The zero-device clients empty state carries
the **+ add device** button itself (the same `AddDeviceCard` modal as the head button — and since plan
[#103](https://github.com/idchrono/id-network/issues/103) the tab's only one, the head button hiding while the empty state
offers it), and #82 had made the traffic
table's zero-device empty state a "**+ add your first device**" CTA onto the device list (Overview) — once plan
[#84](https://github.com/idchrono/id-network/issues/84) moved that table onto Devices itself the CTA became redundant
(it would have pointed at the list right above it), so there the state reads the plain sentence again. The add-device
card is a real `<form>` — **Enter** submits
exactly like OK. An **expired** "device added" card is no longer a dead end: the countdown line points at a
**regenerate join link** button beside *copy*, which runs the same `POST /api/clients/{id}/join-link` as the row
action and replaces the card with the fresh link (keyed on the new token so the countdown restarts) — on the plain
card only; the expired replacement card (#457) carries no button and its line points at the device row's confirmed
replace path. The Backups form
validates interval / keep / directory **inline before the PATCH** (same bounds, operator words — the number inputs'
min/max don't fire outside a `<form>`), a 409 "a backup is already running" from **Create now** keeps the button
disabled (a backup *is* running) until a `running:false` payload lands, and the page intro now **names the restore
command** (`sudo idnet-server restore <archive>.tar.gz` on the host). The
2FA section's (Access page) open setup panel carries its own **Generate new QR** (re-mints through the same setup call without
cancelling out), a failed confirm adds a stale-QR hint under the QR beside the server's verbatim line, and a failed
status GET offers **Retry**. (The Maintenance page's downloads section of that era — its update-source copy row —
was removed with the feature by #461.) And a shared `#/logs?…` link now opens the **Logs** tab at boot, filters
restored — the one override of the Overview landing (see [Dashboard](#dashboard-traffic--host-metrics)).

**Device tools and mesh tiles (plan [#83](https://github.com/idchrono/id-network/issues/83)).** The dashboard now
answers the landing-page question without page switches: a **mesh-summary strip** above the host grid — three stacked
kit `StatTile`s — `#dash-devices` (`N online / M total`, from the SSE-fed client store,
revoked excluded exactly like the Devices filter), `#dash-mesh` (the embedded node's state word `up` / `joining` /
`disabled`, the `reason` while disabled — since plan [#84](https://github.com/idchrono/id-network/issues/84) no
overlay-IP detail line; the mesh card, now on this same tab, states the address once — read from `GET /api/server/mesh` on
MeshAccessCard's exact cadence, mount + every 30 s while the tab is mounted; a failed fetch leaves the tile on `…`;
no SSE event exists for node state, so the tile polls)
and `#dash-uptime` (human uptime — "3 d 4 h" / "4 h 12 m" / "7 m" — the `GET /api/auth/status` `uptimeSeconds`
snapshot advanced against the probe's received time, re-rendered by the tab's 5 s tick; `…` until the first answer).
Summary numbers only — the tiles complement the full cards (host gauges, and Mesh access, which plan #84 moved onto
this same tab), never duplicate them. The
header's `#ver` renders the server's **build stamp** from the same auth-status probe (the kit `AppHeader` `version`
prop), and the SSE-down connection indicator reads **"live data paused — retrying"** — the warn disc stays, the label
now says what is actually paused (pushed events) while the polling feeds keep working. On the **Devices** tab a
toolbar sits above the table: a **search** box (case-insensitive name or overlay-IP fragment, client-side linear
filter; a no-match search says "no devices match the search", distinct from the zero-device state) and an **online
first** toggle (default on — online → waiting to join → offline, a stable sort so creation order survives inside each
group; toggling off restores plain creation order). Row tools: the overlay IP **is** a kit `CopyButton` — plan
[#229](https://github.com/idchrono/id-network/issues/229) made the address itself the copy control (the client's
plan #206 idiom, kit `.copy-plain`: dotted underline, 1500 ms "copied" flip; a device with no address stays a plain
"—"), the relative
"last seen" carries the full timestamp as its `title`, a **traffic** action scrolls onto the per-device traffic table —
#84 moved it from the Dashboard to directly below this device list, so the jump is in-page — and outlines the device's
row (keyed on `nodeIdHex`; the table itself when the device has no traffic row yet), and a
**rename** action opens a kit `Modal` prefilled with the current name — `PATCH /api/clients/{id}` (task 06 of the
plan; [contract](web-api-contract.md#patch-apiclientsclientid--rename--gateway-approval-iclientadminrenameclient--setapprovedgateway-plan-83-213)); a `204`
closes the card, toasts and refreshes the table from the refetched truth, a 4xx surfaces the server's wording in the
sticky toast and keeps the card open. Revoked devices, kept by the API for audit, no longer vanish without a trace:
a collapsed **`revoked (N)`** `<details>` below the table lists name + revoked badge + last-seen (or added) date,
absent entirely when there are none. The list **pages client-side** (#106 — on a phone it was one ~8 500 px column of
cards): the first page is 20 rows, under the table `#clients-page` reads **showing 20 of N** with a **show more**
button that grows it by another page, and the line disappears once nothing is hidden; the slice runs AFTER filter +
sort, so a search narrowing below the page always shows its match. On card widths (`< 840`, the kit's `.wide`
conversion) each card's action buttons sit in a fixed 3-column grid (`#clients td.row-actions`), so every card with
the same action set gets the same height and the buttons keep their slots. The **public join page** helps the visitor too (the public `/downloads/` index it once shared that role with was
removed by #461 — install commands live in [`INSTALL.md`](../../INSTALL.md) and the static GitHub Release scripts under
`install/`, [install and update](../features/client-updates/install-service.md#github-release-install-scripts-and-installmd-spec-386)):
the live join page offers **`INSTALL.md` on GitHub as the not-installed fallback** (`#get-app`, opened in a new tab) —
"Don't have the idnet app on this device yet? Download it". Host-side, the startup banner gained the tunnel line
`(remote access: ssh -L <port>:127.0.0.1:<port> <host>  then open http://127.0.0.1:<port>)` under the `web ui` line while the bind is loopback
(`<host>` is a literal the operator replaces); with a non-loopback bind (the Web UI bind setting, #236) the banner prints the exposure Warn instead, and
`Web/static/favicon.ico` ends the per-page-load silent 404.

**Texts, columns and hierarchy (plan [#84](https://github.com/idchrono/id-network/issues/84)).** The last Server-UX pass
deduped texts and columns and put every fact in one place. **Devices** table re-cut: the columns read name / status /
overlay ip / last seen / version / actions, and the two that earned no column — **exit traffic** and **created** — now
live in an expandable per-row detail line, collapsed by default, toggled by the row's **details** / **hide details**
action (`tr.client-detail`, a full-width cell; local row state, nothing fetched or persisted). The revoke success toast
went past tense (**revoked <name>**). **The per-device traffic table moved off the Dashboard onto Devices** (below the
device list, where the rows read next to the devices they belong to): the tab renders the same store `dashboard` slice,
fires exactly one full `GET /api/dashboard` load per mount while the slice is empty (a `#/logs?…` boot never mounts the
dashboard; a load failure stays silent there — the Dashboard names its poll failures in its own stale line) and hands
the 5 s polling cadence back to the Dashboard whenever the Overview page mounts; its zero-traffic state is the plain sentence
(the old CTA would point at the list right above). The **MeshAccessCard moved the other way, onto the Dashboard**, so
the Overview landing answers "where am I in the mesh" with the full card (its admin URL + copy button), while the
`#dash-mesh` tile keeps only the state word and the disabled reason — the overlay address is stated exactly once, and
the card's own reminder line reads only "full admin on the mesh — sign in with the same token as loopback." (its old internet-exit half is now the dedicated exit line above it, [#334](https://github.com/idchrono/id-network/issues/334)). Tab order is now
frequency-of-use: **Dashboard, Devices, Logs, Security, Downloads, Backups** (`TABS`, both forms; the Downloads tab
and its later Maintenance section were removed by #461). **Backups** saves a partial PATCH: the
body carries **only the fields that differ** from the loaded snapshot (the server's partial body keeps the rest), and
an unchanged form toasts **nothing to save** without a round trip; plan #103 says the full credential-dump warning **once**
— the tab's intro paragraph owns it, the "create now" and "download" tooltips name only their action.
Plan [#92](https://github.com/idchrono/id-network/issues/92) deduped the admin pages further and gave the sha cells
one implementation — the kit **`ShaCell`** (`packages/ui/src/components/ShaCell.tsx`: 16-char mono prefix + `copy the full
sha-256`, the whole 64-char hash reaching the clipboard through kit `copyText` and never rendered as text): the
**Backups** table passes `onCopied` so the page toasts **sha-256 copied** only after the write actually landed (without
`onCopied` the button flips its own label to "copied"; the Downloads table and the public index that also used it are
gone with #461). One word per
concept: **`ui/src/glossary.ts`** pins `ADMIN_TOKEN_TERM` — the gate subtitle + placeholder, the 401 gate copy and the
Security page all name the credential the **admin token**; the file's exception list keeps the server's own masked
`admin code` log/banner wording deliberately out of the sweep ([web-admin-public-exposure](../guides/web-admin-public-exposure.md)),
and the Access page's 2FA state word renders on the kit `Badge`. The
"device added" card dropped its "Its private key is no longer shown in this ui" sentence — the card never shows one.

**Phones and tablets.** The admin SPA imports the shared responsive layer `@idnet/ui/responsive.css` in `index.tsx` right
after `ui.css` (the same kit sheet the client uses, kit since #66 P0; full description in
[desktop-client → Responsive layout](../clients/desktop-client.md#responsive-layout-phones-tablets-touch)):

- **compact (<600 px)**: the `.tab-bar` strip (since #60 one kit `NavBar` renders both forms — `components/NavBar.tsx`
  is a thin wrapper that still exports `TABS`), `<h1>` and the token
  button give way to the same `NavBar`'s compact ☰ form (`menu` + `menuInto` portal into the `<header>`, items = the
  exported `TABS`: **Overview, Logs, Access, Maintenance** (plan [#120](https://github.com/idchrono/id-network/issues/120) folded the seven destinations into four task-oriented pages — Overview = Dashboard + Devices, Access = two-factor, Maintenance = the Server updates card ([#461](https://github.com/idchrono/id-network/issues/461)) then backups then the temporary-files card (#237 S4), Logs unchanged — so every capability stays one click away; the old frequency-of-use order within a page is kept); footer = **change token**) in a sticky header; every table
  (clients, backups) renders as cards — `table.rt` + ARIA roles + `td[data-label]`, emitted by the
  kit `Table`/`Td` family (#66 P4, no app file writes those attributes), icon buttons with
  a `.btn-label`, pinned by `src/__tests__/responsive-conventions.test.tsx`;
  the kit `Modal` becomes a full-screen sheet with a sticky `ModalFooter` action bar (its bodies are kit components now, so
  the old "flatten the inner `.card`" rule is gone with #66 P5); toasts go full width.
- **medium (600–1199 px)**: tables stay tables with tighter padding and scroll inside their `.table-wrap`; `main` is a
  `minmax(0, 1fr)` grid track, so a wide table scrolls in its own box instead of widening the page (log lines no
  longer need that box — they wrap at the console edge since [#230](https://github.com/idchrono/id-network/issues/230)).
  `#clients` is the plan #100 `.rt.wide` case (its `details / traffic / rename / revoke` column clipped at 768 px): cards up
  to <840 px, and 840–1199.98 its actions column pins to the scroller's right edge behind a `var(--shadow)` seam — pinned in
  `src/__tests__/responsive-conventions.test.tsx`, physical check the demo fixture at 601/768/900 px.
- **coarse pointer** (any width): ≥40/44 px tap targets and 16 px form fonts — from the shared layer alone, which since
  plan #92 also covers every `details > summary` (the revoked / older-releases disclosures included) and the plain
  `a[download]` / `a.ghost` anchors (the Backups "download" link); the server's
  id-specific half of that zone (the old `#logs-level` block) was dropped per #66 AC4, the select rendering off
  `ui.css`'s element-level rules.
- **wide (≥1200 px)**: unchanged.

`npm run dev:demo` in `Web/ui` serves the admin SPA from fixtures for layout work (deps install once at the repo
root — `npm ci`, the app is an npm workspace; open `http://localhost:5173/`, token
`demo`; `demo/plugin.ts`, loaded only when `demo/dev.mjs` sets `IDNET_UI_DEMO=1`, so builds and tests never include it;
backup archives answer stub payloads; the #114 downloads-source fixture and its `IDNET_UI_DEMO_PINNED` switch left with
the feature in #461, and `IDNET_UI_DEMO_SERVERUPDATE=current|available|error|unavailable|updating` demos the Server
updates card — [control center](../features/server-web-ui/control-center.md)). #106 added the two fixtures that kept the 2FA section (Access page) and
the join page un-auditable: `/api/security/*` answers the real `SecurityStatus` + TOTP setup/confirm/disable shapes
(the 2FA section walks disabled → pending → enabled → disabled; codes are not checked, setup while enabled mirrors the real
409), and the PUBLIC `GET /join/{token}` (serves the dev join bundle in place of the token URL — the browser keeps
the URL, `join.tsx` reads the token from it and probes `<path>/status`) + `GET /join/{token}/status`
(`{live, reason}` from an in-memory store) work end to end: seeded **`/join/demo-link-live`** (live shell) and
**`/join/demo-link-expired`** (dead-link card), any other token answers `unknown`, and `POST /api/clients` now
returns **201** with the real `…/join/{token}` joinLink format minting a fresh live token.

## Logging

`ServerLog` writes `debug | info | warn | error` lines to a 500-entry ring (the admin Logs tab default view,
`GET /api/logs`) and persists them through the shared `ILogStore` seam into **`<data>/idnet.db`** — a SQLite database
in WAL mode (`SqliteLogStore`, table `logs`; 7-day retention pruned at open and each UTC day rollover; no daily size
cap). The same file also holds `traffic_monthly` and `host_samples` (own store instances per table; see
[Dashboard](#dashboard-traffic--host-metrics)). An open failure there is **never fatal**
([#411](https://github.com/idchrono/id-network/issues/411)): `ServerLog.Initialize` is total — a corrupted
`idnet.db`, root ownership left by a manual `sudo` run, a lock held by a stray process or a full disk while the WAL
is set up leaves the run in the pre-attach posture (no writer, `Store` null, journald + the 500-entry ring only,
which `GET /api/logs` already serves) with exactly one Warn naming the file and the cause, and the run continues;
nothing is repaired or quarantined (the same file holds the two tables above, so the operator decides), and a restart
after the file is fixed re-attaches the store. Info and above still mirror to stdout (journald); debug never leaves
for the journal. Level precedence: `--log-level LEVEL` > env `IDNET_LOG_LEVEL` > `<data>/settings.json` (`"logLevel"`)
> built-in default **`warn`** (the server ships quiet since [#236](https://github.com/idchrono/id-network/issues/236) — debug is opt-in; the client binaries keep `debug` via `AppLog.ClientDefaultLevel`); flag/env are hard overrides for the boot, an invalid value exits 2 before the data dir is
touched. The level is **realtime**: `GET/PUT /api/logs/level` moves the switch without a restart and persists via
`SettingsStore` (source shown in the UI), and `POST /api/logs/clean` + `GET /api/logs/archive` cover on-demand pruning
and gzipped exports. Every diag channel — CoordinationServer telemetry (presence evictions, data-link refusals, the
minute `dropped=` stats), public-address detection, the embedded server node's bootstrap — goes to `ServerLog.Debug`
unconditionally, so it is in the database and the Logs tab but never in the journal. There is no separate verbose switch. Details: [logging](../features/observability/file-logging.md),
level switch procedure: [deploy-run](../guides/deploy-run.md#log-level).

## Dashboard (traffic + host metrics)

Plan sqlite-storage-and-server-dashboard added the admin SPA's **Dashboard** — the host-metrics + mesh-summary + device-traffic slice that plan [#120](https://github.com/idchrono/id-network/issues/120) folds, together with the device list, onto the **Overview** page — which is the **first and default landing
tab** (`TABS[0]`, not persisted; a reload lands here — the one boot-time override is a shared `#/logs?…` link, which
boots the SPA straight on the **Logs** tab with the shared filters restored, plan
[#82](https://github.com/idchrono/id-network/issues/82)) — fed by one endpoint, `GET /api/dashboard`
([contract](web-api-contract.md#get-apidashboard--host-gauges--per-device-monthly-traffic)). Since plan
[#84](https://github.com/idchrono/id-network/issues/84) the endpoint's `traffic` half renders on the **Devices** tab
(below the device list — see the total-row bullet); the Dashboard keeps the mesh-summary strip, the host cards and the
MeshAccessCard:

* **Traffic accounting.** A `TrafficLedger` tap sits in **both relay paths** of `CoordinationServer`
  (`UdpLoopAsync` after `RelayTo`, `DataLinkLoopAsync` same) — allocation-free atomic counters attributing **tx on the
  sender / rx on the receiver for EVERY frame the server relays**, plus an internet-exit subset (`exit_tx`/`exit_rx`)
  attributed exactly like the pre-existing `_exitTraffic` client↔gateway pair accounting (which the ledger never
  replaces — the Devices exit-traffic figure and `GET /api/clients` behave as before; #329 only made that pair's
  counter update atomic, see [Per-client sessions](#per-client-sessions-no-shared-key)). Member/gateway classification mirrors registration and
  departure under the registry gate so it can never diverge.
* **Persistence.** `TrafficPersister` drains the ledger deltas every **60 s** (same cadence as the stats loop) and
  UPSERTs them into `traffic_monthly(node_id, month, tx, rx, exit_tx, exit_rx)` in `<data>/idnet.db`; a final flush
  runs at shutdown; failed writes are restored to the ledger for retry. Month keys are `"yyyy-MM"` computed once per
  tick in **server local time** (raw bookkeeping stays UTC elsewhere). Traffic therefore **survives restarts**; the
  rollup table is never pruned.
* **Host metrics.** `HostMetricsSampler` reads whole-host Linux figures — CPU % from `/proc/stat` deltas, RAM and
  swap from ONE `/proc/meminfo` read per sample (RAM `MemTotal − MemAvailable`; swap used `SwapTotal − SwapFree`, plan
  [#8](https://github.com/idchrono/id-network/issues/8)), load avg from `/proc/loadavg`, disk free/total via `DriveInfo`
  on the data-dir mount. Any unreadable source nulls just that field; off-Linux everything is null and nothing throws.
  Swap specifics: a host with no swap reports `SwapTotal: 0 kB` → total **0** / used **0** (not null); used needs both
  keys and `SwapFree ≤ SwapTotal`, otherwise it is null; a missing or malformed swap key nulls only the swap fields,
  never RAM. `SwapFree` excludes `SwapCached`, so "used" matches `free(1)` and slightly overstates pressure on hosts
  with a large swap cache.
  `HostMetricsReporter` samples every **5 s** into `host_samples` (`ts_utc, cpu_pct, ram_used, ram_total, disk_free,
  disk_total, swap_used, swap_total`; its own cadence, no longer tied to the persister's 60 s heartbeat) and keeps
  **7 days** of raw rows; the retention prune runs at most once per 60 s (the first tick prunes; the throttle is
  stamped on the attempt, so a failing prune warns once per interval).
* **`host_samples` schema upgrades: drop and recreate, never migrate.** On open, `HostSampleStore` probes
  `pragma_table_info('host_samples')`; a table that exists but lacks either swap column (written by an older build) is
  **dropped** (its index goes with it) and recreated with the full schema — there is no `ALTER TABLE` / migration path
  (all migration code went in #5). This is acceptable because the table is a disposable rolling 7-day window, not a
  record of anything durable: the first start after the upgrade only loses host history, so the Dashboard sparklines
  start empty and refill. A fresh DB is created with the full schema directly; a current table is left untouched.
* **The endpoint answer**: `GET /api/dashboard?range=1h|4h|12h[&since=…]` →
  `{ generatedAtUtc, host?, traffic: { currentMonth, previousMonth, rows[] } }` — the newest raw sample drives the
  gauges (incl. `swapUsedBytes` / `swapTotalBytes`); `history[]` is the selected range aggregated into per-minute
  buckets (avg CPU + peak `cpuMaxPct`, avg RAM, avg swap used; `rangeHours`, `bucketSeconds` = 60), and `since=` returns only the buckets from the cursor's minute on. No sample in
  the window → the whole `host` block is omitted, never faked. Rows union node ids seen in either month, missing
  side zeroed; device names resolve at read time from the client records so renames never rewrite history. Counted
  is what the server relays — all client↔client and exit traffic EXCEPT #178 LAN-direct transfers, which cross neither
  the relay nor these counters (restored footnote: "direct peer-to-peer transfers are not visible here"; client-reported
  totals over the control channel were explicitly rejected as out of scope).
* **Dashboard refresh (SPA).** A **1 h / 4 h / 12 h** selector (default 1 h) picks the range. The minute-bucket history
  is cached in the admin store (`dashboardCache.ts`), so it survives tab switches: the first load of a range is a full
  request, later ones are `since=` deltas (re-sending the still-filling minute), a narrower range is sliced locally and
  only widening past the cached range triggers one more full request. The tab polls every **5 s**, only while it is
  mounted and the document is visible (becoming visible fires an immediate delta); one request in flight at a time.
  The **Devices** tab reads the same store slice (plan [#84](https://github.com/idchrono/id-network/issues/84)) and
  fires exactly **one** full load per mount while it is empty — the traffic rows are month totals, so no polling lives
  there; the 5 s cadence belongs to the Dashboard alone.
  Sparklines sit on a time axis over the selected range — minutes the sampler missed show as gaps (a line breaks when
  points are > 2 buckets apart), and since plan [#83](https://github.com/idchrono/id-network/issues/83) a bucket whose
  **value** is missing plots as a hole the same way: the series passes `null` straight through to the kit `Sparkline`,
  which breaks the polyline at it — a missing bucket is a gap, not a cliff to zero (the peak labels keep
  zero-coalescing; only the plotted series changed) — and the CPU label's peak comes from `cpuMaxPct`. The chart is the kit presentational
  `Sparkline` ([#61](https://github.com/idchrono/id-network/issues/61), adopted in
  [#66](https://github.com/idchrono/id-network/issues/66) P3 — the page's hand-rolled `Spark` is gone; its time axis, gap
  break and isolated-point tick are exactly the primitive's) and the host cards are the kit `StatTile` in its `stacked`
  variant (decision 7), the `.dash-card`/`.dash-val` rules retiring with the markup.
* **Swap card (SPA).** The host row's `#dash-swap` card (`<h2>swap</h2>`, plan
  [#8](https://github.com/idchrono/id-network/issues/8)) sits right after `#dash-ram` (memory) and is cloned from it,
  branching on `host.swapTotalBytes`: **> 0** → `used / total` (`fmtBytes` from `@idnet/ui`) plus a time-axis sparkline of
  `history[].swapUsedBytes` labelled `swap used over the last … — peak …`; **0** → a muted `no swap configured` line
  and no sparkline (stating why there is no number, layout stays stable); **null / omitted** (unknown) → `— / —` like
  the other null gauges, also without a sparkline.
* **Traffic table total row (SPA).** The per-device traffic table (`#traffic`) sits on the **Overview** page below the
  device list (plan [#84](https://github.com/idchrono/id-network/issues/84) moved it off the Dashboard, plan
  [#120](https://github.com/idchrono/id-network/issues/120) keeps it and the list together on Overview; the ClientsTable
  **traffic** action now scrolls to it in-page). With **2+ device rows** it gets a
  `<tfoot>` row labelled **`total`** (`tr.dash-total`: bold, heavier top rule; on compact cards the footer is shown as
  one more card with the rule on its top edge). It is summed **client-side** in `DevicesPage.tsx` — exact byte sums
  of tx/rx and exit tx/rx per month (current and previous) over all rows, rendered by the same month cell as the
  device rows (exit sub-line only when an exit counter is non-zero; an all-zero month shows `↑— ↓—`). No API change:
  `GET /api/dashboard` is untouched. With 0 or 1 device the total is omitted.


## Embedded mesh node (`EmbeddedServerNode`)

The server **always** joins its own mesh exactly once, as the mesh's **built-in internet exit** (plan
server-embedded-exit-node; there is no flag or toggle — [#334](https://github.com/idchrono/id-network/issues/334)
deliberately reverted [#189](https://github.com/idchrono/id-network/issues/189)). Plan single-server-mesh-identity
made this node the server's ONLY mesh member by absorbing the earlier self-node. A full
[node-agent](../core/node-agent.md) (`MeshNode`) runs inside the `idnet-server` process with
`MeshNode.Options(AdvertiseGateway: true, FullTunnel: false)`, registers as device **`server`**, holds the overlay
address the admin UI's mesh listener binds, and forwards + NATs full-tunnel members' internet traffic out this host.
The gateway *claim* is advertised on every registration; the *effective* role is **claim && approval**
([#213](https://github.com/idchrono/id-network/issues/213)) — the operator approves the `server` device record in
Devices, and until then the node is a plain member everywhere (directory entry, clients routing, inbound anti-spoof).
Full-tunnel members send their non-mesh traffic to whichever approved gateway they select; with no gateway approved
or up, they drop it per their leak guard (see
[node-agent.md](../core/node-agent.md#multiple-exit-nodes--selection)). External `idnet-client-linux --exit-node`
hosts remain supported exits alongside the built-in one.

- **Gateway claim & approval (#334).** `AdvertiseGateway: true` is unconditional; `FullTunnel: false` stays — the
  node forwards members' packets, it never routes its own host's traffic through the tunnel. The claim makes the
  directory entry readable as a gateway only after approval: `PATCH /api/clients/{id} {"approvedGateway":true}` (the
  Devices row's **approve gateway** action) flips the live entry and every client's routing table without a
  reconnect ([`#213` live flip](web-api-contract.md#patch-apiclientsclientid--rename--gateway-approval-iclientadminrenameclient--setapprovedgateway-plan-83-213)).
  A freshly installed or upgraded server logs the #213 "gateway claim without approval" Warn at registration and
  waits for that approval — the role is never auto-approved, so the next start cannot undo an operator's revoke.
- **Exit NAT (`IDNET`/`IDFWD`, #334).** After the overlay IP is up, the node runs
  [`ExitNode.SetupNat`](../core/node-agent.md#exit-node--full-tunnel): `ip_forward=1` at runtime and idempotent
  `IDNET` (MASQUERADE for `100.64.0.0/10`) / `IDFWD` (FORWARD accept + conntrack return) chains, re-converging on
  every start. Success logs one Info line `[server-node] nat on: forwarding + MASQUERADE for 100.64.0.0/10 enabled`.
  The setup is **process-scoped and never gated on approval** — approval gates discovery/routing, not host plumbing
  — and its failure is **non-fatal**: an Error (`[server-node] nat off: <reason> — egress is broken, the node stays
  up`) is recorded as `ServerNodeState.ExitNat`, the node still registers and turns Up, and `exitNat` on
  [`GET /api/server/mesh`](web-api-contract.md#get-apiservermesh--the-embedded-nodes-status-and-exit-admin) surfaces the
  degradation. On a non-Linux host (the server is Linux-only; the branch exists for tests) the node logs a Warn and
  runs as a plain member with no NAT. Shutdown runs `ExitNode.TeardownNat` once, best-effort and never throwing;
  a crash that leaves the chains re-converges on the next start, and the uninstaller drains them.
- **Forwarding persistence (installer).** `idnet-server install-service` writes its OWN
  `/etc/sysctl.d/90-idnet-server.conf` (`net.ipv4.ip_forward=1`, 0644, idempotent) and applies the runtime value
  best-effort, so forwarding survives a reboot and a service restart. The file is deliberately not the client's
  `/etc/sysctl.d/90-idnet.conf`: the client uninstall removes that one. `uninstall-service` deletes the server
  drop-in, reverts `net.ipv4.ip_forward=0` only when that drop-in existed (its presence is the ownership proof,
  #247), then runs the exit-NAT teardown after `systemctl disable --now`.
- **Identity.** `<data>/server-node-key.json` (mode 0600 atomic write) holds the node's X25519 private key —
  credential material, inside the data dir so backups carry it. The record is ensured through
  `ClientStore.EnsureClient` (first run mints a device record named `server`; an active name-holder forces one
  suffixed self-name `server-<8 hex>` retry, and the winning name is persisted). The loader never overwrites a
  corrupt file; revocation recovery re-runs `EnsureClient` with the persisted keypair (same node id and IP).
  The admin API refuses to revoke this record ([#315](https://github.com/idchrono/id-network/issues/315)):
  `DELETE /api/clients/{clientId}` on it answers `409` "the server's embedded node is not a device — it cannot be
  revoked" before `RevokeClient` runs, the same `IsEmbeddedServerNode` guard as the join-link route
  ([contract](web-api-contract.md#delete-apiclientsclientid--revoke-iclientadminrevokeclient)).
  **#189 renamed the device (`exit-node` → `server`) and key file WITHOUT migration**: an upgraded deployment simply
  ignores a leftover `<data>/exit-node-key.json` (byte-untouched) and registers a fresh identity; the stale
  `exit-node` device record and key file are operator cleanup, not startup work. The optional forwarding drop-in
  from the exit era (`sysctl.d/90-idnet.conf`) is not read by this server — `install-service` owns the server's own
  `90-idnet-server.conf` — and the `IDNET`/`IDFWD` chains a pre-#189 exit left are simply converged by the setup
  above (flush + refill), not treated as debris the built-in exit must step around.
- **Transport.** **tcp data-link over loopback** (`DataTransport.Tcp`) — its frames ride the link to
  our own server, which relays them like every other member's; no UDP presence on loopback. No new ports: tunneled DNS
  is just ordinary traffic (client-side [DNS egress](../features/system-dns/client-dns-modes.md)). TUN name pattern `idnetE%d` (distinct from a same-host client's `idnet%d`).
- **Mesh listener.** Once registered, a second Kestrel host binds the SAME admin surface to the node's overlay
  IP (`WebServer.StartMeshListener`; the primary host keeps its own bind, and a wildcard primary bind covers this
  endpoint instead of opening a second socket) — any peer can open the admin UI at
  **`http://<server-ip>:8787`** ([mesh-access](../guides/mesh-access.md)); every bind / rebind / stop raises
  `WebServer.MeshListenerChanged` (before #461 that re-announced the mesh downloads root — [retired](#public-update-source-retired-461)).
  An overlay-IP reassignment rebinds it (see
  IP reassignment below); status via [`GET /api/server/mesh`](web-api-contract.md#get-apiservermesh--the-embedded-nodes-status-and-exit-admin).
- **Host shape + exit NAT.** `ServerNodeIface` (`src/IdNet.Server/Net/ServerNodeIface.cs`) applies the address +
  overlay-subnet route only — never a default route or DNS (`FullTunnel: false`). The forwarding half lives one step
  later: the exit NAT above installs `IDNET`/`IDFWD` and the runtime `ip_forward` value; nothing here writes
  persistence (the installer's drop-in does). Both are skipped entirely under a TUN override, so tests never touch
  host routing or iptables.
- **No DNS.** The node serves no DNS — the mesh's names are resolved client-side (each client answers `*.idnet`
  from its own directory view; plan dns-two-mode-unification removed the server-side resolver, the `Dns`
  capability bit and every `DnsPolicy` push). The exit role adds no DNS service either: foreign lookups ride the
  tunnel as ordinary traffic.
- **Session.** The node dials the server over loopback with the **same** Noise IK handshake as every client (its own
  record, the server public key); there is no plain mode. Its frames ride its own session's link keys, so the relay
  opens a member's frame with the member's session and re-seals it for the node's (pinned by a test: a UDP client
  reaches the embedded node on its data-link through the session relay).
- **IP reassignment.** The node watches `MeshNode.OverlayIp` (the client Engine's discipline): a (re)registration
  that assigns a new address re-applies the host shape and re-registers, so the directory stays truthful, and
  raises `OverlayIpChanged` so the web mesh listener rebinds to the new address too
  (best-effort — a failed rebind logs and the primary admin UI is unaffected). Restart re-registration gets the previous
  overlay IP back (lease persistence seeds the allocator).
- **Status.** Read-only via [`GET /api/server/mesh`](web-api-contract.md#get-apiservermesh--the-embedded-nodes-status-and-exit-admin)
  — the merged single-node view (`state`: up/starting/disabled, `overlayIp` while up, `port` while the mesh listener
  is bound, `reason` when disabled, `gateway` = up AND the record approved, `exitNat: {ok, reason?}` once the NAT step
  ran). No control surface exists here; the Devices table's gateway approval is the runtime control of the role.
- **Never fatal.** Every failure path (no `/dev/net/tun`, refused join, registration timeout) logs a
  `[server-node]` reason and leaves coordination running. A refused join or a silent server is not
  terminal since [#433](https://github.com/idchrono/id-network/issues/433): the node retries the join
  on the client supervisor's backoff ladder (`MeshNode.ReconnectBackoff` — 1 s doubling to 30 s) until
  it succeeds or the server stops, every attempt a fresh `MeshNode` on the same TUN. Between attempts
  the status surface reads disabled carrying the LAST failure's reason (no new fields on
  `GET /api/server/mesh`), `Startup` has already settled, and a late success binds the mesh listener
  through the same `OverlayIpChanged` rebind hook a reassignment rides. The missing-tun failure stays
  terminal — no registration attempt is ever made.
- **Revocation consequence.** Revoking the `server` device record evicts the live session and the mesh loses mesh
  admin from inside the network — the UI's mesh listener has no overlay IP to
  bind — until the record is re-added (recovery re-uses the persisted keypair — same node id and IP). The server's
  own admin UI keeps working throughout. Revoking only the **gateway approval** is the narrower control: the node
  keeps its record, overlay address and mesh listener, and only the exit role goes inert.
- **Trust — the built-in exit (#334).** With the `server` record approved the server is a decryption point again:
  traffic a full-tunnel member sends to the exit opens at this host and leaves through its interface, exactly like an
  external gateway. It still holds no peer session keys, so ordinary member-to-member traffic stays end-to-end; only
  what a member sends to the exit is readable here. An operator who wants coordination-only revokes the gateway
  approval in Devices — the role goes inert immediately while forwarding/NAT stays installed
  ([security-and-limitations.md](../core/security-and-limitations.md#exit-traffic-trust-the-built-in-exit-and-external-exit-nodes)).

## Registry

In-memory, guarded by `_gate`:

```csharp
Dictionary<string /*nodeIdHex*/, Member> _members;
class Member { string NodeIdHex, PubKeyHex, OverlayIp; TcpClient? ControlConn; IPEndPoint? ObservedUdp;
               byte[]? DataToken /*fresh per registration*/; DataLink? DataLink /*bound tcp data-link*/;
               bool GatewayClaimed /*verbatim registration claim*/, ApprovedGateway /*record half, #213*/;
               bool IsGateway => GatewayClaimed && ApprovedGateway; /*the effective role everything reads*/ }
uint _nextIp;   // monotonic counter into 100.64.0.0/16
```

`ObservedUdp` is each member's public UDP endpoint as seen by the server (from `WhoAmI`, or from the source of any frame it relays — only frames that open under the member's CURRENT session count). It is where relayed frames for that member are forwarded (unless a data-link is bound) and what the dashboard shows; peers never learn it — the directory carries no addresses. `RecordObserved` only updates the field: nothing is re-broadcast. Observation happens strictly **after authentication** (#212): `UdpLoopAsync` reports a remote source only once its datagram has opened under a live session and passed the src-id anti-spoof gate — garbage, probes and any traffic from an unregistered host are never observed at all, and an attacker who knows node ids can no longer shove a member's relay target around with unauthenticated packets from spoofed sources. The field never feeds the server's own public address: client traffic is not an address source ([#315](https://github.com/idchrono/id-network/issues/315), see [Public address](#settings-persisted-by-the-web-ui-settingsjson-236)). Because it is *observed*, it follows a restarted member's new port on its first `WhoAmI` or relayed frame — and it only works if the server's reply to that source reaches the member: a node whose traffic is source-rewritten in a way that does not route back (e.g. an asymmetric port-forward in front of its host) gets a useless entry, and relay to it fails until it connects through a symmetric path. The field moves only on datagrams sealed under the member's own session keys, so knowing a node id is not enough to redirect it (see [security-and-limitations.md](../core/security-and-limitations.md#relay-target-is-bound-to-the-session)).

## Overlay IP allocation

Sequential from a counter, **seeded from persisted assignments** at startup:
```csharp
// On construction: seed _nextIp past any existing lease so new clients never collide
foreach (var (_, ip) in assignedIps?.Invoke() ?? [])
    if (TryParseOverlay(ip, out var n) && n > _nextIp) _nextIp = n;

uint n = ++_nextIp;                       // first assignment → 100.64.0.1
return $"100.64.{(n >> 8) & 0xFF}.{n & 0xFF}";
```
A re-registering member (same `nodeIdHex`) keeps its previously assigned IP (`AddMemberLocked` only runs for new ids). Freed IPs are **not** recycled in this MVP — the counter is monotonic.

### Static IP lease persistence

The assigned IP is written back through `_persistAssignedIp(nodeIdHex, ip)` (wired to `ClientStore.SetAssignedIp`) so the assignment survives restarts and long disconnections — but only when it actually **changed**, after the member is bound, and **outside the registry lock** (#432). `AddMemberLocked` reports through its `out bool persist` whether the new member's address differs from the record's persisted one; `OnRegister` carries that out of the `lock (_gate)` bind hold and invokes the write once the hold is released — synchronously for this registration, so a stalled disk delays only this join's m2, never the relay or any other join (every relayed frame, device-list read and registration takes `_gate`; pre-#432 the write ran inside the hold on EVERY new member, even a reconnect reusing its persisted address, and a failing write escaped mid-bind leaving a half-registered member — shown in snapshots until the presence reaper evicted it). A reconnect reusing its address writes nothing, and `SetAssignedIp` is itself a no-op when the stored address already equals `ip`, so the whole `clients.json` is never rewritten for a join that changed nothing. A failed write is caught and logged as ONE throttled Warn — key `persist|assigned-ip`, `registration: node=<id8> overlay IP <ip> not persisted (<exception>: <message>) — kept in memory, retried at the next join` — while the registration proceeds: the address stays leased in memory, the member keeps its bound connection, and the next join retries the write. `ClientStore.PersistCount` (internal test seam) counts completed `clients.json` writes and proves the no-op. At startup, `assignedIps` (wired to `ClientStore.GetAssignedIps`) seeds the allocator past existing leases. The persistence lives in `<data>/clients.json` alongside the client records.

## Registration flow

1. `HandleControlAsync` reads the connection's first `[4-byte len][body]` (1..65535 bytes, bounded by the 30 s first-frame timeout — `no first frame within 30s — closing`). A body that opens as a sealed `data-link` hello under some active session's link key becomes a [data-link](#tcp-data-links); anything else must be the session handshake's **m1** (`ControlSession.Accept` with the server key). An m1 that does not authenticate (wrong server key, garbage, plain JSON) → Info `handshake failed (…) — closing silently`.
2. `OnRegister` checks, in order: the m1 payload is a `Register` whose `NodeIdHex` / `PubKeyHex` name the proven key; `Network` = `default`; a record exists for fingerprint(key) (`clientLookup`, wired from `ClientStore.FindByNodeId`), is **not revoked** and stores that pubkey; the m1's TAI64N passes the future-skew bound — not more than `Tai64N.MaxFutureSkew` = 5 min ahead of the server clock (#212, checked FIRST so a far-future stamp can never reach the floor) — and is newer than the last accepted for that node — or an **unseen** stamp strictly inside its 5-minute past window (#269), an admitted in-window stamp never rewinding the floor; any stamp already accepted for that node is a replay (#313) (`_lastHandshakeTs`: one `Tai64NReplayFloor` per node — the floor plus up to 64 accepted in-window stamps — in memory, checked and advanced under `_gate`, shared with rekey). A pre-auth m1 whose payload is not a decodable `register` (including one whose `"t"` is not the first property) is refused silently as `m1 payload is not a register frame`. Any failure ⇒ `incoming.Abort()`: the socket closes **without a byte written**, the server logs Info `tcp: <remote> node=<id8> refused silently — <reason>` (`unknown client key — add it via the web ui`, `client revoked (c-…)`, `key mismatch for client c-…`, `handshake timestamp too far in the future (client clock more than 5 min ahead)`, `replayed or stale handshake …`, `single-network server — network '…' is not hosted`, `register names another identity than the handshake key`) and raises `RegistrationRefused`. No refusal message exists (`rejected` / `RegisterRejected` are deleted).
3. Create-or-reuse the `Member`, bind its live `ControlConn`, close any older live connection of that node and retire its session (its UDP/link keys stop opening immediately).
4. Derive the session keys and install the member's UDP/link session **before** m2 goes out (a `WhoAmI` sent the instant the client reads m2 must open), then answer **m2** carrying `Registered{AssignedIp, Peers[], …, DataToken}` — a snapshot of everyone *except* the newcomer, plus a fresh 32-byte data-link token (hex) that replaces the previous registration's (see [TCP data-links](#tcp-data-links)). The member's send gate is held from inside the lock until m2 is written, so broadcasts queue behind it. **Gate discipline (#329):** every `SendGate` hold acquires *inside* the `try`, records the hold in a local flag, and the `finally` releases **only** a gate that flag says this call actually took — so a cancelled or faulting acquisition surfaces as itself and can never leave the `finally` releasing a gate it never held (a stray `Release` on a free gate throws `SemaphoreFullException`; releasing a gate another sender holds admits a second writer into the same length-prefixed control stream). That shape covers registration (when the in-lock `Wait(0)` finds the gate busy, the `WaitAsync` moves inside the try around the m2 write), `OnRekeyAsync` (the `rekey-ok` write + tcp send-key switch) and `SendOnGateAsync` (the replies and pongs that would otherwise interleave frames). Normal-path ordering is unchanged.
   **Gateway role = claim && approval (#213, migration (a)):** the registration's `gateway: true` claim is stored verbatim on the member (`GatewayClaimed`), but the effective role — what `PeerEntry.Gateway`, the traffic accounting, the directory and the `exit` badge show — additionally requires the device record's **`ApprovedGateway`** flag, captured in the same validation lock as the record check. An unapproved claim logs one Warn (`gateway claim without approval — role stays plain member until approved in the web ui`) and otherwise registers as a plain member; m2 echoes the verdict as `Registered.GatewayApproved` (only when the registration claimed: true = effective, false = awaiting approval; absent = no claim — an old client ignores it, an old server never sends it).
5. Broadcast `PeerJoined` to all other members so their directories stay fresh.

Afterwards the control loop reads sealed frames from the session (a bad tag / seq gap closes the connection) and answers `rekey-init` (`OnRekeyAsync`): the m1 must authenticate, prove the session's own key, belong to the member's current session and carry a stamp that first passes the future-skew bound (#212 — a stamp more than 5 min ahead is refused `rekey refused — rekey timestamp too far in the future (client clock more than 5 min ahead); closing` **without installing or storing anything**, so the replay floor stays unpoisoned and the next honest rekey succeeds; the connection itself still closes, as every refused rekey does) and is then newer than the last accepted one — or an unseen stamp strictly inside its 5-minute past window (#269), never rewinding the floor; an already-accepted stamp is a replay and is refused (#313, same replay table); it then installs the new UDP/link receive keys (the old ones open for `RekeyGrace` = 10 s), arms the new tcp receive key, writes `rekey-ok` and switches the tcp send key in one gate hold, and switches the UDP/link send keys when the client's first frame under the new tcp key arrives. A refused rekey is logged (`rekey refused — …; closing`) and closes the connection ([PROTOCOL.md](../core/PROTOCOL.md#rekey-rekey-init--rekey-ok)).

On TCP disconnect (`HandleControlAsync` finally), the member is removed, its session closed and `PeerLeft` is broadcast. **Revoke** (web UI) marks the record revoked, evicts the live session the same way (`EvictMember`), and makes the next handshake hit step 2's revoked branch — dropped silently; the client shows "the server did not accept the connection — the device may be revoked, or the config is outdated / the server key changed; import a new config".

**Gateway approval flips live** (#213): `ClientStore.ClientGatewayApprovalChanged` (fired by the store after the record persists) is wired in `Program.cs` exactly like `ClientRevoked` to `CoordinationServer.UpdateGatewayApproval(nodeIdHex, approved)` — it flips the live member's approval half, mirrors the role into the traffic ledger and re-broadcasts the member's directory entry (`PeerJoined`) + `GatewayPresenceChanged`, so approve/de-approve takes effect on a running session without a reconnect (no-op `false` when the member is not live).

## Backups (data-dir snapshot, web-UI managed)

`idnet-server` wires a **`BackupService`** (`src/IdNet.Server/Backup/BackupService.cs`) over the data dir. A backup is a
single **tar.gz snapshot** of the whole credential-bearing data dir — the **server static key** (`server-key.json`:
restoring it keeps every issued config working), `networks.json`, `clients.json`, the embedded server node's key file
(`server-node-key.json`; a pre-#189 `exit-node-key.json`, if still on disk, rides the snapshot too — harmless), and the `backups.json`
manifest — **minus the backup directory itself** (so a snapshot never nests its predecessors), **minus the
root-level `security.json`**: the base32 TOTP secret must not ride in downloadable archives (plan
admin-public-exposure-hardening task 02), so restoring any archive brings the web admin up with **2FA OFF** —
re-enroll via the Access page (2FA) or clear state with `--web-totp-reset` — **minus the root-level `tls/` directory**
(leftover keys from the removed built-in TLS feature — the ACME account key and issued certificate never ride a
downloadable archive, so a restored archive never re-imports stale private keys) — **minus the root-level
`bundle-extract/` directory** (the single-file host's payload extract cache under `DOTNET_BUNDLE_EXTRACT_BASE_DIR` —
regenerable, never a credential, [#248](https://github.com/idchrono/id-network/issues/248)) — and **minus the live SQLite store
`idnet.db`, `idnet.db-wal`, `idnet.db-shm`** (plan sqlite-storage-and-server-dashboard): a hot WAL database cannot be
archived consistently, and logs/traffic-metrics are not credential material, so restoring comes up with **empty logs
and empty traffic/host history** (the current month's counters restart accumulating from zero). It is a **full credential
dump**: restoring it is restoring the entire server's identity, so the download is Bearer-gated and served
`no-store`. The tar is written by the dependency-free **`TarGz`** writer (`src/IdNet.Server/Backup/TarGz.cs`, ustar
records, deterministic member order, no external `tar` binary).

The **web UI is the only control surface** (there is no CLI backup command): configure (enabled / interval in
hours 1–8760 / retention 1–100 / optional target dir — the target dir must follow the [directory rules](#directory-rules-315)), **Create now**, and download/delete archives. The form
validates those bounds **inline before the PATCH** (whole numbers in range, directory empty or absolute — the number
inputs' min/max don't fire outside a `<form>`, so out-of-range values used to reach the service and come back as its
developer-toned 400; plan [#82](https://github.com/idchrono/id-network/issues/82)). Since plan
[#84](https://github.com/idchrono/id-network/issues/84) the PATCH carries **only the fields that differ** from the
loaded snapshot (the server's partial body keeps the omitted ones — this page's `diffSettings()` is the named pattern), and an
unchanged form toasts **nothing to save** without a round trip. Endpoints
(`GET/PATCH /api/backups[/config]`, `POST /api/backups`, `GET/DELETE /api/backups/{fileName}`) — see
[web-api-contract.md](web-api-contract.md). Behavior:

- Settings persist to `<data>/backups.json` before the response; a scheduler loop creates a snapshot every
  `IntervalHours` while enabled (re-reading the config every 60 s while disabled) and prunes to the newest `Keep`.
- The **manifest** (`backups.json`) rows carry `fileName` / `createdAtUtc` / `sizeBytes` / `sha256` and are
  **reconciled against the directory on load** — an archive deleted out-of-band drops out of the list, and an
  archive that exists but is not indexed (a restore of an older manifest) is **adopted** with its real size and a
  streamed SHA-256, the UTC stamp read from its name, and counted by retention (#412). A manifest that cannot be
  read is **quarantined** to `backups.json.corrupt` (the `SettingsStore` pattern — best effort, overwriting a stale
  `.corrupt`), the service runs on **defaults** with the archives re-indexed and one Warn naming the quarantine —
  it never takes the server down — and an out-of-range `intervalHours`/`keep` resets to its default with one Warn
  each instead of the old load-time `InvalidDataException` (#412); the load-time rewrite is best effort too.
  Archives are newest-first in the listing.
- **Directory availability (#412).** The default `<data>/backups` is always available and still created on demand;
  a **configured** directory is available only when it exists AND carries the `.idnet-backup-dir` marker — written
  when the directory is saved, and at load (upgrade rule) for a pre-marker directory that already holds an indexed
  archive or whose index is empty. The service **never creates a configured directory implicitly** (a missing
  directory would otherwise be created on the root filesystem when the backup disk is the one that is not
  mounted): `DirectoryProblem` returns the operator text (`<dir> does not exist — …` / `<dir> is missing the
  .idnet-backup-dir marker — the <n> indexed archive(s) are not adopted from it: check the disk is mounted and
  writable, or save the directory again to adopt the dir`), `List()` offers nothing while
  it is set — the kept index survives untouched (an unmounted disk's archives drop out of nothing and list again
  once the disk is back; their downloads would only 404 in the meantime) — and a run
  is refused **before any archive or `.part` is written** with `BackupDirectoryRejectedException`
  (`backup dir unavailable: <problem>` — the 409 text of `POST /api/backups`, carried by the scheduler's Warn +
  #278 backoff unchanged). Saving the directory is the one path that creates it (a dir that cannot be created is a
  plain 400) and adopts the archives already inside; the archives left behind in the previous directory stay where
  they are, named by one Info line. The startup banner, the download route and the `backup-part` temp-files source
  read the side-effect-free `EffectiveDirectoryPath` — none of them creates the directory.
- A write in progress goes to `<name>.part` (never looks like a finished archive) and is renamed into place on
  success; `running` in the config response is true while a snapshot is in flight (the UI keeps its button off —
  and since plan #82 a 409 "a backup is already running" from **Create now** keeps it off too, cleared only by the
  next `running:false` payload; any other failure re-enables the button).
- **Temporary-file reclamation (#237 S4 — wired):** that crashed-write `<name>.part` and the data dir's abandoned atomic-write `*.tmp` siblings are the debris classes [#237](https://github.com/idchrono/id-network/issues/237) reclaims through `GET /api/temp` / `POST /api/temp/clean` ([contract](web-api-contract.md)): `Maintenance/TempFilesService(dataDir, backups)` composes the two sources with their owners' declarations (`backup-part` via `BackupService`, `data-tmp` with a 5-minute stale floor; the release-staging and downloads-dir `*.tmp` classes left with the downloads catalog in #461) over the shared `IdNet.Core.Maintenance.TempFiles` scanner, and the Maintenance page's **Temporary files** card (kit `TempFilesPanel`, loaded on open and after a clean, never polled) shows and cleans the inventory. The scanner already shipped client-side: the Diagnostics → Storage inventory, delete-on-install and the 1 h `idnet-update-*` start sweep, alongside the manual update's two-step Download → Install ([client self-update](../features/client-updates/client-self-update.md)).
- The `Completed` event (result + optional error) drives the web UI's SSE toast; the UI refetches
  `GET /api/backups` after.

**Restore is a host-side operation, not a server API**: copy the archive to the host and run
`sudo idnet-server restore <archive>.tar.gz` — stop the unit, **safety-copy** the data dir to
`/var/lib/idnet.pre-restore-<stamp>`, extract the archive into it, fix ownership (the service user from the installed
unit), start. Since #444 the start is verified, not best effort: the unit goes through the installer's shared health
check (`ServiceHealth` — active, then still `active/running` with the same `MainPID`/`NRestarts` across a 5 s settle
window), and a unit that does not stay running fails the restore with exit 1 and stderr naming the safety copy and a
`journalctl -u <unit>` hint, instead of reporting success over a down service. Restoring an *older*
backup is supported (it is just a newer copy of an older state). Since plan #82 the Backups page intro names the
command (`sudo idnet-server restore <archive>.tar.gz` with the effect spelled out) — the UI still
does not restore, it just stops leaving the operator guessing where restoring happens. See
[deploy-run.md](../guides/deploy-run.md).


## UDP loop: whoami + relay

```csharp
if (FindUdpSession(datagram, remote) is not (sender, env)) { dropped++; continue; } // no live session opens it: silent
if (env.SrcId != sender.NodeId) { dropped++; continue; }                              // anti-spoof
switch (env.Type) {
  case WhoAmI:   RecordObserved(sender, remote); reply sender.Tx.Seal(WhoAmIResp(EncodeEndpoint(remote))); break;
  default:       // any peer-directed frame → record sender, then re-seal for dstId
                 if (dstId.Length == 16) { RecordObserved(sender, remote); RelayTo(dstId, Wire.Encode(env)); }
}
```

**Session lookup** (`FindUdpSession`): the session last seen at this source endpoint first (`_udpByEndpoint`, one AEAD open); on a miss a trial over the **active** sessions only (`_activeUdp`, newest first), and a hit re-points the endpoint. A replay fails the session's 64-entry window exactly like a wrong key fails the tag — no reply either way. Each member's `UdpSession` holds its UDP plane (`udp-s2c` send / `udp-c2s` receive) and link plane (`link-*`), both rekeyable `DatagramPlane`s; it is installed at registration and closed on control EOF, re-registration, presence reap, eviction / revoke and shutdown (with any data-link bound to it). `RecordObserved` moves `ObservedUdp` only for the node's CURRENT session.

`RelayTo` looks up `FindByNodeId(dstId)` and hands the re-encoded envelope to `Deliver(target, envelope)`, which seals it under the **target's** session (its next seq): link keys onto the target's [data-link](#tcp-data-links) when one is bound (non-blocking enqueue), else udp keys to `target.ObservedUdp`. If the destination has no live session or neither transport, the frame is dropped and counted (`dropped=`; handshake retries and keepalives re-send once the destination's first `WhoAmI` arrives). Because relay also reveals the sender's address, `RecordObserved` runs on every relayed frame too. The minute heartbeat `udp: rx=… relayed=… dropped=…, members=…` (`UdpRelayedCount` for tests) grows for every client↔client frame. On Windows the UDP socket disables `SIO_UDP_CONNRESET`, so relaying to a closed client port (a client restarted before its next `WhoAmI`) cannot end the UDP loop with a `WSAECONNRESET` on the next receive.

### Per-client sessions (no shared key)
Every member — the embedded server node included — is sealed under its own session keys; there is no plain mode, no first-byte sniff and no shared box (the former network-PSK "stealth" layer was removed by [#17](https://github.com/idchrono/id-network/issues/17)). Traffic accounting (`AccountExitTraffic`, the ledger `Tap`) still counts the sender's datagram length as received. It runs on both relay paths, and since [#329](https://github.com/idchrono/id-network/issues/329) its `_exitTraffic` read-modify-write (`GetOrAdd` of one exit-counter pair, then the re-write) runs under its own `_exitTrafficGate`: the UDP loop and a member's data-link loop relaying toward the **same** exit key can no longer interleave it and silently lose counts. Readers stay lock-free, and attribution and totals are unchanged for non-racing traffic. Cost: one extra AEAD seal per relayed frame, plus up to N opens for a datagram from an unknown endpoint (see [security-and-limitations.md](../core/security-and-limitations.md#residual-risks-of-the-session-layer)). Startup logs `server key : <hex> (minted now|loaded — server-key.json; …)` and `sessions   : every client, its own embedded node included, runs a Noise IK handshake; control, UDP and data-link are sealed under its own session keys`.

## TCP data-links

Plan tcp-data-transport: a node running the **tcp** transport carries all its data-plane frames over a second TCP connection to the control port instead of UDP; the server relays them exactly like UDP datagrams. Wire format and refusal rules: [PROTOCOL.md](../core/PROTOCOL.md#tcp-data-link-optional-data-plane-transport); client side: [node-agent.md](../core/node-agent.md#data-plane-transport-udp--tcp-data-link).

- **Capability.** `OnRegister` mints `Member.DataToken` (32 random bytes) on every registration and sends it lowercase-hex in `Registered.DataToken`. The token is a required field of `Registered`; a node on the tcp transport always gets one.
- **Accept** (`TryOpenDataLinkHello` + `AcceptDataLinkAsync`). A `DataLinkHello` is honoured only as the FIRST frame of a connection (inside a control session → close). The server trial-opens that frame under the `link-c2s` key of every active session, newest first — only when it is at most `DataLinkFraming.MaxOpening` = 4096 bytes (`OpenOpening` refuses a longer body before any decrypt, #313); only a hello that opens counts. It then requires the session to still be the member's current one, the hello's node id to be that member and the token to match the current registration's (`CryptographicOperations.FixedTimeEquals`); anything else → diag `data-link: … refused — …` and close (no reply). Success → `DataLinkAccepted` sealed under the session's `link-s2c` key (`DataLinkFraming.SealOpening`), then the connection leaves the control loop.
- **Bind** (`DataLinkLoopAsync`). The link replaces (and closes) any previous link of that member and clears `ObservedUdp` (relay to a tcp member always goes over its link; nothing is re-broadcast). The member's `DataLink` object owns a bounded `Channel` (1024 frames, `DropOldest`, and since [#213](https://github.com/idchrono/id-network/issues/213) additionally byte-capped at **8 MiB** per link — a queued-frame ledger drops oldest frames until the queue is back under budget, bounding the stalled-consumer memory a 64 KiB-frame flood could pin) and a single writer task (`DataLinkFraming.WriteAsync` on the raw socket) — enqueue never blocks, so a stalled consumer only loses its OWN oldest frames and never stalls relay to other members.
- **Read loop.** Raw `DataLinkFraming.ReadAsync` frames; each refreshes the member's liveness stamps (`Touch` — the monotonic `LastSeenTs` and the display-only `LastSeenUtc`, #433); opened under the bound session's link key only (no trial — a UDP-keyed or foreign frame is dropped); a `srcId` other than the bound node → dropped (anti-spoof); `WhoAmI` ignored; everything else → `RelayTo` + `AccountExitTraffic` (+ the additive `TrafficLedger.Tap` byte counter — see [Dashboard](#dashboard-traffic--host-metrics)), i.e. the UDP default branch incl. the same-network check. EOF / protocol error / reset → unbind (only if still the current link).
- **Teardown.** `RemoveMember` (leave, presence reap, revoke/eviction), the end of the session the link is bound to (re-registration) and `DisposeAsync` close the member's link.
- **Visibility.** The per-minute stats diag gains `data-link: rx=… relayed=… dropped=…` (dropped also counts queue overflow); `MemberSnapshot.Transport` and the web API's `DeviceStatus.Transport` read `tcp` while a link is bound, else `udp` — the admin UI shows a `tcp` badge ([web-api-contract.md](web-api-contract.md#get-apiclients--configured-clients-iclientadmingetclients--live-presence)).
- **Load.** Every tcp node's traffic, exit traffic included, transits the server, with one extra TCP connection per tcp node — size VPS bandwidth/CPU accordingly ([deploy-run.md](../guides/deploy-run.md#tcp-data-plane-transport)).

## Concurrency & robustness notes
- Registry mutations take `_gate`; broadcasts (`SafeSendAsync`) swallow per-peer send failures (a vanished peer is cleaned up by its own read loop).
- The server holds no peer session keys — relayed bytes between members are opaque ciphertext. Its embedded node holds its OWN identity and opens nothing beyond its own traffic — except, with the gateway approval in place, the exit traffic a full-tunnel member sends it, which it decrypts and NATs as the mesh's built-in exit (#334; external `--exit-node` hosts do the same on their own hosts, see [security-and-limitations.md](../core/security-and-limitations.md#exit-traffic-trust-the-built-in-exit-and-external-exit-nodes)).
- **Single instance; the member directory is in-memory**: the server key (`server-key.json`) and client records
  persist across restarts (and are covered by [backups](#backups-data-dir-snapshot-web-ui-managed)),
  but the live member directory, sessions, the handshake replay table, observed endpoints and leases do not — a
  restart forces all nodes to re-register with a fresh handshake (see the replay-after-restart residual risk in
  [security-and-limitations.md](../core/security-and-limitations.md#residual-risks-of-the-session-layer)).

## Presence notifications (`PresenceChanged`)

The server raises `event Action<MeshPresence>` on genuine membership transitions: `Joined=true` when a member is **first admitted** (not on reconnects), `false` when its control connection drops (`RemoveMember`). A `MeshPresence(NodeIdHex, Name, OverlayIp, Joined)` carries the member's **device name** as `Name`. `idnet-server` subscribes and prints `[mesh] + <name> joined (<ip>)` / `[mesh] - <name> left`, falling back to a short node id when no name is known. This is separate from directory/endpoint broadcasts: `RecordObserved` rebroadcasts `PeerJoined` purely to propagate addresses, which does **not** fire this event — so each join is announced exactly once.

## Device naming & the initial roster

A member's display name is its **device name** — the `name` from its web-UI config (sent in `Register.Hostname`) — stored on the server's `Member` and carried in every directory entry (`PeerEntry.Hostname`). It becomes the DNS label `<name>.default.idnet` (normalized, collisions suffixed with a short node id). When a node registers, the `Registered.Peers` snapshot lists all already-connected members (with names + overlay IPs), so a joining client can show the full current roster. A **rename** (`PATCH /api/clients/{id}`, plan [#83](https://github.com/idchrono/id-network/issues/83)) changes only the persisted record's `Name` — the UI label and the DNS label the *next* registration projects — never the wire identity: the live session and the name the device currently answers under stay until it rejoins (see [web-api-contract](web-api-contract.md#patch-apiclientsclientid--rename--gateway-approval-iclientadminrenameclient--setapprovedgateway-plan-83-213)).

