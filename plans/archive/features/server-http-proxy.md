---
type: feature
status: completed
updated: 2026-10-22
created: 2026-10-22
---

# Server HTTP proxy alongside SOCKS5 on the mesh IP

## Status: Completed (2026-10-22 — 83577f0)

> Implemented 2026-10-22 (all four tasks, orchestrator-direct after two subagent deaths) — see Implementation Result below.

## Summary

The server's proxy (`ProxyService`) today speaks only SOCKS5 (RFC 1928/1929) bound to the embedded exit node's overlay IP. Add an **HTTP forward proxy** on its own port of the same overlay IP, so mesh peers can point `http_proxy` / `https_proxy` at the server: absolute-form requests (`GET http://host/...`) are forwarded verbatim and `CONNECT host:port` tunnels HTTPS — with the same device gate, username/password (HTTP Basic), lockout, connection limits and public-internet-only destination filter as SOCKS.

## Context

- Existing subsystem (see `knowledge-base/features/socks-proxy/socks-proxy.md`, archived plan `plans/archive/features/server-socks5-proxy.md`):
  - `src/IdNet.Core/Net/Socks5Server.cs` — listener, per-connection gates (overlay source → lockout → device gate → limits), handshake under deadline, destination-filtered connect, half-close relay.
  - `src/IdNet.Server/Proxy/ProxyService.cs` + `ProxyConfig.cs` — proxy.json persistence (atomic tmp+move, 0600), PBKDF2 credentials with verified-credential cache, device gate (`AuthorizeSource`), lifecycle bound to the exit node's overlay IP.
  - `src/IdNet.Core/Net/Socks5DestinationFilter.cs` — public-internet-only egress policy (reused as-is).
  - API: `GET/PUT /api/proxy` in `src/IdNet.Server/Web/ProxyEndpoints.cs`; UI tab `Web/ui/src/components/ProxyPage.tsx`.
- Decisions from find-a-way (settled): full forward scope (CONNECT + absolute-form); separate port with its own toggle; same username/password via `Proxy-Authorization: Basic` (+ lockout); no TLS on the proxy listener (mesh AEAD already encrypts).
- GitNexus index is 61 commits behind HEAD (`Socks5Server`/`ProxyService` not in graph) — re-index before editing and run impact/detect_changes per `CLAUDE.md`.

## Scope

**Included:** plaintext HTTP forward proxy (CONNECT + absolute-form URI), own port default **3128**, independent enable toggle, Basic auth with the existing credentials, lockout/limits mirroring SOCKS semantics (per-listener counters), destination filter identical to SOCKS, config/API/UI/status surface for both protocols, tests and knowledge-base updates.

**Excluded:** TLS on the proxy listener; origin-form requests (`GET /path` without a proxy — 400); CONNECT-UDP/WebSocket-specific handling beyond raw tunneling (WebSocket rides CONNECT fine); per-user credentials; PAC files; HTTP response rewriting/inspection; client-side changes (apps are configured externally via env/browser).

## Acceptance Criteria

- [ ] With `httpEnabled` and the exit node Up, mesh peers reach `<overlay-ip>:<httpPort>`; non-overlay sources are dropped before any auth exchange; with it off nothing binds.
- [ ] A browser/app pointed at the proxy (`https://…` via CONNECT, `http://…` via absolute-form) gets correct responses through the server.
- [ ] Missing/bad credentials ⇒ `407 Proxy Authentication Required` + `Proxy-Authenticate: Basic`; 5 failed logins from one source within 60 s lock it out for 5 min (connections closed immediately), with a 1 s delay per failure — same numbers as SOCKS.
- [ ] Every destination address passes the existing filter; denied ⇒ HTTP 403, connect failures ⇒ 502/504 mapping; mesh/LAN/server/self addresses unreachable through it.
- [ ] `Proxy-Authorization` (and hop-by-hop headers) never forwarded upstream; credentials never logged.
- [ ] SOCKS behavior unchanged: all existing `Socks5ServerTests`, `ProxyServiceTests`, `ProxyWebApiTests` pass with only mechanical updates for the new config/status shape.
- [ ] Old `proxy.json` without HTTP fields loads as defaults (`httpEnabled=false`, port 3128); a file written by the new server is ignored-gracefully by an old one (unknown JSON members skipped).
- [ ] UI Proxy tab shows both protocols with independent enable + port controls and per-listener status; `web-api-contract.md` and the socks-proxy knowledge page updated.

## Approach

