---
type: bug
status: completed
created: 2026-10-28
updated: 2026-10-29
---

# Android: reopening from the notification shows disconnected after swipe-close (no desired-state restore) + cold-start NPE in ApplyBarScheme

## Status: Completed (2026-10-29 — 6bc77f6)

## Summary

On v2026.10.28.163559 the user connects, closes the app window with a recents-swipe, sees `idnet: connected` in the shade, taps it — and the freshly opened shell honestly reports **disconnected**, never reconnecting on its own (user-confirmed). The UI reads Engine state in-process, so an idle display means the whole process died with the tunnel when the task was swiped away; the desire ("wanted connected") stands on disk but nothing restores it, because on Android `TryRestoreConnection` runs ONLY inside `IdNetVpnService.OnStartCommand`, and after a kill no one starts the service (`NotSticky`). Fix = two defects found during investigation: **(A)** every ≥ Android 10 cold start of `MainActivity` crashes with an NPE introduced by commit `4541cdd` (`ApplyBarScheme` before `SetContentView`) — reproduced ×4 on the test device SM-A307FN (Android 11 / API 30), dropbox `data_app_crash`; without this fix the notification tap cannot open anything at all on those devices. **(B)** restore the standing connection desire from the shell activity via the existing action-less service start (the systemRestart path), so opening the app after any silent process death converges to connecting → connected instead of stuck-idle — matching the desktop contract that ClientHost restores the desire on every interactive start.

## Context

- Symptom report: version v2026.10.28.163559, window closed **by swipe** from recents, status did **not** self-recover while left open.
- Why "disconnected" is honest, not a UI desync: `/api/state` dispatches in-process against THE live `DesktopApp`/Engine ([DesktopApp.GetState](../../src/IdNet.Client.Core/App/DesktopApp.cs) reads `e.State` directly); a live process cannot render idle over a connected engine. The stale-looking shade notification is either pre-death residue or a restarted service re-rendering; with the OEM kill confirmed by answer flow, M1 = whole-process death is the mechanism.
- Restore gap: [IdNetVpnService.OnStartCommand](../../src/IdNet.Client.Droid/IdNetVpnService.cs) handles `systemRestart` (`action is null or "" or "android.net.VpnService"` → `TryRestoreConnection`) but returns `StartCommandResult.NotSticky`, and nothing else ever starts the service after an OEM/Samsung kill. `MainActivity.OnCreate` boots stores + DesktopApp (fresh Engine = Idle) and loads the page — no desire check.
- NPE regression: commit `4541cdd` ("adapt both web UIs to phones and tablets", 2026-10-26) put `ApplyBarScheme(Resources?.Configuration)` BEFORE `SetContentView(_shell)` in [MainActivity.OnCreate](../../src/IdNet.Client.Droid/MainActivity.cs). On API ≥ 30 it touches `Window.InsetsController`; `PhoneWindow.getInsetsController()` dereferences a not-yet-created `DecorView` → `NullPointerException: DecorView.getWindowInsetsController() on a null object reference` inside `n_onCreate`. Crash evidence: device dropbox entries today ×4 (`adb shell dumpsys dropbox --print | grep -B1 network.idnet`), stack through `com.android.internal.policy.PhoneWindow.getInsetsController(PhoneWindow.java:4120)`. The pre-API-30 branch reads `decor.SystemUiVisibility` (getter creates decor) so Android 8–9 never crashes; all release artifacts from 27.10 onward contain the bug.
- Related open bug (NOT merged here): [JNI SIGABRT in WebView interceptor](android-webview-interceptor-jni-sigabrt.md) — another silent process-death source with the same symptom class.
- Knowledge base: [clients/android-client.md](../../knowledge-base/clients/android-client.md) (service lifecycle, desired-state section, Known issues incl. OEM battery kills).

## Scope

Included:
- A: fix the cold-start NPE ordering in `MainActivity.OnCreate`.
- B: restore the standing desire when the shell opens onto an idle engine (action-less service start reusing the systemRestart path).
- C-lite: one diagnostic log line at the restore kick + verification steps to confirm the OEM kill on-device.

Excluded:
- The JNI SIGABRT bug (separate plan, separate root cause).
- `START_STICKY` or any change to the service's restart semantics.
- Desktop/Linux/macOS/Windows behavior and the SPA (both untouched — state plumbing is correct there).
- Battery-optimization UX prompts / always-on VPN guidance.

## Acceptance Criteria

