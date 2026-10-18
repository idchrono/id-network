---
type: Domain
title: Windows service self-update restart follow-up
description: Live 2026-10-18 verification of the Windows service self-update restart — install and the (1066, specific 1) self-stop now work, but SCM recovery did not fire because FAILURE_ACTIONS_ON_NONCRASH_FAILURES was false; records the timeline, evidence and the `sc failureflag` fix (implemented, live retest pending).
tags: [windows, service, updates, scm, troubleshooting]
status: draft
generated: { by: agent/nordrouter-qwen-qwen3.8-max, at: 2026-10-18T13:27:03Z }
sources:
  - id: win-platform
    resource: src/IdNet.Client.Windows/WinPlatform.cs
    title: Windows self-update install/restart path and the recovery self-ensure
  - id: service-runtime
    resource: src/IdNet.Client.Windows/ServiceRuntime.cs
    title: SCM self-stop, the (1066, specific 1) STOPPED report and the teardown watchdog
  - id: installer
    resource: scripts/install-service-windows.ps1
    title: service install, `sc failure` recovery configuration and the missing failure flag
  - id: plan
    resource: plans/archive/bugs/windows-service-self-update-restart.md
    title: original completed plan and incident context
---

# Purpose

This follow-up records the live deployment verification of the Windows service self-update restart after the original plan [windows-service-self-update-restart](../../../plans/archive/bugs/windows-service-self-update-restart.md) was archived. The binary replacement and graceful self-stop are now verified working; the remaining gap is that the SCM does not restart the service because the host's failure actions are disabled for non-crash stop-with-error reports.

# Verified state (2026-10-18)

- Service: `idnet-client-win`
- Installed binary: `C:\Program Files\idnet\idnet-client-win.exe`
- Current product version after the successful update press: `2026.10.18.064004`
- `POST /api/update/run` returned `{"ok":true}` in roughly 3 seconds
- `GET /api/update` after the manual restart reported `state=up-to-date` and `latest=2026.10.18.064004`
- The service installed the new binary and stopped itself with the intended SCM shape:
  - event **7024**
  - `ERROR_SERVICE_SPECIFIC_ERROR` (**1066**)
  - service-specific exit code **1**
  - SCM text: `Incorrect function`
- The SCM did **not** restart the service automatically.
- The service was manually restored with `sc.exe start idnet-client-win`; it is now `RUNNING` on the new build.
- Recovery actions are present:

```text
sc qfailure idnet-client-win
RESET_PERIOD (in seconds) : 86400
FAILURE_ACTIONS          : RESTART -- Delay = 5000 milliseconds.
                           RESTART -- Delay = 5000 milliseconds.
                           RESTART -- Delay = 5000 milliseconds.
```

- But the non-crash failure flag is off:

```text
sc qfailureflag idnet-client-win
FAILURE_ACTIONS_ON_NONCRASH_FAILURES : FALSE
```

# Why the automatic restart did not happen

`sc failure …` configures the recovery **actions**, while `sc failureflag … 1` configures whether those actions also run when a service reports STOPPED with an error instead of crashing. The flag was `FALSE` on the live host.

The self-update deliberately avoids a crash: it cancels its own stop token, runs the normal graceful teardown, and reports `(1066, specific 1)` to make the stop visible in `sc query` and SCM events. That is a **non-crash failure** for SCM purposes, so with `FAILURE_ACTIONS_ON_NONCRASH_FAILURES=FALSE` the configured `restart/5000` actions are inert. The earlier hypothesis that the failure counter had been exhausted is therefore not needed to explain this observation.

# Root-cause and fix timeline

| Commit | What it fixed or added |
|---|---|
| `983c504` | Original service self-stop: no `cmd /c sc stop & timeout & sc start`, no `Environment.Exit`; cancel the service stop token and report `(1066, specific 1)` so SCM recovery should restart the replaced binary. |
| `30483a8` | Closed silent no-op paths in the restart chain. |
| `6eaf9a5` | Logged SCM control arrivals and made the stop timer watchdog-proof. |
| `4d68995` | Instrumented the dead SCM control-delivery path. |
| `4fcf3b3` | Reported the real `SERVICE_ACCEPT_SHUTDOWN` bit. |
| `77618cf` | Moved the self-stop cancellation onto a dedicated thread; a thread-pool task could starve in a wedged process. |
| `a91d0cf` | Announced every step between install and self-stop so a stall could be located. |
| `a12e99f` | Logged the swallowed press exception and compared staged bytes by hash instead of timestamp. |
| `fa7069e` | Captured the press exception's full stack and traced the restart plan. |
| `dccebd4` | Loaded `System.Diagnostics.Process` before the rename-aside; targeted tests green. |
| `5306d23` | Archived the original plan. |