1. **Core: `src/IdNet.Core/Net/HttpProxyServer.cs` (new)** — modeled on `Socks5Server`, self-contained (own limits counters + lockout table, same defaults from a reused `Socks5Options`; per-listener caps are acceptable at this scale):
   - Ctor mirrors Socks5: `(IPEndPoint bind, options, Func<IPAddress, ProxyPeer?> authorizeSource, Func<string,string,bool> verifyCredentials, Socks5DestinationFilter filter, log, allowLoopbackTests)`; binds in ctor, `DisposeAsync` closes listener + all relays.
   - Per connection: overlay-source check → lockout check → device gate → limits (all before parsing), then read request line + headers under the handshake deadline with a header-size cap (~8 KB).
   - Auth: require `Proxy-Authorization: Basic`; decode/verify via the injected verifier; failure ⇒ record lockout failure, 1 s delay, `407` challenge. Success strips the header (plus other hop-by-hop headers) before anything goes upstream.
   - `CONNECT authority`: resolve + filter every candidate address, dial only the first validated one (`ConnectTimeout`), reply `HTTP/1.1 200 Connection Established`, then raw relay until EOF. Errors map to status codes: denied ⇒ 403, connect refused/unreachable ⇒ 502, timeout ⇒ 504.
   - Absolute-form `METHOD http://host[:port]/path HTTP/1.x`: same resolve/filter/dial; forward the original request line + remaining headers verbatim after header stripping; raw bidirectional relay (no keep-alive loop needed — end-to-end HTTP rides the pipe). Anything else (origin-form, garbage) ⇒ 400.
   - Reuse `Socks5Peer`/limits patterns from Socks5Server; extract only trivially shared helpers if it stays mechanical (`ReadExactAsync`, relay pump), otherwise duplicate them here — do not restructure SOCKS beyond that.

2. **Config: `ProxyConfig.cs` / `ProxyService.StoredFile`** — add `HttpEnabled bool` (default false) and `HttpPort int` with new const `DefaultHttpPort = 3128`. Independent toggles: existing `enabled` keeps meaning "SOCKS5 on"; HTTP binds when `httpEnabled && exit node Up`, regardless of the SOCKS toggle. Credentials remain required if either protocol is enabled (extend that validation).

3. **`ProxyService.cs`** — second field `_httpServer`; `UpdateConfig(…, bool? httpEnabled = null, int? port/httpPort…)` validates both ports (`ValidatePort`: 1024..65535 + reserved-ports refusal) and rejects socks-port == http-port; persists then applies live. `Apply()` computes the desired endpoint per protocol from one exit-node state read: start/stop/rebind each listener independently (overlay-IP change rebinds both). Load(): clamp out-of-range HTTP port, same credential rule as today.

4. **Status shape (`ProxyConfig.cs`, `ProxyEndpoints.View`)** — replace single-endpoint status with per-listener list; state derives: any bound ⇒ `listening`; none but ≥1 enabled ⇒ `unavailable` + reason (first bind failure/waiting message); neither enabled ⇒ `stopped`:
   ```jsonc
   { "enabled": true, "port": 1080, "httpEnabled": false, "httpPort": 3128, … ,
     "status": { "state": "listening", "reason": null,
       "listeners": [ { "protocol": "socks5", "endpoint": "…:1080", "activeConnections": 3 } ] } }
   ```

5. **API (`ProxyEndpoints.cs`)** — PUT body gains `httpEnabled`, `httpPort`; GET returns the new shape (password stays write-only). Same ArgumentException→400 mapping.

6. **UI (`Web/ui/src/components/ProxyPage.tsx` + tests)** — an HTTP section mirroring the SOCKS one: enable checkbox, port input, status line per listener from `status.listeners`. Update `__tests__/proxy-page.test.tsx`, rebuild UI bundle as the repo's build step requires.

7. **Program.cs** — startup banner reports both protocols/ports according to config (`http on …` when enabled). Reserved-ports wiring unchanged (the new port is refused if it collides with server ports; socks/http collision caught in UpdateConfig).

8. **Tests**:
   - New `HttpProxyServerTests.cs`: CONNECT echo round-trip; absolute-form GET reaches a test upstream byte-for-byte minus stripped headers; 407 without/with wrong credentials + lockout after threshold (and immediate close while locked); denied destination ⇒ 403 via filter seam (`allowLoopbackTests` like socks tests); origin-form ⇒ 400; header-cap and handshake timeout enforced; global/per-device caps.
   - `ProxyServiceTests`: persistence round-trip of new fields; legacy proxy.json defaults; independent toggles (http-only binds http listener only); port validation incl. reserved + cross-protocol collision; status/listeners derivation across states.
   - `ProxyWebApiTests` updated for the wire shape; UI test update from step 6.

