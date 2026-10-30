---
type: task
status: completed
created: 2026-10-30
updated: 2026-10-30
---

# Harden web-admin for public exposure behind Nginx Proxy Manager (log hygiene, backup secret exclusion, proxy-aware lockout, JSON-body hardening)

## Status: Completed (2026-10-30 — 30b0f73)

## Summary

The security audit of 2026-10-29 verified empirically that the central session gate holds with TOTP enabled (every `/api/*` route, path-trick variants included, answers 401 to anonymous AND raw-admin-token requests; lockout works; sessions are hashed, sliding-TTL). The remaining blockers for exposing the admin UI on a public IP are outside the gate itself: cleartext credentials in log files, the TOTP secret riding inside every backup archive, login-lockout keying breaking behind a reverse proxy, and an unhandled-exception 500 path that bypasses failure accounting. TLS termination is delegated to **Nginx Proxy Manager** (operator decision), so this plan covers everything the server must do to sit safely behind it plus the log/backup hygiene items approved during the audit.

## Context

Audit findings this plan acts on (verified against a live `idnet-server` with TOTP enabled):

- `Program.cs:401`, `:416`, `:441` print the full admin token (`admin code: <token>`) into journald AND `<data>/logs/idnet-*.log`; authed `GET /api/logs?q=admin+code` returns it verbatim — a log consumer permanently holds half the credentials.
- `BackupService` archives the whole data dir minus `backups/` (`src/IdNet.Server/Backup/BackupService.cs:28`), so every tar.gz contains `security.json` with the base32 TOTP secret → downloading any backup = full 2FA bypass (attacker computes codes; token comes from logs or config).
- Login lockout keys on `ctx.Connection.RemoteIpAddress` (`AuthEndpoints.RemoteAddress`). Behind NPM all clients collapse into one bucket (one attacker locks out the operator); enabling forwarded headers without pinning trust allows `X-Forwarded-For` spoofing to dodge lockout entirely.
- `POST /api/auth/login`, `/api/security/totp/confirm`, `/api/security/totp/disable` call `ReadFromJsonAsync` inside `catch (JsonException)` only; a request **without** `Content-Type: application/json` throws `InvalidOperationException` → HTTP 500, and for login this escapes `RecordFailureAsync` — no delay, no lockout count (cheap spam vector). Confirmed live: both probes returned 500.
- No strength validation on an operator-supplied `--web-token` / `IDNET_WEB_TOKEN`.

Gate design confirmed sound and NOT touched by this plan: `UseSessionGate` precedes all routing (`WebServer.cs:208`), constant-time compares, sessions stored as SHA-256 hashes, ±1 window TOTP grace, exempt pair exactly `/api/auth/status` + `/api/auth/login`.

## Scope

Included:

