---
type: Component
title: Android client (IdNet.Client.Droid)
description: '.NET for Android client: a WebView shell over the shared Client.Core stack (SPA via request interception, no HTTP listener), VpnService platform, app groups as tunnel membership, in-tunnel DNS modes and the join-link flow.'
tags: [android, client]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-11-03T12:00:00Z }
sources:
  - id: plan-client-update-sources
    resource: https://github.com/idchrono/id-network/issues/38
    title: "Client update sources: persisted per-client source list, connected server auto-added, the selected source as the only origin of new versions (desktop + Android)"
  - id: update-flow
    resource: src/IdNet.Client.Droid/UpdateFlow.cs
    title: UpdateFlow.CheckAsync(selectedSource, announcement) — the APK check of the selected source + the announcement hash cross-check
  - id: plan-off-mesh-updates
    resource: https://github.com/idchrono/id-network/issues/28
    title: "Client updates without a mesh session"
  - id: plan-per-client-keys
    resource: https://github.com/idchrono/id-network/issues/17
    title: "Per-client keys: replace the network pre-shared key with Noise IK client↔server sessions (import-only profiles)"
  - id: plan-import-only-profiles
    resource: https://github.com/idchrono/id-network/issues/20
    title: 'Clients: import-only profiles'
  - id: plan-join-link-origin
    resource: https://github.com/idchrono/id-network/issues/13
    title: 'Server web: build the join-link URL from the request origin so it works behind Nginx Proxy Manager'
  - id: plan-remove-compat
    resource: https://github.com/idchrono/id-network/issues/5
    title: Remove all backward-compatibility and migration code
  - id: app-host
    resource: src/IdNet.Client.Droid/AppHost.cs
    title: VpnMembershipProvider = AppVpnMembership.For(AppsOnlyVpn, SessionAppRoutes) + AppRoutesProvider for the owner lookup
  - id: membership
    resource: src/IdNet.Client.Core/App/AppVpnMembership.cs
    title: Pure tunnel membership — apps-only tunnel → Allowed = tunnel apps, otherwise Disallowed = "this device" apps, never both
  - id: resolver
    resource: src/IdNet.Client.Core/App/AppFlowGatewayResolver.cs
    title: Pure per-flow app gateway behind AndroidPlatform (owner uid → packages → tunnel app → node; flow + uid caches, rate-limited warning)
  - id: app-groups-editor
    resource: src/IdNet.Client.Core/Web/ui/src/pages/routing/AppGroupsEditor.tsx
    title: 'Routing → Traffic rules app groups — gated on /api/state.platform.apps, nodes on appExitNodes, next-connect badge, #app-groups-empty-warning for target "this device" without a tunnel app'
  - id: shell
    resource: src/IdNet.Client.Droid/MainActivity.cs
    title: WebView shell — SingleTask, Shell day/night theme, edge-to-edge inset padding (InsetsAsPadding) + scheme-matched bars (ApplyBarScheme AFTER SetContentView), tunnel-consent handoff, desire-restore kick on cold open, back-gesture history
  - id: dispatcher
    resource: src/IdNet.Client.Droid/ApiDispatcher.cs
    title: Request-interception host — registry dispatch, native-mode injection, consent/service handoff, body mirror
  - id: bridge
    resource: src/IdNet.Client.Droid/EventBridge.cs
    title: JS-bridge event transport — /__idnet/es-open|es-close + pushed evaluateJavascript frames
  - id: transport-ts
    resource: src/IdNet.Client.Core/Web/ui/src/transport.ts
    title: SPA-side BridgeEventStream (desktop EventSource untouched when __IDNET_NATIVE__ is absent)
  - id: apphost
    resource: src/IdNet.Client.Droid/AppHost.cs
    title: App-wide bootstrap — ConfigPaths override, THE DesktopApp, Droid glue wiring
  - id: platform
    resource: src/IdNet.Client.Droid/AndroidPlatform.cs
    title: 'AndroidPlatform : IClientPlatform, IAppFlowGateways — one-shot Establish baking (allowed OR disallowed packages), DNS carrier ladder, self-test watchdog, GetConnectionOwnerUid on API 29+, AppExitNodesUnsupported below Android 10'
  - id: service
    resource: src/IdNet.Client.Droid/IdNetVpnService.cs
    title: Thin foreground-service host — attach/detach, notification wording, action dispatch
  - id: registry
    resource: src/IdNet.Client.Core/Web/Api/ClientApiRegistry.cs
    title: OS-neutral route table both hosts serve from (Kestrel adapter on desktop, dispatcher on Android)
  - id: responder
    resource: src/IdNet.Core/Dns/TunDnsResponder.cs
    title: TunDnsResponder + TunIp — the in-tunnel DNS answering (zone, pinned host, protected DoH, carrierAddress)
  - id: applog
    resource: src/IdNet.Client.Droid/AppLog.cs
    title: AppLog — Debug/Info/Warn/Error ring (500) + Serilog logcat sink (tag idnet), buffer-only
