---
type: bug
status: draft
created: 2026-10-26
---

# Android: JNI SIGABRT in WebView request interceptor (`MainActivity_Interceptor.n_shouldInterceptRequest`) — shipping blocker

## Summary

The new WebView shell (feature `android-web-ui-parity`, uncommitted) dies with a native `SIGABRT` from ART's JNI check inside the Mono-generated bridge method `network.idnet.app.MainActivity_Interceptor.n_shouldInterceptRequest`. The runtime reports a deleted/stale JNI **Global reference** on the interception path; the process is killed instantly and an active VPN tunnel goes down with it. Reproduced **4 times** across two independent trigger families — including **fully idle with no VPN session**, driven only by ordinary UI/accessibility churn — so this fires on normal user interaction patterns and blocks shipping the Android release.

## Context

**Abort messages observed (all four crashes):**
- `JNI ERROR (app bug): accessed deleted Global 0x95fa`
- `JNI ERROR (app bug): attempt to use stale Global 0x601a (should be 0x6012)`
- `JNI DETECTED ERROR IN APPLICATION: use of deleted global reference 0x3ce6` ×2

**Reproduction log (device SM-A307FN, wireless adb R58M97ALNPP, WebView/Chromium 155.0.8059.46):**

| # | Time | State | Trigger | Evidence |
|---|------|-------|---------|----------|
| 1 | 05:03 | active session | display-config change during session | `/tmp/opencode/task10-evidence/crash-2026-10-26T0503.txt` |
| 2 | 05:16 | active session | display-config change during session | `/tmp/opencode/task10-repro-2T051631.txt` (`crash-repro-2T051631.txt`) |
| 3 | 13:21 | **active session (tcp)** | Routing-page focus-walk via uiautomator right after pressing a card *save* | `/tmp/opencode/verify-defect-jni-repro.txt`, full buffer `/tmp/opencode/verify-jni-crash-full.txt` |
| 4 | 13:40 | **NO VPN session** | plain `uiautomator dump` / tap / keyevent churn on the foreground WebView | same files, "REPRO #2" block; findings §"Verification pass 2026-10-26" |

**Backtrace analysis (both crash families end in Mono, above managed code):**
- Crash #1 shape: `abort ← … ← art::Thread::DecodeJObject ← ArgArray::BuildArgArrayFromJValues ← JNI::CallStaticIntMethodA ← <Mono bridge>` — ART aborts while **decoding the jvalue arguments of the upcall into the managed interceptor**, i.e. one of the `WebView`/`WebResourceRequest` jobject handles handed to the Mono `_n_shouldInterceptRequest` trampoline is already a dead Global. The abort happens **before our managed `ShouldInterceptRequest` body runs**.
- Crashes #3/#4 shape: `abort ← CheckJNI::DeleteRef ← libmonosgen` — Mono's runtime performs **`DeleteGlobalRef` on an already-deleted reference** while servicing the same callback path.
- Both shapes are consistent with the classic Xamarin.Android failure mode where Java-side GC frees indirect references backing Mono's `Java.Lang.Object` wrappers while the native→managed callback registration still holds them (CheckJNI strictness — notably always-on under uiautomator/accessibility-driven sessions) turns it into a hard abort. Upstream-corroboration search was attempted and blocked by tooling quota this session → re-check upstream (`dotnet/android`, issues titled around *shouldInterceptRequest deleted global reference*) as step 1 of triage.

**Code surface (all in the uncommitted change set, current tree = crashing build v2026.10.26.042035):**
- `src/IdNet.Client.Droid/MainActivity.cs` — shell; `Interceptor : WebViewClient` instance created inline at line 50 with no field keeping a managed strong reference beyond `_web`; activity declares only `ConfigChanges.UiMode`, so orientation/theme-other-than-UIMode changes recreate the Activity (old WebView + Interceptor die while Chromium may still have queued interception callbacks). No `OnDestroy` cleanup: the WebView is never detached/stopped/disposed.
- `src/IdNet.Client.Droid/ApiDispatcher.cs` — static dispatcher; `Handle(WebView owner, IWebResourceRequest request)` runs on a WebView network thread and **retains Java object handles across native-call scope**: `GetBodyViaJni` does `((IJavaObject)request).Handle` + raw `JNIEnv.CallObjectMethod` (line ~200); `EventBridge.Open(owner…)` stores the `WebView`. The `IWebResourceRequest` wrapper's jobject validity ends when the native callback returns — anything that keeps decoding it later rides on a dying reference.
- `src/IdNet.Client.Droid/EventBridge.cs` — static `ConcurrentDictionary<(WebView, int), Session>` keyed by the `WebView` **instance**; sessions of a *dead* shell are never closed (nothing calls `CloseAll`), so their pumps keep touching (`Post`/`EvaluateJavascript`) an already-Java-disposed WebView forever after an Activity recreation.
- `src/IdNet.Client.Droid/AppHost.cs` / `AndroidPlatform.cs` — process-wide singletons initialized from the Activity context; recreated shells re-enter `Init` over live state.

**Environment notes:** Samsung One UI ROM ships CheckJNI-sensitive tooling paths; crashes reproduce with the debuggable build whose sources equal `artifacts/idnet-android.apk`. Stale-APK gotcha applies when rebuilding (`rm -rf src/IdNet.Client.Droid/{bin,obj}` first; install with `-r -d`). NEVER read screenshots into agent context — text evidence only (logcat/uiautomator).

## Scope

