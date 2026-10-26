# Findings — Android web UI parity (survives the tasks folder; later tasks read this)

## 2026-10-26 — Verification pass 2: on-device evidence gaps closed (V1–V7, independent re-run)

Device SM-A307FN (`R58M97ALNPP`), app v2026.10.26.042035 (= `artifacts/idnet-android.apk`, md5 8e1c2158…, byte-current with sources). Rig: idnet-server on host 192.168.1.208 (data `/tmp/opencode/idnet-srv05`, web :8787 token spike05token) + three netns peers: `linux-peer` (idnVa, .9), `verify-gw-b` (.83) and `verify-gw-c` (.82) both started `--exit-node`. Evidence files `/tmp/opencode/verify-*`. All rig processes stopped, netns/veth/iptables removed, ports 7443/8787/8789 clear, device VPN off, release APK left installed idle with migrated data.

**Deviation from the V1 recipe:** the server's embedded exit node degrades without CAP_NET_ADMIN (`[exit-node] embedded exit unavailable — TUNSETIFF EPERM`) and running the SERVER as root was rejected as unsafe: its NAT/host-shape would add MASQUERADE + overlay routes for 100.64.0.0/16 on a host that already carries an UNRELATED live mesh client (`idnet0 = 100.64.0.4`). Two gateway candidates were instead provided by two netns `--exit-node` peers — functionally equivalent directory entries for the phone.

| Item | Verdict | Evidence (all TEXT under /tmp/opencode/) |
|---|---|---|
| V1 exit-node live switch | **MET** | `verify-v1-exit-switch.txt`: auto-pick gw-c → picker tap gw-b → logcat `gateway: selected exit-node 0a509ef4…`(=verify-gw-b) + UI state-frame text `routing via verify-gw-b`; NO tun re-establish between taps; post-switch ping 0% loss; back to auto → `preference cleared (auto-pick)`. Dispatcher logs method+path only, so activeGateway change is evidenced through the SSE-driven hero/panel texts + Engine lines. |
| V2 port-forward relay from phone | **MET** | `verify-v2-port-forward.txt`, `v-fw2.xml`: rule listen 9999→192.168.1.208:8899 added through Firewall modal UI; from linux-peer netns `curl http://100.64.0.84:9999/proof.txt` returned the host service payload; host access log shows the request sourced from the gateway netns (10.77.93.2) — full-tunnel egress left via the exit node NAT and hairpinned back. Store file pulled via run-as matches. |
| V3 TCP transport connect | **MET** | `verify-v3-tcp-transport.txt`, `v-hero-tcp.xml`: selector→TCP persisted (`Transport:"tcp"`), reconnect logged `connect: … · tcp` and EFFECTIVE `mesh up … · tcp`; hero chip text 'TCP'; restored UDP afterwards. |
| V4 DNS mode + local subnets persistence | **MET** | `verify-v4-dns-subnets-persistence.txt`: direct-doh+google and `192.168.0.0/16` entered via DNS/Routing page cards' saves → routing.json slots written (run-as); after force-stop+relaunch dumps re-read mode/provider/subnet inputs from disk (`v-subnets-persist.xml`). Defaults restored (routing.json back to `{LocalSubnets:["192.168.1.0/24"]}` before V6 wiped it anyway). |
| V5 firewall access rule effective | **MET** | `verify-v5-firewall-rule.txt` + ping files: block button on linux-peer row → access-rules.json Action 1 all ports, phone→peer ping 100% loss; unblock → 0% loss again. Enforcement is silent-by-design (drop counters only), connectivity flip is the observable. |
| V6 legacy→new migration E2E (AC7) | **MET** | `verify-v6-migration-e2e.txt`, `verify-v6-files.txt`: pre-plan HEAD (c6424f7) worktree built debuggable, installed for real; prefs seeded verbatim per old readers (profiles w/ imported identity fields, connection_settings_json tcp/direct-doh/cloudflare/subnet, camelCase access rule); legacy UI itself listed 'legacy-v6'; current release APK installed `-r -d` over it; logcat `[profiles, routing, access-rules] migrated` + prefs cleared once; SPA showed profile/TCP chip/subnet/block rule; JSONs pulled via run-as; relaunch = no re-migration. Final state: v2026.10.26.042035 with this migrated data. |
| V7 dark mode live toggle | **MET** | `cmd uimode night yes/no` while foreground → logcat-ui `[page] idnet-native color-scheme changed dark=true/false`, no reload; screenshot kept unseen at `verify-dark.png`. |

