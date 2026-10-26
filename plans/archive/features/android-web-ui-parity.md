---
type: feature
status: completed
created: 2026-10-24
updated: 2026-10-26
---

# Android client: embed the shared web UI, unify on IdNet.Client.Core

## Status: Completed (2026-10-26 — 27b80c1)

## Summary

Bring `src/IdNet.Client.Droid` to the same interface as every other platform by embedding the very same React SPA (`src/IdNet.Client.Core/Web/static/index.html`) inside the app and driving it from the shared `IdNet.Client.Core` stack (Engine + storage + endpoint handlers), instead of the hand-built native Activity screens. The SPA is served into a WebView through request interception — **no HTTP server or listening socket anywhere in the phone process** — while desktops keep serving the identical surface over Kestrel. Native screens are deleted; only the thin shell (VPN consent, join intent, foreground notification) stays native. This ends the permanent fork between the phone's subset UI and the seven-page desktop console.

## Context

- Desktop clients (Linux/Mac/Windows) share `IdNet.Client.Core`: `DesktopApp` + `Tunnel/Engine` state machine behind an `IClientPlatform`, token-gated ASP.NET minimal-API control plane (`Web/*Endpoints.cs`, Kestrel on 127.0.0.1:8788), SSE stream (`GET /api/events`), and a single-file React SPA built from `Web/ui/` (pages: Connection, DNS, Routing, Firewall, Statistics, Updates, Logs).
- Android today references only `IdNet.Core`. Its whole management surface is code-built widgets: `MainActivity` (~500 lines: profile spinner, Connect, Full tunnel, DoH+provider, TCP transport, app picker, exit-node spinner), `ProfileSettingsActivity` (profiles + local subnets), `PeerListActivity`, `LogActivity`, `ProfileEditActivity`; storage is SharedPreferences (`ProfileStore.PrefsFile`, `connection_settings_json`, `access_rules_json` via `PeerAccessRules`, port forwards via `PortForwardRules`). Tunnel lifecycle lives in `IdNetVpnService` (DeferredTun establish-after-registration, dead-on-arrival check, pump-death watch, IP-reassignment watch, TUN self-test, re-establish loop) — logic that overlaps the desktop `Engine`'s supervision but has no web API or stats store behind it.
- Decided constraints (from the find-a-way exploration): same web UI literally; deep refactor onto `IdNet.Client.Core` approved; **no HTTP server even on localhost**; APK size and min-version (Android 8+, API-target 36) are not concerns; native screens removed entirely, no fallback screen.
- Key existing seams to reuse: `IClientPlatform` (`src/IdNet.Client.Core/Platform/IClientPlatform.cs`) is explicitly designed so "a platform port is one implementation plus a Program.cs"; Core already carries `DeferredTun` and `TunSelfTest`; `DesktopApp.GetState()/GetProfiles()/RequestConnect()…` return plain anonymous objects that the endpoints serialize — most handler bodies are already transport-light. The SPA's only host coupling is the token (`api.ts` Bearer header + `Gate.tsx`) and `new EventSource("/api/events?token=…")` in `App.tsx`.

## Scope

Included:

- OS-neutral endpoint layer in `IdNet.Client.Core` shared by the Kestrel mappers (desktop) and an in-process dispatcher (Android).
- Android app hosted on `Engine` + Client.Core storage via a new `AndroidPlatform : IClientPlatform`; reconnect supervision unified.
- WebView shell hosting the unchanged SPA bundle over an intercepted virtual origin; native-mode flag skipping the token gate; SSE carried without a socket.
- One-time migration of SharedPreferences data onto the shared file stores.
- An Android-only "per-app VPN" card in the SPA (the per-app allowlist has no desktop equivalent but must stay reachable once native screens go away), gated on the platform name the state frame already reports.
- APK self-update exposed through the existing `/api/update` contract so the Updates page works on the phone.
- Deletion of all management Activities/widgets.

Excluded: any visual/behaviour change to the desktop web UI beyond what the transport refactor requires; exit-node role on phones (still refused by name); iOS or other platforms; Keystore hardening of the PSK.

## Acceptance Criteria

