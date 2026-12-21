---
type: Reference
title: Web management API contract
description: 'REST/SSE JSON shapes of the server web UI: client CRUD, join links, backups, release downloads + the public update source + the public /downloads/* routes, log queries, the dashboard feed, embedded server-node status (incl. the built-in exit''s gateway/exitNat), and auth/TOTP sessions.'
tags: [api, web-ui, rest, sse]
status: stable

generated: { by: agent/qwen4-35b-a3b, at: 2026-12-21T15:21:00+05:00 }
sources:
  - id: spec-388
    resource: https://github.com/idchrono/id-network/issues/388
    title: 'Rename the Android APK artifact to idnet-client-android.apk — the PUT artifact whitelist carries the new name under the unchanged android manifest key; already-published version dirs are honoured as published'
  - id: spec-380
    resource: https://github.com/idchrono/id-network/issues/380
    title: 'OpenWrt client (idnet-client-openwrt) — the artifact whitelist gains idnet-client-openwrt-arm64/-x64 under the additive openwrt-arm64/openwrt-x64 manifest keys; GET /downloads/install-openwrt.sh joins the public bootstraps'
  - id: spec-387
    resource: https://github.com/idchrono/id-network/issues/387
    title: 'Drop the OpenWrt x64 release artifact — publish arm64 only (the stage whitelist loses idnet-client-openwrt-x64 — the old name is now unknown → 400 before any disk touch)'
  - id: spec-334
    resource: https://github.com/idchrono/id-network/issues/334
    title: 'Server: restore the always-on embedded exit node — GET /api/server/mesh gains gateway (up && approved) and exitNat {ok, reason?} additively; gateway on GET /api/clients can now be the embedded `server` row once approved'
  - id: spec-321
    resource: https://github.com/idchrono/id-network/issues/321
    title: 'Whole-project review 2026-11-25: minor findings sweep — item 16: the admin SPA reopens a CLOSED /api/events stream after a backoff step and one authenticated probe'
  - id: spec-315
    resource: https://github.com/idchrono/id-network/issues/315
    title: 'Server safety — GET /api/server/address sources pin | http | none (no address from client traffic); public /downloads/{version}/{file} serves only catalog-listed artifacts; backup/downloads/data directory rules (PATCH /api/backups/config 400, POST /api/backups 409, PUT /api/downloads/config 400); DELETE /api/clients/{id} refuses the embedded server node (409)'
  - id: directory-overlap
    resource: src/IdNet.Server/Maintenance/DirectoryOverlap.cs
    title: DirectoryOverlap — the #315 directory rules between the data, downloads and backup dirs (CheckBackupDir / CheckDownloadsDir / Describe)
  - id: spec-314
    resource: https://github.com/idchrono/id-network/issues/314
    title: 'Close the web-admin 2FA gaps: pre-2FA sessions, TOTP brute force and replay, unbounded login body'
  - id: spec-279
    resource: https://github.com/idchrono/id-network/issues/279
    title: 'Baseline security headers — every response of both embedded web servers (server surface incl. the mesh host and the client web UI) carries X-Frame-Options: DENY, X-Content-Type-Options: nosniff, Referrer-Policy: same-origin; deliberately no CSP (single-file SPA bundles), edge hardening stays the reverse proxy'
  - id: spec-248
    resource: https://github.com/idchrono/id-network/issues/248
    title: 'Backups archive the whole bundle-extract tree — the data-dir archive now also excludes the root-level <data>/bundle-extract/ payload cache; the documented exclusion list names it'
  - id: spec-252
    resource: https://github.com/idchrono/id-network/issues/252
    title: "Remove the built-in Let's Encrypt subsystem — the tls card, its routes and the SSE tls event are gone; a backup archive still excludes the leftover <data>/tls/ keys"
  - id: spec-237
    resource: https://github.com/idchrono/id-network/issues/237
    title: 'Temporary files — GET /api/temp + POST /api/temp/clean wired by the #237 S4 slice (shared IdNet.Core.Maintenance.TempFiles scanner, identical to the client area shipped by S3; junk-only clean over the staging/backup-part/tmp debris classes)'
  - id: temp-endpoints
    resource: src/IdNet.Server/Web/TempEndpoints.cs
    title: "GET /api/temp + POST /api/temp/clean over TempFilesService (src/IdNet.Server/Maintenance/TempFilesService.cs) — 401 unauthorized, 503 temporary-files inventory is not wired on this server; WebOptions.Temp"
  - id: client-temp-area
    resource: src/IdNet.Client.Core/Web/Api/TempApi.cs
    title: the live client-side twin of the /api/temp area (identical wire shape, spec #237 S3)
  - id: spec-236
    resource: https://github.com/idchrono/id-network/issues/236
    title: "Server CLI slim-down — the /api/settings/bind|trust-proxy|public-ip + /api/downloads/config area (#236): bind/trust-proxy/public-ip/downloads moved from flags/env to Web UI settings in settings.json; GET /api/downloads gains undeleted[]; DELETE accepts staging-only versions; live enable/dir switch on DownloadsRuntime"
  - id: settings-endpoints
    resource: src/IdNet.Server/Web/SettingsEndpoints.cs
    title: "GET/PUT /api/settings/bind|trust-proxy|public-ip — shape follows LogsLevelEndpoint (value + source token env|settings|default, 400 bad '<field>' — … wording, bind PUT answers 204); 503 without a wired SettingsStore"
  - id: downloads-runtime
    resource: src/IdNet.Server/Web/DownloadsState.cs
    title: "DownloadsRuntime + DownloadsState.Migrate — the LIVE enable/dir holder behind GET/PUT /api/downloads/config and the per-request reads of GET /api/downloads, /api/downloads/source and the public /downloads routes (spec #236 task 02)"
  - id: spec-234
    resource: https://github.com/idchrono/id-network/issues/234
    title: 'Downloads page: downloadable server binary + one-command server install — the artifact whitelist gains idnet-server-linux-x64/-arm64 under the new server-linux-x64/-arm64 platform keys'
  - id: spec-229
    resource: https://github.com/idchrono/id-network/issues/229
    title: "Server web UI: devices table — click the overlay IP to copy it (drop the separate copy button)"
  - id: spec-220
    resource: https://github.com/idchrono/id-network/issues/220
    title: 'Join/config fetch: reject plain-http URLs to non-private addresses (TLS-or-LAN transport guard)'
  - id: issue-212-handshake-hardening
    resource: https://github.com/idchrono/id-network/issues/212
    title: "Coordination and handshake hardening: observe only authenticated sources, bound TAI64N skew, mesh handshake input discipline"
  - id: spec-156
    resource: https://github.com/idchrono/id-network/issues/156
    title: "Web UI: replace every on/off checkbox with the Storybook ui/Switch toggle"
  - id: plan-132-per-platform-retention
    resource: https://github.com/idchrono/id-network/issues/132
    title: "Client updates: one latest artifact per platform; POST /api/downloads/publish gains the stale-stamp and nothing-changed 409s; retained entries in the merged manifest trimmed to files surviving on disk"
  - id: plan-103-dedupe-server-ui-copy
    resource: https://github.com/idchrono/id-network/issues/103
    title: "Server web UI dedupe: proxy intro without Basic-auth/mesh-IP fragments, one devices-tab CTA per state, Backups tooltips action-only, downloads dir named once"
  - id: plan-server-ux-dedupe-round2
    resource: https://github.com/idchrono/id-network/issues/92
    title: "Web UI audit fixes (UI-side only): Proxy tab prints each endpoint twice (status line + connection string) and the password-reset sentence once on #proxy-pw-hint"
  - id: plan-server-ux-dedupe-glossary
    resource: https://github.com/idchrono/id-network/issues/84
    title: "Server UX 4/4: dedupe texts and columns, one glossary, honest hierarchy (UI-side only — no wire-shape changes: devices table re-cut + row detail, traffic table on Devices, Backups diff PATCH body, Proxy overlay-first line, tab order, ADMIN_TOKEN_TERM glossary)"
  - id: plan-server-ux-mesh-tiles
    resource: https://github.com/idchrono/id-network/issues/83
    title: "Server UX 3/4: add what's missing — mesh tiles on the dashboard, device table tools, public page helpers (auth-status version/uptime, PATCH rename, downloads staging + startup prune, device tools + rename modal, dashboard mesh-summary strip, public page chips/fallback, favicon, SSH banner)"
  - id: plan-server-ux-actions
    resource: https://github.com/idchrono/id-network/issues/82
    title: "Server UX 2/4: from state to action — the admin SPA carries the next action on every state (waiting-to-join badge, expired-card regenerate, inline pre-validation, Security dead ends, copyable downloads link)"
  - id: plan-server-ux-silent-state-traps
    resource: https://github.com/idchrono/id-network/issues/81
    title: "Server UX 1/4: eliminate silent-state traps (token dead-end, join-link burn, stale data, follow filters, form wipes)"
  - id: spec-197-join-link-replacement
    resource: https://github.com/idchrono/id-network/issues/197
    title: "Server web UI: regenerate the join link of an already-connected device — replace its identity, warn that the previous config stops working"
  - id: join-links
    resource: src/IdNet.Core/Coordination/JoinLinks.cs
    title: JoinLinkStore — Status non-consuming why-dead probe (expired / already used / replaced / unknown via a RAM why-dead ledger, 24 h retention, cap 4096), ReissueFor burn-and-remint for the same config, ReplaceFor burn-and-mint for a rotated config, Redeem the only consuming path
  - id: client-store
    resource: src/IdNet.Core/Coordination/ClientStore.cs
    title: ClientStore.RotateClientIdentity — fresh node keypair in place (same clientId/name/created/assignedIp), allowed for a joined client when the caller confirmed the replacement, refused on revoked; raises ClientIdentityRotated once; ClientRecord/ClientStatus EverConnected; ClientStore.RenameClient — persisted-name rewrite, same label/uniqueness rules as CreateClient (plan #83)
  - id: plan-client-update-sources
    resource: https://github.com/idchrono/id-network/issues/38
    title: "Client update sources: persisted per-client source list, connected server auto-added, the selected source as the only origin of new versions (desktop + Android)"
  - id: downloads-source-api
    resource: src/IdNet.Server/Web/DownloadsEndpoints.cs
    title: GET/PUT /api/downloads/source — the public update source (publicUrl / effectiveBaseUrl / pinned; 400 for a loopback host); GET /api/downloads also answers the additive `staging` inventory (plan #83)
  - id: release-publisher
    resource: src/IdNet.Server/Web/ReleasePublisher.cs
    title: ReleasePublisher — staging kernel; EnumerateStaging (the .staging-* leftover inventory behind `staging`) + the >24 h stale-staging prune at construction (plan #83 item 7)
  - id: plan-downloads-on-web-port
    resource: https://github.com/idchrono/id-network/issues/40
    title: Client updates 404 behind Nginx Proxy Manager
  - id: public-downloads-endpoints
    resource: src/IdNet.Server/Web/PublicDownloadsEndpoints.cs
    title: Public /downloads/* routes on the web host (unauthenticated, outside the session gate)
  - id: plan-off-mesh-updates
    resource: https://github.com/idchrono/id-network/issues/28
    title: "Client updates without a mesh session"
  - id: plan-per-client-keys
    resource: https://github.com/idchrono/id-network/issues/17
    title: "Per-client keys: replace the network pre-shared key with Noise IK client↔server sessions (import-only profiles)"
  - id: client-config
    resource: src/IdNet.Core/Coordination/ClientConfig.cs
    title: ClientConfig — nodeKeyHex + serverPubHex (required, 32-byte hex), no network secret
  - id: plan-join-link-origin
    resource: https://github.com/idchrono/id-network/issues/13
    title: 'Server web: build the join-link URL from the request origin so it works behind Nginx Proxy Manager'
  - id: clients-endpoints
    resource: src/IdNet.Server/Web/ClientsEndpoints.cs
    title: POST /api/clients — joinLink = {request-scheme}://{request-host}/join/{token}; config `server` = auto-detected WAN address; POST /api/clients/{clientId}/join-link — re-issue, or replace a joined identity with {"replace":true} (#81, #197), exit-node guard; GET /api/clients carries everConnected; PATCH /api/clients/{clientId} — rename (plan #83)
  - id: spec-213-api
    resource: https://github.com/idchrono/id-network/issues/213
    title: "PATCH /api/clients/{clientId} {approvedGateway} + GET row fields approvedGateway/gatewayClaimed; effective gateway = claim && approval (#213)"
  - id: plan-dashboard-swap
    resource: https://github.com/idchrono/id-network/issues/8
    title: 'Server Dashboard: "swap" host card modelled on "memory" (depends on #6)'
  - id: plan-dashboard-ranges
    resource: https://github.com/idchrono/id-network/issues/6
    title: 'Server Dashboard: 5 s host sampling, 1/4/12 h ranges with per-minute buckets, incremental visibility-gated refresh'
  - id: plan-remove-compat
    resource: https://github.com/idchrono/id-network/issues/5
    title: Remove all backward-compatibility and migration code
  - id: mesh-status-endpoint
    resource: src/IdNet.Server/Web/MeshStatusEndpoint.cs
    title: GET /api/server/mesh (merged single-node shape; #334 adds gateway = up && ServerNodeGatewayApproved and exitNat {ok, reason?} from ServerNodeState)
  - id: webserver
    resource: src/IdNet.Server/Web/WebServer.cs
    title: WebServer.MeshPortSnapshot — the mesh listener's bound port; the forwarded-headers trust check atop MapRoutes (ProxyTrustState since #236 — live per-request snapshot, boot list from env IDNET_WEB_TRUST_PROXY / settings.json trustProxy); DashboardEndpoint mapped after MeshStatusEndpoint
  - id: logs-endpoint
    resource: src/IdNet.Server/Web/LogsEndpoints.cs
    title: GET /api/logs — SQLite store (<data>/idnet.db) + live ring query ({entries,truncated[,nextCursor]}, facet params qnot/re/ci/levels + sort/limit/cursor paging); GET /api/logs/download streaming attachment (~64 MiB cap); GET/PUT /api/logs/level; POST /api/logs/clean; GET /api/logs/archive (.log.gz)
  - id: dashboard-endpoint
    resource: src/IdNet.Server/Web/DashboardEndpoint.cs
    title: GET /api/dashboard?range=1h|4h|12h&since= — {generatedAtUtc, host?{gauges from HostSampleStore.Latest, rangeHours, bucketSeconds, history = minute Buckets}, traffic{currentMonth, previousMonth, rows[]}}; names at read time; months = server-local yyyy-MM
  - id: auth-endpoints
    resource: src/IdNet.Server/Web/AuthEndpoints.cs
    title: Central session gate + /api/auth/status|login + /api/security/* (plan server-web-2fa-totp); /api/auth/status also answers version + uptimeSeconds (plan #83)
  - id: security-service
    resource: src/IdNet.Server/SecurityService.cs
    title: TOTP secret lifecycle, RAM-only session store (30-min sliding TTL), atomic per-source login lockout (TryBeginLogin/EndLogin), TOTP replay guard + server-wide code budget (TryAcceptLoginCode, #314)
  - id: totp
    resource: src/IdNet.Core/Security/Totp.cs
    title: Totp.Verify / TryVerify — ±1-step window, constant-time scan; TryVerify reports the matched step (#314)
  - id: proxy-trust
    resource: src/IdNet.Server/Web/ProxyTrust.cs
    title: ProxyTrust IP-or-CIDR trust list + ProxyTrustState live snapshot (plan admin-public-exposure-hardening task 04; the flag was removed in #236 — sources are env IDNET_WEB_TRUST_PROXY hard-override / settings.json trustProxy via PUT /api/settings/trust-proxy)
  - id: backup-service
    resource: src/IdNet.Server/Backup/BackupService.cs
    title: data-dir tar.gz minus root-level security.json (task 02); ClientsEndpoints/BackupsEndpoints/ProxyEndpoints body → defined 400s (task 03)
  - id: issue-192-server-web-host
    resource: https://github.com/idchrono/id-network/issues/192
    title: 'Server web UI: opt-in bind address with deploy and firewall support (superseded by #236 — the bind is a Web UI setting persisted in settings.json webHost, applied on restart)'
---

# Web management API — contract (T0)

**Status: implemented** (`--web-port`) and **pinned**. This file is the wire shape of the web UI ↔
server interface; the C# side of the same contract lives in
[`src/IdNet.Core/Coordination/Registry.cs`](../../src/IdNet.Core/Coordination/Registry.cs) (`INetworkRegistry`,
`IClientAdmin`, `IDeviceDirectory`). **Change both together or not at all** — parallel tracks build against these
shapes and mock them with `InMemoryNetworkRegistry`.

Serialization: System.Text.Json, camelCase property names, null properties omitted. The records in Registry.cs are the
DTOs — endpoints serialize them directly, no extra wrapper types.

## Auth & transport

- **Baseline security headers (#279):** every response on both embedded web servers — the whole server web surface
  (API, SPA, public join/downloads, the mesh host) and the client web UI — carries `X-Frame-Options: DENY`,
  `X-Content-Type-Options: nosniff` and `Referrer-Policy: same-origin`, set by one shared `IdNet.Core.Web.SecurityHeaders`
  trio in each server's outermost middleware; deliberately **no CSP** — both SPAs ship as single-file bundles with inline
  scripts (an honest policy would need `unsafe-inline`), so further hardening stays the reverse proxy's job.

- Plain HTTP (no TLS), bound to **127.0.0.1** by default — the bind address is a **Web UI setting** (since
  [#236](https://github.com/idchrono/id-network/issues/236) the old flag/env moved to the `webHost` key in
  `<data>/settings.json`, edited via [GET/PUT /api/settings/bind](#get--put-apisettingsbind--admin-bind-address-236)):
  it moves the primary bind to an explicit IP or `0.0.0.0`, is read at **startup only** (a Kestrel listener cannot
  rebind — the card answers `restartRequired`), and costs one startup Warn since the traffic stays plain HTTP —
  and, once the embedded server node is registered, also binds the **node's overlay IP** (reachable by mesh members
  over the overlay; a wildcard primary bind covers that endpoint instead of opening a second listener). The token — and
  2FA, when enabled — still guards every `/api/*` route.
- **Behind a reverse proxy** (trust list in [GET/PUT /api/settings/trust-proxy](#get--put-apisettingstrust-proxy--forwarded-headers-trust-list-236)
  or the env `IDNET_WEB_TRUST_PROXY` hard-override; plan admin-public-exposure-hardening task 04, made live by #236):
  `X-Forwarded-For` / `X-Forwarded-Proto` are honored ONLY
  from TCP peers on that list — ASP.NET's implicit known-proxy defaults are cleared, so entries outside it have their forwarded headers dropped entirely. Then login lockout keys on the real client address (an IPv6 client on its `/64`) and join links use the
  forwarded scheme on the proxy's public host (`https://<domain>/join/…`). Unset ⇒ forwarded headers are never trusted (direct-connect behavior unchanged). The check reads a per-request snapshot, so a settings write is
  effective on the very next request without a restart.
  Setup guide: [web-admin-public-exposure](../guides/web-admin-public-exposure.md).
- With two-factor authentication **off** (the default), every request must send `Authorization: Bearer <admin-token>`
  when a token is configured (the admin code resolves env `IDNET_WEB_TOKEN` > the 0600 `<data>/web-token` file > generated — argv is never a token source, #211/#236). Missing/bad token → `401`. **SSE exception:** `EventSource` cannot
  set headers, so `GET /api/events` also accepts `?token=<admin-token>` (checked in constant time); the Bearer header
  still works there too.
- With two-factor authentication **on** (`totpRequired: true` from the public `GET /api/auth/status` — see
  [Auth & two-factor](#auth--two-factor-plan-server-web-2fa-totp)), a central session gate runs *before routing* on
  both hosts (loopback and mesh): every `/api/…` route except the exempt pair `GET /api/auth/status` +
  `POST /api/auth/login` demands a live **session** credential obtained from login — sent as `Authorization: Bearer
  <session>` or, for SSE, `?session=<session>`. The raw admin token alone then answers `401` everywhere but login
  (also via `?token=`; the gate reads only the Bearer parameter and `?session=`). Any future route added under `/api/`
  inherits enforcement with no per-endpoint work.
- The gate runs on the request that **opens** a route. One response is not request-scoped: `GET /api/events` keeps its
  stream open indefinitely, so the session credential it authenticated with is captured at open and **revalidated on
  every keepalive tick** (spec [#278](https://github.com/idchrono/id-network/issues/278)) — a session revoked by
  `POST /api/security/totp/disable` or lost to TTL expiry ends its stream within one keepalive interval instead of
  streaming to a revoked operator forever. A bare-token stream (2FA off) carries no session and revalidates nothing;
  the per-request gate above stays the whole story for every other route. See
  [`GET /api/events`](#get-apievents--presence-stream-sse) for the interval and the exact shape.
- **Join endpoints are public**: `GET /join/{token}`, `GET /join/{token}/status` and `GET /join/{token}/config` take
  **no** Bearer token — the token in the URL is the credential (single-use, 10-min TTL). Bearer is not accepted on
  them. They stay public regardless of the 2FA state (they never match the gated `/api/` prefix), as does the static
  UI catch-all.
- **Public downloads are public** (issue #40): `GET /downloads/` (index page),
  `GET /downloads/manifest.json` and `GET /downloads/{version}/{file}` are mapped on both hosts (loopback and mesh) and
  take **no** credential in either 2FA state — they never match the gated `/api/` prefix. Read-only, served from
  `<dl-dir>`; a traversal or an unknown version/file → `404`, never `500`. An artifact is served only when the
  catalog lists that exact `(version, file)` pair ([#315](https://github.com/idchrono/id-network/issues/315)):
  `.staging-<version>/` uploads, any other subfolder of `<dl-dir>` and an unlisted file in a published version folder
  answer `404` even though the file exists. While downloads are off the routes stay
  mapped and answer `404` (the live toggle of #236 — enabling is a per-request gate flip, not a re-map).
  Details: [downloads endpoint](../features/client-updates/downloads-endpoint.md).
- Errors are always JSON: `{ "error": "<human-readable message>" }` with the status code carrying the class.

## Endpoints

### Auth & two-factor (plan server-web-2fa-totp)

One security service (`SecurityService`; state persisted in `<data>/security.json`, created 0600, atomic tmp+move
rewrite) owns the TOTP secret lifecycle, the in-memory session store, the per-source login lockout, the TOTP replay
guard and the server-wide code budget (the last three RAM-only, [#314](https://github.com/idchrono/id-network/issues/314)). The two auth routes
are the only `/api/` paths the central session gate exempts; the four `/api/security/*` routes sit behind it like
every other API path (with 2FA off they take the bare admin token — exactly what the enable flow needs to run before
there are any sessions). Login and the four security routes answer `503` "the security service is not wired on this
server" when no service is constructed (test-only — the shipped server always wires it); status simply reports
`totpRequired: false`. Neither secret, code nor session token ever appears in a log line or an error body.

#### GET /api/auth/status — second factor required? + server build stamp (public)

`200 { "totpRequired": <bool>, "version": "<build stamp>", "uptimeSeconds": <int> }` — `totpRequired` is true once TOTP
has been confirmed enabled. Since plan #83 the answer also carries **`version`** — `AppVersion.Current`, the same
`YYYY.MM.DD.HHMMSS` stamp clients verify version parity against, rendered by the SPA header's `#ver` — and
**`uptimeSeconds`** — whole seconds since the server process started (`Environment.TickCount64 / 1000`, monotonic,
never negative; the dashboard's uptime tile advances it against the response's arrival time). Both ride the login-gate
probe the SPA already fires at boot (one answer: gate flag + header version + tile); older pre-#83 servers simply
omit the two fields and the SPA renders without them. Public by design: the SPA's login gate queries it before any
credential exists, so the shape is secret-free by construction (a build stamp and an uptime say nothing an
unauthenticated visitor could use).

#### POST /api/auth/login — obtain a session `{ token, code }`

The **only** place the raw admin token travels when 2FA is on. `code` may be absent while 2FA is off (token alone logs
in; sessions stay inert until the gate goes up, and confirming 2FA drops every one of them — #314). Success → `200`:

```json
{ "session": "<base64url of 32 CSPRNG bytes>", "expiresAt": "2026-10-29T15:34:00Z" }
```

Every subsequent request authenticates with that session (`Authorization: Bearer` / SSE `?session=`); the SPA persists
the *session*, never the admin token, and re-shows the login gate on expiry (a `401` bounces to the gate everywhere).
Since plan #81 the bounce names the honest reason, composed client-side from what the browser holds (every unauthorized
request answers one uniform `401`, so only the client knows which credential failed): a stored **session** — or any
server whose `totpRequired` answered true — reads "session expired — sign in again", a bare admin token reads "token
rejected — enter a valid admin token" (the term is pinned — plan #84's `ui/src/glossary.ts` exports `ADMIN_TOKEN_TERM`
= "admin token", feeding this copy, the gate subtitle/placeholder and the Security page; server log lines keep their
own masked "admin code" wording, deliberately out of the UI sweep). A failed `GET /api/auth/status` at boot means UNKNOWN, not false: a `401` on the
token-probe path then **re-probes** auth status before naming a rejection, and if 2FA is on the gate re-renders **with**
the code field asking for token + code (the two exported copy constants `TOKEN_REJECTED_COPY` / `SESSION_EXPIRED_COPY`
are shared with the Downloads/Logs tabs' raw-fetch bounces).

Failure semantics are deliberately indistinguishable: wrong-token and wrong-code answers run both checks, cost the same
uniform 1 s delay, and carry the same body `401 { "error": "invalid credentials" }` (a malformed JSON body or a
missing/uninferable Content-Type reads as bad credentials — counted toward lockout like any failure, never a raw 500;
plan admin-public-exposure-hardening task 03). The body is capped at **4 KiB** (#314): the per-request
`MaxRequestBodySize` is lowered before the read, so a larger body — streamed, or advertised by `Content-Length`, which is
refused without reading it — answers the same uniform `401` and counts as a failed login. A request aborted mid-handler
counts as a failure too.

**Per-source lockout** (atomic since #314). Admission runs before the body is read: a source that is locked, or whose
failures inside the 60 s window **plus its logins still in flight** already reach 5, is answered `429` ("too many failed
logins from this address — wait before trying again") without reading or comparing anything — so a burst of concurrent
requests gets at most 5 evaluated. 5 failures within 60 s from one source lock it for 60 s (one `[security]` Warn per
lockout); any successful login clears its history. The source key is the peer address after trusted-proxy rewriting:
IPv4 as is (IPv4-mapped IPv6 collapsed to it), **IPv6 grouped by its `/64`** (`2001:db8:0:1::/64`), because one
subscriber usually holds a whole /64 — neighbours sharing a prefix share its bucket.

**Server-wide code budget** (#314). With 2FA on, 10 logins with the **correct** token but a wrong or replayed code within
a sliding 15 min suspend every code check for 15 min: each login during the suspension — even with the correct token and
code — answers the uniform `401`, and exactly one `[security]` Warn names the likely token compromise ("… the admin
token is likely compromised: rotate it (<data>/web-token or IDNET_WEB_TOKEN) and restart"; no secret, code or token is
logged). A wrong token never counts, so anonymous floods cannot lock the operator out; only a token holder can spend
the budget, which caps a leaked token at about 960 guesses a day.

**Replay guard** (#314, RFC 6238 §5.2). The server remembers the newest TOTP step a login used (disable must present a
newer one and resets it, as confirm does); a login whose code belongs to that step or an older one is rejected like a
wrong code (with the correct token it spends a budget unit), so an observed code cannot be reused within its ±1-step
(~90 s) acceptance window — the next step's code works. A wrong-token login never marks a step used, so guessing cannot burn the operator's live code. The confirm code
is the exception: it is not marked used, so it logs in once more right after enabling. The used step is RAM-only — a
restart forgets it, leaving a replay window only if the server restarts within ~90 s of a sniffed code.

The **session** itself: 30-min **sliding** TTL — every validated request extends it, 30 idle minutes are fatal; RAM-only
(only its SHA-256 hash is stored), capped at 1000 concurrent sessions (at cap the soonest-expiring one is evicted);
dropped by server restart, by confirming 2FA (#314: a session minted on the token alone while 2FA was off must not
outlive the gate going up) and by disabling it — all deliberate.

#### POST /api/security/totp/setup — mint a pending secret

`200 { "secretBase32": "…", "otpauthUri": "otpauth://totp/…" }` — render the URI as a QR in the 2FA section (Access page). Nothing
is enabled or persisted yet; walking away costs nothing (a re-setup replaces an unconfirmed pending secret; a restart
discards it). Already-enabled → `409` ("disable it before enrolling a new secret" — never a silent swap). Since plan
#82 the Security tab's **open** setup panel carries its own **Generate new QR** button: re-minting is exactly this
call, so a stale/failed scan regenerates in place — no cancel back to Enable first.

#### POST /api/security/totp/confirm `{ code }`

Validates the authenticator's current code ONCE against the pending secret; success promotes it, flips enabled and
writes security.json — this instant is when 2FA turns on for subsequent logins. Since #314 it also **drops every
session** (one minted on the bare token while 2FA was off would otherwise survive the gate going up) and resets the
replay guard; the confirm code's step is not marked used, so the operator's first login right after enabling may
reuse it once (the confirm request already carries the admin token, so replaying its code gives an observer nothing
new). Response `200 { "enabled": true }`.
Wrong/absent code → `400` with no state change (retry within the window stays possible; the message names clock drift).
On a failed confirm with the setup panel open, the Security tab adds a warn line **under the QR** (plan #82): codes
from an older QR or a re-paired app never match this secret — press **Generate new QR** and scan again before typing
a code (the likelier cause with a fresh panel; the server's own line still shows verbatim).

#### GET /api/security/status

`200 { "enabled": <bool>, "hasPendingSetup": <bool> }` — what the Security tab renders (on? setup awaiting confirm?).
A failed GET used to leave the tab at a bare error line with no way back; since plan #82 the error is joined by a
**Retry** button that re-runs the mount load.

#### POST /api/security/totp/disable `{ code }`

Requires a **currently-valid** code (proves the operator still holds the device) from a step newer than any a login
already used (#314 replay guard: re-sending the code that signed this session in → `400`, the next step's code works;
outside the code budget — the caller already holds a session), then clears flag + secret from RAM and file and drops every session — including the caller's, so the next API call bounces to the login gate. Response
`200 { "enabled": false }`; wrong/absent code → `400`, nothing changes. Since plan #81 the Security tab states the
consequence **before** the button is pressed (`#security-disable-warning`: "disabling two-factor authentication signs
out every session, including this one"), so the gate bounce is expected, not a surprise.

Recovery without an authenticator: host access + `--web-totp-reset` erases the stored state before startup (one log
line, idempotent) — there are **no backup codes by design**. TOTP over plain HTTP defends a stolen static token but
NOT an on-path attacker sniffing a live login ([security model](../core/security-and-limitations.md#web-management-ui)).

### The networks area — REMOVED (single-network server)

The server hosts exactly one network (`default`, `100.64.0.0/16`); there is nothing to manage. The former routes are
gone and answer as follows: `GET/POST/PATCH/DELETE /api/networks*` → `404` (no route) or `405` (method not allowed on
a colliding pattern), and `INetworkAdmin` no longer exists in [Registry.cs](../../src/IdNet.Core/Coordination/Registry.cs).
Network naming survives only on the wire (`Register.Network`, `ClientConfig.Network`) — pinned to `default`; a
registration naming any other network is refused with `single-network server — re-import a config from the server web ui`.

### POST /api/clients — add device (IClientAdmin.CreateClient)

Clients are created ONLY through the web UI (plan SPLIT T6) — the old `POST …/invite` endpoint and the CLI
`gen-config` are removed.

Request `{ "name": "office-phone" }` — the only field. Every client is sealed under its own session (plan #17), so there
is no sealing switch; a stray `stealth` key is ignored like any unknown property.
`name` must satisfy `NetworkInfo.IsSafeLabel` — it becomes the
device's DNS label and is unique among ACTIVE clients; invalid → `400`, duplicate → `409`. A missing or malformed
JSON body (absent/uninferable Content-Type included) reads as an empty name → that same `400`, never a raw 500
(plan admin-public-exposure-hardening task 03).
There is **no `serverHost` field** (plan auto-server-address): the address the device dials is the server's own
auto-detected WAN address (`GET /api/server/address` below), with the request's `Host` header only as a last resort; a
stray `serverHost` key is ignored. (Clients carry no resolver settings either (plan server-controlled-dns) — a stray
`dns` key is ignored like any unknown property. There is no network field — every client belongs to the single `default` network.)

Response `201 application/json` — a **one-time join link**, not the config (the private key never reaches the admin
UI or the clipboard anymore):

```json
{
  "client": { "clientId": "c-9f2b7c", "name": "office-phone", "networkId": "default" },
  "joinLink": "https://admin.example.com/join/AbC…",
  "joinExpiresAtUtc": "2026-09-21T03:41:00Z"
}
```

The link is built server-side from the **request origin** — `{request-scheme}://{request-host}/join/{token}`, i.e. the
origin the admin UI was opened on (`Host` as sent, port included only when the browser sent one), so it works wherever
the admin's browser reached the server (plan #13). With the proxy trusted (trust-proxy setting), the scheme follows `X-Forwarded-Proto`,
giving `https://<domain>/join/<token>`; from an untrusted peer the scheme stays the raw `http` while the host still
follows `Host`. The WAN address and the web listen port are **not** in the link — only the config's `server` field
still uses the auto-detected WAN address (request `Host` as last resort), because that is what the tunnel dials. Minted configs carry **no** update origin: the `downloadsUrl` stamp of plan #28 was removed by plan #38 (an older config that still has the key imports fine — the unknown key is ignored); clients learn the server's downloads root from its announcement instead, which is the [public update source](#get--put-apidownloadssource--public-update-source). Since [#210](https://github.com/idchrono/id-network/issues/210) the minted config DOES carry one update fact — the optional trailing field `updateSignPublicHex` (64 lowercase hex, the server's update-signing public key stamped at redemption; omitted while the server has no key — downloads off): the client's PIN, imported onto the profile and refreshed by every registration that carries the key again (rotation). The import echo of the client web UI (`Profile` objects, e.g. `POST /api/config`) gained the same additive field (golden `import-config-ok.json` regenerated).
The UI shows it
with a QR code and a live expiry countdown; the card is a real `<form>` — **Enter** in the name field submits exactly
like OK (plan #82). The config itself (a ready [ClientConfig](../../src/IdNet.Core/Coordination/ClientConfig.cs)
carrying the client's **server-generated X25519 private node key** `nodeKeyHex`, the **server's public key**
`serverPubHex` (64 hex chars — the static key the client's session handshake authenticates; `ClientConfig.Parse`
rejects a missing or malformed one), `clientId`, `network`, `name`, `server`/ports — no shared secret, no `stealth`, no `downloadsUrl`
field) now leaves the server only through
`GET /join/{token}/config` below — **the link is a bearer credential: never log it, never cache it in proxies.**
The server stores a record (node key fingerprint: `nodeIdHex` + `pubKeyHex`, no secrets) in clients.json; the client
later proves that key in its Noise IK handshake to the server key, and every byte it exchanges with the server is
sealed under its own session keys, so a leaked config compromises exactly that device and can be revoked (below).
Over plain HTTP an on-path attacker can read the config or swap its `serverPubHex` — serve the join link through TLS
([web-admin-public-exposure](../guides/web-admin-public-exposure.md)).

The token is 16 random bytes (base64url, 22 chars), **single-use** (atomic redemption), **valid 10 minutes**
(injectable; not persisted — a server restart drops all pending links), capped at 1000 pending, and revoked clients
are rejected at redemption. An expired/used link is gone — the recovery path is the re-issue endpoint below (never
re-add — the taken name 409s). Since plan #82 the expired **"device added"** card carries that recovery itself: the
dead hint reads "expired — regenerate the join link for a fresh one" and a **regenerate join link** button beside
*copy* POSTs the endpoint below, replacing the card with the fresh live link (a card whose device has since connected
surfaces the endpoint's 409 explanation as the error toast).

### GET /api/server/address — the auto-detected WAN address (admin)

The server's best-known public IPv4 — the address stamped into new client configs (their `server` field; join links
follow the request origin instead) (plan
auto-server-address), so the operator never types the server's public address. Two sources, by priority:
1. **pin** — `IDNET_PUBLIC_IP` (env) or the Web UI pin (`PUT /api/settings/public-ip`, persisted as the `publicIpPin` settings key — a runtime PUT even overrides an env pin for the running process; the env re-seeds at the next boot); always wins (the escape hatch for tunneled egress / CGNAT / multiple-egress
   setups and hosts without egress internet, where auto-detection cannot work — a pin may be any IPv4, including a
   CGNAT one);
2. **http** — an IP-echo probe (`https://ifconfig.me/ip`, fallback `https://api.ipify.org`) at startup, refreshed
   ~every 10 min (a dynamic WAN IP follows along; a failed refresh keeps the stale value).

Client traffic is never a source ([#315](https://github.com/idchrono/id-network/issues/315)): the source address of a
client datagram is the client's address, not the server's.

```json
{ "host": "203.0.113.7", "source": "http" }
```

`source` is `pin` | `http` | `none`. When nothing is detected, `host` is **absent** (null-omission convention)
and `source` is `none` — the POST above then falls back to the request's `Host` header and the UI shows a yellow
warning. A server with no pin and no egress internet stays at `none` until the operator sets the pin. When the
first refresh pass at startup ends with no pin and no http result, the server logs exactly one Warn:
`public address: unknown — set the public IP on the Server access card (or IDNET_PUBLIC_IP); new join links fall back to the address you browse from`;
later passes log no further Warn. Unauthenticated → `401`. Changes (detection completing, a new egress IP) are pushed live as an `address`
event on `GET /api/events`.

### GET /api/server/mesh — the embedded node's status and exit (admin)

Source: the `ServerNodeState` holder of the server's ONE embedded mesh node — device `server`, the admin UI's
overlay host and, since [#334](https://github.com/idchrono/id-network/issues/334), the mesh's built-in internet exit
— plus this host's live mesh bind (`WebServer.MeshPortSnapshot`) and the node record's approval
(`WebOptions.ServerNodeGatewayApproved`, read per request; plan single-server-mesh-identity had merged
the retired self-node's view into it, so there is no separate `exit` sub-object):

```json
{ "state": "up", "overlayIp": "100.64.0.x", "port": 8787, "gateway": true, "exitNat": { "ok": true } }
```

`state` is `up` | `starting` | `disabled`; `overlayIp` is present **only while up** (null-omission convention) — a
starting/disabled node has no serving address. `port` is the mesh admin listener's bound port and appears **only
while that listener is bound** (it binds once the node is up — an overlay-IP reassignment rebinds it — and is omitted
while nothing is bound, whatever the node's state). `reason` appears only while disabled (why the node is unavailable
— no `/dev/net/tun`, refused join, registration timeout, …).

`gateway` ([#334](https://github.com/idchrono/id-network/issues/334)) is `true` only while the node is **up AND its
`server` device record is approved** as a gateway — the same `claim && approval` rule every gateway follows
([#213](https://github.com/idchrono/id-network/issues/213)). The claim itself is always advertised (no flag, no
setting); an unapproved node answers `gateway: false` and every client treats it as a plain member. The approval is
read from the live store per request, so approving or revoking the `server` row in Devices shows here on the next
poll (30 s in the SPA) without a restart.

`exitNat` ([#334](https://github.com/idchrono/id-network/issues/334)) is the outcome of this host's forwarding +
MASQUERADE setup: `{ "ok": true }` on success; `{ "ok": false, "reason": "…" }` when it failed (egress is broken, the
node stays up and approved — the field is how the degradation surfaces). The whole object is **omitted until the
setup ran** (still starting, a failed earlier step, a non-Linux host, or a test that supplied a TUN override instead
of a NAT seam), and `reason` is omitted when `ok` is true (null-omission). Both fields are additive: a server that
predates #334 lacks them and the rest of the shape is unchanged.

A fresh install before the approval:

```json
{ "state": "up", "overlayIp": "100.64.0.x", "port": 8787, "gateway": false, "exitNat": { "ok": true } }
```

There is no second node and no `exit` sub-object: one embedded member — the built-in exit — one view. Read-only — no
control surface exists here; the Devices table's gateway approval is the runtime control of the role. The UI's "Mesh access" card (since plan #84
on the **Dashboard** tab, moved off Devices) renders the node's admin-URL line from this same object plus one exit
line — `exit node — on (this host NATs the mesh's internet)` / `exit node — awaiting gateway approval in Devices` /
`exit node — degraded: <reason>` (a NAT failure wins over the approval state), and since plan
#83 so does the dashboard's **mesh** summary tile
(`#dash-mesh`, same mount + 30 s poll cadence: state word `up` / `joining` / `disabled`, `reason` while disabled; a
failed fetch leaves the tile on its `…` placeholder — the card stays the full mesh-access story, and since #84 the tile
shows no overlay IP, so the address is stated exactly once, in the card's admin URL). Same auth gate as every other `/api` route (`401` without a valid credential — the admin token
with 2FA off, a live session with it on).

### GET /join/{token} — join page (public)

Serves the embedded `static/join.html` verbatim — a React/Vite single-file build (sources in `src/IdNet.Server/Web/ui`,
committed into `Web/static`; C# no longer substitutes templates, the page reads its own token client-side from
`location.pathname`). **No admin auth, no config content** — for a **live** link the page only offers "Open in idnet
app" (`idnet://join?url=<origin>/join/<token>/config`, built client-side from `location.origin` so reverse-proxied
hosts work), "Download config (.json)" and "Copy link"; since plan #83 the live page also always offers the
not-installed fallback — "Don't have the idnet app on this device yet? **Download it**" linking `/downloads/` (the
page cannot know what the device has installed, so the public index is offered on every live link). For a **dead**
link it renders the same shell stating *why*
(plan #81 — instead of the phone landing on a bare 404). `Cache-Control: no-store`. Viewing the page does **not**
consume the token. The route answers `404` (empty body) in exactly two cases: join links not wired on this server, or
the embedded page missing — token liveness is never a 404 any more. The page itself first fetches
`GET <url>/status` (non-consuming, see below): live → the controls; dead → the reason line (expired / already used /
replaced / unknown) plus the advice to ask the admin for a new link, with no controls that could only fail; probe
failure → "could not reach the server … reload". "Download config" is a `fetch()` click (no plain
`<a href download>` any more): a link that died between probe and click surfaces the server's `{error}` on the page instead of saving
the 404 body as a `.json` file.

### GET /join/{token}/status — liveness probe (public, non-consuming; plan #81)

`200 application/json`, `Cache-Control: no-store`, answered from `JoinLinkStore.Status(token)` — **never redeems, may
be asked repeatedly without burning anything** (the same rule as viewing the page; the token in the URL is still the
credential and is never logged):

```json
{ "live": true }
{ "live": false, "reason": "expired" | "already used" | "replaced" | "unknown" }
```

`reason` explains why a dead link is dead: `expired` (past its TTL — observed lazily by this very probe, by a redeem,
or by the store's 60 s sweep), `already used` (redeemed — even for a since-revoked device: the burn happened),
`replaced` (burned by an admin re-issue, never redeemed), `unknown` (never minted here — including a server restart,
which drops all pending links). The distinction is a RAM-only why-dead ledger next to the pending table: bounded at
4096 entries (the stalest degrade back to `unknown`), reasons kept 24 h, swept on the same 60 s timer; it carries no
config material. The probe does **not** check revocation — a minted-then-revoked client's live link reports
`live: true`; only redemption refuses it. Join links not wired on this server → `503 { "error": … }` (the page then
shows its unreachable state).

### GET /join/{token}/config — deliver the config (public)

`200 application/json`: the full `ClientConfig` JSON, `Cache-Control: no-store`,
`Content-Disposition: attachment; filename="idnet-<name>.json"`. **Consumes the token atomically** — the second
request (or any request after the first) gets `404`, as do unknown/expired tokens and clients revoked since the
link was minted. `404 { "error": … }` otherwise. The token in the URL is the credential: **no Bearer is accepted**
on either `/join/…` route, and the token is never logged.

Clients import via `ClientConfig.FetchAsync(url)` (Core): it normalizes a bare page link (`/join/<token>` →
`/join/<token>/config`) and maps `404` to "join link is expired, already used, or unknown — generate a new one in
the server web ui". The #220 transport guard runs **before any request**: a plain-`http://` url whose host is not
private (loopback, the literal `localhost`, RFC1918, link-local, or the CGNAT overlay space `100.64.0.0/10` —
`IpPrivacy` in Core, IP literals only, never DNS) throws the stable `insecure config url: …` sentence and sends
nothing, no DNS either; the desktop importer maps it to `400` like any fetch failure, and the override is CLI-only
(`--allow-insecure-config-url`, see [deploy-run](../guides/deploy-run.md)).

### GET /api/clients — configured clients (IClientAdmin.GetClients + live presence)

Source: `IClientAdmin.GetClients()` (clients.json, secrets stripped) merged with
`INetworkRegistry.GetDevices()` (live presence, joined by `nodeIdHex`). Revoked clients stay
listed (audit) with `revoked: true` and no live fields.

```json
{ "clients": [ {
    "clientId": "c-9f2b7c",
    "name": "office-phone",
    "online": true,
    "overlayIp": "100.64.0.9",
    "lastSeenUtc": "2026-09-16T04:40:00Z",
    "createdAtUtc": "2026-09-15T18:02:11Z",
    "revoked": false,
    "clientVersion": "2026.09.16.044000",
    "gateway": false,
    "approvedGateway": false,
    "gatewayClaimed": false,
    "transport": "tcp",
    "nodeIdHex": "3f2a…",
    "everConnected": true
} ] }
```

`online`/`overlayIp`/`lastSeenUtc`/`clientVersion`/`gateway`/`transport` come from the live session (false/""/omitted while

offline); `createdAtUtc`/`revoked`/`nodeIdHex`/`everConnected` come from the stored record (`nodeIdHex`, the node key
fingerprint, is always present). `everConnected` (plan
[#197](https://github.com/idchrono/id-network/issues/197)) is the durable joined proof: a registration persisted the
record's overlay IP, so the identity has been used at least once — true even while the device is offline (which is
exactly what a join-link replacement leaves behind). The SPA keys the waiting badge and the destructive replacement
gate on it; a server too old to send it falls back to presence. `gateway: true` marks an effective exit node — any
gateway member whose device record the operator approved: external gateway members
(`idnet-client-linux --exit-node` hosts) and, since [#334](https://github.com/idchrono/id-network/issues/334), the
embedded `server` row too, once its own record is approved (the node always claims; unapproved it reads as a plain
member). Since
[#213](https://github.com/idchrono/id-network/issues/213) `gateway` is the **effective** role — the live session's claim
AND the record's approval; `approvedGateway` (from the stored record, false on pre-#213 stores) is the operator's
toggle ("this device may relay traffic whose source is outside the mesh"), and `gatewayClaimed` (live presence, false
offline) the verbatim claim — an online row with `gatewayClaimed: true, approvedGateway: false` is a device advertising
exit while the directory keeps it a plain member (the SPA shows a warn "gateway pending" badge; approving flips the live
role without a reconnect). `transport`
(`ClientStatus.Transport`, plan tcp-data-transport) is `"udp"` or `"tcp"` for an ONLINE row — the effective data-plane
transport, `"tcp"` while a TCP data-link is bound — and is null/omitted for offline rows. The admin SPA's clients table
(`components/ClientsTable.tsx`) shows a small `tcp` badge next to the name of an online tcp row (udp rows show none). SSE
`presence` events carry no transport — the UI refetches the clients list on each event. A row the server has **never**
seen (`everConnected == false`, offline, not revoked — plan #197 replaced the older `lastSeenUtc == null` test) reads
**waiting to join** (a Badge beside the status dot) instead of
"offline" — added but never connected is a different state with a different next step — the wording never claiming the
one-time join link still works (plan #82). A row whose identity was replaced keeps `everConnected: true` and reads
`offline`, never `waiting to join`. The zero-device empty state is a sentence plus the **+ add device** button
itself, not a pointer at the head button (plan #82). Plan [#103](https://github.com/idchrono/id-network/issues/103) made it
the tab's **only** one — while there are no non-revoked devices to list the head's own **+ add device** button hides, and it
returns the moment the network has a device. Since plan #83 the table carries a toolbar — a search box (a
case-insensitive name or overlay-IP fragment, filtered client-side; a search matching nothing reads "no devices match
the search", distinct from the zero-device state) and an **online first** switch (the kit `Switch` since plan [#156](https://github.com/idchrono/id-network/issues/156); default on: online → waiting to
join → offline, stable, so creation order survives inside each group; off restores plain creation order) — the overlay
IP cell **is** a kit `CopyButton` (plan [#229](https://github.com/idchrono/id-network/issues/229): clicking the
address copies it — kit `.copy-plain`; a device without one renders a plain "—"), the relative "last seen" carries
its full timestamp as the `title`, and a non-revoked
row with a node id gets a **traffic** action scrolling onto the per-device `#traffic` table rendered on the same
**Devices** tab below the client list (plan #84 moved it off the Dashboard; the scroll is in-page — onto the device's
row by `nodeIdHex`, or onto the table when it has none, briefly outlined). The table's own columns are name / status /
overlay ip / last seen / version / actions since plan #84 — the two that left the column set, **exit traffic** (the
`exitTraffic` map rendered per exit as `label: ↑tx ↓rx`) and **created** (`createdAtUtc` date), read in an expandable
detail line under the row, collapsed by default. Revoked rows — still answered here for audit —
are no longer invisible: they render in a collapsed **revoked (N)** `<details>` below the table (name + revoked
badge + last-seen/added date), absent when there are none.

### DELETE /api/clients/{clientId} — revoke (IClientAdmin.RevokeClient)

Marks the record revoked and evicts the live session (the server closes the control connection and broadcasts
`PeerLeft`). Idempotent. Unknown id → `404`. Response `204` empty. A revoked client's config stops working: its next
(re)registration is refused with `client revoked`.

The server's **embedded server node** cannot be revoked ([#315](https://github.com/idchrono/id-network/issues/315)).
The route uses the same match as the join-link route's #197 guard: record name `server`, the collision self-name
`server-<8 hex>`, or the node id behind `WebOptions.ServerNodeId`. A match → `409` "the server's embedded node is not
a device — it cannot be revoked". The check runs before `RevokeClient`, so the record stays unrevoked and no session
is evicted. Revocation cannot be undone, and revoking that node would stop the mesh listener and the mesh downloads
address for good.

### PATCH /api/clients/{clientId} — rename / gateway approval (IClientAdmin.RenameClient + SetApprovedGateway; plan #83, #213)

Rename a device's **label** — control-plane metadata only. Request `{ "name": "laptop-2" }` (the only field, trimmed
before validating). Same auth gate as every other verb on the route (Bearer admin token with 2FA off, live session
with it on — `401` otherwise). Success → `204` empty (the UI refetches the list, like DELETE).

What changes is the persisted record's `Name` in clients.json — the UI label everywhere and the DNS label **the next
registration** projects. The node keypair / identity, the assigned overlay IP and the revocation flag are never
touched; the live session keeps running and the live device keeps answering under the name it registered with until
it rejoins (nothing on the wire or in the handshake carries a rename). Name validation is exactly
`CreateClient`'s — `NetworkInfo.IsSafeLabel`, unique among ACTIVE clients (case-insensitive; renaming to the name the
record already holds is a no-op success — a row never collides with itself). Failure map: malformed/absent JSON body
or an unsafe label → `400` (the message names the DNS-safe rule); unknown `clientId` → `404`; `revoked: true` → `409`
("… its record stays as-is for the audit trail and cannot be renamed"); a name another active client already holds →
`409` ("a client named '<name>' already exists (revoke it first)"). A missing Content-Type or malformed JSON reads
as an empty name → the same `400`, never a raw 500.

`IClientAdmin.RenameClient(clientId, name)` is a **default interface member** (`Registry.cs`): implementations without
a persisted store keep the default and it throws `NotSupportedException`. In the admin SPA the action renders as a
**rename** ghost button on every non-revoked row — a kit `Modal` prefilled with the current name (the AddDeviceFlow
idiom), empty-after-trim guarded client-side; a `204` closes the card, toasts `rename <name>` and reloads the table
from the refetched truth; a 4xx surfaces the server's own wording in the sticky error toast and **keeps the card
open** for a corrected name (a 409 duplicate is one keystroke away).

**`approvedGateway` half (#213).** The same PATCH route also takes `{ "approvedGateway": true|false }` — alone or
together with `name` (either half alone leaves the other untouched; a body with neither, or unparseable JSON, → the
same `400` as before). It flips the **server-approved gateway role** of the record — the approval half of the
effective exit-node role (the claim half is the device's own `gateway: true` registration).
`ClientStore.SetApprovedGateway(clientId, approved)`: unknown `clientId` → `404`; a **revoked** record → `409`; the
same value is a silent no-op (no persist, no event); a real transition persists clients.json and fires
`ClientGatewayApprovalChanged`, which `Program.cs` routes to `CoordinationServer.UpdateGatewayApproval` so a live
session's role + directory entry flip immediately (approve = promote, revoke = demote, no reconnect). Success → `204`,
the SPA refetches like rename. `IClientAdmin.SetApprovedGateway` is a default interface member (throws
`NotSupportedException` without a store). In the admin SPA the control renders as an **approve gateway / revoke
gateway** ghost row action (visible once `gatewayClaimed || approvedGateway` — an approved offline row can still
revoke) behind a confirm naming the security meaning, and a claimed-but-unapproved row carries a warn **gateway
pending** badge. `GET /api/clients` row and the record's projections gained `ApprovedGateway` (record) and
`GatewayClaimed` (presence); `ClientRecord`/`clients.json` gained `ApprovedGateway` (old rows load as `false` —
migration (a): after the upgrade every external exit-node runs as a plain member until approved).

Since [#334](https://github.com/idchrono/id-network/issues/334) this same toggle is the **runtime control of the
server's built-in exit**: its embedded `server` node always advertises the claim, so approving that row promotes it
into the mesh's internet exit and revoking it demotes the node to a plain member — traffic goes inert at once while
the host's forwarding/NAT stays installed (approval gates discovery/routing, not host plumbing). A server upgraded
from a pre-#334 install arrives with the `server` row **unapproved** (the role is never auto-approved), so approving
it is the one step that turns the built-in exit on; until then the registration logs the #213 "gateway claim without
approval" Warn.

### POST /api/clients/{clientId}/join-link — re-issue or replace a join link (#81, #197, IClientAdmin.RotateClientIdentity)

Mints a fresh join link for a device. A device whose identity has **never** been used gets the original treatment:
its live pending link is burned and re-minted for the same config, or its never-used node keypair is rotated. A device
that **has connected** is a destructive *replacement* and is refused unless the request explicitly confirms it with the
JSON body `{ "replace": true }`. Same auth gate as every other `/api` route (Bearer admin token with 2FA off, live
session with it on — `401` otherwise); `503 { "error": "join links are not wired on this server" }` when the store is
absent (test-only). Behavior, in order — every refusal happens **before** anything is burned or rotated:

1. unknown `clientId` → `404 { "error": "unknown client '<id>'" }`; `revoked: true` → `409` "the device was revoked —
   its identity is in use and cannot be rotated; add a new device instead";
2. the server's **embedded server node** — record name `server` / the collision self-name `server-<8 hex>` (exact, not a
   prefix — a user device like `server-room` stays rotatable, #189), or its node id behind
   `WebOptions.ServerNodeId` → `409` "the server's embedded node is not a device — its identity cannot be rotated"
   (its keypair lives in `server-node-key.json`, not in the rotated record);
3. `joined = record.EverConnected || the registry holds the node id` — `EverConnected` is a registration's persisted
   overlay IP, the proof that survives the restarts the registry forgets;
4. `joined` without `{ "replace": true }` (a missing or malformed body counts as no) → `409` "the device has already
   connected — its current config is in use; regenerate its join link from the device row, where the replacement is
   confirmed" — nothing burned, nothing rotated;
5. **never connected**: a live pending link is burned (`replaced`) and re-minted for the **same stored config**;
   otherwise `IClientAdmin.RotateClientIdentity(clientId, serverHost)` mints a **fresh node keypair** under the same
   `clientId`, name and created date, persists it, and a link is minted for the new config;
6. **joined + confirmed**: `RotateClientIdentity` replaces the keypair **in place**, keeping `clientId`, name, created
   date and the persisted overlay IP, persists, and raises `ClientIdentityRotated(clientId, oldNodeIdHex,
   newNodeIdHex)` once. The host's wiring then evicts the old identity's live session (`CoordinationServer.EvictMember`)
   and `JoinLinkStore.ReplaceFor` burns every pending link of the client
   (`replaced`) and mints the new config's token. The old config is refused at its next handshake ("unknown client key")
   and the device stays offline until it imports the new link. Registration re-checks the record inside the server gate
   (`CoordinationServer.OnRegister`), so a rotation that lands mid-handshake cannot leave the superseded identity bound.

Success → `201` with **exactly the `POST /api/clients` body** — `{ client: { clientId, name, networkId }, joinLink,
joinExpiresAtUtc }` (no `everConnected` in this embedded client object — the row comes from `GET /api/clients`), the
link again built from the request origin. The `JoinLinkStore` pending cap still answers `503`; after a replacement it
is the one case where the identity is already rotated — pressing regenerate again mints the link.
`IClientAdmin.RotateClientIdentity` is a **default interface member** (`Registry.cs`): implementations without a
persisted store keep the default and it throws `NotSupportedException`. In the admin SPA the action renders as
**"regenerate join link"** on every non-revoked row except the embedded server node: a **never-connected** row regenerates
silently (bodyless), while a **joined** row opens a `danger` confirm — "This replaces the device's current config: it
stops working immediately, its session is dropped, and the device stays offline until it imports the new link. Its
name and overlay IP stay the same." — and only then POSTs `{"replace":true}`; the resulting "device added" card carries
a warn line naming the dead previous config. Since plan #82 the **expired "device added" card** also offers the same
action beside *copy*; it posts the bodyless form, so a device that joined meanwhile gets that `409` wording in the toast
instead of being silently replaced.

### The /api/dns area — REMOVED (fully; plan dns-two-mode-unification)

The server no longer serves or configures DNS at all: the mesh's names are resolved client-side (each client
answers `*.idnet` from its own directory view and, since [#352](https://github.com/idchrono/id-network/issues/352), forwards foreign names out its own connection through **this device's detected DNS servers** — fixed egress, nothing configured — [client DNS egress](../features/system-dns/client-dns-modes.md)). Both the former
listener-management endpoints (`GET/PUT /api/dns`, `<data>/dns.json`) and the successor state are gone — `404`/`405`
like the networks area; the `Dns` capability bit and every DNS field/push left the wire too.

### Backups — the in-server backup service (plan container-deploy)

The server snapshots its own data directory (a `tar.gz` of the whole dir: the server static key `server-key.json`,
`networks.json` (id / name / subnet), `clients.json`, the embedded server node's key file (`server-node-key.json`, the #189 name; on a deployment upgraded from the pre-#189 build a stale `exit-node-key.json`, or from the retired self-node build a stale `server-node.json`, is swept in as an inert leftover), `backups.json` — minus the backup
directory itself, stray `*.tmp`, the root-level `tls/` directory (leftover keys from the removed built-in TLS
feature — the ACME account key and certificate never ride an archive, so a restore never re-imports stale private
keys), the root-level `bundle-extract/` directory (the single-file host's payload cache under
`DOTNET_BUNDLE_EXTRACT_BASE_DIR` — regenerable and never a credential, and ~100-150 MB per kept archive is a disk
self-DoS on small hosts, [#248](https://github.com/idchrono/id-network/issues/248)) and the root-level `security.json`: the TOTP secret never rides a downloadable
archive, so **restoring one brings the admin up with 2FA off** — re-enroll via the Security tab or `--web-totp-reset`
(plan admin-public-exposure-hardening task 02)) on a schedule. These endpoints are the whole management surface; a backup is a
**full credential dump**, so the download is Bearer-gated + `no-store`. All five answer `503` "backups are not
wired on this server" when the service is not constructed (test-only — the shipped server always wires it).

### GET /api/backups — config + archive list

```json
{
  "config":  { "enabled": true, "intervalHours": 24, "keep": 14, "directory": "" },
  "running": false,
  "backups": [ {
    "fileName": "idnet-backup-2026.09.23-120000.tar.gz",
    "createdAtUtc": "2026-09-23T12:00:00Z",
    "sizeBytes": 48213,
    "sha256": "…"
  } ]
}
```

`directory` empty = the default `<data>/backups`. `running` is true while a snapshot is in flight (the UI keeps
its "create now" button disabled on it — and since plan #82 also after a `409` from Create now, which says a backup
*is* running: only a `running:false` payload re-enables the button there; any other failure does). `backups` is newest first and joined with the directory — a file deleted
out from under the manifest drops out of the list.

### PATCH /api/backups/config — save the settings

Partial body (nulls/omitted keep the current values): `{ "enabled"?, "intervalHours"?, "keep"?, "directory"? }`.
Out of range → `400` (`intervalHours` 1..8760, `keep` 1..100, `directory` must be absolute when non-empty) with the
reason as `error`; a missing/malformed body (absent Content-Type included) → `400 "a JSON body with the backup
settings is required"` instead of a raw 500 (plan admin-public-exposure-hardening task 03).

The `directory` also has to follow the directory rules of
[#315](https://github.com/idchrono/id-network/issues/315) (`DirectoryOverlap.CheckBackupDir`). The resulting backup
dir (an empty value means `<data>/backups`) may not be the data dir or one of its parents, and may not overlap the
downloads dir: it may not be that dir, a dir inside it or a parent of it. A violation → `400` with
`'directory' rejected: <reason>`, for example
`'directory' rejected: the backup dir '<path>' is the data dir or one of its parents — every archive would be empty` or
`'directory' rejected: the backup dir '<path>' overlaps the downloads dir '<path>' — archives would sit under the public /downloads route, or the release artifacts would be archived`.
The downloads dir is the runtime's configured dir, whether downloads are enabled or not; without a web host there is
no downloads dir and only the data-dir rule applies. A backup dir **inside** the data dir (such as `<data>/mybackups`)
stays allowed. Every check runs before anything is applied, so a rejection leaves `backups.json` unchanged. Paths are
compared as full paths (case-insensitive on Windows); symlinks are not resolved.

The settings persist to `<data>/backups.json` before the response; the scheduler loop picks the
change up on its next pass. The admin SPA pre-validates the same bounds inline before sending (whole 1..8760 / whole
1..100 / directory empty or absolute — the number inputs' min/max don't fire outside a `<form>`), so the 400 text
stays the server's last resort rather than the operator's first message (plan #82); since plan #84 its body is a
**diff** — only the fields that differ from the loaded snapshot (the diff-only PATCH pattern; a missing field keeps the
server's value) — and an unchanged form toasts **nothing to save** without a request. Response: `{ "config": { …the updated settings… } }`.

### POST /api/backups — create now

Runs a snapshot synchronously (single-flight): `201 { "backup": { …the list row… } }` when it finishes, `409`
"a backup is already running" while one is in flight (scheduled or manual). A large data dir can take a while —
the request stays open until the archive is written and recorded.

A backup dir that breaks the [#315](https://github.com/idchrono/id-network/issues/315) directory rules (see
`PATCH /api/backups/config` above) can still be in `backups.json`: it was saved before the API checked it, or the
downloads dir was moved onto it later. The run then fails before any archive or `.part` file is written, and the
route answers `409` with the reason: `backup dir rejected: <reason>` (the same reason texts as the PATCH `400`). The
failed run is logged at Error (`[backup] backup failed: …`) and the SSE `backup` event reports `failed`. A scheduled
run fails the same way and also logs `[backup] scheduled run failed: …` at Warn.

### GET /api/backups/{fileName} — download the archive

Streams the archive: `Content-Type: application/gzip`, `Content-Disposition: attachment; filename="…"`,
`Cache-Control: no-store`. `fileName` must be an exact manifest entry (no path separators — a traversal-shaped
name is `404`), and the file must still exist on disk. Unknown or deleted → `404`. The credential may also be
sent as a query param for plain `<a href>` downloads: `?token=<admin-token>` with 2FA off (the fallback the SSE
stream uses too); with 2FA on the gate reads only the Bearer header or `?session=<session>`.

### DELETE /api/backups/{fileName} — delete an archive

Deletes the manifest entry and the file (exact entry only, no traversal). Unknown → `404`. Response `204` empty.

### Temporary files — the `/api/temp` area (#237 S4 — wired, `Web/TempEndpoints.cs`)

Mapped by [#237](https://github.com/idchrono/id-network/issues/237) S4: `WebOptions.Temp` (`IdNet.Server.Maintenance.TempFilesService`) + a `TempEndpoints` area, `401` `unauthorized` like every `/api` path and `503` `temporary-files inventory is not wired on this server` while the service is null — the Backups posture. The client shipped the identical area with its S3 slice, and the wire shape is **identical on both hosts**:

```
GET  /api/temp       → { "totalBytes": 16777216, "totalCount": 3,
                         "items": [ { "id": "release-staging", "label": "abandoned release uploads",
                                      "root": "/var/lib/idnet/downloads", "bytes": 16777216, "count": 3 } ] }
POST /api/temp/clean → { "freedBytes": 16777216, "removed": 3,
                         "failed": [ { "path": "/var/lib/idnet/downloads/.staging-2026.11.17-081000", "error": "…" } ] }
```

One shared scanner (`IdNet.Core.Maintenance.TempFiles` — the same code behind the client's storage card and its 1 h `idnet-update-*` start sweep) selects from debris sources **declared by their owners** — the server card's four classes and their stale windows (D3 of the S4 plan): `release-staging` = unregistered `.staging-*` dirs (≥ 10 min old) in the **live** downloads dir (`DownloadsRuntime`, resolved per pass), with this process's registered `_staged` set AND its in-flight staging writes (`_activeWrites`) skipped exactly via `LivePaths` — a staged release still awaiting its publish and an upload in progress are never abandoned debris; `backup-part` = `.part` siblings (≥ 10 min) of the `BackupService` archives (a `.part` streams continuously, so its mtime can never interrupt a creation); `data-tmp` / `downloads-tmp` = atomic-write `*.tmp` (≥ 5 min) in the data dir / downloads dir. Published version dirs and `bundle-extract/` match no pattern; directories are sized recursively. An entry that refuses deletion (a locked staging dir) lands in `failed` per entry rather than throwing. `items: []` means nothing to show AND nothing to clean — one selection drives both routes. Both sit behind the central session gate like every `/api` path (`401` unauthenticated; with 2FA on only the Bearer header or `?session=`), answer `503` while the service is unwired, and are pure disk walks: the Maintenance card loads on open and after a clean, it is never polled. The client-side half of the same spec — the manual update's **two-step Download → Install** (`POST /api/update/download`, install-only `POST /api/update/run`, and `GET /api/update`'s new `staged` / `downloading` / `stagedBytes` / `downloadedBytes` snapshot fields) — is the client web UI's contract, not mapped on this host: [client self-update](../features/client-updates/client-self-update.md).

### Downloads — read the catalog + publish/roll back releases

The published-client-artifact catalog (plan client-auto-update, write surface plan release-upload-web-ui; the LIVE
enable/dir switch added by [#236](https://github.com/idchrono/id-network/issues/236) — see
[GET/PUT /api/downloads/config](#get--put-apidownloadsconfig--live-enable--dir-switch-236)). The
read route answers from the **CURRENT** catalog snapshot (the shared `DownloadsState` holder), so a publish made
through the write routes appears here — and on the public `/downloads` endpoint, the per-registration self-update
announcement seed, and every live client's control channel (`update-notify` push) —
**without a server restart**. With the live `DownloadsRuntime` wired (production), the publisher exists **iff enabled**, so while downloads are off the write routes answer
`503` `"downloads are disabled on this server"`; a host with no runtime wired answers `503` `"publishing is not wired on this server"` until a
`ReleasePublisher` is wired. The public `/downloads/*` routes on the same web host are
GET-only (no write route under `/downloads/`); every write goes through these gated `/api/downloads` routes.

### GET /api/downloads — catalog read

```json
{ "enabled": true, "dir": "/var/lib/idnet-downloads",
  "versions": [ { "version": "2026.10.11.171500", "latest": true,
    "artifacts": [ { "platform": "linux-x64", "file": "idnet-client-linux-x64", "sha256": "…", "size": 123 } ] } ],
  "staging": [ { "version": "2026.10.11.171500", "sizeBytes": 45678912 } ],
  "undeleted": [ "/var/lib/idnet-downloads/2026.10.11.171500" ] }
```

`enabled`/`dir` read the **live** `DownloadsRuntime` per request (env `IDNET_DL`/`IDNET_DL_DIR` boot overrides seeding it; the card switch is
[GET/PUT /api/downloads/config](#get--put-apidownloadsconfig--live-enable--dir-switch-236)) — a toggle or dir switch appears here without a restart; disabled ⇒ `versions` is empty regardless of what the dir holds.
`versions` is newest-first and cross-checked against disk
(a manifest entry whose dir or files are gone never appears), `latest` marks the offered release. Empty/null-omitted
fields follow the repo camelCase convention. **`staging`** (plan #83, additive) inventories the interrupted-upload
debris — every `<dl-dir>/.staging-<suffix>/` dir with the recursive sum of its bytes, invisible to the `versions`
scan: `version` is the dir name minus the `.staging-` prefix (a release stamp when the upload was for one, the raw
suffix otherwise — unknown provenance, still bytes), ordered release stamps newest-first then raw suffixes. Always
present, `[]` when nothing is left; consumers that ignore the new field keep working. The scan is static — the GET
answers it even with no publisher wired — and is a report, not an integrity claim: an unreadable dir contributes its
partial sum and never fails the answer. A `ReleasePublisher` **prunes `.staging-*` dirs whose last write is over 24 h old** — debris whose in-memory staged records died with the old
process — at construction (server start) **and on an hourly sweep while the server runs** (#236): a sweep stands down while a publish is in flight and never touches a staging dir this process
still holds a staged-integrity record for; a dir that refuses to die only logs. The retained copies a best-effort delete could not remove (e.g. a foreign-owner artifact tree the retention pass cannot erase)
ride the additive **`undeleted`** array (#236) — absolute paths the operator must clean by hand instead of vanishing silently; the Downloads card renders them as a `#dl-undeleted` warn line
("could not delete: … — clean these paths up by hand"), shown in every state. The Downloads tab renders a non-empty inventory as a `#dl-staging` line ("staged
uploads: … — kept for a publish in progress or its retry; abandoned ones are listed on the temporary-files card below, and dirs older than a day are pruned
automatically on restart"), deliberately with
no delete button. Since plan #84 the enabled tab's sections run in frequency-of-use order — intro + the shareable
**upload release** first, the versions catalog, then the set-once **update source for clients** last (the separate public-link row was removed by request after #155)
(the on-but-empty catalog line points "up" at the folder pick) — and its update-source section says each thing once
(one merged warn when the unset mesh default is itself cleartext — [downloads-endpoint → Public update
source](../features/client-updates/downloads-endpoint.md#public-update-source)). Feature doc: [downloads endpoint](../features/client-updates/downloads-endpoint.md).

### PUT /api/downloads/artifact/{version}/{name} — stage one artifact (write)

Raw request-body stream (NOT JSON — the bytes go straight to `<dl-dir>/.staging-<version>/<name>` with SHA-256
computed on the fly; the only size cap is Kestrel's global 100 MB request-body limit). `version` must be a release
stamp (`YYYY.MM.DD.HHMMSS`, passing the shape regex AND `DownloadsCatalog.IsSafeName`); `name` must be one of the
whitelist `idnet-client-linux-x64 | idnet-client-linux-arm64 | idnet-client-mac | idnet-client-win.exe |
idnet-client-android.apk | idnet-client-openwrt-arm64 | idnet-server-linux-x64 | idnet-server-linux-arm64`
(the two server names of spec #234 — the same release train publishes them, under the `server-linux-x64` /
`server-linux-arm64` manifest keys no client ever resolves — and the OpenWrt name of spec #380, under the
`openwrt-arm64` key only the musl OpenWrt client resolves; #387 dropped the x64 publish, so the old
`idnet-client-openwrt-x64` name is unknown now → 400; spec #388's rename of the Android entry to `idnet-client-android.apk` under the unchanged `android` key — the old name is no longer accepted for new uploads, while already-published version dirs keep their old file and are honoured as published; existing platforms keep their bytes).
Anything else is rejected **before** any disk touch. A re-stage of the same `(version, name)`
replaces the previous body. Success echoes the integrity data the client uses for its own cross-check:

```json
{ "version": "2026.10.11.171500", "name": "idnet-client-linux-x64", "sha256": "…", "size": 123 }
```

Bad stamp / name outside the whitelist → `400` (the message names the offending value); the version is already
published → `409`.

### POST /api/downloads/publish — finalize a staged release (write)

Request `{ "version": "2026.10.11.171500", "manifest": "<optional manifest.json text>" }`. `manifest` is the staged
folder's OWN `manifest.json`; when present, every staged artifact is cross-checked against it (both directions)
BEFORE the atomic move; when absent/empty the cross-check is simply skipped. On success the staging dir moves
atomically into `<dl-dir>/<version>/`, **per-platform retention** runs (plan [#132](https://github.com/idchrono/id-network/issues/132):
exactly one copy of each artifact name survives — inside the newest version dir carrying it; the fresh version's bytes
are never touched; dirs left without files are removed), and the root
`manifest.json` is rewritten (this release + retained older entries trimmed to their surviving files, `latest` = the
published version). The response is the
published release's artifact table in the same row shape as the GET's `versions[]` entries:

```json
{ "version": "2026.10.11.171500", "latest": true,
  "artifacts": [ { "platform": "linux-x64", "file": "idnet-client-linux-x64", "sha256": "…", "size": 123 } ] }
```

`400` for an invalid JSON body, a missing `"version"`, a bad stamp, nothing staged, or a **cross-check mismatch** (a
mismatch is `400`, not `422` — the fix is client-side; the message names the offending artifact; on any `400` the
staging is cleaned so nothing is left on disk); `409` when the version is already published, another publish holds
the single-flight gate, the stamp is **older than the newest published release** (`version … is older than the newest
published release …`), or the staged artifacts are **identical to the published ones** (`staged artifacts are
identical to the published ones — nothing to publish` — SHA-256 vs each platform's retained latest, manifest ∩ disk;
`idnet-server publish-release` applies the same gate before staging). The two
plan-#132 `409`s preserve the staging dir and every existing byte; every rejection leaves catalog, manifest and
`<dl-dir>` byte-identical.

### DELETE /api/downloads/{version} — roll back a release (write)

Drops `<dl-dir>/<version>/` and its manifest entry; `latest` is left untouched so the catalog's newest-surviving
fallback re-announces the next-newest version to new registrations **and** live members (an `update-notify` push on
the control channel — plan update-push-on-publish) (the UI confirm dialog names it). Response `204`
empty. Bad stamp → `400`; version not published → `404`; the delete would remove the ONLY published release → `409`
(≥1 must survive, or none when the catalog is already empty). A version that exists ONLY as an interrupted-upload `.staging-<version>/` dir (#236) is deleted through this same route — `204`, no manifest rewrite (the catalog never saw it); while THIS server is receiving that version's upload or moving its publish, the delete is refused with `409` ("…in progress…" — `StagingInUseException`; the staging dir of the write in flight stays, the admin retries after it lands — an idle staged-for-retry dir remains deletable); an
unknown version — no dir AND no staging — is the same `404` as before. A failing DISK operation on any of the three write
routes (recursive delete over a tree owned by another user, unwritable dl dir, manifest rewrite failure) answers `500`
with `{ "error": "<what failed>: <OS reason>" }` (`PublishStorageException`) — never a bare bodyless 500; the live shape
was an externally rsync-published tree owned by the ssh user instead of the unit's service user (`publish-release`
now chowns `<dl-dir>` back to `User=` after publishing).

### GET / PUT /api/downloads/source — public update source

The root announced to clients as `BaseUrl` (plan #38; [server → Public update source](server.md#public-update-source)). Both
routes are Bearer-gated (`401` without a valid token) and answer `503` `"downloads are disabled on this server"` while downloads are off — the live enable flag of the runtime decides, so the toggle card flips these routes without a restart (the admin card hides the section then).

`GET` →

```json
{ "publicUrl": "https://vpn.example.com/downloads/", "effectiveBaseUrl": "https://vpn.example.com/downloads/", "pinned": false }
```

`publicUrl` is the value stored in `<data>/settings.json` (key `publicDownloadsUrl`), omitted when unset; it is still
reported while pinned so the UI can show what the pin overrides. `effectiveBaseUrl` is what clients are announced —
pin > stored > the mesh root `http://{overlayIp}:{web}/downloads/` while the mesh listener is bound — omitted while
none resolves (the embedded server node is not up). `pinned` is true when `--public-url` /
`IDNET_PUBLIC_URL` is set.

`PUT { "publicUrl": "https://vpn.example.com/downloads/" }` stores the value normalized (lower-cased scheme + host,
default port dropped, trailing `/`); `{ "publicUrl": null }` or a blank string clears it (back to the mesh root).
Success answers `200` with the GET body; the write raises the store's change event, which pushes `update-notify` with
the new `BaseUrl` to every live member. Errors, nothing written: `409` while pinned (message names the flag and env);
`400` for an invalid JSON body, a non-object, a missing `publicUrl` key, a non-string/non-null value, a value that is
not an absolute http(s) URL without user info, query or fragment, or a **loopback host** — `localhost`, `127.0.0.0/8`,
`::1` (e.g. `http://localhost:8787/downloads/`, `http://127.0.0.1:8787/downloads/`, `http://[::1]:8787/downloads/`,
what "use this page's address" yields over an `ssh -L` tunnel): `{"error":"publicUrl '<url>' points at the loopback
host <host> — every client would look for updates on its own machine; …"}`.

### GET / PUT /api/downloads/config — live enable / dir switch (#236)

The Downloads card's switch + dir field. `GET` → `{ "enabled": true, "dir": "/var/lib/idnet-downloads" }`; `503`
`"downloads are not wired on this server"` when no `DownloadsRuntime` exists (a host without `--web-port` — there is
no card to serve). `PUT { "enabled": <bool>, "dir": <string> }` — at least one field (`400` `"a JSON body with
\"enabled\" (bool) and/or \"dir\" (string) is required"`; `bad 'enabled' — expected true|false`, `bad 'dir' —
expected a non-empty path string`; a path-invalid string (a NUL riding in the JSON) is caught before anything moves — `400 "bad 'dir' — not a valid path"`, store and live dir untouched). A `dir` that breaks the directory rules of [#315](https://github.com/idchrono/id-network/issues/315) is refused the same way, before `SetDir` or any settings write (`DownloadsRuntime.CheckDir` → `DirectoryOverlap.CheckDownloadsDir`): the downloads dir may not overlap the data dir (it may not be the data dir, a dir inside it such as `<data>/dl`, or a parent of it), and may not overlap the effective backup dir (`BackupService.EffectiveDirectoryPath`). A violation → `400 "bad 'dir' — <reason>"`, for example `bad 'dir' — the downloads dir '<path>' overlaps the data dir '<path>' — artifacts would be archived into every backup, or data would sit under the public /downloads route`, or `bad 'dir' — the backup dir '<path>' overlaps the downloads dir '<path>' — …`. The whole body is refused, an `enabled` field in it included; `settings.json` and the live dir stay untouched. The rule applies even when the body repeats the current dir. **LIVE effects, no restart** — dir applies BEFORE the toggle, so a two-field body
starts the NEW dir's catalog: enabling loads the catalog holder + publisher and mints `<data>/update-sign-key.json`
**if absent — never overwriting** an existing key (a corrupt key file answers `500 "cannot enable downloads: …"` and
downloads stay off); disabling flips the gate (public `/downloads/*` → `404`, write routes → `503`, the registration
announcement drops from the next one, live members hear `update-notify` with the field gone); a dir switch re-reads
the catalog in place (the `DownloadsState` instance migrates, so the SSE bridge survives). Success answers the GET
shape; each accepted field persists to `settings.json` (`downloadsEnabled`, `downloadsDir`) for the next start — where
env `IDNET_DL` / `IDNET_DL_DIR` stay the boot hard-overrides.

### GET / PUT /api/settings/bind — admin bind address (#236)

The primary Kestrel bind (settings key `webHost`); the flag/env channel is gone. `GET` →

```json
{ "host": "127.0.0.1", "effectiveHost": "127.0.0.1", "restartRequired": false }
```

`host` is what the NEXT start binds (the saved value, else the running one), `effectiveHost` the socket answering
today, `restartRequired` true while the two disagree. `PUT { "host": "0.0.0.0" }` persists the canonical IP literal
and answers `204` — there is nothing live to echo; `{ "host": null }`/blank clears it (loopback again next start);
an unparsable host → `400 bad 'host' — expected an IP literal (e.g. "0.0.0.0", "192.168.1.5", "::")` with the store
untouched. No restart-from-UI mechanism exists — the card states the value applies on `systemctl restart idnet-server`.

### GET / PUT /api/settings/trust-proxy — forwarded-headers trust list (#236)

The IP/CIDR list whose `X-Forwarded-For` / `X-Forwarded-Proto` this server believes (settings key `trustProxy`).
`GET` → `{ "entries": ["10.0.0.0/24"], "source": "env" | "settings" | "default" }` — env `IDNET_WEB_TRUST_PROXY`
read LIVE so the card keeps naming the boot override for the whole process. `PUT` takes a **raw JSON array** of
IP/CIDR strings (empty array = trust nothing); the WHOLE list validates through `ProxyTrust.Parse` before a byte is
persisted (`400` with the offending entry, store untouched), then — unless the env hard-overrides — swaps the
per-request `ProxyTrustState` snapshot, so the very next request on either host keys login lockout and join-link
origin on the real client address, no restart. While the env pins the list, `PUT` only persists and `GET` keeps
answering `source: "env"`. Success answers the GET body.

### GET / PUT /api/settings/public-ip — public-IP pin (#236)

The WAN address stamped into new client configs + join links (settings key `publicIpPin`). `GET` →
`{ "ip": "203.0.113.9", "source": "env" | "settings" }` — `ip` null-omitted while auto-detecting (`source: "default"`
then). `PUT { "ip": "203.0.113.9" }` applies through `PublicAddress.SetPin` — the pin wins for join links/configs from
this very response, the SSE `address` event rides the detector's `Changed` — and persists; `{ "ip": null }`/blank
clears and auto-detection resumes at once (an immediate http probe kicks). IPv4 only, `400 bad 'ip' — expected an
IPv4 address (e.g. "203.0.113.9")` otherwise. Env `IDNET_PUBLIC_IP` seeds the pin at boot (env > settings); a runtime
PUT overrides even an env pin **for this process** — the running value then reads `source: "settings"`, and the env
re-asserts at the next boot while the PUT's value stays persisted.

### GET /api/logs — server log query

The retained rows in `<data>/idnet.db` (`SqliteLogStore`, table `logs`) plus `ServerLog`'s live ring, queried in UTC for the admin UI's Logs console (plan file-logging-incident-analysis, extended additively by plan log-search-console; storage moved onto SQLite by plan sqlite-storage-and-server-dashboard without changing this contract; feature doc: [logging](../features/observability/file-logging.md)). Every success answers one shape — there is no unfiltered legacy payload like on the client side:

```json
{ "entries": [ { "tsUtc": "2026-10-19T12:33:05.123Z", "level": "warn", "message": "[mesh] ! refused from …" } ],
  "truncated": false, "nextCursor": "MjAyNjEwMTk6MTA0ODU3Ng==" }
```

`tsUtc` is the canonical timestamp form (byte-for-byte what a rendered log line carries), `level` one of `debug|info|warn|error`; `nextCursor` appears ONLY on paged `sort=newest` answers with older content remaining (`WhenWritingNull` keeps every pre-existing response byte-identical). **No params** → newest ~500 lines: the latest stored rows' tail merged with the live ring, deduped on exact `(timestamp-ms, level, message)`, chronological; when more existed beyond that window they are dropped from the top and `truncated` is true. Any filter param switches to a query over ALL retained rows via `ILogStore.Query`. Params (all parsed before any store IO):

| param | contract | invalid → |
|---|---|---|
| `from`, `to` | inclusive UTC ISO timestamps (naive values read as UTC) | `400 bad 'from'/'to' — expected a UTC ISO timestamp like 2026-10-19T12:33:05.123Z` |
| `level` | floor: `warn` matches warn AND error, `info` excludes debug, `debug` = everything (case-insensitive token) | `400 bad 'level' — expected debug\|info\|warn\|error` |
| `levels` | explicit comma set of `debug,info,warn,error` (tokens trimmed; `levels=debug` = diagnostics only); wins over the floor when both present; empty segments rejected | `400 bad 'levels' — expected comma-separated debug\|info\|warn\|error` |
| `q` | ordinal case-sensitive substring; with `re=1` a .NET regex (`Compiled \| NonBacktracking`) over the MESSAGE only | `400 bad 'q' — invalid regular expression` |
| `qnot` | substring exclusion under the ci comparison — even in regex mode | — |
| `ci`, `re` | flags: presence means on, an explicit `0` keeps them off | — |
| `sort` | `newest` \| `oldest` (default `oldest` — legacy responses unchanged) | `400 bad 'sort' — expected newest\|oldest` |
| `limit` | integer ≥ 1, values above 5000 clamp silently to 5000 | non-integer or < 1 → `400 bad 'limit' …` |
| `cursor` | opaque base64 `<yyyyMMdd>:<offset>` from a previous paged answer (payload is server-internal: today it encodes a per-day row-id cutoff); ONLY valid with `sort=newest`; shape-checked before IO, undecodable-but-well-formed answers an empty page | wrong shape / no sort=newest → `400 bad 'cursor' …` |

Filtered oldest-first results cap at `limit` and hitting the cap sets `truncated`. `sort=newest` pages via `ILogStore.QueryBackward` (descending keyset read, resumable cursors, ~500 000 rows scanned / ~1000 ms work caps per page): `truncated = workCapped || nextCursor !== null`, and only a first page whose window reaches now merges unflushed ring lines in at the head. The cursor's wire shape is unchanged from the day-file era; its payload is now an opaque per-day row-id cutoff rather than a byte offset — clients must not decode it. Garbage timestamp/level/regex/cursor → `400 { "error": … }`; unauthenticated (same auth gate as every other `/api` route — admin token with 2FA off, live session with it on) → `401`. Params are bound as SQL parameters or caller-side predicates over the store; they can never steer storage IO.

### GET /api/logs/download — filtered log dump

Same auth and same filter params (`from/to/level/levels/q/qnot/re/ci`; `sort/limit/cursor` ignored), streaming EVERY matching entry rendered canonically (`[ISO ms] [level] message`, LF endings) chronologically as `text/plain; charset=utf-8` attachment named `server-logs-<yyyyMMdd'T'HHmmss'Z'>.log` — lazy over `ILogStore.Enumerate`, ring entries merged deduped like the filtered view, stopping at **~64 MiB** with a final `[truncated at 64 MiB]` marker line. Errors before streaming answer plain `{ "error": … }` JSON with the status. The admin UI's download button carries the console's committed filters through an authorized fetch-blob click.

### GET /api/logs/archive — gzipped log dump

Same auth, same filter params as `/download`. Answers the exact same rendered content **gzipped**: `Content-Type: application/gzip`, `Content-Disposition: attachment; filename="logs-<yyyyMMdd'T'HHmmss'Z'>.log.gz"`, exact `Content-Length` (the archive is buffered in memory — bounded by the same ~64 MiB rendered budget — because GZipStream's synchronous trailer write is rejected by Kestrel). Gunzips to byte-identical output of `/download` for one query. Errors before streaming answer plain `{ "error": … }` JSON.

### GET /api/logs/level — effective level + its source

```json
{ "level": "debug", "source": "settings" }
```

`level` is the live minimum kept everywhere (ring, store, SSE), lowercase token; `source` names what decided it:
`flag` (`--log-level`), `env` (`IDNET_LOG_LEVEL`), `settings` (`<data>/settings.json` — startup seed or a previous
PUT) or `default` (nobody configured anything — the server's built-in default is **warn** since #236). Precedence is exactly flag > env > settings > default, and a present
flag/env is a hard override **for this process**. Auth like every other route. Feature doc:
[logging](../features/observability/file-logging.md).

### PUT /api/logs/level — change the level live

Body `{"level":"debug|info|warn|error"}` (tokens case-insensitive). Applies immediately through the shared
`LoggingLevelSwitch` — ring gate and store sink follow on the next line logged, no restart — persists the canonical
lowercase token under `settings.json`'s `"logLevel"` key, flips `source` to `"settings"`, and answers the GET shape.
A bad, missing or malformed body → `400 bad 'level' — expected debug|info|warn|error` with nothing changed (one
unified wording for every bad request shape; there is deliberately no 415 content-type guard). A startup flag/env
override is NOT undone in the running process — it re-asserts at the NEXT boot while the new value stays persisted;
the admin UI shows that warning whenever the current source is `flag`/`env`.

### POST /api/logs/clean — delete entries older than 7 days

No body. Fixed horizon matching the store's own retention: deletes every entry **strictly** older than now − 7 days
through `ILogStore.Prune` and reports what WAS deleted — the range is captured before the delete because after it the
evidence is gone:

```json
{ "olderThanDays": 7, "deleted": 4213, "oldestUtc": "2026-10-22T03:11:07.500Z", "newestUtc": "2026-10-23T22:40:19.004Z" }
```

Nothing matched → `{ "olderThanDays": 7, "deleted": 0 }` (`oldestUtc`/`newestUtc` null-omitted). Never an error; the
admin UI drives it preview-first (bounded query → confirm naming count + oldest doomed line → POST → toast with
`deleted`).

### GET /api/dashboard — host gauges + per-device monthly traffic

The admin SPA's host + traffic feed (plan sqlite-storage-and-server-dashboard; ranges, minute buckets and deltas per
[#6](https://github.com/idchrono/id-network/issues/6); server doc:
[server.md](server.md#dashboard-traffic--host-metrics)). The host half renders on the Dashboard tab with its 5 s
visibility-gated polling; since plan #84 the `traffic` rows render on the **Devices** tab (the per-device `#traffic`
table below the device list), which reads the same store slice and fires one full load per mount while it is empty —
a failure there stays silent, and the delta/poll machinery belongs to the Dashboard alone:

`GET /api/dashboard?range=1h|4h|12h[&since=<ISO-8601>]`

* `range` — the host history window `[now − range, now]`; absent → `1h`; any other value → `400 bad range`.
* `since` — optional delta cursor (ISO-8601; no offset = UTC); unparseable → `400 bad since`. History then starts at
  `max(floorMinute(since), floorMinute(now − range))`: the (possibly still filling) bucket containing `since` is
  re-sent plus every newer one, and a `since` older than the window is clamped to the window start. The SPA passes
  its last cached bucket's `tsUtc`.

```json
{ "generatedAtUtc": "2026-10-31T08:00:00.000Z",
  "host": { "cpuPct": 12.5, "ramUsedBytes": 506…,"ramTotalBytes": 823…,"swapUsedBytes": 31…,"swapTotalBytes": 214…,
            "diskFreeBytes": …,"diskTotalBytes": …,
            "diskPath": "/var/lib/idnet", "loadAvg": [0.21, 0.18, 0.12], "rangeHours": 1, "bucketSeconds": 60,
            "history": [ { "tsUtc": "…", "cpuPct": 9.1, "cpuMaxPct": 23.4, "ramUsedBytes": …, "swapUsedBytes": … }, … ] },
  "traffic": { "currentMonth": "2026-10", "previousMonth": "2026-09",
    "rows": [ { "nodeIdHex": "3f2a…", "name": "alice-laptop",
                "current":  { "txBytes": …, "rxBytes": …, "exitTxBytes": …, "exitRxBytes": … },
                "previous": { "txBytes": …, "rxBytes": …, "exitTxBytes": …, "exitRxBytes": … } } ] } }
```

* `month` keys are `"yyyy-MM"` in **server local time** (the writer's bucketing convention); the endpoint only selects
  the two current strings, December rolls to `("2025-12","2025-11")` style pairs with no special case. Rows union every
  node id seen in either month (ordered by `nodeIdHex`), the missing side zeroes all four counters; `name` resolves at
  READ time from the client records (same merge as `GET /api/clients`) — unknown ids omit it, renames never rewrite
  history. No store wired → empty rows with valid month keys, still `200`.
* `host` gauges (`cpuPct`, `ramUsedBytes`, `ramTotalBytes`, `swapUsedBytes`, `swapTotalBytes`, `diskFreeBytes`,
  `diskTotalBytes`) come from the newest RAW row of `host_samples` (`HostSampleStore.Latest()`), not from a bucket
  average. Swap (plan [#8](https://github.com/idchrono/id-network/issues/8)): `swapTotalBytes` = `SwapTotal`,
  `swapUsedBytes` = `SwapTotal − SwapFree` from `/proc/meminfo`; a host with no swap answers `0` / `0` (present, not
  omitted — the SPA shows "no swap configured"), an unreadable value is null and therefore omitted. `history[]` is
  per-minute buckets (`bucketSeconds` = 60, UTC-epoch aligned, oldest→newest; 60–720 points per range): `tsUtc` =
  bucket start, `cpuPct` / `ramUsedBytes` / `swapUsedBytes` = bucket averages (rounded to whole bytes for the byte
  fields; a bucket whose rows are all NULL averages to null), `cpuMaxPct` = the bucket's peak CPU; the same fields ride
  full and `since=` delta answers alike; per-point nulls are omitted and
  minutes with no rows are simply absent (the client renders the gap). `rangeHours` echoes the window. **No store, no
  sample, or a newest sample older than the window start → the whole `host` property is omitted**, never faked with
  zeros; a delta with nothing newer keeps `host` with `history: []`. `diskPath` and `loadAvg` are read LIVE per
  request (persisted rows don't carry them; off-Linux they simply omit themselves). Counters cover everything the server RELAYS for that node plus the
  exit subset (`exitTxBytes`/`exitRxBytes`) — everything the node sends through the server; #178 LAN-direct transfers are in
  neither number (see the Overview footnote).

### GET /api/events — presence stream (SSE)

Bridges `INetworkRegistry.PresenceChanged`, the WAN-address detector's `Changed` (plan auto-server-address), the
backup service's `Completed` (plan container-deploy) and the catalog holder's `Changed` (plan
release-upload-web-ui). Four event types, extensible later:

```
event: presence
data: {"joined":true,"nodeIdHex":"9f2b…","name":"alice-laptop","overlayIp":"100.64.1.2"}

event: address
data: {"host":"203.0.113.7","source":"http"}

event: backup
data: {"status":"completed","fileName":"idnet-backup-2026.09.23-120000.tar.gz"}

event: downloads
data: {"versions":2,"latest":"2026.10.11.171500"}
```

The `address` event carries the detector's new value (see `GET /api/server/address`) and only fires while the
detector is wired (the shipped server always is). The `backup` event fires after every run (scheduled or manual)
with `status` `completed` | `failed` (`fileName` on success) and only fires while the backup service is wired. The
`downloads` event fires once per successful publish/delete reload with the new catalog's `versions` count and
`latest` version (`null` when the catalog is empty), and only fires while the `DownloadsState` holder is wired
(downloads enabled).

The stream opens with a `: connected` comment line (flushed immediately so clients observe the stream as open before
the first data), then a `: ping` comment line every 15 s to keep proxies from buffering the stream open-but-idle.
The tick is also the **revocation checkpoint** (spec
[#278](https://github.com/idchrono/id-network/issues/278)): a stream that rode a TOTP session captured that credential
at open and revalidates it — side-effect-free, the TTL never slides — on **every** tick, so a session revoked by
`POST /api/security/totp/disable` or lost to its 30-min sliding TTL since the stream opened ends the response at the
next tick instead of streaming forever. The client sees the stream close and its `EventSource` reconnect, which the
session gate then refuses with `401`: at most one keepalive interval of events after the revocation, never an
indefinite feed. A bare-token stream (2FA off) has no session, so nothing is revalidated. The interval is
`WebOptions.EventsKeepaliveMs` — **default 15000**, the pinned 15 s ping; only tests shrink it (the wire contract
stays 15 s).
Clients treat events as cache invalidation: on any `presence` event, refetch the clients list; on a `backup`
event, refetch `GET /api/backups`; on a `downloads` event, refetch `GET /api/downloads` (the payloads are enough for
a toast meanwhile). The stream is the freshness source, so its loss is now **stated, not silently absorbed** (plan #81):
`EventSource` reconnects on its own and `onerror` flips the header indicator to **"live data paused — retrying"**
(warn disc; plan #83 renamed the label from "reconnecting" — what is actually paused is the pushed data, while the
dashboard's polling keeps working). A non-200 answer on `/api/events` (a proxy 502 while the server restarts) is the
one case the browser does NOT retry — it closes the `EventSource` for good (`readyState` `CLOSED`). Since spec
[#321](https://github.com/idchrono/id-network/issues/321) item 16 the SPA's store takes over then: it waits one backoff
step (1 s, doubled per failure, capped at 30 s), probes the credential once with an authenticated `GET /api/clients`
and reopens the stream only when the probe passes; a `401` probe bounces to the gate through the `api()` wrapper, any
other failure waits the next step, a stream that opens resets the ladder, and sign-out drops a pending step. While that
indicator is down, the admin SPA's 30 s clients-table tick (runs only while rows exist; visible tab, one request in flight at a time) also
**refetches `GET /api/clients`** — and until such a refetch lands, every status cell of the table carries a warn
**"stale"** marker (kept rows older than the poll interval + stream down: "this state is from the last successful
fetch"). With the stream live the tick only redraws relative times, exactly as before. The same honesty covers the
polling feeds: a failing `GET /api/dashboard` or `GET /api/server/mesh` after a first success keeps the last data but
renders `stale — <reason>` (`#dash-stale` / `#mesh-stale`).

## Endpoint → interface map (for track B wiring)

| endpoint | method behind it |
|---|---|
| GET /api/auth/status, POST /api/auth/login | Gate-exempt pair: atomic admission `SecurityService.TryBeginLogin` (refused → `429`), 4 KiB body cap, constant-time admin-token compare + `TryAcceptLoginCode(code, tokenOk, out epoch)` (replay guard + code budget) → epoch-checked `TryCreateSession(source, epoch)`; every admitted attempt ends in `EndLogin` / `EndLoginFailedAsync` (public status flag) |
| POST /api/security/totp/setup·confirm·disable, GET /api/security/status | `SecurityService` (security.json secret lifecycle + RAM session store + per-source lockout; plan server-web-2fa-totp; `Confirm` clears every session, `Disable` honors the replay guard — #314) |
| GET /api/networks… (any method) | REMOVED — no route (single-network server; the hosted network is not a managed entity) |
| POST /api/clients, GET /api/clients, DELETE /api/clients/{clientId}, PATCH /api/clients/{clientId}, POST /api/clients/{clientId}/join-link | `IClientAdmin` (clients.json store; `RenameClient` for the rename, `RotateClientIdentity` for the re-issue/replacement and its `EverConnected` projection) + `INetworkRegistry` (presence merge, eviction, ever-seen check) + `JoinLinkStore` (mint/redeem/`ReissueFor`/`ReplaceFor`) + `ClientIdentityRotation.Wire` (evict the rotated identity's live session); `IsEmbeddedServerNode` refuses the server node on DELETE (#315) and on the join-link route (#197) with `409` |
| GET /join/{token}, GET /join/{token}/status, GET /join/{token}/config | `JoinLinkStore` (in-memory, single-use; `Status` non-consuming + why-dead ledger) + revocation check via `IClientAdmin` (redemption only) |
| GET /api/server/address | `PublicAddress` (the server's WAN-address detector: pin — env `IDNET_PUBLIC_IP` / `PUT /api/settings/public-ip` — → http echo → `none`; client traffic is never a source (#315); `SetPin` raises `Changed` → SSE `address`; `StartRefreshLoop(ct, warn)` logs the one startup Warn when the first pass finds nothing) |
| GET /api/server/mesh | `ServerNodeState.Current` (`state`/`overlayIp`/`reason`/`exitNat`) + the mesh host's bound port (`WebServer.MeshPortSnapshot`) + `WebOptions.ServerNodeGatewayApproved` (up && approved → `gateway`) — one merged single-node view — plan single-server-mesh-identity (merged server-mesh-web-ui + server-embedded-exit-node); #334 adds `gateway` + `exitNat` |
| GET/PUT /api/dns | REMOVED (404/405) — the server serves no DNS at all (plan dns-two-mode-unification); DNS is per-client ([client DNS modes](../features/system-dns/client-dns-modes.md)) |
| GET /api/backups, PATCH /api/backups/config, POST /api/backups, GET/DELETE /api/backups/{fileName} | `BackupService` (backups.json + the data-dir snapshots; plan container-deploy); the #315 directory rules via `DirectoryOverlap.CheckBackupDir` against `BackupService.DownloadsDirectory` (`() => dlRuntime?.Dir`) — `UpdateConfig` throws `ArgumentException` (→ 400), a run throws `BackupDirectoryRejectedException` from `ValidateDirectoryLocked` (→ 409 on create; any other run failure, `InvalidDataException` from a corrupt interval/keep or an archive write included, stays a 500) |
| GET /api/downloads | live `DownloadsRuntime` (`WebOptions.Downloads`) for `enabled`/`dir`/catalog `Current` per request (falls back to the boot snapshot fields without one) + static `ReleasePublisher.EnumerateStaging(dir)` for the `staging` array (works with no publisher wired) + `ReleasePublisher.Undeleted` for the `undeleted` array (#236) |
| GET /downloads/, /downloads/manifest.json, /downloads/{version}/{file} | `PublicDownloadsEndpoints` (mapped by `WebServer.MapRoutes` on loopback + mesh; no auth): embedded `downloads.html`, else files read per request from `WebOptions.DownloadsDir` with segment + containment guards; `/downloads/{version}/{file}` additionally requires the `(version, file)` pair in the live catalog (`DownloadsState.Current`), else in a fresh `DownloadsCatalog.LoadQuiet(dir)` (silent: no Warn per anonymous request) — unlisted → `404` (#315) |
| GET/PUT /api/downloads/source | `PublicDownloadsSource` (`WebOptions.Downloads?.Source` — exists whenever the web host runs; 503 follows the runtime's LIVE enable flag): `Stored` / `EffectiveBaseUrl` / `Pinned`; PUT → `TrySetStored` → `SettingsStore` (`<data>/settings.json`, key `publicDownloadsUrl`) → `Changed` → `PushUpdate` (plan #38) |
| GET/PUT /api/downloads/config | `DownloadsRuntime` (`WebOptions.Downloads`, #236): `Enabled`/`Dir` + `Enable` (publisher + `UpdateSigningKeyStore.LoadOrMint`, never overwrite) / `Disable` / `SetDir` (`DownloadsState.Migrate`); persists `downloadsEnabled`/`downloadsDir` to `SettingsStore`; `CheckDir` (the #315 directory rules against the data dir and `backups.EffectiveDirectoryPath`) runs before `SetDir` |
| GET/PUT /api/settings/bind · trust-proxy · public-ip | `SettingsStore` (`<data>/settings.json`, keys `webHost` / `trustProxy` / `publicIpPin`) + `ProxyTrustState.SetEffective` (live swap) + `PublicAddress.SetPin` (live pin, #236); bind read once at boot by `Program.cs` (`IPAddress.TryParse`, default loopback); env `IDNET_WEB_TRUST_PROXY` / `IDNET_PUBLIC_IP` stay boot hard-overrides |
| PUT /api/downloads/artifact/{version}/{name}, POST /api/downloads/publish, DELETE /api/downloads/{version} |
 `ReleasePublisher` (stage → atomic move + per-platform retention + manifest merge trimmed to surviving files → rollback; `409` nothing-changed / stale-stamp rejects since plan #132; reloads `DownloadsState` on success; plan release-upload-web-ui) |
| GET /api/logs | `ServerLog.Recent()` (live ring) + `<data>/idnet.db` stored rows via `ILogStore.Query` / paged `QueryBackward` (`sort=newest` + cursor); merged, deduped, capped by `limit` with the `truncated` flag (+ plans file-logging-incident-analysis, log-search-console; store per sqlite-storage-and-server-dashboard) |
| GET /api/logs/download | same sources via lazy `ILogStore.Enumerate`, streamed text/plain attachment (~64 MiB cap), no interface behind it |
| GET/PUT /api/logs/level | `ServerLog.MinimumLevel` (`LoggingLevelSwitch`) + `ServerLog.LevelSource`; PUT persists through `SettingsStore` (`<data>/settings.json`, key `logLevel`) |
| POST /api/logs/clean | `ServerLog.Store.Prune(now−7d)` on the `SqliteLogStore` (bounds read before the delete) |
| GET /api/logs/archive | `/download`'s rendered-match stream gzipped in memory (application/gzip, `logs-<stamp>.log.gz`) |
| GET /api/dashboard | `MetricsStore.GetTrafficByMonths(current, previous)` + `HostSampleStore.Latest()` / `Buckets(from, 1 min)` from `<data>/idnet.db`; names via `WebOptions.Clients` at read time; live `HostMetricsSampler` for diskPath/loadAvg |
| GET /api/events | `INetworkRegistry.PresenceChanged` + `PublicAddress.Changed` + `BackupService.Completed` + `DownloadsState.Changed` |
| GET /api/temp, POST /api/temp/clean | **#237 S4 — wired**: `WebOptions.Temp` + a `TempEndpoints` area over the server `TempFilesService` composing the unregistered `.staging-*` dirs (`ReleasePublisher._staged` + `_activeWrites` live-set skipped, 10 min floor, live `DownloadsRuntime` dir), `.part` (10 min, `BackupService`) and `*.tmp` (5 min, data/downloads dirs) sources through the shared `IdNet.Core.Maintenance.TempFiles` scanner; 401/503 like the Backups endpoints |

## Mesh DNS — resolved client-side (plan dns-two-mode-unification)

There is no server-side mesh DNS anymore: the embedded node binds no `:53`, the `Dns` capability bit and every
`DnsPolicy` push left the wire, and `--doh-url` / `IDNET_DOH_URL` are gone. What survives is the naming convention
the clients now resolve themselves: every member answers `*.idnet` from its own directory view (zone-only resolver
on the desktop, in-tunnel responder on Android), with the same name semantics the server once applied:

- Case-insensitive on both the device name and the network label; the device-name part may be dotted
  (`alice.pc.work.idnet` finds the registered `alice-pc`) — both sides match through the same normalization
  (`DnsServer.NormalizeName`: lowercase, non-alphanumerics → `-`, ≤ 63 chars).
- A/AAAA in zone: A → the member's overlay IP (TTL 5 s); AAAA and other types → NOERROR with no answer (IPv4-only
  overlay). Unknown name or network → NXDOMAIN.
- **Collisions**: the server suffixes the later joiner's directory name with a short node id at registration
  (`dual`, `dual-a1b2c3`) — both stay resolvable, and the web UI shows the resolvable label.
- **Offline = NXDOMAIN** (the lease may already be reused).
- Foreign names never touch the server: they are forwarded by the client's own resolver through this device's
  detected DNS servers (fixed egress since [#352](https://github.com/idchrono/id-network/issues/352); no automatic plaintext fallback) — see
  [client DNS egress](../features/system-dns/client-dns-modes.md) and
  [server.md](server.md#embedded-mesh-node-embeddedservernode).