**DEFECT — task-10 JNI crash reproduced twice, incl. IDLE.** `JNI DETECTED ERROR IN APPLICATION: use of deleted global reference … MainActivity_Interceptor.n_shouldInterceptRequest` killed the process at 13:21:53 (active session, Routing-page focus-walk after a card save) and again at 13:40:58 with NO VPN session active, driven only by ordinary uiautomator dump/tap/keyevent churn on the foreground WebView. Full tombstones `verify-jni-crash-full.txt`, summary `verify-defect-jni-repro.txt`. This refines §Follow-up defect: not limited to display-config changes nor to active sessions — accessibility-driven UI churn alone is sufficient. Escalate before shipping.

Other notes: (1) run-as evidence required a debuggable build — plain `dotnet publish -c Debug` yields Fast Deployment APKs that abort on launch without the pairing package; `-p:UseSharedRuntime=false -p:EmbedAssembliesIntoApk=true` gives a standalone debuggable APK (used for identical sources, installed over data with `-r -d`). (2) An accidental extra 'save' press on the Routing page's Exit nodes card persisted `ExitNodes.Default=<gw-c>` mid-pass (a stray tap landing during re-layout); wiped by V6's uninstall+pm-clear path — final state unaffected. (3) The seeded empty `default` profile did NOT reappear when profiles.json came from migration — it originates in store-default seeding on fresh installs only.

## 2026-10-25 — Task 04: WebView shell + SSE over request interception (device spike)

Device: Samsung SM-A307FN, `com.google.android.webview` **155.0.8059.46**. Spike code:
`src/IdNet.Client.Droid/Spike/{SpikeWebViewActivity,SpikeApiDispatcher,SpikeEventBridge,SpikePipeStream}.cs`,
all marked `// SPIKE(task-04)`; activity component `network.idnet.app/network.idnet.app.spike.WebUi`
(started via `adb shell am start`, shipping MainActivity untouched). Logcat tag `idnet-spike`.

### What works (proven on-device, logcat evidence)

- SPA renders inside the WebView from Core's embedded resource
  (`IdNet.Client.Web.static.index.html`, 363 KB) under virtual origin `https://idnet.local/` served
  entirely from `ShouldInterceptRequest` — no `WebViewAssetLoader` needed for the spike. Gate card
  visible in uiautomator dump ("idnet client" / "Enter the token printed at startup." / "Connect"),
  React root mounted (`react-root children=1`).
- `/api/*` round-trips IN-PROCESS onto `ClientApiRegistry.TryFind` against a real `DesktopApp` rooted
  at app-private files dir via `ConfigPaths.OverrideDirectory`: GET `/api/state` 200, GET `/api/profiles`
  200, POST create ×2 → 201 with ids, DELETE ×2 → 204, request→handler→response lines all logged.
  Interceptor runs off UI thread; handlers block there directly (no hop needed); pushes to the page must
  hop TO the UI thread (`web.Post(() => web.EvaluateJavascript(...))`).
- **No listening socket**: while the spike ran, `adb shell ss -ltnp | grep -i idnet` empty and full
  `ss -ltn` byte-identical to pre-launch baseline.

### THE SSE VERDICT: intercepted-stream SSE is BUFFERED → JS-bridge transport WINS

A/B on the same device/run (server pushed a named frame every 2 s over both transports simultaneously):

- **Pipe path (intercepted `WebResourceResponse` body = custom blocking `System.IO.Stream`,
  content-type `text/event-stream`)**: fetch resolves headers fast (`status=200` at t+0.06 s) but the
  page received **zero body chunks** across ≥8 server-side pushes / 9+ s of live streaming — reader only
  finished when the client cancelled (`RAW done EOF chunks=0`). Predecessor's earlier run saw the same
  as "everything batched at stream close". Chromium delivers an intercepted response body ONLY when the
  stream closes. **Streaming through interception is dead; do not pursue it in task 08.**
