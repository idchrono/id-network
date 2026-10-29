---
type: feature
status: completed
created: 2026-10-29
updated: 2026-10-29
---

# Server web admin 2FA: admin token + TOTP sessions (phase 1, server only)

## Status: Completed (2026-10-29 — 2a1a802)

## Summary

Add optional two-factor authentication to the idnet-server web management surface. Today every API endpoint is guarded by a single static bearer token (`--web-token`, checked in `ApiResults.Authorized()`); anyone who obtains it can read device names/IPs and mint new client configs with full join capability. With this feature the operator enables TOTP (RFC 6238, Google Authenticator-compatible) in a new **Security** tab; from then on the raw token only authenticates `POST /api/auth/login`, which additionally requires a valid 6-digit code and returns a short-lived session token that all other endpoints accept. When 2FA is off, behaviour is byte-for-byte what it is today — fully backward compatible. Phase 1 touches the server only; mesh data plane and clients are not affected.

## Context

- Current gate: `src/IdNet.Server/Web/ApiResults.cs` → `Authorized(HttpContext, string expected)` — constant-time token compare with a `?token=` query fallback for SSE (`EventsEndpoint`). Called per-endpoint from `BackupsEndpoints.cs`, `ClientsEndpoints.cs`, `DownloadsEndpoints.cs`, `ProxyEndpoints.cs`, etc., all mapped through `WebServer.MapRoutes(app)` which serves both the loopback host and the mesh host (full parity by construction).
- `WebOptions` record (`src/IdNet.Server/Web/WebServer.cs`) carries `Token` into both hosts.
- Persistence convention: `<data>/networks.json`, `<data>/clients.json` (see `Program.cs`, `--data DIR` / `IDNET_DATA_DIR`).
- Lockout pattern to reuse conceptually: `src/IdNet.Core/Net/Socks5Server.cs` — failed-auth delay + N failures in window → source lockout.
- Server UI: Vite/React SPA in `src/IdNet.Server/Web/ui/src` — token gate (`App.tsx` `#gate`, stores token in localStorage via `store.tsx`), tab shell (`TabBar.tsx`, pages under `components/`), API client `api.ts`. `qrcode` npm package is already a dependency (used by join flow) — reusable for the TOTP provisioning QR.
- `knowledge-base/core/security-and-limitations.md` lists web-UI hardening in its roadmap; this feature closes the 2FA part of it.

## Scope

**Included:**
- TOTP secret lifecycle: setup → confirm → enabled → disable, persisted in `<data>/security.json`.
- Login endpoint issuing in-memory session tokens (30 min sliding TTL), consumed by every existing endpoint when 2FA is on.
- Per-source lockout on login attempts.
- Security tab in the server web UI; code input on the existing token gate.
- CLI reset flag `--web-totp-reset`.
- Unit tests (TOTP vectors, gate behaviour, login/session/lockout, endpoints) and security-doc update.

**Excluded:**
- Any change to mesh clients, wire protocol, join links, or data-plane registration.
- Backup/recovery codes (deliberately rejected; `--web-totp-reset` is the recovery path).
- HTTPS/TLS, per-device admin tokens, audit log (roadmap items, separate work).
- Passkeys/FIDO2, other second factors.

## Acceptance Criteria

- [x] With 2FA disabled (default): every existing request works exactly as before with only the bearer token / `?token=` SSE fallback; no new required fields anywhere.
- [x] Security tab shows status "disabled" → Enable generates a secret, renders an `otpauth://` QR + manual base32 entry; TOTP is enabled only after the operator confirms one valid current code.
- [x] With 2FA enabled: any API call carrying only the raw admin token gets 401; `GET /api/auth/status` reports `{totpRequired:true}` without auth; the UI gate shows a 6-digit code field alongside the token.
- [x] Correct token + code within ±1 time step returns a session token that authorizes all endpoints (header Bearer and `?session=` for SSE) until it expires.
- [x] Session TTL is 30 minutes sliding — activity extends expiry; idle >30 min forces re-login; server restart drops all sessions.
- [x] Wrong code or wrong token at `/login`: constant delay on failure; 5 failures from one source within the window lock that source out for the lockout duration (mirrors `Socks5Server`). Neither response body nor logs reveal which half failed.
- [x] Disable requires a currently-valid TOTP code through the authenticated session.
- [x] `--web-totp-reset` starts the server with TOTP disabled and the stored secret erased (host-access recovery path), logged once at startup.
- [ ] The mesh-host web listener enforces the identical gate (same routes, same session store).
- [x] `security.json` never appears in backups listing as world-readable beyond the existing `<data>` dir convention; neither secret nor valid codes appear in any HTTP response other than setup, nor in logs.
- [x] Unit tests: RFC 6238 test vectors; gate matrix (2FA off/on × token/session/SSE query); login success/failure/lockout/expiry; setup→confirm→disable flow; reset flag.