1. **Token masking in logs** — replace the three `admin code: {token}` lines with a masked form (first 4 chars + `…`), update the usage text at `Program.cs:30`; add a one-line note that pre-existing day files may still contain old tokens → rotate the token when going public.
2. **Exclude `security.json` from backups** — `BackupService` skips it when creating archives; restore works without it (fresh boot reads "no file = 2FA off", re-enroll via UI or `--web-totp-reset`). Manifest/rows unchanged.
3. **Proxy-aware client IP** — new server option `--web-trust-proxy <IP|CIDR>` (+ env `IDNET_WEB_TRUST_PROXY`, repeatable): when set, ASP.NET `UseForwardedHeaders` (XFF + X-Proto) is enabled for requests whose connection peer matches the trust list only. Lockout keying and join-link URL/scheme generation then see real client IPs through NPM. Default unset ⇒ behavior byte-for-byte today's.
4. **JSON-body hardening** — catch `JsonException or InvalidOperationException` at all three auth endpoints (audit other `ReadFromJsonAsync` call sites too); login treats missing-content-type/malformed body as an ordinary failed login (`RecordFailureAsync`: uniform delay + lockout counting).
5. **Weak-token startup warning** — operator-supplied token shorter than 16 chars ⇒ leveled warn at start (generated 128-bit tokens never trip it); non-fatal.
6. **Docs** — knowledge-base guide: NPM setup (HTTPS proxy host → `127.0.0.1:<web-port>`, TLS cert, HSTS on, `proxy_buffering off` / long read timeout for `/api/events` SSE, matching `--web-trust-proxy` = NPM's IP/CIDR) + go-live checklist (enable TOTP BEFORE creating the public proxy host, rotate any token that ever appeared in old logs, use a ≥32-char generated token).

Excluded: native TLS or bind-address options in the server; redesign of query-string credentials (`?token=`/`?session=` SSE fallbacks); backup encryption; DNS-rebinding/Host-header validation; client-side logging changes.

## Acceptance Criteria

- [x] No log line (journal, stdout, day files) contains the full admin token after startup; masked form shows ≤4 leading chars. Authed `/api/logs` grep for the token returns nothing new.
- [x] A created backup tar.gz does not contain `security.json`; restore-from-backup still restores networks/clients/proxy state; existing archives are left untouched.
- [x] With `--web-trust-proxy <npm-ip>`: lockout follows the real client IP from XFF; requests arriving from an untrusted peer ignore XFF entirely (spoofed header cannot mint fresh buckets nor hide the true source). Without the flag: current behavior unchanged.
- [x] Login / confirm / disable with no Content-Type or malformed JSON answer 401/400 respectively (never 500), and login failures count toward the 5-per-60 s lockout regardless of body shape.
- [x] Starting with a short operator token emits one warn line; generated tokens emit none.
- [x] New tests cover all five behaviors above; `AuthWebApiTests` + `SecurityService` + `Totp` suites stay green; route-enumeration guard test updated if any route changes.
- [ ] Docs page committed; live re-audit battery passes against a server behind NPM with TOTP on: anonymous + raw-token probes → 401, path tricks consistent, e2e login→session→expiry works over HTTPS, SSE streams through NPM.

## Approach

1. **Masking** (`Program.cs`): helper `MaskToken(string t) => t.Length > 4 ? t[..4] + "…" : "…"` applied at lines 401/416/441; adjust usage text (line ~30) to say the code is printed masked and only once in full via… nowhere — it is never printed in full again; operators set their own token or read it from env.
2. **Backup exclusion** (`BackupService`): add `security.json` to the archive-skip list next to the backups dir; comment why (audit finding); test asserting absence inside the produced tar.gz plus restore round-trip without it.
3. **Forwarded headers**: parse trust list into `IPNetwork`s; in both Kestrel hosts configure `ForwardedHeadersOptions { ForwardedHeaders = XForwardedFor | XForwardedProto }` with `KnownProxies`/`KnownNetworks` from the option; wire as middleware first in `MapRoutes` so `RemoteAddress()` and join-link generation consume normalized values. Reject the flag when web UI is off (usage error).
4. **Body parsing**: widen catches; login's catch path sets `body = null` exactly like today's malformed-JSON branch, so failure accounting flows unchanged; same widening for confirm/disable (they answer their existing 400 messages). Grep sweep for other `ReadFromJsonAsync` sites and apply identically.
5. **Weak-token warn**: at web startup where the token is resolved (`Program.cs:385`), if operator-supplied and `< 16` chars → `ServerLog.Warn`.
6. **Docs + re-audit**: write the NPM guide under knowledge-base (near the web-api contract), then repeat this session's probe battery against a staging instance fronted by NPM (HTTP→HTTPS redirect on) and record results here.

## Alternatives Considered

- **Native TLS / bind-address option in idnet-server** — rejected: operator chose Nginx Proxy Manager for termination; keeps cert management out of the mesh binary.
- **Encrypting backup archives instead of excluding security.json** — rejected as heavier UX (passphrase management on every restore); exclusion restores the same posture with one line.
- **Replacing SSE query-string credentials with one-time tickets** — deferred to its own plan; audit-rated medium, not a blocker while sessions are short-lived and HTTPS-only via NPM.
- **Hard-fail on weak tokens** — rejected: breaks existing deployments' restarts; warn preserves operability.

## Risks & Open Questions

- Old day files / journald history keep previously logged full tokens until rotated — go-live checklist mandates token rotation; nothing in code can retroactively scrub them.
- Operators who lost their TOTP device after the exclusion change must re-enroll (`--web-totp-reset` or fresh setup) since backups no longer carry the secret — documented trade-off accepted during planning.
- `X-Forwarded-Proto` trust changes generated join-link URLs from `http://` to `https://` when enabled — verify UI flows still redeem links correctly behind NPM.
- Residual accepted risks (documented, not fixed here): query-string credential leakage into browser history/Referer, Host-header/DNS-rebinding trust, per-IP lockout still trivially rotated by an internet attacker (mitigated only by 1 s uniform delay + 5/min cap).

## Implementation Result

**Status:** completed · **Date:** 2026-10-30 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Mask admin token in logs + weak-token warning | done | `AdminToken.MaskToken` (first 4 chars + …; ≤4 → …; empty → `(none)`) applied to all three `admin code:` lines in Program.cs; usage text updated; one startup Warn for operator tokens <16 chars (generated never warn). New `AdminTokenLogTests` incl. live-server child asserting zero full-token occurrences in stdout/stderr/day files. |
| 2 | Exclude security.json from backup archives | done | `BackupService.CreateArchive` skips the exact data-dir-root `security.json` (nested names of that shape stay); class doc records reason + restore consequence (2FA comes up OFF → re-enroll via UI or `--web-totp-reset`). No server-side restore flow exists — host-side operation, documented. New exclusion test. |
| 3 | JSON-body hardening on auth endpoints | done | All seven `ReadFromJsonAsync` sites reviewed: AuthEndpoints ×3 now catch `InvalidOperationException` alongside `JsonException` (missing Content-Type ⇒ login = counted failed login with uniform delay; confirm/disable = their 400s); Clients/Backups/Proxy body reads likewise return defined client errors instead of raw 500; Downloads was already correct. Tests prove no-Content-Type login → 401 + counts toward lockout (loop to 429). |
| 4 | --web-trust-proxy forwarded headers | done | New repeatable flag / env `IDNET_WEB_TRUST_PROXY`; parsed by new `Web/ProxyTrust.cs` (IPs + CIDRs, fail-loud naming the bad entry); `UseForwardedHeaders(XFF|X-Proto)` installed at the very top of `MapRoutes` for BOTH loopback and mesh hosts only when set, stock implicit trust cleared so ONLY the operator list may rewrite a peer; unset ⇒ zero middleware, behavior unchanged. .NET 10 note: uses sanctioned `System.Net.IPNetwork` + `KnownIPNetworks` (`HttpOverrides.IPNetwork` is obsoleted). Tests: forged XFF from untrusted peers mints no buckets and cannot hide the source; through a trusted CIDR each forwarded IP gets an independent lockout budget; join-link scheme flips to https only via trusted peer. |
| 5 | Docs: NPM guide + knowledge-base refresh | done | New `knowledge-base/guides/web-admin-public-exposure.md` (NPM proxy host → 127.0.0.1 web port, TLS+Force SSL+HSTS, SSE buffering off — server already sends `X-Accel-Buffering: no`, `--web-trust-proxy` = NPM source IP/CIDR, go-live checklist, behavior-change table). Contradictions fixed in place across security-and-limitations, deploy-run, server.md, web-api-contract, file-logging, incident-log-analysis; index.md + log.md updated per knowledge-base skill. ~30 claims grep-verified against shipped code. |

**Changed areas:** `src/IdNet.Server` (Program.cs, Backup/, Web/ endpoints + ProxyTrust.cs + WebServer/WebOptions), `tests/IdNet.Tests` (AdminTokenLogTests, TrustProxyTests new; AuthWebApiTests, BackupServiceTests extended), `knowledge-base/` (guide + 6 refreshed docs), plans/.
**Verification:** final full `dotnet test`: 2214/2216 — the 2 failures (`SecurityServiceTests.Session_Create_Validate_Slide_And_Idle_Expiry`, `IntegrationTests.Full_Tunnel_Client_Egresses…Over_The_Relay`) are load flakes passing standalone, same family as baseline's single flake; every task filter re-run green by the orchestrator (Auth+mask 22/22, Backup 27/27, Auth 17/17, Auth+TrustProxy 22/22). Build: 0 warnings / 0 errors.
**Manual checks remaining:** live battery behind the operator's actual NPM (HTTPS redirect, HSTS header, SSE unbuffered through proxy, lockout following real client IPs); rotate any admin token that appeared in pre-fix log files before going public; enroll TOTP before creating the public proxy host. Follow-up noted out of scope: `scripts/install-service-linux.sh` help text still points operators at journalctl for the (now masked) admin code.

### Deviations worth knowing

- Weak-token Warn threshold is **<16 chars** (message recommends ≥32) — plan prose said "≥32 else warn"; shipped behavior is the warning bound, docs state it accurately.
- Mesh-listener `admin code:` lines share the unit-tested mask helper but only fire with a live overlay IP (unreachable in test sandbox) — covered by construction.
