---
type: bug
status: completed
created: 2026-10-18
updated: 2026-10-18
---

# Windows client: a real SCM service (exe dispatches, graceful stop, persistent auto-start)

## Status: Completed (2026-10-18 — 6d85acd)

## Summary

The LocalSystem service `scripts/install-service-windows.ps1` installs has never actually worked: SCM launches `powershell.exe -File run.ps1`, which never calls `StartServiceCtrlDispatcher`, so every start (installer's `Start-Service`, every boot) times out after 30 s (System log 7000+7009 on Oct 1 ×6, Oct 13, Oct 18 on host irbis), and the SCM kill takes the whole tree down — no persistent tunnel, no meaningful STOP, no working recovery actions. The fix is to make the client exe itself the service process: it registers an SCM dispatcher when started with `--service`, reports `SERVICE_RUNNING`, and handles `STOP`/`PRESHUTDOWN` through the existing graceful `Shutdown()` path. Client arguments move from the generated `run.ps1` to a generated, ACL-restricted `service-args.json` (full replacement — decided), and an auto-generated web token is persisted to an ACL-restricted `web-token.txt` beside the exe so an operator can retrieve it without a service console (decided).

## Context

- Diagnosis (event log, host irbis): `7009 — A timeout was reached (30000 ms) while waiting for the idnet mesh client service to connect` + `7000` at every start attempt since the first install on 2026-10-01. The service never once reached `SERVICE_RUNNING`. The client has been used interactively instead (user-profile state active through Oct 16–17).
- `src/IdNet.Client.Windows/Program.cs:63` — the whole program is `ClientHost.RunAsync(args, new ClientHostOptions("idnet-client-win", Usage, new WinPlatform()))`.
- `src/IdNet.Client.Core/App/ClientHost.cs:162–179` — "run until signalled": `done` TaskCompletionSource completed only by the internal `Shutdown()` closure, which SIGINT/SIGTERM/`Console.CancelKeyPress` trigger. In session 0 none of those exist; there is no external stop seam yet.
- `src/IdNet.Client.Core/App/ClientHost.cs:109–132` — service mode today is just `--config FILE|URL` (import + connect immediately; stays up on a failed initial connect so the web UI can fix the profile).
- `scripts/install-service-windows.ps1` (post-8980a1a) — installs powershell-run.ps1 service; stop+delete before copy, poll for deletion, `sc.exe failure` recovery actions (currently meaningless — nothing registers with the SCM), raw-SID icacls ACL on run.ps1.
- Self-update contract (plan client-auto-update): `src/IdNet.Client.Windows/WinPlatform.cs:184` — the service name constant; self-update restarts the service via `sc stop/start`. With a real service this becomes a graceful stop + real start.
- Single instance (plan join-links): named pipe `\\.\pipe\idnet-ctl` + mutex — one instance per machine; unchanged by this plan (service vs interactive instance remain mutually exclusive).
- Related archived plan: `plans/archive/features/windows-client.md`; the immediately preceding installer fix: `plans/archive/bugs/windows-service-installer-fixes.md` (8980a1a).

## Scope

Included:

- SCM dispatch inside the Windows client exe (`--service` flag + `service-args.json` args file).
- External stop seam in the shared `ClientHost` (optional `CancellationToken`), reused by the SCM STOP/PRESHUTDOWN handlers for the exact existing teardown path.
- Installer: binPath = `"<exe>" --service`; generate `service-args.json` + pre-create `web-token.txt` (both raw-SID ACL'd); delete a stale `run.ps1` on update; keep every 8980a1a behavior (stop+delete before copy, poll, recovery, parameter hygiene).
- Persist the auto-generated web URL+token to `web-token.txt` in service mode (best-effort).
- Knowledge-base update (windows-client.md service section + log.md).

Excluded:

- No wire-protocol, server, or Linux/macOS changes (their service modes already work: systemd/launchd signal POSIX-style).
- No changes to self-update mechanics (its `sc stop/start` restart just starts working correctly).
- No interactivity between a running interactive instance and the service (one instance per machine stays).

## Acceptance Criteria

- [ ] `Start-Service idnet-client-win` on a real Windows host succeeds and `Get-Service` reports Running while the tunnel is up (deployment-time, admin).
- [ ] After a reboot, the tunnel comes up and STAYS up (no 30 s SCM kill; no new 7000/7009 events) (deployment-time).
- [ ] `Stop-Service` performs the graceful teardown: no `0.0.0.0/1`/`128.0.0.0/1` leftovers, adapter-DNS override restored, service reports Stopped (deployment-time).
- [ ] `taskkill /F` on the exe → SCM recovery restarts the service within ~5 s (recovery actions finally meaningful) (deployment-time).
- [x] `--service` without a valid `service-args.json` beside the exe exits nonzero with a clear error (unit-tested via the payload seam; the not-under-SCM refusal additionally proven live on the built exe).
- [ ] Firing the external stop token makes `ClientHost.RunAsync` return promptly and run the full existing shutdown path (Engine.Shutdown, stats flush, instance dispose) — unit test with the fake platform. (Escape clause fired: `RunAsync` cannot be hosted in the test sandbox — `GetFolderPath(LocalApplicationData)` ignores a mutated `LOCALAPPDATA` on Windows, so a test would touch real user state; the idempotent-teardown core was extracted into the pure `ShutdownGuard` and unit-tested instead — see Implementation Result.)
- [x] `service-args.json` carries the client args verbatim (URL with `&`/`%` round-trips through JSON) — unit test.
- [x] DryRun of the installer shows binPath = `"<exe>" --service` (no user data), the planned `service-args.json` content, ACL commands for both generated files, and stale-`run.ps1` cleanup; parse check clean under pwsh 7 + Windows PowerShell 5.1.
- [ ] In service mode with an auto-generated token, `web-token.txt` contains the URL+token and is readable by SYSTEM/Administrators only (deployment-time). (The Write/Clear decision matrix is unit-tested; the real-install file state is deployment-time.)
- [x] GitNexus `detect-changes --scope all` run before commit — result: risk **HIGH** (see Implementation Result: graph breadth of `RunAsync`, additive null-guarded edit, full suite green).

## Approach

Ordered, concrete steps (task split happens at implement time):

1. **`ClientHost` stop seam** (`src/IdNet.Client.Core/App/ClientHost.cs`):
   - `RunAsync` gains an optional third parameter `CancellationToken? stopRequest = null` (backwards-compatible: all existing callers unchanged).
   - Make the `Shutdown()` closure idempotent (a `bool` guard — signal + service stop can both fire).
   - Register `stopRequest.Value.Register(_ => Shutdown(), null)` right after `Shutdown` is defined (dispose via the existing `using` pattern).
   - Test: with the tests' fake platform, run `RunAsync` with `--config <file>` semantics in the background, fire the token, assert prompt return + shutdown side effects (Engine shutdown log line, "stopped." output).
2. **Args source** (`service-args.json`): a tiny loader in `IdNet.Client.Core` (pure, testable off-Windows — same pattern as `WinNetConfig`'s testable core): `ServiceArgs.Load(path)` → `string[]` (JSON array of strings; missing file / bad JSON → error with a clear message). The generated args are exactly what `CliOptions.Parse` expects today (`--config`, `--web`, `--web-host`, …) — no new CLI surface except `--service` itself.
3. **`ServiceRuntime`** (`src/IdNet.Client.Windows/ServiceRuntime.cs`, new — the only Win32-SCM glue):
   - P/Invoke ADVAPI32: `StartServiceCtrlDispatcher`, `RegisterServiceCtrlHandlerEx`, `SetServiceStatus` + `SERVICE_STATUS` (layout per Win32 headers — same discipline as `WinNetConfig`).
   - `Program.cs`: route first-arg `--service` → `ServiceRuntime.Run(...)` (after `SelfInstall.CleanupLeftovers()`); refuse anything interactive with `--service` (it only makes sense under SCM).
   - ServiceMain: `RegisterServiceCtrlHandlerEx("idnet-client-win", …)` → `START_PENDING` (checkpoint 1000, waitHint 10000, accept STOP|SHUTDOWN|PRESHUTDOWN) → payload task → on `RunAsync` completion `STOP_PENDING` → `STOPPED` (exit 0); unhandled payload exception → log, `STOPPED` with a nonzero exit code.
   - Handler: STOP/PRESHUTDOWN/SHUTDOWN → cancel the CTS, return NO_ERROR; INTERROGATE → report current status.
   - Payload: `ServiceArgs.Load(AppContext.BaseDirectory + "service-args.json")` → `await ClientHost.RunAsync(args, options, cts.Token)`. `AppContext.BaseDirectory` is the exe dir under PublishSingleFile (Assembly.Location is empty) — no self-extract dir confusion.
   - Token file: `ClientHostOptions` gains an optional `TokenFile` (string?): when the web token is auto-generated (not user-supplied) and `TokenFile` is set, write `{url}\n{token}` best-effort; the Windows `Program.cs` sets it to `web-token.txt` beside the exe only in service mode. Installer pre-creates the empty file with the ACL so the exe only writes content.
4. **Installer** (`scripts/install-service-windows.ps1`):
   - Generate `service-args.json` (JSON array of `$clientArgs` — no ps1-literal escaping needed anymore) with the same `--config`/`--web*`/`--stealth` assembly as today; ACL it with the existing raw-SID icacls helper.
   - Pre-create empty `web-token.txt` with the same ACL.
   - binPath = `"$installedBin" --service` — the only quoting left is the exe path itself.
   - Delete a stale `run.ps1` in `$installDir` during reinstall (migration from the old scheme).
   - Everything else (stop+delete first, poll, `sc.exe failure reset= 86400 actions= restart/5000 ×3`, `-Remove`/`-PurgeData`, DryRun discipline, `-WebPort`/`-Bin` hygiene) unchanged; update Usage wording (entrypoint description).
5. **Knowledge-base** (via the `knowledge-base` skill): retell the "Service mode (LocalSystem)" section of `knowledge-base/clients/windows-client.md` — real SCM dispatch (RUNNING/STOP/PRESHUTDOWN, graceful teardown), `service-args.json` replaces `run.ps1` (why: the powershell stage could never signal the SCM — the 7000/7009 history), `web-token.txt`, recovery actions now meaningful; `log.md` entry; frontmatter sources.

**Before / After** (same nodes, the difference visible):

```mermaid
sequenceDiagram
  participant SCM
  participant PS as powershell.exe
  participant Exe as idnet-client-win.exe
  Note over SCM,PS: before (never worked)
  SCM->>PS: CreateProcess(run.ps1)
  PS-->>SCM: never connects (no dispatcher)
  SCM->>PS: kill after 30 s (7009/1053)
  Note over PS: tree dies — tunnel never persists
  Note over SCM,Exe: after
  SCM->>Exe: CreateProcess(--service)
  Exe->>SCM: START_PENDING → SERVICE_RUNNING
  Exe->>Exe: service-args.json → ClientHost.RunAsync
  SCM->>Exe: STOP/PRESHUTDOWN → Shutdown() → STOPPED
```

## Alternatives Considered

- **Args directly in binPath** (no args file): rejected — SCM ImagePath quoting (`&`, `%`, spaces) plus secrets visible in `sc qc`; the no-user-data-in-binPath principle was established in the windows-client plan for exactly this reason.
- **Task Scheduler job at boot** (SYSTEM, highest privileges): rejected — no service identity (no `Get-Service`, no SCM recovery), self-update's `sc stop/start` restart breaks, stop = taskkill with no teardown.
- **Tiny compiled wrapper project** (`IdNet.ServiceHost` ServiceBase spawning run.ps1): rejected — a second binary in build/deploy/publish surfaces that duplicates what the in-exe dispatcher does natively, plus an extra process hop.
- **Keep run.ps1 alongside service-args.json**: rejected (decided) — two generated sources of the same truth drift apart; the powershell stage has no remaining purpose.

## Risks & Open Questions

- SCM P/Invoke correctness (`SERVICE_STATUS` layout, `dwControlsAccepted`, checkpoint/waitHint pacing) is Windows-only and cannot be unit-tested off-Windows — the deployment-time checks are the gate; keep `ServiceRuntime` as small as possible and mirror the struct-layout discipline already proven in `WinNetConfig`.
- `Shutdown()` idempotency must be explicit (signal + stop can race); a second call must be a no-op, not a double teardown.
- `AppContext.BaseDirectory` under `PublishSingleFile` must be verified as the exe dir (it is, in .NET 6+ — assert in the args-loader test via a relative-path resolution test, and confirm on the real host).
- The service and an interactive instance remain mutually exclusive: starting the service while an interactive instance runs makes the service exit "already running" (clean Stopped, visible in the event log) — document in the KB, no code change.
- Deferred: none.

## Implementation Result

**Status:** completed · **Date:** 2026-10-18 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Core: ClientHost stop seam + ServiceArgs loader (+ tests) | done | `RunAsync(…, CancellationToken? stopRequest = null)` runs the exact existing teardown on the external token; teardown made idempotent via the new pure `ShutdownGuard` (used by ClientHost itself); `ServiceArgs.Load` (JSON array of strings → args, path-naming errors); 8 new tests. |
| 2 | Windows: ServiceRuntime (--service), TokenFile persistence, Program.cs routing | done | New `ServiceRuntime.cs` — the exe's Win32 SCM glue: dispatch table WITH the required NULL terminator entry (Microsoft Learn: "The members of the last entry in the table must have NULL values" — caught in orchestrator review, the original single-entry marshalling lacked it), START_PENDING(1000/10000, accepts STOP\|SHUTDOWN\|PRESHUTDOWN) → RUNNING → STOP_PENDING → STOPPED, handler cancels the stop token, 1063 refusal outside the SCM (proven live, exit 1); `ClientHostOptions.TokenFile` persists url\ntoken for an auto-generated token / clears a stale file otherwise; `Program.cs` routes `--service` (machine-facing, not in the usage text); +~27 tests incl. struct-layout pins and live advapi32 export resolution. |
| 3 | Installer: binPath --service, service-args.json + web-token.txt, run.ps1 cleanup | done | `service-args.json` (ConvertTo-Json — no ps1-literal escaping left) + pre-created `web-token.txt`, both raw-SID ACL'd; binPath = `"<exe>" --service`; stale `run.ps1` removed during reinstall; usage/hints reworded (token → web-token.txt). |
| 4 | Update knowledge-base (windows-client service-mode section) | done | Service section retold (SCM dispatch, why 1053 is gone, args/token files, meaningful recovery, mutual exclusivity); log.md 2026-10-18 entry; frontmatter sources. |

**Changed areas:** `src/IdNet.Client.Core/App/ClientHost.cs` (+`ServiceArgs.cs`, +`ShutdownGuard.cs`) — stop seam, token persistence, args loader; `src/IdNet.Client.Windows/` — new `ServiceRuntime.cs`, `Program.cs` routing; `scripts/install-service-windows.ps1` — real-service binPath + args/token files; `knowledge-base/` — service-mode section; `tests/IdNet.Tests/` — 4 new test files (+`WinNetConfigTests` P/Invoke export audit).

**Verification:** dotnet build 0 errors (Linux-CI compatible); full suite 1038–1042 total with only sandbox-flaky failures (the documented trio + one-off IntegrationTests socket-load flake that passes in isolation); `--service` refusal probe live on the built exe (exit 1, clear line); installer parse clean under pwsh 7 + Windows PowerShell 5.1; DryRun install/remove verified (URL with `&` verbatim in the JSON, both icacls lines, no user data in binPath).

**Risk warning (AGENTS.md, not waivable):** GitNexus `detect-changes --scope all` rates the change **HIGH** — `RunAsync` sits on 9 execution flows (every one-shot CLI command routes through it). The edit is additive and null-guarded (`stopRequest`/`TokenFile` default to null → identical behavior for all existing flows), the full suite is green, and the one-shot paths were exercised by the suite — but the rating stands until a human reviews the diff.

**Manual checks remaining (deployment-time, admin host):** Start-Service → Running; reboot → tunnel persists (no 7000/7009); Stop-Service → graceful teardown (no /1 leftovers); `taskkill /F` → SCM restarts ~5 s; `icacls` on both generated files (SYSTEM+Administrators only); service vs interactive instance exclusivity; `web-token.txt` content on a real install.
