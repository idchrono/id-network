---
type: Guide
title: Exposing the web admin publicly (Nginx Proxy Manager)
description: How to put the loopback-only idnet-server web admin behind TLS with Nginx Proxy Manager — proxy host to 127.0.0.1:<web-port>, Force SSL + HSTS, SSE /api/events buffering off + long read timeouts, --web-trust-proxy so XFF/X-Proto are trusted only from the proxy — plus the go-live checklist (TOTP before exposure, token rotation vs masked logs) and what plan admin-public-exposure-hardening changed.
tags: [deployment, security, reverse-proxy, nginx, tls, guide]
status: stable
generated: { by: agent/qwen3.8-flash-next, at: 2026-10-30T10:22:33Z }
sources:
  - id: deploy-script
    resource: scripts/deploy-server.sh
    title: --trust-proxy forwarded verbatim to the installer; pinned-token reuse + migration from container.env / current unit ExecStart into /etc/idnet/web.env (plan deploy-scripts-token-and-trust-proxy)
  - id: installer-script
    resource: scripts/install-service-linux.sh
    title: repeatable --trust-proxy → per-entry --web-trust-proxy in the server unit's ExecStart (other roles note + ignore); --web-token written atomically to /etc/idnet/web.env (0600 root:root), units read it via EnvironmentFile=-
  - id: server-program
    resource: src/IdNet.Server/Program.cs
    title: --web/--web-token/--web-trust-proxy flags + envs; AdminToken.MaskToken; weak-code Warn; trust-list parse exit 2
  - id: webserver
    resource: src/IdNet.Server/Web/WebServer.cs
    title: UseForwardedHeaders atop MapRoutes for both hosts, KnownProxies/KnownIPNetworks cleared then operator list
  - id: proxytrust
    resource: src/IdNet.Server/Web/ProxyTrust.cs
    title: IP-or-CIDR parsing of the trust entries
  - id: auth-endpoints
    resource: src/IdNet.Server/Web/AuthEndpoints.cs
    title: login lockout keyed on RemoteAddress; malformed body counts as failed login
  - id: events-endpoint
    resource: src/IdNet.Server/Web/EventsEndpoint.cs
    title: SSE /api/events — X-Accel-Buffering no, pinned 15 s ping
  - id: clients-endpoints
    resource: src/IdNet.Server/Web/ClientsEndpoints.cs
    title: join-link URL built from ctx.Request.Scheme; missing Content-Type → 400 not 500
  - id: backup-service
    resource: src/IdNet.Server/Backup/BackupService.cs
    title: root-level security.json excluded from every archive
---

# Purpose

The server's admin UI/API binds **`127.0.0.1:<web-port>` only** (default `8787`, flag/env
`--web [PORT]` / `IDNET_WEB_PORT`; the bind address is not configurable — `src/IdNet.Server/Program.cs`)
and normally you reach it via `ssh -L` ([deploy-run](deploy-run.md)). This guide covers the other supported
shape: publishing it to the internet over HTTPS with **Nginx Proxy Manager (NPM)** in front of the loopback
endpoint, and what plan **admin-public-exposure-hardening** changed so this can be done without losing
per-client lockout or leaking credentials into logs and archives. Plain HTTP remains the server's own
protocol — TLS terminates at NPM; the token/TOTP story is in
[security-and-limitations](../core/security-and-limitations.md) and the endpoint shapes in
[web-api-contract](../server/web-api-contract.md).

## Server side: flags to set before creating the proxy host

- **Pin a strong admin code**: `--web-token CODE` / `IDNET_WEB_TOKEN`. The server **never writes the full
  code to any log line anymore** — all three startup lines print the masked form (`AdminToken.MaskToken`:
  first 4 chars + `…`; ≤4 chars → just `…`; empty → `(none)`), e.g. `web ui : http://127.0.0.1:8787/   admin code: S3cr…`
  (`src/IdNet.Server/Program.cs`). If you don't pin one, a generated 32-char hex code exists but is never
  shown in full either — with `--web` on, pinning is effectively mandatory for an operator who wants to
  know their own credential. An **operator-supplied** code shorter than 16 chars earns one non-fatal
  startup `Warn` carrying only its length ("use >=32 random characters"); the generated code can never
  trip it. On hosts installed by [install-service-linux.sh](../../scripts/install-service-linux.sh) the pinned value
  is stored in **`/etc/idnet/web.env`** (written atomically, `0600 root:root`) and both unit templates carry
  `EnvironmentFile=-/etc/idnet/web.env` — the code never appears in `ExecStart`, `ps` or the journal, and re-running
  the installer keeps it there (`--remove --purge-data` deletes `/etc/idnet`, hence the file).