- [x] Spike 1 documented with its outcome: SSE frames stream incrementally to `EventSource` through an intercepted `WebResourceResponse` InputStream on a real device/emulator — or the JS-bridge fallback is adopted and recorded as the decision. *(Outcome: intercepted streams are BUFFERED by Chromium 155 → JS bridge adopted; findings §Task 04.)*
- [x] Spike 2 documented: `Engine` driving `AndroidPlatform` reproduces every reconnect scenario from `knowledge-base/clients/android-client.md` (dead-on-arrival retry, pump-death, IP-reassignment re-establish, TUN self-test, user-intent-wins) on an emulator. *(GO verdict on the physical phone; DOA netd race not inducible there — engine-side proof + escape clause noted in findings §Task 05.)*
- [x] The phone shows the same seven pages as desktops, dark+light, driven by the shared bundle; no second copy of the UI exists.
- [x] Connect/disconnect, profile CRUD + one-time join-link import, exit-node selection, DNS modes, transport switch, local subnets, access rules, port forwards, statistics, updates and logs all work through the SPA on-device. *(Verification pass 2026-10-26 closed every sub-item on-device incl. live exit-node switch without reconnect, phone-side port-forward relay end-to-end bytes, tcp effective plane, firewall block/unblock connectivity flip — findings §"Verification pass".)*
- [x] `adb shell ss -ltn` while the app runs shows **no idnet listener**; the process opens no TCP listen socket for the UI.
- [ ] A QR/camera join link still imports a profile and lands the user in the SPA's Connection page. *(Deep-link path proven end-to-end via `am start`; the physical camera scan remains a human check.)*
- [x] Existing installs upgrade over old APKs; their profiles/settings/rules migrate once onto the shared JSON stores with nothing silently dropped. *(Proven e2e in verification pass: pre-plan HEAD legacy APK built, seeded via its native UI, current release installed `-r -d` over it — logcat `[profiles, routing, access-rules] migrated`, prefs cleared, data visible in SPA, no re-migration on relaunch; evidence `/tmp/opencode/verify-v6-*`.)*
- [x] `ProfileEditActivity`, `ProfileSettingsActivity`, `PeerListActivity`, `LogActivity` and the widget-built main screen are gone; remaining native code is shell/service/intents only.
- [x] Desktop suites green (`dotnet test`, `npm test`, `npm run lint`) with unchanged web-API contract; Android builds via the documented standalone command.

## Approach

Ordered phases; 1–2 are blocking spikes that decide details before any irreversible refactor (per the decision record).

### Phase 0 — OS-neutral endpoint seam (design constraint for everything after)

The handlers behind `Web/*Endpoints.cs` must stop seeing ASP.NET types at their core:

- Introduce a compact route registry in `IdNet.Client.Core/Web/Api/`: each endpoint becomes a plain handler `(request DTO, DesktopApp) → result record {status, json}` — most bodies already are (`DesktopApp.GetState()` etc.); today's inline lambda parsing moves into small per-route request records. Keep `ApiResults.cs` shapes as the wire truth.
- The existing `*Endpoints.Map(app, o)` files shrink to desktop adapters: extract path/query/body → call handler → write response; token middleware stays here (desktop-only concern). SSE keeps its ASP.NET implementation on desktop.
- `IdNet.Client.Core.csproj` multi-targets `net10.0;net10.0-android`; `<FrameworkReference Include="Microsoft.AspNetCore.App" />` and the Kestrel-side adapter files get conditioned off for android (the handler classes themselves stay AspNetFree). Android dispatcher lives in the Droid project and maps intercepted requests onto the same registry.
- Guardrail: new contract tests in `tests/IdNet.Tests` drive every registered handler through the desktop adapter and pin the whole route table's JSON responses against golden fixtures, so any drift between the two hosts fails loudly (one host suffices on the SDK-free CI).

### Phase 1 — Spike: SPA + events inside WebView without a socket

- Load `Web/static/index.html` from assets via `WebViewAssetLoader` under virtual origin `https://idnet.local/`.
- Prove `/api/*` fetches round-trip through `ShouldInterceptRequest` into the Phase-0 handlers (in-process, thread-hopped, results serialized back).
- **SSE decision**: return `text/event-stream` with an open pipe-backed `InputStream` written per frame; verify incremental delivery, client disconnect detection (for unsubscribing) and EventSource reconnect semantics on a real device. Fallback (pre-agreed): inject at document-start a shim replacing `EventSource` with a bridge over `postWebMessage`/`evaluateJavascript`; make this the pluggable transport module in `ui/src` either way (`App.tsx` line that does `new EventSource(...)` moves behind it).

### Phase 2 — Spike: Engine on AndroidPlatform

- New `AndroidPlatform : IClientPlatform`: `CreateTun` returns Core's `DeferredTun`; `ConfigureInterface`/`SetupFullTunnel` translate to `VpnService.Builder` routes (overlay /16, default minus local subnets as disallowed routes); DNS redirect = the existing `AddDnsServer("127.0.0.1")` + `TunDnsResponder` wiring moved behind the interface; exit-node refused by name; socket protection via `ProtectSocket`.
- Run `Engine` against it on an emulator and walk the reconnect scenario table from the knowledge-base page. Where Engine's supervision can't express a phone-specific shape (dead-on-arrival, self-test cadence), extend Engine rather than fork it — those behaviours must end up shared-callable so both platforms benefit.
- Gate for proceeding: all scenarios pass or have an agreed plan; otherwise fall back to Option B (kept below) — do not half-migrate.