## Approach

1. **TOTP core** — new `src/IdNet.Core/Security/Totp.cs`: RFC 6238 (HMAC-SHA1, 6 digits, 30 s step) + base32 encode/decode + `GetUri(secret, label)` building the `otpauth://totp/...` URI. Verify accepts window ±1 step, constant-time compare. No NuGet dependencies. Unit-test against the RFC's SHA-1 test vectors.

2. **Security service** — new `src/IdNet.Server/SecurityService.cs`: holds enabled flag, TOTP secret, issuer label; loads/saves `<data>/security.json` (same write pattern as `clients.json`). Owns the session store: `ConcurrentDictionary<tokenHash, expiry>`, random 32-byte tokens (store hash only), 30-min sliding TTL refreshed on validation, periodic sweep. Owns per-source lockout counters for login (delay + 5-in-window → lockout, thresholds mirroring `Socks5Server`).

3. **Auth endpoints** — new `src/IdNet.Server/Web/AuthEndpoints.cs`, mapped inside `MapRoutes` so loopback and mesh hosts get them identically:
   - `GET /api/auth/status` — public, returns `{totpRequired}`.
   - `POST /api/auth/login {token, code}` — checks lockout → token (constant time) → TOTP when enabled; success creates a session `{session, expiresAt}`; failure = uniform 401 after delay.
   - Security management (behind the normal gate): `POST /api/security/totp/setup` (generate secret, return it + otpauth URI; not yet enabled), `/confirm {code}` (validates once, then flips enabled + persists), `/disable {code}` (requires valid current code).

4. **Gate change** — extend `ApiResults.Authorized(ctx, expected)` into a single check that also consults `SecurityService`: if TOTP disabled → today's logic unchanged; if enabled → raw admin token accepted only at `/login`, otherwise require a live session token (header or `?session=` query for SSE). All existing call sites keep working through this one function; add an assertion-style test enumerating every mapped route to prove none bypasses the gate.

5. **Wiring** — `WebOptions` gains the `SecurityService` reference; `Program.cs` constructs it from `<data>/security.json`, parses `--web-totp-reset` (documented in usage text next to `--web-token`).

6. **UI** (`src/IdNet.Server/Web/ui/src`):
   - `App.tsx` gate: on mount fetch `/api/auth/status`; when `totpRequired`, render a 6-digit input beside the token field and submit both to `/api/auth/login`; store the returned session token where the admin token is stored today (`store.tsx`, localStorage) and treat 401 as "back to gate".
   - `api.ts`: send whatever credential the store holds (unchanged shape); add login/status/security calls.
   - New `components/SecurityPage.tsx` + `TabBar.tsx` entry: status card, Enable flow (QR via existing `qrcode` dep + copyable secret + confirm-code input), Disable with code prompt.

7. **Docs & tests** — update `knowledge-base/core/security-and-limitations.md` web-UI section (2FA exists now; note TOTP over plain HTTP protects against a stolen token but not an on-path attacker sniffing a live login — HTTPS stays on the roadmap). Tests per Acceptance Criteria in `tests/IdNet.Tests` (pattern: `ProxyWebApiTests.cs` for endpoint-level, plus pure `TotpTests`).

```mermaid
sequenceDiagram
    participant U as Browser UI
    participant S as idnet-server
    Note over U,S: BEFORE
    U->>S: GET /api/clients (Bearer admin-token)
    S-->>U: 200 data
    rect rgb(200,230,255)
    Note over U,S: AFTER, 2FA enabled — NEW steps marked
    U->>S: GET /api/auth/status            NEW
    S-->>U: {totpRequired:true}
    U->>+S: POST /api/auth/login {token,code}   NEW (lockout guarded)
    S-->>-U: {session, expiresAt}
    U->>S: GET /api/clients (Bearer session)
    S-->>U: 200 data   (raw admin token → 401)
    end
```

## Alternatives Considered