- **Tell the server which proxy to believe**: `--web-trust-proxy <IP|CIDR>` (plan
  admin-public-exposure-hardening task 04). Repeatable; entries may also be comma-separated; env
  `IDNET_WEB_TRUST_PROXY` carries the same list and applies only when no flag occurrence exists (flags
  always win). A malformed entry fails startup like any bad option (stderr message + usage, exit 2);
  passing the flag without `--web` logs a Warn and does nothing. Semantics
  (`src/IdNet.Server/Web/WebServer.cs`, `src/IdNet.Server/Web/ProxyTrust.cs`):

  | aspect | behavior |
  |---|---|
  | headers honored | `X-Forwarded-For` + `X-Forwarded-Proto` only |
  | trusted peers | **exclusively** your list — ASP.NET's implicit defaults (loopback/RFC1918) are cleared first |
  | untrusted peer sends the headers | dropped entirely — spoofing mints no fresh lockout bucket and hides no source |
  | where installed | top of the pipeline of BOTH web hosts (loopback + mesh listener), before the session gate |
  | effect on login lockout | `RemoteIpAddress` is rewritten to the real client, so the 5-failures-per-60 s lockout keys per client instead of collapsing onto the proxy address (`AuthEndpoints.RemoteAddress`) |
  | effect on join links | `Request.Scheme` follows `X-Forwarded-Proto`, so "Add device" hands out `https://…/join/<token>` links behind TLS (`ClientsEndpoints`) |
  | unset | forwarded headers are never trusted — direct-connect behavior, byte-for-byte unchanged |

## NPM setup

1. **Same host.** The admin endpoint exists only on the server machine's loopback, so run NPM on that same
   host (or terminate its own tunnel there). Proxy Host → *Forward target*: `http://127.0.0.1:<web-port>`
   (default `8787`).
2. **TLS.** Issue/select a certificate, enable **Force SSL**, and turn on **HTTP/2** and **HSTS** per your
   risk appetite. This is what makes logins and join-link fetches confidential in transit — plain HTTP to
   the browser leaks the token on every un-redirected request.
3. **SSE passthrough for `/api/events`.** The live-updates stream answers `Content-Type: text/event-stream`,
   `Cache-Control: no-cache` and an `X-Accel-Buffering: no` header, and pins a comment ping every 15 s so
   proxies don't drop idle streams (`src/IdNet.Server/Web/EventsEndpoint.cs`). nginx honors
   `X-Accel-Buffering` by default, but with NPM set it explicitly too under the proxy host's Custom
   Settings: `proxy_buffering off;` plus long read timeouts (e.g. `proxy_read_timeout 3600s;`) so the
   stream survives quiet periods. Verify after go-live: the Devices list must update within seconds of a
   peer connecting — if it only refreshes on reload, buffering/timeouts are still eating the stream.
4. **Match `--web-trust-proxy` to NPM's source address as the server sees it.** Same-host NPM →
   `--web-trust-proxy 127.0.0.1`; NPM reached over another interface or tunnel → that IP or CIDR
   (e.g. `--web-trust-proxy 10.0.0.9` or `IDNET_WEB_TRUST_PROXY=10.0.0.0/24`). List the proxy itself, not
   client ranges — clients' real IPs arrive *inside* the forwarded headers and never need trust entries.
   Scripted: pass each entry through [deploy-server.sh](../../scripts/deploy-server.sh) as
   `--trust-proxy <IP|CIDR>` (repeatable; non-secret, safe in argv) — it forwards every pair verbatim to the target-side
   installer, which renders one `--web-trust-proxy` per entry into the server unit's `ExecStart`. The installer takes
   the same repeatable `--trust-proxy` directly for on-host installs; roles other than `server` print a note and ignore it.

