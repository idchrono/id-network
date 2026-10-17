---
type: bug
status: completed
created: 2026-10-17
updated: 2026-10-17
---

# Windows service installer: reinstall fails while the service is running (+ installer hardening)

## Status: Completed (2026-10-17 — 8980a1a)

## Summary

`scripts/install-service-windows.ps1` has one real defect and a handful of smaller issues found during review. The real defect: the in-place update path copies the client binary (and wintun.dll) **before** it stops and deletes the existing service, so a running service holds the exe image locked and `Copy-Item -Force` aborts the whole install — contradicting the script's own promise "Re-running updates the service in place" (header, line 8). Additionally, the script's trailing usage hints are an orphaned bare here-string (valid PowerShell, but an accident), a relative `-Config` file path breaks under the service (service CWD is `C:\Windows\System32`), and secrets embedded in `C:\Program Files\idnet\run.ps1` (join-link URL / web token) are readable by every local user via inherited Program Files ACLs.

## Context

- Script: `scripts/install-service-windows.ps1` (153 lines). Syntax verified clean via `[System.Management.Automation.Language.Parser]::ParseFile` (no parse errors — the trailing here-string is a legal bare expression statement, which is why the bug is not caught by parsing).
- Install flow today: copy exe (line 104) → copy wintun.dll (108) → write generated `run.ps1` entrypoint (113–130) → `Stop-Service` + `sc.exe delete` + `Start-Sleep 500ms` (139–140) → `New-Service` (141) → `Start-Service` (143).
- The service runs `powershell.exe -File run.ps1`, which spawns `idnet-client-win.exe @clientArgs`; `run.ps1` carries the raw client arguments as single-quoted PowerShell literals (URLs with `&`/`%` stay out of the SCM binPath).
- Related archived plan: `plans/archive/features/windows-client.md` (client + service-mode baseline).

## Scope

Included:

1. Reorder the install path so the existing service is stopped and deleted **before** any file copy.
2. Replace the fixed `Start-Sleep -Milliseconds 500` with a bounded poll until the service object is actually gone.
3. Merge the orphaned trailing here-string (lines 147–153) into the `Write-Host "done."` block.
4. Resolve a `-Config` file path to an absolute path before embedding it in `run.ps1` (URLs pass through untouched).
5. Tighten the ACL on `run.ps1` to SYSTEM + Administrators after each write (locale-independent SIDs).
6. Fail fast when the user explicitly passes a nonexistent `-Bin` instead of silently building and installing the default artifact.
7. Configure service recovery (`sc.exe failure … actions=restart/…`) so a client crash auto-restarts the tunnel.
8. Parameter hygiene: reject `-WebPort` values < -1; warn when `-WebPort -1` silently discards `-WebHost`/`-WebToken`; drop the dead `exit N` after `Write-Error` (EAP=Stop already terminates).
9. Usage text: note that `-Remove` keeps `C:\Program Files\idnet` (exe, run.ps1, wintun.dll) and how to delete it manually.

Excluded:

- No changes to the client binary itself, its CLI, or the Linux/macOS service-mode equivalents.
- No firewall rules, no delayed-start/Automatic-Delayed tuning beyond what exists, no rollback-on-Start-Service-failure.
- No changes to `scripts/build.ps1` or the artifacts layout.

## Acceptance Criteria