- **Bridge path (fallback, adopted)**: document-start shim injected right after `<head>` replaces
  `window.EventSource`; page→native open/close via `GET /__spike/es-open?id=N` / `/__spike/es-close?id=N`
  through the SAME request interception; native→page per-frame `evaluateJavascript` of
  `window.__spikeEsDeliver(id, name, data)` posted onto the UI thread. Frames arrived LIVE while the
  stream stayed open: every 2 s beat reached the page ~5–7 ms after its embedded server UTC timestamp;
  event-driven frames (profile-delete `log` frames) arrived before the originating DELETE's HTTP response
  even returned. Server-side close fires error and the shim auto-reopens after 3 s (observed id=1 closed
  → id=2 opened +3.0 s, initial snapshots re-sent). Disconnect contract: `es-close` → dispose
  `EventStreams.Subscribe`.

**Transport contract for task 08**: carry events over the JS bridge exactly as above — keep the SPA
speaking plain `EventSource`, replace it at document start, ids sequence streams, `__open`/`__closed`
pseudo-frames map to open/error events, reconnect delay 3 s mirrors Chromium SSE semantics. The pipe/SSE
code (`SpikePipeStream` + dispatcher `Events()`) may be deleted by task 08 except that a real
`Stream`-body adapter is still useful for download endpoints (`ApiResponse.StreamBody` path works —
it just arrives whole at close, which is fine for downloads).

### Gotchas (each cost real time)

1. **`dotnet publish src/IdNet.Client.Droid -c Release` can silently reuse a stale packaged APK** when
   sources changed incrementally (device kept running old code; verified by pulling the installed APK
   back off the device and md5-matching it against the pre-edit artifact). After editing Droid or
   referenced-project sources: `rm -rf src/IdNet.Client.Droid/{bin,obj}` then publish, or otherwise
   verify freshness. This masquerades as "my code never runs".
2. `adb install -r` keeps stale assemblies → always `adb uninstall network.idnet.app` before installing
   spike APKs (predecessor note, confirmed).
3. `WebResourceRequest.getBody()` is NOT reachable via JNI on this WebView build
   (`LinkageError: no non-static method WebResourceRequestAdapter.getBody()[B`). The spike's injected
   fetch-patch mirrors string bodies into an `X-Idnet-Spike-B64` header instead — task 08 needs its own
   body channel decision (patched fetch in native mode, or POST-body-through-interception re-test later).
4. Client-side abort of an intercepted stream is invisible natively: JS `reader.cancel()` produced NO
   dispose/error on our pipe until we explicitly closed server-side. Disconnect detection therefore only
   works over the bridge's explicit `es-close`. Another reason interception loses for events.
5. `OnPageFinished` fires again for the SPA's `#/connection` hash navigation — inject once.
6. Mirror page console with a `WebChromeClient.OnConsoleMessage` override (deprecated API but current);
   it was the primary evidence channel.
7. Shim must be injected at document start (before bundle scripts capture `window.EventSource`) —
   prepending a `<script>` after `<head>` in the intercepted HTML works; `evaluateJavascript` at
   `OnPageStarted` is too late/unreliable for this.