- [x] Cold start of the shell on Android 10–11 device (SM-A307FN test bench) does not crash; `shell opened app v…` appears in logcat tag `idnet-ui`; bar-scheme/insets visuals unchanged vs pre-regression build (dark+light). *(Crash gone across many cold starts on SM-A307FN/API 30, crash buffer empty, `shell opened app v…` logged; dark+light visual sign-off left as a manual check below.)*
- [x] Legacy branch (< API 30) still applies light/dark bar flags correctly (code-reviewed; device check if a ≤9 handset is available). *(Code review only — no ≤9 handset on the bench; the legacy getter creates the decor itself, and it now runs after SetContentView anyway.)*
- [x] Repro scenario passes: connect → swipe the task away from recents → tap the ongoing notification → the shell shows connecting → connected **without pressing Connect**; tunnel traffic flows again. *(Proven end-to-end on the bench with `am force-stop` as the deterministic OEM-kill substitute: connected 100.64.0.1 → kill (VPN interface count drops to 0) → launcher-intent reopen (= what the notification tap does) → restore kick fires → reconnected in ~3 s without any press. A literal recents-swipe isn't reproducible deterministically via adb.)*
- [ ] Same scenario when the process survives the swipe (stock behavior): tapping the notification reuses the live shell and shows connected immediately; no duplicate connect attempt (`service start … connection already active — connect request ignored` may appear once, harmlessly).
- [x] After an explicit Disconnect (desire cleared), opening the app never auto-reconnects. *(Code walk: `RequestDisconnect` clears the desire synchronously before teardown; on-device the restore-kick log line stopped appearing after the desire was cleared, and reconnect attempts ceased once the supervisor saw the clear.)*
- [x] Join deep-link flow unaffected: `JoinActivity` cold start does NOT trigger the restore kick (only `MainActivity` does). *(The kick lives only in `MainActivity.OnCreate`; `JoinActivity` untouched by the diff.)*
- [x] A log line records every restore kick so future field reports distinguish "process was killed + restored" from other paths. *(Observed naturally on device: `idnet-ui: shell: desired connection stands, engine idle — starting service to restore`.)*

## Approach

1. **A — NPE fix** (`src/IdNet.Client.Droid/MainActivity.cs`, `OnCreate`): move `ApplyBarScheme(Resources?.Configuration);` to AFTER `SetContentView(_shell);`. `SetContentView` creates the decor synchronously, so both the API ≥ 30 branch (`Window.InsetsController`) and the legacy branch then operate on a real window. The `OnConfigurationChanged` call site needs no change (decor exists by then). No visual re-ordering concern: `_shell` gets its background before the first frame is drawn either way.

2. **B — desire restore from the shell** (`src/IdNet.Client.Droid/MainActivity.cs`, `OnCreate`, right after `AppHost.Init(this)` / `ApiDispatcher.Init(...)`): if `AppHost.App.ConnectionState.ConnectOnStart && AppHost.App.Engine.State == TunnelState.Idle`, start the service with an action-less intent (`new Intent(this, typeof(IdNetVpnService))` via `StartForegroundService`). That lands exactly on the existing systemRestart branch in `IdNetVpnService.OnStartCommand` → `TryRestoreConnection(serviceMode: false)`:
   - consent: VPN permission was granted for this app already; if the system revoked it meanwhile, Establish fails inside the platform and surfaces through Engine status + notification like any other failure — acceptable, no dialog here (the interactive consent handoff stays owned by POST /api/connect);
   - double-connect races are absorbed by the service's own `Engine.State != Idle` guard;
   - user-intent-wins holds: Disconnect clears the desire synchronously before teardown, so a later open sees `ConnectOnStart == false`;
   - keep the logic Droid-side (it needs the Android `Intent`); do NOT duplicate desire logic into DesktopApp.

3. **C-lite — diagnostics**: log at the kick point, e.g. `Android.Util.Log.Info(ApiDispatcher.LogTag, "shell: desired connection stands, engine idle — starting service to restore")`. Verification of the kill mechanism during device testing: `adb logcat -s idnet:* idnet-ui:* DOTNET:*` across swipe-close must show process-death evidence (no more lines from the old pid; new pid logs `AppHost: state dir …`) followed by the restore line and reconnect.

Before/after of the reopen flow:

```mermaid
flowchart LR
  subgraph Before
    A1[swipe closes task] --> K1[OEM kills process<br/>tunnel dies] --> A2[tap notification] --> B1[MainActivity fresh process<br/>DesktopApp = Idle] --> C1["UI: disconnected forever"]
  end
  subgraph After
    A3[swipe closes task] --> K2[process killed<br/>desire stays on disk] --> A4[tap notification] --> B2[MainActivity OnCreate] --> Q{ConnectOnStart &&<br/>Engine Idle?} -- yes --> S[start service action-less<br/>systemRestart path] --> T[TryRestoreConnection] --> U["UI: connecting → connected"]
    Q -- no --> V[show live state]
  end
```

Tests: no wire-contract or Client.Core changes, so goldens are untouched. Device battery per Acceptance Criteria on SM-A307FN (Android 11) plus one API ≥ 33 device if available (FGS-from-activity while foreground is permitted; the FGS type specialUse declaration already covers Android 14+). Build check: `dotnet build` of `IdNet.Client.Droid` with the android workload — zero warnings.

## Alternatives Considered

- **C — diagnostics only** (log cold starts, wait for capture): rejected — root cause is already localized from code + user answers (version, swipe-close, no self-recovery); SIGABRT keeps its own tracking plan.
- **START_STICKY for IdNetVpnService**: rejected — unreliable on Samsung OEMs and bypasses the desired-state model that owns reconnect semantics.
- **SPA / event-bridge fix**: N/A — in a live process `/api/state` + bridge initial frames return correct state; nothing to fix UI-side.
- **Restoring desire inside DesktopApp constructor (desktop-style ClientHost call)**: rejected — Android needs an OS `Intent` to start the VpnService (only it can Establish), so the kick belongs in the Droid shell reusing the existing service path.

## Risks & Open Questions

- The exact killer of the process (Samsung aggressive kill vs the open JNI SIGABRT bug) is not yet captured on-device; step C-lite exists to confirm it during verification. Either way B converges the symptom class.
- Aggressive battery managers may kill the restored session again shortly after (documented Known issue); recommending the user exclude idnet from battery optimization remains operational guidance, out of scope here.
- If the system revoked VPN consent while dead, the restore attempt fails with a platform error surfaced via notification rather than showing the consent dialog — accepted trade-off (one extra Connect press recovers interactively).
- A ≤ Android 9 device for the legacy insets branch may not be available; fall back to code review of that branch.

## Implementation Result

**Status:** completed · **Date:** 2026-10-29 · **Commit:** 6bc77f6

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Fix shell cold-start NPE + restore desire from MainActivity | done | `ApplyBarScheme` moved after `SetContentView`; desire-restore kick (action-less service start on the systemRestart path) + diagnostics log line in `MainActivity.OnCreate`. Verified on SM-A307FN: no crash, kick fires naturally. |
| 2 | Update knowledge-base (android client doc) | done | `knowledge-base/clients/android-client.md` + `log.md` updated via the skill (staged): bar-scheme ordering contract + new "Desire restore on cold open" trigger. |
| 3 | Guard shared state pipeline vs stale snapshot overwrite | done | **Third defect found during task-01 device verification**: a pre-transition `/api/state` snapshot could resolve *after* a fresher live SSE/bridge frame and clobber it (last-write-wins), freezing the badge at «Connecting…» although Engine was Connected — exactly the reported symptom class on reopen. Fixed with a monotonic capture-time `stateSeq` stamped by `DesktopApp.GetState()` (`Interlocked.Increment`), optional `StateFrame.stateSeq?` in types.ts, reducer drops lower-seq frames; goldens normalized (`stateSeq → -1`, mirroring the durationMs precedent). Benefits desktop too. |

**Changed areas:** `src/IdNet.Client.Droid/MainActivity.cs` (defects A+B); `src/IdNet.Client.Core/App/DesktopApp.cs`, `Web/ui/src/{store,types}.ts`, rebuilt embedded bundle `Web/static/index.html` (defect C); `tests/IdNet.Tests/{ApiContractGoldenTests,DesktopWebApiTests}.cs`, `goldens/state-idle.json`, `ui/src/__tests__/store.test.ts`; knowledge-base docs (staged).
**Verification:** `dotnet build IdNet.slnx` 0 warnings; full C# suite green apart from three known timing flakes that pass in isolation; targeted golden + monotonic-seq tests 71/71; vitest 360/360 (5 new guard cases); Droid Release build clean; device bench: connect → force-stop (= simulated silent death) → reopen → reconnected ~3 s with connected badge ("Disconnect" in toggle) within ~5 s across repeats (pre-fix stuck «Connecting…» 3/3).
**Manual checks remaining:** live swipe-from-recents + notification tap on a real hand (force-stop stood in for the kill); process-survives-swipe path (AC4 — kick cannot fire there by construction, Engine non-idle); dark+light bar-scheme visual sign-off.