- [ ] Re-running the installer while the service is running succeeds: old service stopped+deleted, files replaced, service recreated and started with the new arguments (deployment-time verification on a Windows host).
- [x] `-DryRun` output reflects the new order and shows the planned `icacls` and `sc.exe failure` commands without executing anything and without needing admin.
- [x] Final console output prints "done." followed by the status/stop/remove/web-ui hints as one `Write-Host @"…"@` block.
- [x] A relative `-Config` file path is embedded into `run.ps1` as an absolute path; a URL is embedded unchanged.
- [ ] After install, `run.ps1` grants access only to SYSTEM and Administrators (verify with `icacls run.ps1`); the service still starts and runs (it executes as LocalSystem). (The icacls SID syntax was proven on a scratch file; the real-install check is deployment-time.)
- [x] `-Bin` given explicitly but pointing to a missing file produces an error mentioning `-Bin PATH`; only an *absent* `-Bin` triggers the auto-build fallback.
- [ ] After a forced client crash (kill the idnet process), the SCM restarts the service within the configured recovery delay (deployment-time verification).
- [x] `-WebPort -7` errors; `-WebPort -1 -WebToken x` prints a warning that the token is ignored.
- [x] No `exit N` statements follow `Write-Error` (messages unchanged, terminating behavior preserved).
- [x] Usage block mentions the leftover `C:\Program Files\idnet` after `-Remove`.
- [x] PowerShell parse check still clean; GitNexus `detect-changes --scope all` run before commit.

## Approach

1. **Reorder install path.** Move the stop+delete block (current lines 137–141) to the top of the install path, before the `New-Item`/`Copy-Item` steps (before current line 101). Replace the fixed 500 ms sleep with a poll loop: `Get-Service -Name $serviceName -ErrorAction SilentlyContinue` until `$null` or ~10 s timeout (then proceed and let `New-Service` fail loudly if the SCM still holds it).
2. **Fix the tail.** Change line 146 from `Write-Host "done."` to `Write-Host @"` and absorb lines 148–152 as the here-string body, ending with the existing `"@` (line 153). Removes the accidental bare statement.
3. **Absolute config path.** After the `-Config` required check (line 76): if `$Config` does not start with `http://`/`https://`, require `Test-Path $Config` and set `$Config = (Resolve-Path $Config).Path`; otherwise leave it alone.
4. **ACL on run.ps1.** Right after `Set-Content` (line 130) run `icacls $runScript /inheritance:r /grant:r "*S-1-5-18:F" "*S-1-5-32-544:F"` (SIDs, not localized group names); check `$LASTEXITCODE`. In `-DryRun`, print the planned icacls line.
5. **-Bin validation.** Track `$binSupplied = $PSBoundParameters.ContainsKey('Bin')`; if `$binSupplied -and -not (Test-Path $Bin)` → `Write-Error` (no build fallback). Keep the existing auto-build only for the unsupplied case.
6. **Recovery actions.** After `New-Service` (line 141): `sc.exe failure $serviceName reset= 86400 actions= restart/5000/restart/5000/restart/5000`; surface `$LASTEXITCODE` failure as a warning, not a hard stop. DryRun prints it.
7. **Parameter hygiene.** Manual guard `if ($WebPort -lt -1) { Write-Error … }`; `Write-Warning` when `-WebPort -1` while `-WebHost`/`-WebToken` were supplied; replace `Write-Error "…"; exit N` triplets (lines 59, 76, 84) with plain `Write-Error` (EAP=Stop terminates with code 1 anyway).
8. **Usage note.** Add to the remove section of `Usage`: service files under `C:\Program Files\idnet` are kept; delete the folder manually if unwanted.
9. **Header comment.** Line 8 already promises in-place updates — after the reorder it becomes true; no text change needed unless wording must mention recovery actions.

## Alternatives Considered

- **Copy-over-rename trick** (stop service only when the exe is actually locked, otherwise copy live): rejected — more state to reason about, and the stop-first order is simple and always correct.
- **Store the config/token in a SYSTEM-only file instead of embedding the URL in run.ps1**: better long-term, but changes the entrypoint contract and the client's `--config` flow — out of scope for this bug; the ACL fix covers the immediate exposure.
- **Use `Register-ScheduledTask` / `New-Service -StartupType` only without delete+recreate for updates**: rejected — `sc.exe`-style delete+recreate is already the established update mechanism; switching service primitives is a redesign, not a bug fix.
- **Skip ACL work because join links burn on first fetch**: rejected — until first fetch the link carries the device key + network PSK, and `-WebToken` stays valid permanently.