9. **Docs**: extend `knowledge-base/features/socks-proxy/socks-proxy.md` (title → proxy on the mesh IP: SOCKS5 + HTTP) and the `/api/proxy` section of `knowledge-base/server/web-api-contract.md`.

**Process gates:** re-index GitNexus first (`node .gitnexus/run.cjs analyze --index-only`), impact-upstream before touching `ProxyService.Apply`/status, `detect_changes --scope all` on every commit (per CLAUDE.md); pre-commit hook runs `dotnet format`.

Before / after — listener wiring:

```mermaid
flowchart LR
    subgraph Before
        PS1[ProxyService] --> S1[Socks5Server<br/>overlay-ip:port]
    end
    subgraph After
        PS2[ProxyService] --> S2[Socks5Server<br/>overlay-ip:socksPort]
        PS2 --> H2["HttpProxyServer NEW<br/>overlay-ip:httpPort"]
        G2["device gate + credentials<br/>(shared)"] -.-> S2
        G2 -.-> H2
    end
```

## Alternatives Considered

- **Single-port multiplex (first-byte sniff 0x05 vs HTTP)** — one endpoint/status, but edits the shipped SOCKS parser hot path and makes client misconfig silent; separate port is standard and transparent. Rejected.
- **Anonymous HTTP side** (device gate only) — simpler clients, but drops credential + lockout defense-in-depth and diverges from SOCKS UX. Rejected by user decision.
- **TLS on the proxy listener** — needs cert management; redundant over mesh AEAD. Out of scope.
- **Shared access-guard extraction for cross-protocol global limits/lockout state** — one true 256-global cap and shared lockout, but restructures shipped Socks5Server internals for modest gain at this scale (worst case 2× caps). Deferred; per-listener counters documented instead.

## Risks & Open Questions

- Status wire shape changes (`endpoint`/`activeConnections` → `listeners[]`) — server API and its own UI ship together, but any external script reading `/api/proxy` must be updated at deploy time (note in release).
- Basic auth carries credentials base64-encoded: acceptable because the listener is mesh-only + plaintext-by-design like SOCKS; documented in trust model.
- `MaxCredentialBytes = 255` stays (shared credential with RFC 1929); HTTP clients with longer creds are rejected at config time anyway.
- GitNexus index staleness: exact impact numbers unavailable until re-indexed — run the gates above before edits/commits.

## Implementation Result

All four tasks done in one run; changes left uncommitted for review.

- **01 Core** — `src/IdNet.Core/Net/HttpProxyServer.cs` (new): CONNECT + absolute-form http:// forwarding, Basic auth with free 407 challenge on a missing header and counted failures otherwise, hop-by-hop stripping, Latin-1 byte-exact head round-trip, status codes 407/431/502/504/403/400; own counters mirroring SOCKS limits. `tests/IdNet.Tests/HttpProxyServerTests.cs` — 13 tests.
- **02 Server/API** — ProxyConfig + HttpEnabled/HttpPort (default 3128) and status reshaped to `{state, reason?, listeners[]}`; ProxyService runs the two listeners independently from one exit-node read with per-protocol bind reasons joined into Status.Reason, cross-port collision refused ("cannot share a port"), credentials required when either toggle is on; PUT body + View carry httpEnabled/httpPort and status.listeners[]; startup banner lists both ports. Tests: 6 new service tests + API shape/400 coverage (EndpointOf helper).
- **03 UI** — Proxy tab gains the HTTP checkbox/port fields, one status line per protocol (`#proxy-status-socks5` / `#proxy-status-http`, disabled protocols stay "stopped" while an enabled-but-unbound one shows the reason), password-less env-var hint; vitest 19/19; server bundle rebuilt via scripts/ui-build.sh (client Core bundle diff was rebuild noise over untouched sources → reverted).
- **04 Knowledge base** — socks-proxy.md retitled "Proxy on the mesh IP (SOCKS5 + HTTP)" with a full HTTP section, web-api-contract.md /api/proxy rewritten for both plans, server.md section extended, index blurb + log entry.

Verification: `dotnet test IdNet.slnx` **1306/1306** green (baseline 1286); Proxy-filtered run 56/56; vitest **19/19**; vite build clean. Manual mesh checks from the plan's task list remain for a live deployment: browser pass of the Proxy tab, `curl -x http://<overlay-ip>:3128 --proxy-user u:p https://ifconfig.me` and the plain-http variant, 407 without creds, lockout after 5 bad logins closing connections on that listener only.