Re-run recipe: see task file Result section commands (`/tmp/opencode/spike04d-logcat.txt` holds the
decisive run's logcat; screenshots `/tmp/opencode/spike04*.png`).

## 2026-10-25 — Task 05: Engine driving `AndroidPlatform : IClientPlatform` (device spike)

Device: Samsung SM-A307FN (USB adb `R58M97ALNPP`). Spike code:
`src/IdNet.Client.Droid/AndroidPlatform.cs` + `Spike/{SpikeEngineActivity,SpikeEngineVpnService}.cs`,
all marked `// SPIKE(task-05)`; components `network.idnet.app.spike.Engine` / `.EngineVpn`; shipping
MainActivity/IdNetVpnService untouched. Rig: local idnet-server on host 192.168.1.208 (`--public-ip` pinned),
second member = idnet-client-linux inside netns `idnetpeer05`. Evidence files `/tmp/opencode/task05-*.{log,txt}`.

### What moved into Engine cleanly (zero platform branching)

The whole session lifecycle ran on stock Engine against a phone-shaped platform: register → overlay IP →
Connected; clean disconnect (~150 ms to Idle, tun gone, server logged peer left); **pump-death auto-reconnect**
(fd killed via test hook → generic watch fired "tunnel lost mid-session — auto-reconnecting (up to 10 attempts)"
→ attempt 1/10 reconnected in ~300 ms); **user-intent-wins** (STOP during backoff of a genuinely dead server →
"auto-reconnect loop stopped (user disconnect)", silence after); **overlay-IP reassignment** (server restarted
with swapped assignedIp while connected → platform log "re-establishing the VPN interface", fresh Establish +
`DeferredTun.Swap`, session stayed Connected, mesh ping OK both directions afterwards). The self-test watchdog
(30 s / 3 s / two strikes) lives *inside* AndroidPlatform mirroring IdNetVpnService and kills its own fd to
reuse Engine's pump-death path — no engine change needed for it either.

### New OS-neutral hooks (the only Core-side deltas)

1. `IClientPlatform.AnnounceConnect(ConnectParams)` (default no-op): Engine calls it before CreateTun so the
   platform can bake its one-shot `VpnService.Builder.Establish()` (Android bakes address/routes/DNS at establish;
   desktop ignores it). `SetupFullTunnel`/`TeardownFullTunnel` became logged no-ops on the platform side.
2. `IClientPlatform.SocketProtector` (DIM, null default) → Engine passes it as `MeshNode.Options.ProtectSocket`;
   null everywhere else = byte-identical desktop behavior. Proven under full tunnel: control TCP + UDP data plane
   flow (`tcpdump` shows phone↔server udp/7443 both ways while default route is captured by tun0).
3. `TunIp.TryParseDnsQuery(..., IPAddress? alsoAcceptDestination, out IPAddress serverAddress)` +
   `TunDnsResponder(carrierAddress:)`: claim DNS aimed at a non-loopback carrier and reply FROM it (loopback stays
   the default; existing 40 DNS tests pass untouched). Needed because of finding #1 below.

### THE device findings (each cost real time)

1. **This Samsung rejects loopback VPN DNS outright**: `AddDnsServer("127.0.0.1")` — BOTH string and InetAddress
   overloads — and `addRoute("127.0.0.1",32)` throw `IllegalArgumentException("Bad address")` from
   `android.net.VpnService.check`, in any order. The shipping `IdNetVpnService.ConnectAsync` does exactly that
   call today ⇒ direct-doh on this device must crash/refuse there too. Task 07 needs the spike's fallback ladder.
2. **The resolver carrier cannot be our own interface IP either** — the kernel's local table delivers packets for
   a tun's assigned address in-kernel; they never reach the fd (verified: config applied cleanly per dumpsys, zero
   queries arrived). Working carrier = an UNOWNED address inside the overlay subnet covered by the baked route
   (spike uses second-to-last host addr → 100.64.255.253): ordinary routed packet → fd → responder claims it and
   replies from the exact aimed-at address. Proven end-to-end: google/cloudflare/github resolved via DoH AND zone
   names (`linux-peer.default.idnet` → .9, pinged through the tunnel) with full-tunnel + direct-doh active.
3. Core AppLog lands under logcat tag `DOTNET`, Droid AppLog under `idnet` — filter `-s idnet:* DOTNET:*`.
4. FGS `foregroundServiceType` attribute + `BIND_VPN_SERVICE` permission required or start/Establish throws;
   stale-APK gotcha recurred once more (always rm -rf bin,obj + md5 check); adb passes args through a device
   shell — wrap JSON extras in single quotes inside the remote command string.
5. Control-link "no-reply for 60 s" half-open flaps appeared during long full-tunnel runs on BOTH the phone AND
   the Linux peer ⇒ environmental (server/Wi-Fi NAT), not Engine-on-Android. Mesh pings failed only in flap
   windows and right after connect before relay convergence (~seconds).

### Not provable on this rig (escape clause, none blocking)

Dead-on-arrival netd race (never reproduced on this physical phone — DOA converges through WatchForTunnelDeath
anyway); Wi-Fi↔LTE handover (not inducible remotely); full-tunnel EXTERNAL egress data plane (test mesh has no
online gateway by design — routing shape proven instead: default dev tun0 in the per-uid table, local subnet
excluded, protected sockets escape).

### Gaps handed to task 07

