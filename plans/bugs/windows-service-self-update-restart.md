---
type: bug
status: implemented
created: 2026-10-18
implemented: 2026-10-18
---

# Windows service: make the self-update restart reliable (graceful self-stop + SCM recovery, no cmd/console)

> Implemented — AC 1–3 are deployment-time (a real elevated host); see [Implementation Result](#implementation-result).

## Summary

Pressing Update in the service's web UI currently wedges the machine's service: the install step succeeds, but the restart step spawns `cmd /c sc stop & timeout & sc start` and then calls `ExitSelfGracefully`, whose `Environment.Exit(0)` fallback hangs the process during CLR shutdown (a session-0 service has no console and live handles deadlock the finalizers). The result, observed live on 2026-10-18: a zombie service that cannot answer SCM STOP ("stop failed"), a hung helper cmd, and no restart onto the already-installed new binary. The fix: the service-branch restart must use the SAME graceful path as an SCM stop — the self-update cancels the service's own stop token (full teardown runs), `ServiceMain` reports STOPPED with a nonzero exit code, and the SCM recovery actions (already configured, now self-ensured) restart the new binary ~5 s later. No child processes, no console semantics, no `Environment.Exit` in the service path; a watchdog turns a hung teardown into a FailFast that recovery also restarts.

## Context

- Incident timeline (2026-10-18): Update press #1 failed with `cannot write … not writable by this user` (transient write failure — likely an AV sharing violation on the fresh image; unproven, retried manually); Update press #2 replaced the exe on disk (`v020339`, `.old` = previous build) but the restart chain hung: the spawned cmd sat blocked (killed manually, PID 28356), `Environment.Exit(0)` left the service process unresponsive to SCM STOP (`Restart-Service` → "stop failed"), and after the process finally exited with code 0 the recovery correctly did NOT fire (a clean exit is not a failure) — the service stayed down until a manual `Start-Service`.
- Pieces this builds on (all shipped today, plan windows-client-real-service): the exe is the SCM service process (`ServiceRuntime` — dispatch table with the required NULL terminator, handler cancels `StopCts`), `ClientHost.RunAsync(…, CancellationToken? stopRequest)` runs the exact existing teardown on that token, `ShutdownGuard` makes it idempotent, and the installer configures SCM recovery (`sc.exe failure … reset= 86400 actions= restart/5000 ×3`) — which is now meaningful because payload failures report STOPPED nonzero.
- The SCM contract this exploits: a RUNNING service that reports STOPPED with a nonzero win32ExitCode **without a stop request** is treated as a failure — 7034 — and counts against the recovery actions (restart after 5 s, counter reset after a clean day).
- Relevant code: `src/IdNet.Client.Windows/WinPlatform.cs` (`RunRestartPlan`, `ExitSelfGracefully`, `InstallSelfUpdateAsync` — the rename-aside + copy + rollback write, `CannotWriteError`), `src/IdNet.Client.Windows/ServiceRuntime.cs` (`Run`, `ServiceMain`, `PayloadAsync`, `Handler`, `StopCts`, status reporting), `src/IdNet.Client.Core/App/ClientHost.cs` (the stop seam + `ShutdownGuard`), tests `WinPlatformTests`, `ServiceRuntimeTests`, plus the self-update tests that already drive `InstallSelfUpdateAsync` through seams.

## Scope

Included: the service-branch restart mechanics (self-stop + recovery), the recovery self-ensure, the teardown watchdog (hard fallback), the interactive reexec fallback hardening (`Environment.Exit(0)` → immediate process kill), and a bounded write retry in `InstallSelfUpdateAsync`. Windows client only (`WinPlatform`, `ServiceRuntime`).

Excluded: the Linux/macOS `RunRestartPlan` twins (their service restarts go through systemctl/launchd and are not broken); the installer script (recovery setup stays as-is); the self-update download/verify pipeline; the desktop UI's Update card flow beyond what already tolerates the process exit (the SSE drop + refetch).

## Acceptance Criteria

- [ ] Pressing Update in the **service's** web UI replaces the exe, runs the full graceful teardown (log `shutting down…`, routes and adapter-DNS override removed), reports STOPPED nonzero, and the SCM restarts the service on the new build within ~10 s — verified on a real Windows host (deployment-time, admin).
- [ ] The update path guarantees recovery actions exist before it stops the service: the service runs the installer's exact `sc.exe failure … reset= 86400 actions= restart/5000 ×3` shape itself (idempotent — no qfailure parsing, unconditional), best-effort with a log line on failure (deployment-time; the command-line shape is unit-asserted off-Windows).
- [ ] A hung teardown cannot wedge the service again: once a stop begins (SCM STOP or self-request), a watchdog disarms on completion and FailFasts the process after ~20 s, so recovery restarts the service either way (deployment-time for the live path; the arm/disarm decisions are unit-tested off-Windows through a seam).
- [x] The interactive reexec branch keeps its working CTRL_C graceful exit, but its fallback is an immediate self-kill (`Process.Kill(self)`) instead of `Environment.Exit(0)` — the finalizer-hang class is gone (code-review-level + covered by the same seam decisions as above).
- [x] The self-update write (rename-aside + copy) retries up to 3 attempts with a short pause on `UnauthorizedAccessException`/`IOException`, rolling back between attempts and returning the existing `CannotWriteError` text only after the last failure (unit-tested through the existing seams).
- [x] GitNexus `detect-changes --scope all` run before commit.

## Approach

1. **`ServiceRuntime` gains the self-stop seam + watchdog** (`src/IdNet.Client.Windows/ServiceRuntime.cs`):
   - `internal static void RequestRestart(int exitCode)`: records the requested exit code (volatile), arms the watchdog, cancels `StopCts`. The cancel runs the registered `Shutdown()` on the caller's thread — for the update path that is a Kestrel request thread, so `RequestRestart` cancels from a worker (`Task.Run`) to give the HTTP handler a beat to answer; the response is best-effort either way (the web host dies moments later — the UI already tolerates the SSE drop and refetches, which is how the Update card learns the new version).
   - Watchdog: a one-shot timer armed by both the `Handler` STOP/PRESHUTDOWN/SHUTDOWN case and `RequestRestart`, disarmed when `ServiceMain` observes `PayloadAsync` completing; on fire: log + `Console.Error` + `Environment.FailFast("…teardown exceeded …s…")`. `FailFast` is deliberate: it skips finalizers entirely (the observed hang class), the process dies, the SCM counts the failure, recovery restarts. 20 s chosen — the normal teardown is ~1–3 s (route deletes + one powershell spawn per adapter + node dispose); generous headroom without making a stuck SCM wait feel eternal.
   - `ServiceMain` uses the requested exit code for the final STOPPED report: `_exitCode = Volatile.Read(requested) ?? payloadExit`. Exit-code shape: `Win32ExitCode = ERROR_SERVICE_SPECIFIC_ERROR (1066)`, `ServiceSpecificExitCode = 1` — the proper Win32 shape, distinctive in `sc query` output (distinguishes an update restart from a payload crash's plain exit 1), and any nonzero counts for recovery.
2. **`WinPlatform.RunRestartPlan` — service branch rewritten** (`src/IdNet.Client.Windows/WinPlatform.cs`):
   - New `EnsureRecoveryActions(serviceName)`: runs the installer's exact recovery line — `sc.exe failure <name> reset= 86400 actions= restart/5000/restart/5000/restart/5000` — unconditionally (idempotent, no output parsing), via the same redirect-and-drain process pattern the class already uses for `sc.exe query`; failure logs and continues.
   - Then invokes the self-stop through a test seam (`internal Func<int,string,string?>? RestartRequester`-style, cf. `ServiceRunningProbe`/`RestartRunner`) that calls `ServiceRuntime.RequestRestart(…)` in production and records the call in tests. Returns null — "installed; the service restarts itself through the SCM" — nothing else happens in-process.
   - Delete the service branch's cmd/`ProcessStartInfo` block and the `ExitSelfGracefully` call there (the doc comment's "belt-and-suspenders" rationale is exactly what hung the process).
3. **Harden the interactive fallback** (`WinPlatform.ExitSelfGracefully`): on `GenerateConsoleCtrlEvent` failure (no console — e.g. a console-less interactive run started by a scheduler), kill the current process immediately (`Process.GetCurrentProcess().Kill()` — TerminateProcess, no finalizer pass, no hang) instead of `Environment.Exit(0)`. The reexec branch's CTRL_C-based graceful exit is kept untouched — it works and is exercised by every interactive self-update.
4. **Bounded write retry** (`WinPlatform.InstallSelfUpdateAsync`): wrap the rename-aside + copy unit in a ≤3-attempt loop — on `UnauthorizedAccessException`/`IOException` roll back (the existing `File.Move(old, target)` discipline) and retry after ~1.5 s (the transient AV lock outlives milliseconds, not seconds); return the unchanged `CannotWriteError` text only after the final attempt. Attempts/delay behind minimal internal seams so the existing failure-path tests stay fast (drive attempts=1 there) and a new fail-twice-then-succeed test exercises the retry.
5. **Tests**: `ServiceRuntimeTests` — the requested-exit-code reporting (off-Windows, `DispatcherFailure`-style pure helpers + the arm/disarm state decisions), the distinct 1066/1 shape; `WinPlatformTests` — the restart plan now records `RequestRestart` and the recovery command line instead of spawning anything; the retry loop (fail-twice-then-succeed via the seams). Keep the existing plan-purity tests green.
6. **Knowledge base**: `features/client-updates/client-self-update.md` — the Windows service restart story retold (no cmd, self-stop + recovery, watchdog, retry); `clients/windows-client.md` — service-mode section + Known pitfalls gains the session-0 lesson (no `Environment.Exit`/console signaling inside a service; the recovery-restart contract); `log.md` entry.
7. **Verify**: `dotnet build IdNet.slnx` (0 errors, Linux-CI compatible), full suite (sandbox-flaky exclusions as documented), parse-check for any script touch (none expected), then `detect-changes --scope all`.

**Before / After**

```mermaid
sequenceDiagram
    participant UI as Web UI (Update)
    participant Svc as Служба (старый exe)
    participant SCM
    participant New as Служба (новый exe)
    Note over UI,Svc: БЫЛО: cmd-ребёнок ждёт sc stop; Exit(0) виснет; зомби; "stop failed"
    UI->>Svc: install (+retry ×3 при AV-локе)
    Svc->>SCM: sc failure (idempotent)
    Svc->>Svc: RequestRestart → cancel stop token (worker)
    Svc->>Svc: изящный teardown (watchdog 20 с → FailFast)
    Svc->>SCM: STOPPED, exit = 1066/specific 1
    SCM->>New: recovery restart +5 с → RUNNING
```

## Alternatives Considered

- **Option B — fix the detached helper (keep the cmd approach)**: spawn the restart helper detached from the console group (P/Invoke `CREATE_NEW_PROCESS_GROUP`/breakaway), drop `ExitSelfGracefully` from the service branch, let `sc stop` in the helper do the stop. Lost: it keeps the root cause — console/child-process semantics in session 0 remain unreliable, `sc stop` in the helper is synchronous and can still hang on a wedged service, and if the new binary fails to start nothing restarts it (recovery is bypassed). Two mechanisms to maintain instead of one.
- **Option C — FailFast after install, recovery does everything**: ensure-recovery + `Environment.FailFast`, no graceful teardown at all. Lost as the primary (the user chose graceful + hard fallback): it skips the full teardown (routes/DNS linger until the new instance converges; peers see an abrupt drop) and adds WER/7031 crash noise at every update — but its core idea IS adopted inside Option A as the watchdog's fallback action.

## Risks & Open Questions

- **Watchdog timeout (settled at ~20 s)**: the normal teardown is ~1–3 s even with several adapters (one powershell spawn each); 20 s is generous headroom. If the deployment check ever shows a legitimate teardown near 20 s (slow disk, many adapters), raise the constant — it is one named value.
- **Exit-code shape (settled)**: `ERROR_SERVICE_SPECIFIC_ERROR` + specific 1. If the recovery configuration on some host does not count service-specific errors (it counts any nonzero), fall back to a plain nonzero win32ExitCode — decide at implementation against `sc qfailure` documentation/behavior.
- The first Update attempt's "cannot write" root cause is unproven (AV sharing violation is the hypothesis); the retry makes the practical outcome right either way.
- Deployment-time verification remains manual on a real Windows host (admin): the full Update press, the recovery restart timing, and the watchdog path (can be exercised by pausing the debugger on a stop — noted, not automated).
- A stray `cmd.exe` (PID 23572, started 01:43) was observed on the incident host predating all install activity — unrelated to this code path, out of scope.

## Implementation Result

Implemented 2026-10-18 (tasks 01–03; all changes uncommitted).

- **`src/IdNet.Client.Windows/ServiceRuntime.cs`** — the self-stop machinery: `RequestRestart(exitCode)` (records the code volatile-safely, arms the watchdog, cancels `StopCts` from a `Task.Run` worker so a Kestrel request thread answers first), the epoch-fenced one-shot teardown watchdog (`WatchdogTimeout` = 20 s; armed by the Handler's stop cases and `RequestRestart`, disarmed after the payload unwinds; on fire: log + `Environment.FailFast`), `ResolveStoppedExit` (update-restart → `(1066, specific 1)`; no request → plain passthrough), `Report` gained `serviceSpecificExitCode`, `UpdateRestartExitCode = 1066` const, `ResetForTests`. `ServiceMain` raises the requested code over the payload's verdict.
- **`src/IdNet.Client.Windows/WinPlatform.cs`** — the service branch of `RunRestartPlan` spawns nothing: `EnsureRecoveryActions` re-runs the installer's exact recovery line (`RecoveryFailureArguments` pins `failure <name> reset= 86400 actions= restart/5000/restart/5000/restart/5000`, idempotent, best-effort, redirect-and-drain), then the `RestartRequester` seam hands 1066 to `ServiceRuntime.RequestRestart` and the branch returns null; the cmd/`ProcessStartInfo` block is deleted. `ExitSelfGracefully`'s no-console fallback is `Process.GetCurrentProcess().Kill()` (no finalizer pass — the hang class is gone). `InstallSelfUpdateAsync` retries the rename-aside+copy unit ×3 (`WriteAttemptBudget`, rollback between attempts, ~1.5 s `WriteRetryPause`), the unchanged `CannotWriteError` only after the final attempt, and the missing-artifact check runs before anything is touched.
- **Tests** — `ServiceRuntimeTests` +8 (25/25: the 1066/1 shape, passthrough, watchdog arm/disarm decisions, `RequestRestart` worker-cancel), `SelfUpdateInstallTests` +4 (71/71 across the three classes: the service branch records `RequestRestart(1066)` + the exact recovery line and spawns nothing; fail-twice-then-succeed retry with `pauses == 2`; final-failure text unchanged).
- **Knowledge base** — `features/client-updates/client-self-update.md` (Windows restart bullet retold; write-retry documented), `clients/windows-client.md` (recovery sentence + the session-0 "never `Environment.Exit`/console signaling inside a service" pitfall), `log.md` Fix entry.

Verification: `dotnet build IdNet.slnx` 0 errors; full suite 1054 passed / 2 failed — exactly the documented sandbox flakes (`DesktopWebApiTests.Stats_Idle_Has_The_Documented_Shape`, `EmbeddedExitNodeTests.Up_Path_Registers_The_Gateway_And_Probes_NAT`; both pass in isolation); `dotnet format whitespace/style --verify-no-changes` clean; `detect-changes --scope all` → 8 files / 12 symbols, risk **low**, no HIGH/CRITICAL.

Deviations from the Approach (all additive seams, documented per task): `StopCts` non-readonly + `ResetForTests`; `RestartRequester` as `Func<int, string?>`; a `RecoveryActionsRunner` seam so tests never spawn `sc.exe`; the missing-artifact check hoisted before the rename-aside; `InstallSelfUpdateAsync` became `async Task<string?>`; watchdog epoch fencing (~15 lines closing the arm/disarm-vs-fire race).

AC status: 1–3 remain **deployment-time** (need an elevated real host: the live Update press → teardown + recovery restart ≤10 s, the watchdog's live path, the recovery self-ensure on a pre-plan install); 4–6 done as ticked.