The decisive code bug found by the added tracing was the single-file bundle's lazy assembly loading:

1. `InstallSelfUpdateAsync` renames the running exe to `<exe>.old`.
2. The first use of `System.Diagnostics.Process` happened later, inside `RunRestartPlan`.
3. A single-file bundle can resolve some assemblies relative to the running image path, so the load failed after the rename:
   `FileNotFoundException: 'System.Diagnostics.Process, Version=10.0.0.0'`.
4. With no catch on the press chain, the API answered a generic failure, no restart plan ran, and the old process stayed alive.

Fix: `WinPlatform.WarmProcessAssembly()` forces the assembly into the loaded set while the executable is still at its original path:

```csharp
GC.KeepAlive(typeof(System.Diagnostics.Process));
```

After `dccebd4`, the live update press installed and self-stopped correctly. The remaining problem is the SCM flag above.

# Fix (implemented — live retest pending)

Status: items 1–3 are implemented — the installer runs `sc.exe failureflag $serviceName 1` after `sc.exe failure`, and
`WinPlatform.EnsureRecoveryActions` runs both `RecoveryFailureArguments` and the new `RecoveryFailureFlagArguments`
(`failureflag <service> 1`) through the `RecoveryActionsRunner` seam, each best-effort and logged independently.
`SelfUpdateInstallTests` pins both argument strings and asserts the service branch records both commands in order and
spawns no stop/start helper. Item 4 (live retest) is still open. Hosts installed before this fix get the flag on their
next update press (the self-ensure runs before the self-stop) — or set it now with `sc.exe failureflag idnet-client-win 1`.

1. **Installer** — after the existing recovery configuration, enable actions for stop-with-error:

   ```powershell
   sc.exe failure $serviceName reset= 86400 actions= restart/5000/restart/5000/restart/5000
   sc.exe failureflag $serviceName 1
   ```

   A failure should warn but not abort the install, matching the existing best-effort recovery setup.

2. **`WinPlatform.EnsureRecoveryActions`** — the update path currently re-runs only `sc failure`. It must also run:

   ```text
   sc.exe failureflag <service-name> 1
   ```

   before the self-stop, best-effort and logged. The existing `RecoveryFailureArguments` should stay pinned by tests, with a matching helper/test for the flag arguments.

3. **Tests** — extend the restart-plan tests so the service branch records both recovery commands and still spawns no stop/start helper.

4. **Live retest** — with the flag enabled, press Update once more and verify the full cycle without manual intervention:
   - install succeeds
   - service stops with `(1066, specific 1)`
   - SCM restarts it in about 5 seconds
   - new process is `RUNNING` and reports the newer version

A detached delayed `sc start` helper should be treated only as a fallback if the correct SCM flag still proves insufficient on a host; it is not the primary mechanism and must not reintroduce the old stop/start child-process chain.

# Local diagnostics

Do not hard-code the web token in docs or commands. It is persisted beside the service binary:

```powershell
Get-Content 'C:\Program Files\idnet\web-token.txt'
```

Useful checks:

```powershell
sc.exe query idnet-client-win
sc.exe qfailure idnet-client-win
sc.exe qfailureflag idnet-client-win
(Get-Item 'C:\Program Files\idnet\idnet-client-win.exe').VersionInfo.ProductVersion

Get-WinEvent -FilterHashtable @{
  LogName='System'
  ProviderName='Service Control Manager'
  Id=7023,7024,7031,7034,7036
} -MaxEvents 30 |
  Where-Object Message -match 'idnet-client-win' |
  Select-Object TimeCreated, Id, Message
```

Client API endpoints used during verification:

```text
GET  http://127.0.0.1:8788/api/update
POST http://127.0.0.1:8788/api/update/run
GET  http://127.0.0.1:8788/api/logs
```

# Related documents

- [Client self-update & auto update](client-self-update.md)
- [Windows client](../../clients/windows-client.md)
- [Original archived plan](../../../plans/archive/bugs/windows-service-self-update-restart.md)