**Included:** root-causing and fixing the SIGABRT on the interception path in `src/IdNet.Client.Droid` (shell lifecycle, interceptor/wrapper lifetime, dispatcher thread-safety, EventBridge session GC); a soak/stress harness that makes regressions visible; upstream-corroboration check for the Mono bridge shape.

**Excluded:** changing the no-listener interception architecture or the JS-bridge transport (their verdicts stand); desktop code; SSE revival; refactoring `ApiDispatcher` beyond what lifetime safety requires.

## Acceptance Criteria

- [ ] Root cause identified and written down here (§Root Cause once known) with the exact reference-lifetime violation named, corroborated by at least one of: targeted experiment flipping the fix off→on reproducing/not-reproducing, or an upstream issue match quoted with number.
- [ ] A repeatable device stress recipe exists (script under `scripts/` or documented in this plan) executing ≥10 min of continuous UI churn — focus-walks, taps, navigations, card saves, orientation changes (`adb shell settings put system user_rotation`), Activity recreate (`am start`), foreground/background flips — with logcat monitored for `JNI DETECTED ERROR|A/libc.*abort`. Baseline: crashes within minutes (documented). Fixed build: **zero aborts across ≥3 consecutive runs**.
- [ ] The four recorded trigger scenarios each pass post-fix on-device: ① display-config change mid-session ×5, ② idle accessibility-driven churn ≥10 min, ③ Routing-page save + immediate focus-walk ×10, ④ connect/disconnect cycles interleaved with rotation ×5 — VPN state consistent afterwards, no process restart in `dumpsys activity processes`.
- [ ] After an Activity recreation the old shell's bridge sessions are provably gone (logcat shows `CloseAll`/session-closed lines; no `+ bridge frame` from a dead view id; `Sessions` cannot grow per recreation).
- [ ] Full suites stay green: `dotnet test IdNet.slnx` (known load-flakes rule applies), Droid Release build 0 errors; if shared code is touched at all, vitest + lint too.
- [ ] Feature plan `android-web-ui-parity` Blockers note and this plan's README row updated when fixed; findings file gets the dated root-cause entry.

## Approach

Ordered steps, cheapest discriminator first:

1. **Upstream check** — search dotnet/android issues for `shouldInterceptRequest deleted global reference` / Mono `_n_` trampoline GC races. If a known issue with a version fix exists, record it; upgrading the workload may be the whole fix (still needs the soak to prove).
2. **Root the managed peers** — keep strong static/field references to the live `Interceptor`, `ConsoleToLogcat`, and `WebView` for as long as they're registered (`MainActivity` fields + `GC.KeepAlive` where relevant); never let Java-side registration outlive the managed wrapper's GC lifetime.
3. **Kill-after-callback JNI usage in `ApiDispatcher`** — snapshot everything needed from `IWebResourceRequest` *synchronously inside* `Handle` (url/method/headers/body via `GetBodyViaJni`) into plain managed data before dispatching; pass no `Java.Lang.Object` downstream except the `owner` WebView handled per step 4. Review raw `JNIEnv.CallObjectMethod` use against correct local-ref handling (`DeleteLocalRef`).
4. **Shell lifecycle hardening** — override `OnDestroy`: `EventBridge.CloseAll(_web)`, stop loading, remove from view hierarchy, call `_web.Destroy()`; make `AppHost.Init` idempotent across recreations; on recreate ensure only the newest shell's sessions pump. Consider adding more `ConfigurationChanges` flags (e.g. `Orientation|ScreenSize|KeyboardHidden…`) so ordinary rotation stops recreating the shell at all — matches how SPA state already survives UiMode flips without reload.
5. **Discriminator run**: with steps 2–4 in place but CheckJNI still strict, re-run the stress recipe; if crashes persist, bisect which handler retains refs (temporarily stub `GetBodyViaJni`, then EventBridge, one at a time under soak).
6. If proven upstream-only and unfixed: evaluate containment options (§Alternatives) and record the decision here before shipping.

## Alternatives Considered

- **Ship as-is / crash-and-restart resilience** — rejected first: kills an active tunnel silently, ×4 reproduction incl. idle proves ordinary interaction triggers it; unacceptable for a VPN product.
- **Disable CheckJNI to hide the abort** — not a fix (and not app-controllable on these paths); would only mask reference-lifetime corruption that later manifests as stranger memory bugs. Rejected.
- **Recreate-free single-instance WebView kept in a process singleton (never destroyed)** — contains the JNI churn by never tearing down the peer objects, but leaks across config changes and fights Android lifecycle expectations; keep only as last-resort containment.
- **Move interception to a custom `WebView` subclass or per-request `Java.Lang.Object` registry** — heavier restructuring of the shell for the same lifetime problem; only worth it if steps 2–4 fail.

## Risks & Open Questions

- The abort may be purely inside Mono's generated `_n_` trampoline (upstream bug we cannot patch locally) — mitigated by discriminator step 5 + containment option; needs the upstream check first.
- Reproduction is probabilistic (minutes-to-hours under churn): every "fix" must be judged by the ≥3-run soak, never one clean manual pass.
- Adding broad `ConfigurationChanges` flags means the SPA itself must tolerate rotation layout-wise — verify visually during scenario ① runs.
- ~~Evidence files live under `/tmp/opencode/` and are ephemeral~~ — resolved at plan creation: all four tombstone/log captures are committed-safe copies under `plans/bugs/evidence-android-jni-sigabrt/`.
- Whether Samsung-specific ROM behaviour (CheckJNI always-on with accessibility services) hides additional OEM variance from our test device — soak on at least one more WebView version if available.
