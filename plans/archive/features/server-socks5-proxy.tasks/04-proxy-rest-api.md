# 04 — REST API: GET/PUT /api/proxy

**Status:** done
**Depends on:** 03
**Plan:** [Server SOCKS5 Proxy on the Mesh IP (+ inbound source-IP anti-spoofing)](../server-socks5-proxy.md)

## Description

Plan Approach step 4. NEW `src/IdNet.Server/Web/ProxyEndpoints.cs` with `Map(WebApplication app, WebOptions o)` using `ApiResults.Authorized/Ok/Err` (see `BackupsEndpoints.cs`). Add optional `Proxy: ProxyService? = null` to `WebOptions` (`src/IdNet.Server/Web/WebServer.cs` ~line 36), map it next to `BackupsEndpoints.Map`, pass it from `Program.cs`.

- GET → `{ enabled, port, username, hasPassword, allowMode: "all"|"selected", allowedDevices: [nodeIdHex], status: { state, endpoint?, reason?, activeConnections } }` — never the password or hash.
- PUT partial `{ enabled?, port?, username?, password?, allowMode?, allowedDevices? }` → 200 same shape, or 400 `{ error }`. When `Proxy` is null, behave like other optional features (e.g. backups) do.
- Document both endpoints in `knowledge-base/server/web-api-contract.md` (contract only; the full KB pass is task 06).

## Acceptance Criteria

- [ ] Web API tests (existing server web test fixture, e.g. alongside `MeshListenerWebApiTests`) green: 401 without token; GET shape and absence of password/hash/salt in the raw JSON; partial PUT keeps other fields; setting a password flips `hasPassword`; 400 cases (port, short password, enable without creds, bad allowMode).
- [ ] `web-api-contract.md` documents both endpoints.
- [ ] `dotnet build IdNet.slnx` clean; format check clean.

## Result

DONE.

Changes:
- `src/IdNet.Server/Web/ProxyEndpoints.cs` (new): `GET /api/proxy` + `PUT /api/proxy` (partial), Bearer-gated via `ApiResults`, 503 when `WebOptions.Proxy` is null (same convention as backups), `ArgumentException` → 400 `{ error }`, unknown `allowMode` / missing or mistyped JSON body → 400; the wire view is built field by field (`hasPassword`, never the hash/salt).
- `src/IdNet.Server/Web/WebServer.cs`: optional `Proxy: ProxyService? = null` appended to `WebOptions` (+ doc sentence); `ProxyEndpoints.Map` mapped right after `BackupsEndpoints.Map`.
- `src/IdNet.Server/Program.cs`: passes `Proxy: proxy` into `WebOptions`.
- `tests/IdNet.Tests/ProxyWebApiTests.cs` (new, 13 cases): 401 (GET + PUT), fresh-install GET shape, no password/hash/salt in raw JSON (GET + PUT), partial PUT keeps other fields + PUT shape == GET shape, hasPassword flip, enabled-without-exit-node reports `unavailable` + reason, 400 theory (port 80, port 70000, short password, enable without creds, bad allowMode, mistyped body) with config unchanged, 503 when not wired.
- `knowledge-base/server/web-api-contract.md`: new "Proxy" section with `GET /api/proxy` and `PUT /api/proxy` + a row in the endpoint → interface map.

GitNexus impact: server `WebOptions` constructor MEDIUM (14 direct callers, all tests/Program.cs) — the new parameter is optional and trailing, so no caller changes; `WebServer.MapRoutes` not resolvable in the index (UNKNOWN) — confirmed by text search it is called only from the WebServer ctor and the mesh-listener host.

Verification:
- `dotnet build IdNet.slnx` → 0 errors.
- `dotnet test tests/IdNet.Tests --filter "FullyQualifiedName~ProxyWebApiTests|FullyQualifiedName~BackupWebApiTests|FullyQualifiedName~ProxyServiceTests"` → 46/46 passed.
- `dotnet test tests/IdNet.Tests` → 1280 passed, 6 failed = exactly the documented baseline (DesiredConnectionSupervisorTests ×2, LogsWebApiTests, EmbeddedExitNodeTests, WinNetConfigTests, DesktopWebApiTests).
- `dotnet format IdNet.slnx style --verify-no-changes --include <the 4 .cs files>` → clean.
- `dotnet format IdNet.slnx whitespace --verify-no-changes --include <the 4 .cs files>` → clean except 3 findings in Program.cs on the comment lines inside the `new WebOptions(...)` argument list; verified they are pre-existing (identical findings on the HEAD version of Program.cs), not introduced here.

Deviations: PUT also maps a mistyped JSON body (JsonException) to 400 instead of letting it 500 — small robustness addition beyond the description.