### Phase 3 — Port the app

- **Host**: an application-wide `DesktopApp` equivalent constructed with android paths (`ConfigPaths` → app-private files dir); `IdNetVpnService` becomes a thin foreground service owning the host instance, its notification driven by state frames; consent flow (`VpnService.Prepare`) stays exactly where user presses Connect.
- **Shell**: rewrite `MainActivity` as WebView host (toolbar-free, matches SPA chrome); inject `window.__IDNET_NATIVE__ = true`; in the SPA: `Gate.tsx` auto-passes when that flag is set (`api.ts` sends no token then; Android dispatcher trusts the in-process origin). Keep `JoinActivity`: fetch+burn link through `DesktopApp.ImportFromUrlAsync`, toast-equivalent via SPA toast after load, navigate to Connection.
- **Storage migration** on first launch of the new build: profiles + active index + `connection_settings_json` → shared `ProfileStore` JSON and `routing.json` slots (`fullTunnel`, `transport`, `dnsMode`, `dohProvider`, `localSubnets`); `access_rules_json` → access-rules store; port forwards likewise. Old keys removed only after successful write.
- **Android-only UI additions in the shared SPA** (platform-gated off `/api/state.platform.name === "android"`): per-app VPN card — new endpoints `GET /api/apps` (launchable apps, answered from a native bridge) and routing-settings slot `allowedApps`; APK update actions route through the existing `ApkUpdate`/`ApkInstaller` flow behind the standard `/api/update` contract (the "restart overlay" becomes an install-prompt state).
- **Delete**: `MainActivity` widgets, `ProfileEditActivity`, `ProfileSettingsActivity`, `PeerListActivity`, `LogActivity`, `AppPickerActivity`, plus their now-dead helpers (`PortForwardRules.cs`, `PeerAccessRules.cs` replaced by shared stores).

```mermaid
flowchart LR
  subgraph before [Before]
    NUI[Native Activity UI] --> VPN[IdNetVpnService own logic] --> CORE1[IdNet.Core]
    WUI[React SPA] -->|HTTP+SSE| KEST[Kestrel 127.0.0.1:8788] --> ENG[Engine Client.Core] --> CORE2[IdNet.Core]
  end
```

```mermaid
flowchart LR
  subgraph after [After]
    WV[WebView shell] -->|"intercepted requests, no port NEW"| API[OS-neutral endpoint layer in Client.Core]
    API --> ENG[Engine + shared storage in Client.Core]
    ENG --> PLAT["AndroidPlatform : IClientPlatform (VpnService) NEW"] --> CORE[IdNet.Core]
    DESK["Desktop: same layer via Kestrel"] --> API
  end
  classDef changed stroke-width:3px
```

### Phase 4 — Verification & docs

- On-device pass of all seven pages against a live server (join QR flow included), reconnect battery from the knowledge-base page, `ss -ltn` check, upgrade-over-old-build migration check.
- Update `knowledge-base/clients/android-client.md` (architecture now = shared core + WebView shell), `src/IdNet.Client.Droid/README.md`, and cross-links in `desktop-client.md`.

## Alternatives Considered

- **Real Kestrel on 127.0.0.1 inside the app** — technically simplest; rejected outright by the hard constraint "no HTTP server even on localhost".
- **Option B — unified Engine/storage but Android-only JSON dispatcher mirroring the endpoint contracts** — zero desktop risk, faster to beta; lost because every future desktop endpoint would need manual mirroring, re-growing the platform fork this plan exists to kill. Kept as the emergency fallback if Phase 2 shows VpnService→Engine can't reproduce reconnect behaviour without pain.
- **Option C — WebView over the current service without moving to Engine** — fastest visual parity; lost because it permanently duplicates the state engine and stats semantics ("second brain" maintenance).
- **Native UI restyled/reorganised to mirror the web pages** — keeps two full UI implementations forever; contradicts the chosen direction of literal identity.

## Risks & Open Questions

- SSE-through-intercepted-stream is unproven on target WebViews → resolved by Spike 1 outcome; pre-agreed fallback: JS-bridge EventSource shim (accepted to touch shared SPA code). *(open until spike)*
- Reconnect-behaviour equivalence when `IdNetVpnService` logic folds into `Engine` — the phone's supervision was hardened against real OEM/Android shapes (dead-on-arrival races, netd wiring); regression here means "connected but dead" sessions in the field. Mitigation: Spike 2 gate + keeping Option B available. *(open until spike)*
- Multi-targeting `IdNet.Client.Core` with a conditioned ASP.NET reference may fight the build (android workload outside `IdNet.slnx`, embedded resources) — early validation inside Phase 0.
- WebView availability/version drift across devices (Android System WebView updatable component) — verify oldest supported device renders the bundle.
- Per-app allowlist card adds Android-only surface to the shared SPA — keep it strictly platform-gated so desktops never render or fetch it.