## Risks & Open Questions

- Client CLI assumption: bare `--web` defaults to port 8788 (taken from the script's own comments, line 13) — verify against `idnet-client-win --help` during implementation.
- `icacls` with raw SIDs works on all supported Windows versions, but confirm on the target host; if the installer runs under a localized Windows, SIDs avoid the localization pitfall.
- `sc.exe failure` needs the service to already exist — ordering after `New-Service` is mandatory; verify `reset=`/`actions=` quoting under `pwsh` and Windows PowerShell 5.1.
- Open: should `Start-Service` failure roll back (delete the just-created service)? Currently the script leaves it installed and stopped — acceptable, but flag for the implementer to decide.
- Open: does anything else (backup jobs, AV) legitimately need read on `run.ps1`? SYSTEM+Administrators ACL assumes no.
- GitNexus: this is a standalone PowerShell script; the symbol index may not cover it — run `node .gitnexus/run.cjs impact "install-service-windows.ps1" --repo .` before editing and `detect-changes` before commit per repo rules; if the index returns `UNKNOWN` risk, the script has no in-repo callers (verify with a text search that nothing else references it).

## Implementation Result

**Status:** completed · **Date:** 2026-10-17 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Reorder the install path: stop+delete before copy, poll for deletion, recovery actions | done | Existing service now stopped+deleted at the top of the install path (before any file copy); bounded poll (~10 s) replaces the fixed 500 ms sleep; `sc.exe failure … restart/5000 ×3, reset= 86400` configured after `New-Service` (warning on failure); DryRun prints the new order. |
| 2 | Hardening: tail here-string, absolute -Config, -Bin validation, WebPort hygiene, dead exits, run.ps1 ACL, usage note | done | Hints print from one `Write-Host @"…"@` block; file `-Config` resolved via Test-Path+Resolve-Path (URLs untouched); explicit nonexistent `-Bin` errors (no silent build fallback); `-WebPort < -1` rejected, `-WebPort -1` + `-WebHost`/`-WebToken` warns; dead `exit N` after `Write-Error` removed; `run.ps1` ACL set to SYSTEM+Administrators via raw-SID icacls (best-effort, warns); Usage documents the leftover `C:\Program Files\idnet` after `-Remove`. |
| 3 | Update knowledge-base (windows-client service-mode section) | done | `knowledge-base/clients/windows-client.md` "Service mode (LocalSystem)" retold to the new behavior; frontmatter `generated`/`sources` refreshed; `log.md` entry added — per the knowledge-base skill. |

**Changed areas:** `scripts/install-service-windows.ps1` (install-path reorder + poll + recovery + hardening); `knowledge-base/clients/windows-client.md` + `knowledge-base/log.md` (service-mode section retold).

**Verification:** dotnet test 994/996 green (2–3 pre-existing sandbox-flaky socket-bind failures, unrelated — PowerShell-only change); `Parser::ParseFile` zero errors under pwsh 7.6.6 and Windows PowerShell 5.1; `-DryRun` install runs verified (new order, planned icacls + sc.exe failure lines, no admin); `-Remove -DryRun` verified; relative-config → absolute path and URL passthrough verified in fresh %TEMP% dirs; icacls raw-SID grant proven on a %TEMP% scratch file (only SYSTEM + Administrators remain); GitNexus `impact` LOW/0 callers pre-edit, `detect-changes --scope all` clean (4 files, risk low, 0 processes affected).

**Manual checks remaining:** (1) re-run the installer on a real Windows host while the service is running (admin): files replaced, service recreated and started with new arguments; (2) after a real install `icacls "C:\Program Files\idnet\run.ps1"` grants only SYSTEM + Administrators and the service runs as LocalSystem; (3) kill the client process → the SCM restarts the service within ~5 s; (4) confirm the client's bare `--web` defaults to port 8788 (`idnet-client-win --help`).