AllowedPackages / DeviceDirectoryFactory are host-set properties on AndroidPlatform today (wire from real config);
self-test watchdog should be unified with IdNetVpnService's copy when MainActivity switches to Engine; ExitNode/
LocalExit refusals + `SetupDnsRedirect` wording already OS-neutral.

**VERDICT: GO.** The Engine drives a complete Android session — both DNS modes, both tunnel shapes, all four
reconnect behaviours — through two default-interface-member hooks plus one optional responder parameter, with
desktop behavior untouched; nothing encountered forces fallback Option B.

## 2026-10-25 — Task 07: shipping IdNetVpnService rebased onto AppHost/DesktopApp/Engine (device-verified)

Device SM-A307FN (`R58M97ALNPP`), rig = local idnet-server on 192.168.1.208 (data dir /tmp/opencode/idnet-srv05,
web token `spike05token`, join via `adb reverse tcp:8787` + `am start -a VIEW -d "idnet://join?url=http://127.0.0.1:8787/join/<tok>/config"`),
second member = rootless Linux client in netns `idnetpeer07` (veth 10.77.7.0/24 + MASQUERADE). Server ran WITHOUT
root (embedded exit degrades to "TUNSETIFF EPERM" — relay-only mesh, pings still flow). Evidence logs `/tmp/opencode/task07-*`.

### Architecture adopted (productionized from the task-05 spike)

- **AndroidPlatform is a late-attaching singleton**: AppHost.Init constructs it with NO VpnService (activities may
  open first); whichever IdNetVpnService instance hosts the tunnel `Attach()`es in OnStartCommand and `Detach()`es
  in OnDestroy (identity-checked so an old instance's destroy can't unbind a replacement). Establish() throws a clear
  error when detached; Protect() returns false. Engine/DesktopApp are constructed once per process either way.