## What changed for exposure (plan admin-public-exposure-hardening)

| area | before | now |
|---|---|---|
| startup log lines | full admin code printed (`admin code: <token>`) in all three web-UI lines | masked everywhere: first 4 chars + `…` (`AdminToken.MaskToken`, `src/IdNet.Server/Program.cs`) — journald, the stored logs in `<data>/idnet.db` and the Logs tab all see only the mask |
| weak operator codes | accepted silently | one startup Warn below 16 chars (length only; recommends ≥32 random), non-fatal |
| backup archives | contained root-level `security.json` (base32 TOTP secret) | excluded from every tar.gz (`src/IdNet.Server/Backup/BackupService.cs`) ⇒ **restoring an archive brings the admin up with 2FA OFF** — re-enroll via the Security tab or clear state with `--web-totp-reset` |
| auth/config POSTs with missing or malformed JSON body / Content-Type | raw 500 on some routes; login failures could bypass lockout accounting | defined client errors: `POST /api/auth/login` counts it as a failed login (uniform 1 s delay, 401, toward lockout); `/api/security/totp/confirm·disable`, `POST /api/clients`, `PATCH /api/backups/config`, `PUT /api/proxy` answer their existing 400s (`AuthEndpoints.cs`, `ClientsEndpoints.cs`, `BackupsEndpoints.cs`, `ProxyEndpoints.cs`) |
| behind a reverse proxy | forwarded headers never honored — every client shared the proxy's address (one lockout bucket, http join links) | opt-in trust list via `--web-trust-proxy`; unset keeps direct-connect behavior exactly |

## Go-live checklist

1. **Pin a strong token first**: `--web-token` / `IDNET_WEB_TOKEN`, ≥32 random characters (below 16 the
   server Warns at start). Remember the code lives only in your env file now — logs show just the mask; on
   script-installed hosts that file is `/etc/idnet/web.env`. A re-run of `scripts/deploy-server.sh` migrates an
   already-pinned token into it automatically (precedence explicit `--web-token` > legacy container `/etc/idnet/container.env`
   > current unit/drop-in `ExecStart`), so upgrades never rotate or lose your code.
2. **Rotate any code that ever appeared in pre-fix logs.** Masking protects fresh boots only: day files and
   journald written by older builds still contain the full old code, and `GET /api/logs` serves those lines
   back verbatim to anyone authenticated. If such a host was reachable beyond loopback, treat the code as
   burned: restart with a new one and prune/archive the old log files.
3. **Enroll TOTP BEFORE creating the public proxy host** — Security tab → setup → confirm
   (`/api/security/totp/setup·confirm`). Once the URL is on the internet, token-only auth means every bot
   on the net aims at your single static credential; sessions then guard everything under `/api/`.
4. **Set `--web-trust-proxy` to NPM's source IP/CIDR** and restart. Without it all login traffic shares one
   lockout bucket (NPM's address): five failures from any attacker 429 *every* admin for 60 s — and join
   links stay `http://…`. With it, lockout is per real client and links are `https://…`.
5. **Smoke-test through the proxy**: login + SSE live updates (step 3 above), an https join link, a backup
   create/download round-trip.
6. **Know the restore semantics**: archives no longer carry `security.json`, so a restored server answers
   with 2FA off until you re-enroll (or run once with `--web-totp-reset`).

## Caveats

- The SSE/backups-download query fallbacks put the credential in a URL (`?token=` / `?session=`, by design —
  `EventSource` cannot set headers). If NPM access logs are enabled for this host, those URLs land in them:
  disable access logging for the admin proxy host or scrub its logs like secret material.
- Sessions are RAM-only: every server restart drops them and the SPA re-shows the login gate — expected, not
  a proxy bug ([web-api-contract](../server/web-api-contract.md)).
- The mesh listener (admin UI on the embedded exit node's overlay IP) gets the same routes *and* the same
  forwarded-header treatment when `--web-trust-proxy` is set; it stays mesh-internal either way
  ([server.md](../server/server.md)).