---

# Android client (IdNet.Client.Droid) — architecture

.NET for Android (`net10.0-android`, built against API 36 — the minimum the .NET android workload accepts; runs on Android 8+, including 15) app that is now **the same client as the desktops**: it references `IdNet.Client.Core` (Engine state machine, DesktopApp orchestrator, JSON stores, endpoint handlers, the React SPA bundle) alongside `IdNet.Core`. The hand-built native screens are gone — the phone renders the very same seven-page SPA as Linux/macOS/Windows inside a WebView, fed **in-process through request interception with no HTTP server and no listening socket anywhere**. Only what Android uniquely requires stays native: the WebView shell, the foreground VpnService, the join intent and the APK update installer. Device-verified decisions behind each shape come from plan android-web-ui-parity (its findings file is in git history before `a120a62`).

```
WebView shell ──intercepted requests──▶ ApiDispatcher ──▶ ClientApiRegistry (Client.Core) ─▶ DesktopApp / Engine
     ▲                                        │                                                │
EventBridge ◀── JS bridge (pushed frames)      └─ connect/disconnect → IdNetVpnService          ▼
                                                                                        AndroidPlatform : IClientPlatform
                                                                                         (VpnService.Builder / Protect)
```

## Host bootstrap (`AppHost`)

Whichever component starts first (a shell activity or the service) calls `AppHost.Init(context)`; everything else reaches the same objects through it:

