# 03 — ProxyService (config, hash, allow-list, lifecycle) + Program wiring

**Status:** done
**Depends on:** 02
**Plan:** [Server SOCKS5 Proxy on the Mesh IP (+ inbound source-IP anti-spoofing)](../server-socks5-proxy.md)

## Description

Plan Approach step 3. Model persistence on `src/IdNet.Server/Backup/BackupService.cs` (`BackupConfig`, `Config`, `UpdateConfig`, atomic tmp+move with 0600).

- NEW `src/IdNet.Server/Proxy/ProxyConfig.cs`: `ProxyConfig(bool Enabled, int Port, string? Username, ProxyPasswordHash? Password, ProxyAllowMode AllowMode, IReadOnlyList<string> AllowedDevices)`, `ProxyPasswordHash(string SaltB64, string HashB64, int Iterations)`, `enum ProxyAllowMode { All, Selected }`. Defaults: disabled, 1080, All, empty list.
- NEW `src/IdNet.Server/Proxy/ProxyService.cs`:
  - load/save `<data>/proxy.json` (missing/invalid → defaults + warning);
  - `UpdateConfig(...)` partial update with validation (port 1024-65535 and not the server's web/coordination/download ports; username + password ≥ 12 chars required to enable) → persist → apply;
  - password: `Rfc2898DeriveBytes.Pbkdf2(pw, salt16, 210_000, SHA256, 32)`; verifier compares the cached SHA-256 of the last accepted password with `CryptographicOperations.FixedTimeEquals`, falls back to PBKDF2; username compared in constant time too; a password change clears the cache;
  - device authorizer: source IP → NodeIdHex via `CoordinationServer.SnapshotMembers()` / `ClientStore.GetAssignedIps()`; reject unknown, revoked, `exit-node`; Selected mode requires membership; evaluated per connection;
  - own addresses: `PublicAddress.Current` + local interface addresses, refreshed on `PublicAddress.Changed`;
  - lifecycle: `AttachExitNode(...)` waits for `Startup`, binds if Up + enabled, rebinds on `OverlayIpChanged`; `Apply()` starts/stops/rebinds under a lock; logs listener start/stop and enable/disable; `Status` (state listening | stopped | unavailable, endpoint, reason, activeConnections). Make the exit-node dependency an injectable seam so tests do not need a TUN.
- `src/IdNet.Server/Program.cs`: construct after `EmbeddedExitNode.Launch`, independent of `--web`; attach (respect `cts`, mirror the mesh-web block ~330-375); dispose in `finally` before the exit node. `WebOptions` is task 04 — leave it unless trivially needed (then keep the parameter optional).

## Acceptance Criteria

- [ ] `ProxyServiceTests` green: persistence round-trip where the JSON contains no plaintext password; validation errors (low port, server's own port, short password, enable without creds); verify cache incl. invalidation on change and wrong password rejected; authorizer All / Selected / revoked / unknown / exit-node; apply transitions enable → listening, port change → rebind, disable → stopped (bind on loopback via the test seam); exit node not Up → `unavailable` with reason.
- [ ] File written with 0600 on Unix (OS-conditional test, or reuse/assert the same helper BackupService uses).
- [ ] `dotnet build IdNet.slnx` clean; a server smoke (`dotnet run --project src/IdNet.Server -- --help` or equivalent) shows no exceptions; format check clean.

## Result

DONE (uncommitted). GitNexus `impact(Serve, upstream)` = LOW (1 direct caller, no processes). No existing symbol besides `Serve` was edited; `Socks5Server` already exposed `ActiveConnections`/`LocalEndPoint`, so it was left untouched.

Changed files:
- NEW `src/IdNet.Server/Proxy/ProxyConfig.cs` — `ProxyAllowMode`, `ProxyPasswordHash`, `ProxyConfig` (+ `Default`: disabled/1080/All/[]), `ProxyStatus` (listening | stopped | unavailable, endpoint, reason, activeConnections).
- NEW `src/IdNet.Server/Proxy/ProxyService.cs` — proxy.json load (missing → defaults; unreadable/empty → defaults + warn; out-of-range port / enabled-without-creds sanitized with a warn) and atomic tmp+move save created 0600 (`UnixCreateMode` + `SetUnixFileMode`); `UpdateConfig(enabled?, port?, username?, password?, allowMode?, allowedDevices?)` validates (port 1024..65535, not a reserved server port; password ≥ 12; ≤ 255 bytes per RFC 1929; enable needs username + password) → persist → `Apply()`; PBKDF2-SHA256 (16-byte salt, 32-byte hash, 210_000 default, injectable for tests); verifier with constant-time username (SHA-256 digests) and cached SHA-256 of the last accepted password (FixedTimeEquals), PBKDF2 fallback, cache cleared on password/username change (generation guard against races); device gate `AuthorizeSource` (live members → persisted assigned IPs → record must exist, not revoked, not the exit node by node id or `exit-node[-xxxx]` name, Selected-mode membership); own addresses = `PublicAddress.Current` + local NIC addresses, 30 s cache dropped on `Changed`; lifecycle `AttachExitNode(EmbeddedExitNode|ProxyExitSource, ct)` (seam record `ProxyExitSource` → tests need no TUN), `Apply()` start/stop/rebind/keep serialized under a lock, never throws; `DisposeAsync`.
- `src/IdNet.Server/Program.cs` — `--web` port resolution moved up (unchanged semantics); `ProxyService` constructed after `EmbeddedExitNode.Launch`, independent of `--web`, with reserved ports {tcp, udp, web, dl}, leveled log → ServerLog; `AttachExitNode(exitNode, cts.Token)` fire-and-forget; a `proxy :` banner line; disposed in `finally` before the exit node. `WebOptions` untouched (task 04).
- NEW `tests/IdNet.Tests/ProxyServiceTests.cs` — 22 tests: defaults; round trip (JSON has no plaintext, iterations + camelCase enum persisted, reload verifies); invalid file → defaults + warn; 0600 (skipped on Windows); bad ports (80, 1023, 65536, coordination, web, download); short password; enable without creds; verify cache + wrong password + wrong username + invalidation on change; authorizer All / Selected / unknown / no-record / revoked / exit-node (name and node id); enable → listening, port change → rebind, disable → stopped (loopback); bind after Startup + rebind on OverlayIpChanged; exit node Disabled → unavailable with reason; bind failure → unavailable, not fatal.

Verification:
- `dotnet build IdNet.slnx` → Build succeeded, 0 errors.
- `dotnet test tests/IdNet.Tests --filter "FullyQualifiedName~ProxyServiceTests"` → 22/22 passed (~4 s).
- `dotnet test tests/IdNet.Tests` → 1267 passed, 6 failed = exactly the known baseline (DesiredConnectionSupervisorTests x2, DesktopWebApiTests.Stats_Idle…, EmbeddedExitNodeTests.Up_Path…, LogsWebApiTests.No_Params…, WinNetConfigTests.Best_Route…).
- `dotnet format IdNet.slnx whitespace|style --verify-no-changes --include <the 4 files>` → clean (exit 0).
- Smoke: `dotnet run --no-build --project src/IdNet.Server -- --help` prints usage; `-- --tcp 17444 --udp 17444 --data .tmp/proxy-smoke --web 18787` for ~12 s prints `proxy      : off   (managed in the web ui)`, 0 exception lines (the repeated `[backup] … being used by another process` lines are a pre-existing Windows-only log-file lock, unrelated).

Deviations:
- A missing proxy.json yields defaults silently (no warning, nothing written until the first change) — warning on every proxy-less boot would be noise; unreadable/empty files do warn.
- The 0600 test is OS-conditional and returns early on Windows (this host), so the Unix mode branch was only exercised by code review here.
- Listener start/stop lines come from `Socks5Server` itself (`socks5: listening on …` / `socks5: stopped listening on …`); `ProxyService` adds `[proxy] enabled/disabled from the web ui` and `[proxy] cannot bind …` (Error).