- **The service is ~235 lines** (was 576): attach platform → bake allowed-apps carry-over → FGS notification rendered
  from `Engine.State/Status/AutoReconnectActive` → action dispatch: STOP=`RequestDisconnect`(+StopSelf),
  CONNECT=`RequestConnect`, none/**`android.net.VpnService`**=desired-state restore (`TryRestoreConnection`;
  StopSelf when no desire stands). Deleted outright: ReestablishLoopAsync, TransitionAsync gate, ArmReconnect/_reconLock,
  StartIpReassignmentWatch, StartTunSelfTest copy, WatchForTunnelDeath, TunnelDeadOnArrivalException, PendingConfig,
  ConnectionConfig — all covered by Engine supervision + AndroidPlatform watchdog (task-05 proven).
- New additive OS-neutral seam: `Engine.ForceReconnect()` (drops the live session's control socket) called from the
  service's ConnectivityManager default-network OnLost — handover parity with the bespoke `_node?.ForceReconnect()`.

### Acceptance evidence (logcat tag idnet/DOTNET, TEXT only)

1. **join→connect→ping→disconnect**: `deep link: imported 'task07-phone'` → tap Connect (+consent button1 tap) →
   `service start: action=network.idnet.app.CONNECT` → `tun interface up in 136 ms (100.64.0.10/16 full-tunnel)` →
   `idnet: connected — 100.64.0.10`; peer↔phone pings 0% loss both directions
   (`/tmp/opencode/task07-ping-{peer-to-phone,phone-to-peer}.txt`). Disconnect: `stop requested — tearing down tunnel`
   → `disconnected` → `idnet: disconnected` → `service destroyed`, server `[mesh] - task07-phone left` (~250 ms).
2. **server-restart IP reassignment** (killed server, edited clients.json assignedIp .10→.77, restarted): phone kept
   the session; control supervisor re-registered and within one watch tick:
   `overlay IP reassigned 100.64.0.10 -> 100.64.0.77: re-establishing the VPN interface` → fresh Establish 165 ms →
   `idnet: connected — 100.64.0.77`; ping after = `/tmp/opencode/task07-ping-after-reassign.txt` 0% loss.
3. **kill-and-restart resumes desired state**: force-stop (process death), then OS-driven start via Always-on toggle:
   `service start: action=android.net.VpnService` (fresh pid) → `restart: restoring the previously active profile
   (desired connection state)` → `idnet: connected — 100.64.0.78`. NOTE: Android names its always-on starts with
   action `android.net.VpnService`, NOT a null intent — classified as system restart now.
4. **notification wording** preserved verbatim from the bespoke lines (`AppLog` mirrors every notification text;
   dumpsys shows ongoing FGS on channel idnet-vpn, text `idnet: connected — 100.64.0.78`): "idnet: connecting…",
   "idnet: connected — <ip>", "idnet: failed — <reason>" (live-observed for a validation refusal),
   "idnet: reconnecting… (attempt N/10)" and "reconnect failed after 10 attempts — press Connect" mapped from Engine
   status strings in RenderNotification (engine-side wording proven live in task 05).
5. **airplane-mode cycle mid-session**: control link flap absorbed silently (`control link lost … attempt #1` →
   `control link restored after 31.2s down`), overlay ping healthy afterwards, no session churn.

### Gotchas found (each cost time)

1. **`VpnService.Builder.ExcludeRoute(IpPrefix)` does not exist in this .NET-android binding** — the call throws
   "no non-static method …excludeRoute" per CIDR and is swallowed by the per-entry guard. The OLD service had the
   identical call shape ⇒ LAN-bypass carve-outs were already dead-on-device BEFORE this rebase; behavior preserved,
   fix belongs to whoever touches route baking again (use `AddRoute` with excluded=false? verify on device).
2. Samsung One UI: writing secure setting `always_on_vpn_package_component` via adb flips the Settings toggle but
   enforcement only fires at the moment of a Settings-UI toggle; NO watchdog restart after force-stop/reboot was ever
   observed (96 s + boot polls). Process-kill auto-restart therefore stays an OEM manual check (escape clause).
   `am start-foreground-service` on the component is blocked for shell (BIND_VPN_SERVICE signature perm); raw `kill -9`
   from shell = EPERM (non-rooted). Use the Settings-UI toggle as the OS-driven-start generator.
3. VPN consent survives process restarts (tap once per install), so restore-path connects need no dialog — matches old app.
4. `adb reboot` drops `adb reverse` → join fetch fails "Connection failure"; re-run `adb reverse tcp:8787 tcp:8787`.
5. Divergence by design: after Engine's 10-attempt in-session budget exhausts, DesktopApp's desired-state supervisor
   keeps retrying while the desire stands (old Android hard-stopped at "press Connect"). Notification shows each attempt.
6. The service posts one transient `idnet: idle` line at every start before acting (RenderNotification-first for the
   FGS window) — cosmetic only.


## 2026-10-25 — Task 08: production WebView shell + SPA native mode (device-verified)

Device SM-A307FN (`R58M97ALNPP`), rig = task-07's still-running server (host :8787 token spike05token, join via
`adb reverse tcp:8787`; direct host-IP fetch from the phone FAILS — only loopback-through-reverse reaches it here).
Shipping code now: `MainActivity.cs` (WebView shell, widget UI deleted), `ApiDispatcher.cs`, `EventBridge.cs`,
`InterceptedStream.cs`; task-04 spike files deleted; SPA side in `Web/ui/src/transport.ts` (+ Gate bypass through
store init, no-Authorization by construction, startup/shell-message toasts). Final APK md5 d41c777e… Evidence
`/tmp/opencode/task08-*.{xml,png,txt}` incl. `task08-final-logcat.txt`.

### Transport contract as shipped (promoted from §Task 04 verbatim, renamed)
page→native `GET /__idnet/es-open?id=N&url=…` / `/__idnet/es-close?id=N`; native→page
`window.__idnetEsDeliver(id,name,data)` posted to UI thread; `__open`/`__closed` → open/error + 3 s reconnect. The
bridge class lives SPA-side (`BridgeEventStream`) so vitest covers selection/reconnect; window.EventSource is NOT
monkey-patched anymore — desktop path literally untouched (`openEventStream` returns the real thing when
`window.__IDNET_NATIVE__` is absent). Bodies: JNI getBody() still dead on this WebView build ⇒ injected fetch mirror
`X-Idnet-Body-B64` is THE channel in production too (dispatcher tries getBody first for future builds).

### Design decisions worth remembering
1. **Consent handoff**: POST /api/connect intercepted BEFORE registry dispatch → shell resolves consent (UI-thread
   Prepare(), system dialog, TCS with 120 s self-clearing deadline) → accepted = StartForegroundService(CONNECT
   [+profile-id extra]) and a synthesized desktop-shaped 202 {ok:true}; denied = 403 error JSON the page toasts. One
   tap end-to-end, no bespoke failure UI. Disconnect likewise routes ActionStop through the service.
2. **Chromium derives prefers-color-scheme from the HOST APP THEME** — under Theme.Material.Light, `cmd uimode night
   yes` never reached matchMedia (device-proven). Fix: values/+values-night `Shell` style pair + Activity
   ConfigurationChanges=UiMode → theme flips update media queries LIVE without reload ("changed dark=true/false").
3. **One shell instance** (`LaunchMode SingleTask`) + owner-bound bridge sessions keyed by `(WebView,int)`: stacked
   shells each numbered streams from 1 and pumped duplicates (observed live before fix). Deep link onto a live shell
   delivers via OnNewIntent → `idnet-shell-message` CustomEvent {message, refreshProfiles} (the natively-imported
   profile must refetch — SPA can't know profiles.json changed underneath it).
4. Notification tap returns to MainActivity unchanged (GetLaunchIntentForPackage; explicit component name
   network.idnet.app.MainActivity now set on [Activity] — am start needs it, crc64 default is gone).

### Gotchas (each cost real time)
1. **uiautomator does NOT reliably see WebView DOM changes while idle**: the toast rendered for its full 4.2 s
   (proven by injected DOM probe logging `<div class="toast">profile 'task08i-phone'…` + screenshot pixels) yet ~20
   consecutive dumps missed it; one dump taken during a window transition caught it earlier. For transient page UI:
   console-log evidence or screenshots, not uiautomator loops.
2. uiautomator itself flakes returning near-empty dumps right after launches — retry loop with size>5k check works.
3. AppLog ("idnet" tag) fans out as SSE log frames — bridge/dispatcher per-frame logs MUST go to their own logcat tag
   (`idnet-ui`) or they'd feed themselves. Spike's separate-tag pattern kept for that reason.
4. `adb shell cmd uimode night yes|no` is the dark-mode generator on this phone (works without root).
5. The Connection hero shows a seeded "default" profile on first launch (empty host ":7443") — pre-existing store
   seeding, unrelated to task 08.

### Acceptance evidence (final build d41c777e…, fresh uninstall/install each cycle, installed-APK md5 matched)
- Fresh launch → seven-page SPA (all nav texts in dump), no gate card; hash tap Routing→content, Back→connection IN-APP.
- Dark: `changed dark=true/false` console lines + #101418-pixel screenshot; live, no reload.
- Join cold start: import log + hero 'task08X-phone' @192.168.1.208:7443 selected + toast consumed-at-mount (+DOM/screenshot);
  reuse path: "shell message delivered to page" + hero switched to freshly imported profile.
- Connect: dialog ("Запрос на подключение") → OK → consent resolved granted → service CONNECT w/ profile id → tun up
  146 ms → connected 100.64.0.80; hero "connected — 100.64.0.80", single bridge session, 1 Hz stats frames. Disconnect:
  stop requested → disconnected → hero "disconnected". npm test 214 ✓ lint ✓ dotnet 1496 ✓.

## 2026-10-26 — Task 09: per-app allowlist + APK self-update surfaces (device-verified)

Device SM-A307FN (`R58M97ALNPP`), rig = task-07's server restarted WITH `--dl` (dir `/tmp/opencode/idnet-downloads`,
announcing v2026.10.26.001135 into every registration reply). The published artifact was the freshly built release APK
itself copied to `<dl>/<stamp>/idnet-android.apk` + a hand-written root `manifest.json`
(`{"latest":…,"versions":[{…,artifacts:[{platform:"android","file":"idnet-android.apk","sha256":…}]}]}`); the client build is
unstamped (`AppVersion.Current == "dev"`), which sorts older than ANY real stamp, so an offer always stands. Evidence
`/tmp/opencode/task09-*.{xml,json,log}`.

### Capability seams as shipped (all OS-neutral in Core, Droid supplies implementations)
- `IAppInventory.ListApps()` / `IClientUpdateHost { GetSnapshot, RunAsync, SubscribeChanged }` on `DesktopApp`; Desktop
  registers NEITHER → `GET /api/apps` answers its own 404 golden and no update host exists, so desktop bytes never move.
- `RoutingSettings.AllowedApps` writes NO key when unset/empty — routing.json and GET /api/routing stay byte-identical for
  existing users; PUT tri-state: array present replaces (`[]` clears), absent keeps.
- Android reads it through `AndroidPlatform.AllowedPackagesProvider`, resolved fresh at every Establish (IP-reassignment
  re-establishes pick up edits without a restart). Legacy carry-over now LANDS in this slot once and deletes its stash.
- SPA gate is one line: `String(platform?.name||"").toLowerCase()==="android"` — PackageManager reports `"Android"`, so the
  compare MUST be case-folded or the card silently vanishes on device while every vitest still passes.

### Acceptance evidence (TEXT only: logcat tag idnet/DOTNET + uiautomator dumps)
1. **card lists launchable apps**: expanded body enumerated 29 launcher packages with labels ("Amazon Shopping", "Chrome",
   "Facebook", … `com.android.chrome`) from `GET /api/apps`.
2. **selection persists across restarts**: two toggles → summary flipped to "only 2 apps routed through the VPN"; after
   `am force-stop` + relaunch the SAME text stood, read back off disk.
3. **allowlist actually restricts traffic** — three independent channels:
   - bake log: `app allowlist baked: only these 2 apps enter the tunnel (com.android.chrome, com.facebook.katana) —
     everything else keeps direct egress`;
   - OS-side config: `dumpsys connectivity` VPN agent shows `Uids: <{10172-10172, 10251-10251}>` on tun0 and Chrome's own
     default-network request tracked onto it; `userId=` for both packages matches those UIDs exactly;
   - re-bake after a second connect reproduced the same line.
4. **Updates page**: card reads "update available v2026.10.26.001135" + "this build v1.0.0 · server latest v2026.10.26.001135".
5. **Update press reaches the system installer**: pre-download over the *protected* socket finished in ~2 s while fully
   connected ("downloaded + hash-verified — staged at …/idnet-update-2026.10.26.001135.apk"); pressing update opened
   `PackageInstallerActivity` ("Установить обновление для этого приложения?"), session committed, and the eventual
   Play-ProTECT rejection surfaced as `install status 3 (INSTALL_FAILED_VERIFICATION_FAILURE)` → "install cancelled by the
   user — Install stays available" (no crash, offer still live). The unknown-sources leg was exercised too: with the grant
   absent the tap opened Settings ▸ ManageAppExternalSourcesActivity with an actionable message; granting it and retrying
   reached the real install prompt.

### Gotchas found (each cost time)
1. **uiautomator reports `[0,0][0,0]` bounds for WebView virtual nodes** on this One UI build unless accessibility is being
   actively driven — so coordinate taps computed from a dump land nowhere. What works: walk focus with `KEYCODE_TAB`, read
   the FOCUSED node's text each stop, act with `KEYCODE_DPAD_CENTER`. Blind-but-indexed toggling is verifiable afterwards
   through the bake log (it names exactly which packages got selected).
2. Chromium also drops whole collapsed `<details>` bodies out of the tree entirely — an unexpanded Apps card shows only its
   summary line, which looks identical to "the endpoint returned nothing". Expand before concluding.
3. Release APKs are not debuggable ⇒ `run-as … cat files/routing.json` fails ("package not debuggable"). Persistence proof
   must come from the UI state after force-stop, or from the connect-time bake log.
4. The seeded `default` profile reclaims hero selection after every process restart (task-08 §gotcha 5), so a blind Connect
   press hits it and dies on validation ("no server host" → then "PSK is empty" once a host is typed → then "missing node key").
   Delete it (`edit/delete` buttons are two unnamed stops after the row) instead of trying to repair it.
5. Play Protect gates self-updates of sideloaded builds on this device: the install session commits but verification can end
   in `INSTALL_FAILED_VERIFICATION_FAILURE`. Nothing in our flow assumes success — the offer survives and Install stays pressable.
6. `--dl` defaults to port 8789 bound to all interfaces while `--web` binds loopback; that asymmetry is what lets the phone's
   *protected* download socket reach the artifact when the join link still needs `adb reverse tcp:8787`.