## Implementation Result

**Status:** completed · **Date:** 2026-10-26 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Multi-target Client.Core for android | done | net10.0;net10.0-android, AspNetCore + Web Kestrel files conditioned off per-file; ConfigPaths override seam; self-update refuses on Android |
| 2 | OS-neutral endpoint registry + goldens | done | Web/Api/ registry + AspNetApiAdapter; golden contract harness (drift guard proven by tamper test) |
| 3 | Migrate remaining REST endpoints | done | All 9 *Endpoints.cs folded into the registry (33 routes); raw-byte pre/post capture identical; EventStreams factored out of SSE |
| 4 | Spike: WebView shell + SSE (device) | done | SPA renders from embedded bundle via interception, no socket; **SSE verdict: intercepted streams BUFFERED → JS bridge**; findings §Task 04 |
| 5 | Spike: Engine on AndroidPlatform (device) | done | GO — full session incl. both DNS modes/tunnel shapes/reconnect behaviours via new AnnounceConnect/SocketProtector hooks + carrierAddress resolver param; Samsung loopback-DNS ladder discovered |
| 6 | Storage migration + AppHost | done | LegacySettingsMigration (prefs→profiles/routing/access-rules/port-forwards JSON, idempotent, corrupt-tolerant) + single DesktopApp host; AllowedApps stashed then landed in task 9 |
| 7 | VpnService rebased onto Engine | done | Service 576→235 lines, bespoke supervision deleted; device-verified connect/ping/IP-reassign/desired-state restore |
| 8 | Production WebView shell + native mode | done | MainActivity = shell; ui/src/transport.ts picks bridge vs EventSource; Gate/api token-free in native mode; consent handoff on POST /api/connect; DayNight theme fix |
| 9 | Android-only SPA surfaces | done | GET /api/apps capability seam + allowedApps routing slot + gated per-app card (UID diversion proven); APK updates behind /api/update → installer intent |
| 10 | Delete legacy screens; release APK | done | All old activities/helpers gone, manifest clean; artifacts/idnet-android.apk v2026.10.26.042035 installed over data; seven-page + connect-cycle device pass |
| 11 | Knowledge-base + README update | done | android-client.md rewritten; cross-links fixed across desktop/guide/feature pages; log.md updated |

**Changed areas:** `src/IdNet.Client.Core` (multi-target csproj, Web/Api registry replacing *Endpoints.cs, IClientPlatform/Engine hooks), `src/IdNet.Core/Dns/TunDnsResponder.cs` (carrierAddress param), `src/IdNet.Client.Droid` (full restructure: AppHost/AndroidPlatform/ApiDispatcher/EventBridge/LegacySettingsMigration/shell; all legacy screens deleted), `Web/ui` (transport module, native mode, apps card), tests (+golden harness, migration tests, gating tests).
**Verification:** dotnet test IdNet.slnx green (~1498; only known load-flakes, each passing isolated re-runs); vitest 219/219; eslint clean; Droid Release publish 0 errors; on-device evidence incl. no-listener proof — full trail in `plans/archive/features/android-web-ui-parity.findings.md` and `/tmp/opencode/task{04..10}*`.
**Manual checks remaining:** QR-camera join scan (deep-link path itself fully automated-proven); Wi-Fi↔LTE handover + overnight Doze/battery battery after the VpnService rebase; visual pass of seven pages dark+light on the physical screen (dark live-toggle log-proven in verification pass).

### Follow-up defect (escalated by verification pass 2026-10-26, out of this plan's scope)

Native SIGABRT `JNI ERROR: use of deleted/stale Global reference` in `MainActivity_Interceptor.n_shouldInterceptRequest` — reproduced FOUR times total: during display-config change with an active session (task 10, ×2) AND **fully idle under plain accessibility-driven UI churn** (verification pass, ×2; tombstones `/tmp/opencode/task10-evidence/crash-*.txt`, `/tmp/opencode/verify-defect-jni-repro.txt`, `verify-jni-crash-full.txt`). Not display-config-specific, not session-dependent — a lifecycle bug in the WebView request-interceptor's JNI global handling (suspect interceptor instance recreated/disposed while Mono keeps a stale JObject wrapper). Fires on ordinary user interaction patterns → shipping blocker. Tracked as dedicated bug plan **[android-webview-interceptor-jni-sigabrt](../../bugs/android-webview-interceptor-jni-sigabrt.md)** (evidence archived under `plans/bugs/evidence-android-jni-sigabrt/`).