- **TOTP code on every request (stateless)** — worst UX: the SPA's fetches break whenever the 30 s window passes while a tab is open; SSE would leak codes into query strings; caching the code in the browser to fix this is an uncontrolled pseudo-session. Lost to sessions.
- **TOTP only on dangerous operations (mint/revoke/backups), reads by bare token** — leaves the full read-side compromise the security doc calls out (device names, IPs, topology); two authorization paths multiply gate-mistake surface; still needs state (short-lived confirm tokens). Lost to the uniform gate.
- **Passkeys/FIDO2** — heavy new dependencies and browser API for phase 1; user chose Google Authenticator/TOTP.
- **NuGet TOTP library (e.g. Otp.NET)** — the codebase deliberately avoids extra dependencies; RFC 6238 SHA-1 is ~60 lines with vectors available.
- **Backup/recovery codes** — explicitly rejected by the operator; `--web-totp-reset` is the recovery path instead.

## Risks & Open Questions

- **Self-lockout**: no backup codes ⇒ losing the authenticator requires host access + `--web-totp-reset`. Accepted consciously; must be stated loudly in the Security tab confirmation dialog.
- **Clock skew**: ±1 step tolerates ≤30 s drift; a badly skewed server clock makes all logins fail — surface a hint when setup-confirm fails repeatedly ("check server time").
- **Plain HTTP transport**: unchanged limitation — 2FA defeats a stolen static token but an on-path attacker can sniff a live login (token+code together). Documented; HTTPS remains roadmap.
- **Gate bypass risk**: enforcement lives in one function, but a future endpoint forgetting to call it would silently bypass 2FA — mitigated by the route-enumeration test from step 4.
- Deferred: making session TTL configurable; audit logging of enable/disable/login events.

## Implementation Result

**Status:** completed · **Date:** 2026-10-29 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | TOTP core (IdNet.Core) | done | `src/IdNet.Core/Security/Totp.cs` — RFC 6238 + base32 + otpauth URI, no NuGet; 24 tests incl. all Appendix B SHA-1 vectors |
| 2 | SecurityService | done | `src/IdNet.Server/SecurityService.cs` — secret lifecycle, `<data>/security.json` atomic persistence (0600), RAM sessions (SHA-256 hashes, 30-min sliding TTL, sweep, cap), per-source lockout; 16+3 tests |
| 3 | Auth endpoints + central session gate + wiring | done | `AuthEndpoints.UseSessionGate` middleware inside `MapRoutes` (loopback + mesh inherit it); `/api/auth/status`, `/api/auth/login`; additive `Authorized()` honor of the gate key; optional `WebOptions.Security`; route-enumeration guard test; 9 HTTP tests |
| 4 | Security management endpoints + `--web-totp-reset` | done | `/api/security/totp/setup·confirm·disable` + `/api/security/status` behind the gate; reset extracted as `SecurityService.ResetTotpState`, applied pre-boot in `Program.cs`, documented in usage text; headless smoke: enable via curl → restart with flag → token-only restored |
| 5 | UI login gate | done | Gate fetches `/api/auth/status`, conditional 6-digit field (`one-time-code`), session-path submit persists only the session token; SSE sends credential under both `?token=` and `?session=`; uniform "invalid token or code"; 4 new vitest cases |
| 6 | UI Security tab | done | `components/SecurityPage.tsx` + TabBar entry — status card, QR setup (`qrcode`), copyable secret, confirm/disable prompts, no-backup-codes warning asserted before confirm; 6 new vitest cases |
| 7 | Update knowledge-base | done | `core/security-and-limitations.md` (web-UI section + roadmap) and `server/web-api-contract.md` (auth endpoints, session semantics, gate scope) rewritten per shipped code; `index.md`/`log.md` bookkeeping |

**Changed areas:** IdNet.Core (new Security/TOTP); IdNet.Server (SecurityService, AuthEndpoints, WebServer gate+options, Program wiring/flag); server SPA (gate, store/api, Security page, fakeServer); tests (+52 C# / +10 vitest); knowledge-base docs.
**Verification:** `dotnet build IdNet.slnx` clean; full `dotnet test`: 2198/2199 green in parallel run — the single failure (`MeshNodeLocalEgressTests`, pre-existing mesh-timing flake unrelated to web/auth paths) passes in isolation; UI: `npm run build` clean, vitest 54/54. Orchestrator additionally fixed a gap found at review: backup-download `<a href>` now sends both credential slots like SSE (worked around 2FA-enabled 401).
**Manual checks remaining:** real Google Authenticator scan of the setup QR on a phone; browser pass of the gated login + Security tab via `npm run dev:demo` at 400/768/1280 px dark+light; live restart drops sessions → re-login required; **mesh-host runtime proof** — parity is by construction (single `MapRoutes`) but no overlay-bound runtime test was executed (AC left unticked accordingly).

Note: backups are a tar.gz of the whole data dir, so `security.json` rides existing backup protection exactly like the network PSK — losing a backup also hands over the TOTP secret (same trust level as before for that artifact).