- **Config root**: `ConfigPaths.OverrideDirectory` is set to the app-private files dir before any store resolves a default path — profiles/routing/access-rules/port-forwards/stats all persist there as the shared JSON files ([routing settings](../features/exit-routing/routing-settings.md), desktop-client storage section; see [Configuration storage](#configuration-storage-shared-json-stores)).
- Constructs **THE one `DesktopApp`** on THE one `AndroidPlatform`, then wires what Engine/DesktopApp cannot do themselves: the DNS responder's device directory (live closure over Engine's peers + own identity), the tunnel membership provider (`AppVpnMembership.For(app.AppsOnlyVpn, app.SessionAppRoutes())` read fresh at every Establish — in an `AppsOnlyVpn` session, i.e. the Full tunnel [route mode](../features/exit-routing/route-modes.md) with target "this device" and an app group using the tunnel, the tunnel apps as an allowed list; in any other Full session the "this device" apps as a disallowed list; both null = every app routed), the routes reader of the per-flow owner lookup (`AppRoutesProvider = () => app.SessionAppRoutes()`), `UpdateFlow.ProtectSocket` ← platform socket protector, `DesktopApp.OffMeshChecker` → `UpdateFlow.CheckAsync(app.UpdateSettings.SelectedSource, app.Updates.LastAnnouncement)` (plan #38 — the shared update-check loop drives the APK check of the selected source instead of UpdateService's RID-based one; announcements reach only the shared `DesktopApp` handler, which upserts the server's source and wakes the loop), and the two capability seams behind the shared API surfaces: `app.Apps = PackageManagerAppInventory` and `app.UpdateHost = ApkUpdateHost`.

## The WebView shell (`MainActivity`)

One window, no toolbar: a `WebView` loading the virtual origin `https://idnet.local/`, filling a `FrameLayout` (`_shell`) that is the content view. Component name stays `network.idnet.app.MainActivity` so launcher icons and the notification tap intent keep landing here.

- **No-listener design**: every request from that origin is answered in `ShouldInterceptRequest` — `/api/*` dispatches onto `ClientApiRegistry.TryFind` against the shared DesktopApp; everything else serves the embedded SPA bundle (`IdNet.Client.Web.static.index.html`) with a document-start script injected that sets `window.__IDNET_NATIVE__ = true`. There is deliberately no localhost server; `adb shell ss -ltn` while the app runs shows no idnet listener.
- **No token gate by construction**: interception happens inside our own process, so the origin IS the trust boundary — the page never sends `Authorization` and the dispatcher trusts it (the registry handlers are auth-free on both hosts; the desktop token middleware lives only in the Kestrel adapter).
- **Consent handoff** (one of exactly two native affordances left): `POST /api/connect` is intercepted BEFORE registry dispatch → hop to the UI thread for `VpnService.Prepare()` → system dialog when consent is missing (120 s self-clearing deadline) → accepted: start the foreground service with the profile-id extra + synthesize the desktop-shaped 202 `{ok:true}`; denied: an ordinary API error JSON the page toasts. Disconnect routes `ActionStop` through the service likewise. One tap end-to-end, no bespoke failure UI.
- **Desire restore on cold open**: an OEM process kill takes the tunnel down together with the app while the desire ("wanted connected") stands on disk — and the desktop contract restores that desire on every interactive start. So when the shell opens with `ConnectOnStart` standing and `Engine.State == Idle`, `OnCreate` starts `IdNetVpnService` with an ACTION-LESS intent, which lands exactly on the service's systemRestart branch → `TryRestoreConnection`; reopening after a silent death converges to connecting→connected instead of sitting at idle (logcat `shell: desired connection stands, engine idle — starting service to restore`). Safe by existing guards: the service ignores starts while Engine is not Idle (no double-connect) and `RequestDisconnect` clears the desire synchronously (user intent wins). `JoinActivity` deliberately has no such kick.
- **One instance** (`LaunchMode SingleTask`): deep links and notification taps reuse the live shell via `OnNewIntent`; stacked shells would each number bridge streams from 1 and pump duplicates. A message handed to a live page arrives as an `idnet-shell-message` CustomEvent `{message, refreshProfiles}` — a natively-imported profile changed profiles.json underneath the SPA, so the page must refetch.
- **Dark mode follows the system**: Chromium derives `prefers-color-scheme` from the HOST APP THEME, so the shell uses a `Shell` style pair (`Resources/values` + `values-night`) and declares `ConfigurationChanges=UiMode` — a dark/light flip updates the page's media queries live without reloading, and lands in `OnConfigurationChanged`, which re-runs `ApplyBarScheme` for the native strips.
- **Edge-to-edge insets**: the app targets API 36, so Android 15+ draws the window under the status/navigation bars and ignores `adjustResize`, while `env(safe-area-inset-*)` inside a WebView is always 0. The native side therefore keeps the page clear: the `InsetsAsPadding` listener pads `_shell` by `WindowInsets.Type.SystemBars() | DisplayCutout() | Ime()` (`GetInsets` takes the per-edge max, so the keyboard's height replaces the nav bar's while it is up) and returns `WindowInsets.Consumed` so the WebView is not padded twice; API 26–29 uses the legacy `SystemWindowInset*` values + `ConsumeSystemWindowInsets()`. The page itself is the shared SPA with its own [responsive layout](desktop-client.md#responsive-layout-phones-tablets-touch) (compact zone, ☰ menu, card tables, bottom Connect bar).
- **Bar appearance** (`ApplyBarScheme`, at create and on every uiMode change; at create it runs only AFTER `SetContentView` — on API ≥ 30 it touches `Window.InsetsController`, and `PhoneWindow.getInsetsController()` dereferences the not-yet-created DecorView before the content view exists → NPE at every cold start, proven ×4 on SM-A307FN; no visual reorder concern since `_shell`'s background is set there before the first frame, and `OnConfigurationChanged` needs no such care): `_shell` is painted in the page's `--bg` for the active scheme (dark `#101418`, light `#f4f6f8`), so the inset strips match the page; on the light scheme the bar icons turn dark (API 30+ `InsetsController.SetSystemBarsAppearance(LightStatusBars | LightNavigationBars)`, earlier `SystemUiFlags.LightStatusBar | LightNavigationBar`). Below API 35, where bars are opaque, the status/navigation bar colours are set to the same `--bg`.
- **System font scale is honoured**: the shell leaves `WebSettings.TextZoom` at its default, which follows the system font-size setting (accessibility); the SPA's wrapping rows and card tables absorb the narrower effective CSS width.
- Back gesture walks the page history first (sub-page → main), exiting only when there is nowhere left; the page console mirrors to logcat tag `idnet-ui`.

## Live events: the JS-bridge transport (SSE-over-interception is dead)

Device verdict (Samsung SM-A307FN, WebView 155, findings §Task 04): **Chromium delivers an intercepted `WebResourceResponse` body only when the stream CLOSES** — a `text/event-stream` InputStream never reaches the page incrementally, and client-side aborts of such a stream are invisible natively. So `GET /api/events` answers 501 on Android and events ride a bridge instead, while the SPA keeps speaking plain EventSource-shaped code ([transport.ts](../../src/IdNet.Client.Core/Web/ui/src/transport.ts)):

- page → native: tiny GETs `/__idnet/es-open?id=N&url=…` / `/__idnet/es-close?id=N` through the same interception; `es-close` disposing `EventStreams.Subscribe` IS the disconnect contract.
- native → page: per-frame `window.__idnetEsDeliver(id, name, data)` evaluated on the UI thread; frames come from the SAME `EventStreams` sources the desktop Kestrel SSE endpoint subscribes to — byte-identical payloads, different last hop.
- `__open`/`__closed` pseudo-frames map to open/error exactly like a socket open and a server-side EOF, including the 3 s auto-reconnect (mirroring Chromium's SSE retry cadence); each reconnect gets a fresh id. Bridge sessions are keyed by `(WebView, int)` because every shell instance numbers its streams from 1.
- The SPA picks the transport at `openEventStream()`: with `__IDNET_NATIVE__` absent (desktop, vitest) it returns the real `EventSource` — desktop bytes untouched. A whole-body stream adapter (`InterceptedStream`) survives only for download endpoints (`ApiResponse.StreamBody`, e.g. the log download), where "arrives complete at close" is fine.
- **Request bodies**: `WebResourceRequest.getBody()` is not reachable via JNI on current WebView builds, so an injected fetch patch mirrors string bodies into an `X-Idnet-Body-B64` header (the dispatcher still tries getBody first for future builds).

## Engine on `AndroidPlatform : IClientPlatform`

The full session lifecycle runs on stock [Engine](../clients/desktop-client.md#in-session-auto-reconnect) with zero platform branching (findings §Task 05): register → overlay IP → Connected; pump-death auto-reconnect; user-intent-wins; overlay-IP reassignment re-establish. What the OS layer does:

- **Late-attaching singleton**: AppHost constructs it WITHOUT a VpnService (activities may open first); whichever `IdNetVpnService` instance hosts the tunnel `Attach()`es in OnStartCommand and `Detach()`es in OnDestroy (identity-checked, so an old instance's destroy can't unbind a replacement). Establish() throws when detached; Protect() returns false.
- **One-shot interface baking**: Android fixes address/routes/DNS at `Builder.Establish()`. Two new OS-neutral hooks carry this shape: `IClientPlatform.AnnounceConnect(ConnectParams)` (default no-op — Engine calls it before CreateTun so the platform knows the session shape to bake; desktop ignores it) and `IClientPlatform.SocketProtector` (default null — Engine passes it as `MeshNode.Options.ProtectSocket`, byte-identical desktop behavior elsewhere). `CreateTun` returns Core's `DeferredTun`; `ConfigureInterface` runs THE one Establish (`SetBlocking(true)` — the fd is non-blocking by default and mesh-only connects died instantly without it) and attaches `AndroidTun` wrapped in `TunSelfTest`. A later call with a DIFFERENT ip is Engine's IP-reassignment watch → fresh Establish + `DeferredTun.Swap` (keeps the mesh node alive). `SetupFullTunnel`/`TeardownFullTunnel` are logged no-ops — the routes were baked.
- **Full tunnel** = default route minus local subnets as disallowed routes, decided from the announced params (Engine's own formula); see [Known issues](#known-issues--platform-limitations) for the ExcludeRoute binding gap.
- **App groups → tunnel membership** (plan traffic-rules-app-groups): only the ACTIVE app groups count — the App rules section on AND the group on (plan traffic-rules-switches; `SessionAppRoutes()` reads `RoutingSettings.ActiveAppGroups`), so the apps of a switched-off group, or of every group while App rules is off, are treated as in no group. `VpnMembershipProvider` is read FRESH at every Establish, so a web-UI edit lands on the next connect even across pure auto-reconnects. It answers the pure `AppVpnMembership.For(appsOnlyVpn, routes)` — EITHER `Allowed` OR `Disallowed`, never both (the builder refuses a mix):
  - an **`AppsOnlyVpn`** session — Full tunnel ([route mode](../features/exit-routing/route-modes.md#per-platform)) with the unmatched-traffic target "this device" (`ExitNodes.Default == "local"`) and at least one active tunnel app (`RoutingSettings.ActiveTunnelApps`), decided at connect by `DesktopApp.ConnectAppsOnlyVpn` and carried by the session → `Allowed` = the tunnel apps, baked via `AddAllowedApplication` (`app allowlist baked: …`): only those apps' traffic enters the tunnel and everything else goes direct (the engine logs `local exit: unmatched traffic of non-selected apps goes direct (per-app tunnel)` instead of the full-tunnel fallback warning). With an allowed list the TUN self-test stays off (the kernel does not divert our own probe's reply into the tunnel).
  - any other Full-tunnel session (target auto / a node) → `Disallowed` = the "this device" apps (null when there are none), baked via `AddDisallowedApplication` (`app groups baked: these N "this device" apps keep direct egress (…) — every other app enters the tunnel`); idnet's own package is never disallowed (skipped with a warning — the self-test and the on-fd resolver need its traffic inside), unknown packages are skipped with a warning, and the self-test keeps running.
  - no active app group (or a mesh-only / exit-node session) → both null: every app in the tunnel. With target "this device" and no ACTIVE tunnel app — e.g. after switching App rules or the last tunnel group off — the connect runs mesh only (`ConnectRouteMode` reads `ActiveTunnelApps`).
  Target "this device" with no tunnel app connects mesh-only (`DesktopApp.ConnectRouteMode` logs `… no app group uses the tunnel — this session runs mesh only …`). "This device" apps are outside the tunnel, so they reach neither the mesh nor an advertised LAN.
- **Per-flow app gateway (Android 10+)**: `AndroidPlatform` implements `IAppFlowGateways`, so the engine hands its `GatewayFor` to the MeshNode (`FlowGatewayFor`) in every Full-tunnel session. On API 29+ the constructor builds the pure `AppFlowGatewayResolver` (Client.Core) over two system lookups — `ConnectivityManager.GetConnectionOwnerUid(IpprotoTcp|IpprotoUdp, InetSocketAddress(tunnel address, source port), InetSocketAddress(destination, port))` (`Process.InvalidUid` → no owner) and `PackageManager.GetPackagesForUid` — and the live routes reader: a NEW flow's owner uid → its packages → the first tunnel app → its group's node, cached per flow (≤ 8 192 flows; idle expiry UDP 2 min / TCP 30 min) and per uid (10 min); a group without a node, a "this device" app or an unknown owner answers no opinion, and a lookup exception answers null with at most one warning per minute ([route modes](../features/exit-routing/route-modes.md#app-routes-tunnel-membership-and-the-flow-hook)). A group's node change reaches new flows at once; open flows keep their node. JNI: the four Java address objects are disposed per call; the `ConnectivityManager` / `PackageManager` peers are fetched per call and neither disposed nor stored. On Android 8–9 (`AppExitNodesUnsupported` = "choosing an exit node per app needs Android 10 or newer") no resolver is built and `GatewayFor` answers null at once — every packet is still parsed, routing is unchanged.
- **Self-test watchdog lives INSIDE the platform** (mirrors the old service loop: 30 s cadence, 3 s probe, two strikes): two misses kill the fd so Engine's generic pump-death watch rebuilds — one re-establishment mechanism for every platform. Dead-on-arrival converges there too (a pump that dies right after attach exits, arming the bounded loop).
- **Refused by name**: exit-node role (`a phone cannot NAT the mesh behind its mobile interface…`) and local-exit (`VpnService bakes routes at Establish time…`). The local-exit refusal is why the phone applies no per-domain exit rules: the Routing page's rule, group, observation and capture controls are disabled with that reason (`platform.localExitReason`). Full tunnel applies only its app-group half (membership by group, and on Android 10+ each group's node), and "this device" as the target works as the per-app tunnel above. Both route modes (Full tunnel, Mesh only) work.
- **Network handover**: the service's ConnectivityManager default-network OnLost calls the additive OS-neutral `Engine.ForceReconnect()` (drops the live control socket; Core's supervisor redials on the new network instead of waiting out its 60 s dead-link deadline).

## Service lifecycle (`IdNetVpnService`)

~210 lines (was ~580) of what only a VpnService can do — everything else moved to Engine/AndroidPlatform/DesktopApp desired state:

- Foreground with type **specialUse** (subtype "vpn" property) — mandatory FGS typing on Android 14+; ongoing notification whose wording is rendered from `Engine.State/Status/AutoReconnectActive`, verbatim-compatible with the old bespoke lines ("idnet: connecting…" / "connected — <ip>" / "reconnecting… (attempt N/10)" / "failed — …" / "reconnect failed after 10 attempts — press Connect"); tap returns via `GetLaunchIntentForPackage`. Manifest keeps `BIND_VPN_SERVICE` + the `android.net.VpnService` intent filter, which also surfaces it in the system's *Always-on VPN* picker.
- Action dispatch: `network.idnet.app.STOP` = user disconnect (`RequestDisconnect` clears the desire synchronously + StopSelf); `network.idnet.app.CONNECT` (+ optional profile-id extra from the SPA) = `RequestConnect`; no action / action `android.net.VpnService` (how Android names its Always-on starts — and how the shell's cold-open desire-restore kick arrives, see [The WebView shell](#the-webview-shell-mainactivity)) = **desired-state restore** — `TryRestoreConnection` resumes "wanted connected with profile X" across crashes/reboots/service restarts, StopSelf when no desire stands. Restore thus has two starters, the service being started by Android and the shell activity opening onto an idle Engine; both funnel through this one branch.
- `OnDestroy`: finish the session teardown best-effort (server sees PeerLeft), detach from the platform. The desire, if any, stays on disk for the next start.

Deleted outright by the rebase (all covered by Engine supervision): ReestablishLoopAsync, TransitionAsync gate, ArmReconnect/_reconLock, StartIpReassignmentWatch, StartTunSelfTest copy, WatchForTunnelDeath, TunnelDeadOnArrivalException, PendingConfig/ConnectionConfig.

## In-session auto-reconnect

The behaviours this page used to document as bespoke service logic are now the shared [Engine supervision](desktop-client.md#in-session-auto-reconnect) driving the Android platform — all device-proven on a Samsung SM-A307FN (findings §Task 05/07): pump-death detection + bounded reconnect (≤10 attempts, 1 s → 30 s capped backoff), user-intent-wins (Stop during backoff stops the loop; a new Connect supersedes it), overlay-IP reassignment after a server restart (`overlay IP reassigned …: re-establishing the tunnel interface` → fresh Establish + Swap, session stays Connected), dead-on-arrival converging on the pump watch, and the TUN liveness self-test via the platform watchdog. Control-link flaps still ride Core's supervisor (`LinkLost`/`LinkRestored`).

One deliberate divergence from the old app: when Engine's in-session 10-attempt budget exhausts while the **desire** stands, DesktopApp's desired-state supervisor keeps retrying with capped backoff ([self-update doc covers the supervisor](../features/client-updates/client-self-update.md#restoring-the-connection-across-restarts)) instead of hard-stopping at "press Connect"; each attempt shows in the notification.

## DNS (two modes: direct-doh | system)

Unchanged client-side choice, mirroring [client DNS modes](../features/system-dns/client-dns-modes.md); stored in `routing.json` (`DnsMode`, default `system`; unknown values read as system):

- **`system` (default)** — idnet touches nothing; the phone keeps its resolvers and their :53 rides the tunnel as ordinary traffic.
- **`direct-doh`** — answered ON THE TUNNEL FD by `TunDnsResponder`: provider host pre-resolved over the ordinary network before Establish (on failure that name answers SERVFAIL until reconnect), zone names from the live peer directory, foreign names over DoH on **protected sockets**, no plain-UDP fallback. The responder is disposed before the node at teardown.
- **The loopback ladder** (device finding, findings §Task 05): some devices — proven on Samsung One UI — reject a loopback tunnel DNS server outright (`AddDnsServer("127.0.0.1")` throws `IllegalArgumentException("Bad address")` from `VpnService.check`). The platform tries rung 1 (string overload), then the InetAddress overload, then falls back to carrying the resolver on an **unowned address inside the overlay subnet** (second-to-last host of the session's /prefix — our OWN interface IP never works: the kernel delivers it in-kernel and queries never reach the fd). For that, Core gained `TunIp.TryParseDnsQuery(…, alsoAcceptDestination)` + `TunDnsResponder(carrierAddress:)`: claim queries aimed at the carrier and reply FROM that exact address. Loopback stays the default everywhere else.

## Configuration storage (shared JSON stores)

All state lives as the shared Client.Core JSON files under the app-private files dir — `profiles.json`, `routing.json` (the `RouteMode` — absent = `full` —, transport, dnsMode/dohProvider, localSubnets, preferred-exit-node default, and the app groups — `ExitNodes.AppGroups` with package names here, desktop-ids on Linux, which shares them since plan linux-per-app-split-tunnel), `access-rules.json`, `port-forwards.json`, `stats.json`. The app keeps no settings in SharedPreferences. Unknown keys in these files are ignored and fall back to defaults; every app stays in the tunnel until the user picks "this device" as the target or an app group sends its apps elsewhere.

## Joining a mesh (the one-time join link — still the primary flow)

1. On the server's web UI, **Add device** (name only — every connection runs the per-client Noise IK session, so a config carries no sealing setting; it holds the device's node key and the server's public key `serverPubHex`) → a **one-time join link** (`{scheme}://{host}/join/<token>` — the origin the admin UI was opened on, e.g. `https://<domain>/join/<token>` behind the reverse proxy) with QR code and expiry countdown (single-use, 10 minutes).
2. Scan the QR → browser → **"Open in idnet app"** fires `idnet://join?url=<…/join/<token>/config>` → **`JoinActivity`** (unchanged intent filter: VIEW + BROWSABLE, scheme=idnet host=join; NoHistory so back can't re-burn the link) fetches and imports through `DesktopApp.ImportFromUrlAsync` (this consumes the token; re-import of the same device updates in place), then lands the shell — success shows as an SPA toast via the document-start extra on cold starts or the `idnet-shell-message` event on a live one; errors end in a native toast + main screen.
3. **Connect** in the Connection page → consent handoff → tunnel up. The imported node key rides along and the session handshake proves it to the server key from the config, so the server admits this device from its `clients.json`. A revoked device, or a config from before the server key changed, is dropped silently and shows "the server did not accept the connection — … import a new config".

Copy-paste / file import moved into the SPA's Import modal (link URL or raw config JSON, textarea or `.json` file picker) against `/api/import-link` / `/api/import`. Profiles are import-only (plan #20): a fresh install has none — nothing is seeded — so the SPA shows its zero-profile state (placeholder select, disabled Connect, an "import config" button in the profiles card), the only hand edit is a profile's display name, and `POST /api/profiles` has no route (404 `no route POST /api/profiles`). A profile without an imported config still cannot connect (refused with a hint to import). With no profile at all, a `POST /api/connect` that reaches the dispatcher is still accepted (202 — consent and the service start come first), and the tunnel service then refuses with `no profile — import a config first`, shown as an `idnet: failed — …` notification; the desktop hosts answer that refusal as a 400 directly ([Linux desktop client](desktop-client.md#the-local-web-api-token-gated)). Hostname servers are now resolved by Engine **at connect time** like every platform.

## Exit-node selection

The phone **consumes** exit-nodes advertised by other members (the server's embedded exit, Linux clients running `--exit-node`) and cannot advertise one itself ([node-agent.md](../core/node-agent.md)). Selection is identical to desktop in Full tunnel: gateways arrive in the state frame (`gateways[]`, `activeGateway`); the SPA's "Exit node" line (the Connection card's third setting, under Transport; no separate Exit Node card, and the Connection page is one column at every width, ≥1200px tablets included) is the Full-tunnel target picker — "auto (first available)", the gateways, and "this device (direct)" (offered because `platform.apps` is true; its hint `#gateway-local-hint` reads "only the selected apps use the tunnel"). A pick persists `ExitNodes.Default` and, while connected, POSTs `/api/gateway/select` — a live re-preference between nodes with no reconnect, cleared automatically when that gateway leaves. A pick that crosses the connect-time "this device" ↔ node boundary would need a new `Establish`, so the engine returns `appliesAtNextConnect` and the SPA toasts "applies at the next connect". In Mesh only the line is replaced by the dim mesh-only hint.

## Android surfaces in the shared SPA

- **Routing mode selector** (Connection page, shared with desktop — [route modes](../features/exit-routing/route-modes.md#interface)): a native `<select id="route-mode">`, so the WebView opens the system picker. Its two options, Full tunnel and Mesh only, both work on the phone; the `#route-mode-desc` line under the select describes the stored mode, and `#route-mode-pending` also covers the mesh fallback (target "this device" + no tunnel app in the SAVED active app groups — App rules on AND the group on → the next connect is mesh only).
- **App rules** (Routing → Traffic rules, the App rules section — named "App groups" before plan traffic-rules-switches — under the read-only "unmatched traffic →" line (`#exit-default`, the Connection page target) and above the inert domain rules — plan traffic-rules-app-groups merged the former Apps sub-tab, the Connection page's AppsCard before it, into one sub-tab with ONE Save): the apps collected into named groups, each with ONE gateway. A group header row carries the fold chevron, the name (renamed in place), the gateway select and delete; member rows carry a remove button; "+ new group" asks for a name and a gateway, "+ add app" opens a picker with a group select and a search box over the inventory minus the apps already in any group. The section head has the App rules switch `#app-rules-enabled` ("on"; off shows the dim `#app-rules-off` "off — kept, not applied; switch on and save to apply" and keeps everything editable) and every group header row its own switch ("enable group <name>"; an off group's rows are dimmed and tagged "off"); the Domain rules switch and the domain group switches are disabled here with the inert hint. Every edit, switches included, is a draft until the Traffic rules bar's Save, which is enabled for app edits although the domain rules are inert here, and sends ONE `PUT /api/routing` with `exitNodes.appGroups` and/or `appRulesEnabled` (Discard restores the last save). Switching App rules or a group off applies at the next connect, like any other membership change. Stored as `AppRulesEnabled` and a group `"Enabled": false` in routing.json (missing = on; API `appRulesEnabled` / `exitNodes.appGroups[].enabled`; [routing settings](../features/exit-routing/routing-settings.md)). Gateway options: "this device (own internet)" (titled "outside the tunnel — no mesh access", and the row says so), the exit nodes — enabled on Android 10+ (`platform.appExitNodes`), disabled on Android 8–9 with `appExitNodesReason` ("choosing an exit node per app needs Android 10 or newer", also shown as `#app-groups-nodes-unavailable`) — and "follow the Connection page target" (not chosen, `""`), selectable only on Android 8–9 (the one way to put apps into the tunnel there; on Android 10+ the row asks to "pick an exit node" and Save refuses `""`). The section is gated on the capability flag `/api/state.platform.apps === true`, not on the platform name. `DesktopApp.GetState` emits `apps = Apps is not null`, and `AppHost` sets `app.Apps = PackageManagerAppInventory`, so the flag is always true on the phone. Without the flag (false or absent) the section shows its "not available" reason and fetches nothing. Candidates come from `GET /api/apps` (launchable packages + labels via PackageManager, no QUERY_ALL_PACKAGES needed), fetched once when the Traffic rules sub-tab is first shown. Android wording: one `next-connect` badge; the save toast says "traffic rules saved; app rules apply at the next connect" (+ " (a group's exit-node change switches new connections live)" on Android 10+) or, with target "this device" and no tunnel app, "… no app group uses the tunnel — the next connect reaches only the mesh, internet goes direct"; `#app-groups-empty-warning` appears while the target is "this device" and the DRAFT has no active tunnel app (switching App rules or the last tunnel group off raises it). The same section renders on Linux (cgroup v2), with its own wording and an extra `live` badge ([per-app tunnel](desktop-client.md#per-app-tunnel-linux)). macOS lists its `.app` bundles ([macOS client](macos-client.md#app-groups-app-identity-and-the-local-relay)); Windows registers no inventory, so `/api/apps` answers its 404 golden there and the section shows the reason ([route modes](../features/exit-routing/route-modes.md#interface) has the full UI contract).
- **Updates page works on the phone**: `ApkUpdateHost : IClientUpdateHost` serves the standard `/api/update` contract from the APK flow ([client self-update](../features/client-updates/client-self-update.md#android)) — offers arrive ONLY from [update checks](../features/client-updates/client-self-update.md#update-checks) of the selected update source's manifest (plan #38), connected or not: `AppHost` wires `DesktopApp.OffMeshChecker` to `UpdateFlow.CheckAsync`, so the shared trigger loop (start / ~6 h / announcement / source selection / check now) drives them, selection goes through pure `ApkUpdate.SelectOfferFromManifest` (platform key `android`) followed by the announcement hash cross-check (`ApkUpdate.AnnouncedHashConflict`), and the fetch accepts http and https; the source list itself (add / select / remove, server auto-added on connect) is the shared Updates card + `UpdateSettings`; an announcement alone never produces an install prompt;
 pre-download over the protected socket + SHA-256 verify against the offer hash, POST run stages the APK and opens the system installer; the check-now button reaches this too via the shared `POST /api/update/check`. The restart overlay ends when the process dies on replace. Play Protect may reject the final commit for sideloaded builds — the error surfaces and the offer stays live.

## Logging

Buffer-only by design — no database and no day files on Android (`IdNet.Storage` is never referenced from this app, so no native `libe_sqlite3` ever enters the APK). Two rings feed three logcat tags:

- **Client.Core `AppLog`** carries everything Engine/DesktopApp/DNS-side logs; those lines ARE the SPA experience — the SPA's Logs page console queries them over the bridge (follow polls `GET /api/logs` every ~2 s) with .log/.gz downloads (`GET /api/logs` answers from the ring only — no store attached is the documented buffer-only posture, exactly like a desktop run whose DB failed to open; `/api/logs/archive` answers a valid gzip of the ring slice, `POST /api/logs/clean` reports zero without creating any file, and `PUT /api/logs/level` moves the level switch for the current run but persists nothing — there is no settings.json on Android). On logcat this ring appears under tag `DOTNET` (the console mirror).
- **The Droid-side `AppLog`** ([AppLog.cs](../../src/IdNet.Client.Droid/AppLog.cs)) — 500-line ring + Serilog logcat sink, tag `idnet`, priorities d/i/w/e — holds shell/service/platform lines (notification texts double as log lines, DNS carrier ladder, the tunnel membership bake lines `app allowlist baked: …` / `app groups baked: …`). The old native Log screen is gone; read it with `adb logcat -s idnet`.
- Per-frame UI-stack lines (dispatcher/event bridge/page console) go to their own tag `idnet-ui` ON PURPOSE — logging them into an AppLog that fans out as SSE `log` frames would feed itself.

Filter with `-s idnet:* DOTNET:* idnet-ui:*`. Level starts at `IdNetLogging.DefaultLevel` (no flag/env/settings.json on Android); the Logs page selector (`PUT /api/logs/level`) can raise or lower it for the current run only — nothing persists across launches. See [file logging](../features/observability/file-logging.md#android-srcidnetclientdroidapplogcs).

## Known issues & platform limitations

- **JNI SIGABRT on display-config change during an active session** (found task 10, ×2 reproduced): a configuration change (e.g. rotation/display event) landing while the tunnel runs crashes the process; evidence `/tmp/opencode/task10-evidence/crash-*.txt`. Needs follow-up before shipping.
- **LAN-bypass carve-outs are inert on device**: `VpnService.Builder.ExcludeRoute(IpPrefix)` compiles but its Java
  counterpart is missing from the device-side binding — every call throws `no non-static method …excludeRoute` at
  runtime and is skipped by the per-entry guard (with a warn line). The pre-Engine service had the identical dead
  call shape, so behavior is preserved, not regressed; whoever touches route baking next should try an alternative
  (`AddRoute(…, excluded: false)`) and verify on-device. Until then local subnets do NOT keep LAN traffic off the
  tunnel on Android.
- **Per-flow owner lookup cost** (plan traffic-rules-app-groups): on Android 10+ the first packet of every new TCP/UDP flow in a session whose app groups name a node costs one binder call (`getConnectionOwnerUid`) on the TUN pump thread — its latency is still to be measured on a device, and it runs JNI while the SIGABRT above is open (the lookup keeps no Java reference past the call). A flow key reused within its idle window inherits the cached answer.
- **Play Protect gates self-updates of sideloaded builds**: the PackageInstaller session commits but verification can end in `INSTALL_FAILED_VERIFICATION_FAILURE`; nothing assumes success — the offer survives and Install stays pressable.
- Aggressive OEM battery managers may still kill the service despite the FGS notification — exclude the app from battery optimization for overnight reconnects.

## Build & usage

Toolchain, commands and current limits: see [`src/IdNet.Client.Droid/README.md`](../../src/IdNet.Client.Droid/README.md). Setting up an emulator or a real phone for checks and tests (adb, camera-less join, logcat, scenario knobs): [android-test-device.md](../guides/android-test-device.md). The project is intentionally outside `IdNet.slnx` so the Linux build stays SDK-free; Client.Core multi-targets `net10.0;net10.0-android` with the whole Kestrel surface compiled out of the android target, and the shared registry's wire shapes are pinned by golden contract tests (`tests/IdNet.Tests/goldens`) so host drift fails loudly.

The byte-level contract both sides must honor lives in [PROTOCOL.md](../core/PROTOCOL.md), pinned by golden vectors in `tests/IdNet.Tests/ProtocolVectorsTests.cs`.
