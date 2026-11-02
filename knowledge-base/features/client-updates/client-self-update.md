---
type: Component
title: Client self-update & auto update
description: How desktop and Android clients check for updates from two trusted sources (authenticated mesh announcements OR a TLS-fetched public manifest.json), verify against the offer's SHA-256 and atomically install new builds; manual Update vs opt-in auto update; desired-state reconnect across restarts.
tags: [client, updates, security]
status: stable
generated: { by: agent/llama-cpp-gmk-128/Qwen3.8-Flash-Next-UD-IQ4_XS, at: 2026-11-02T02:30:03Z }
sources:
  - id: plan-off-mesh-updates
    resource: https://github.com/idchrono/id-network/issues/28
    title: "Client updates without a mesh session"
  - id: manifest-model
    resource: src/IdNet.Core/Updates/UpdateManifest.cs
    title: Shared downloads-manifest wire model + UpdateOffers.SelectOffer — consumed by the server catalog AND both clients' off-mesh checks
  - id: off-mesh-loop
    resource: src/IdNet.Client.Core/App/DesktopApp.cs
    title: Off-mesh trigger loop — startup / ~6 h (DefaultOffMeshCheckInterval) / right-after-SessionEnded checks, suppressed while a session is live; OffMeshChecker seam drives Android's APK check instead
  - id: plan-per-client-keys
    resource: https://github.com/idchrono/id-network/issues/17
    title: "Per-client keys: replace the network pre-shared key with Noise IK client↔server sessions (import-only profiles)"
  - id: plan-remove-compat
    resource: https://github.com/idchrono/id-network/issues/5
    title: Remove all backward-compatibility and migration code
  - id: service
    resource: src/IdNet.Client.Core/Updates/UpdateService.cs
    title: State machine + verified download pipeline (desktop) + StateChanged event feeding the SSE "update" frame
  - id: support
    resource: src/IdNet.Client.Core/Updates/SelfUpdateSupport.cs
    title: SelfInstall / SelfRestart shared helpers (+ startup leftover cleanup)
  - id: settings
    resource: src/IdNet.Client.Core/Storage/UpdateSettings.cs
    title: update-settings.json — the autoUpdate switch
  - id: connection-state
    resource: src/IdNet.Client.Core/Storage/ConnectionStateStore.cs
    title: connection-state.json — the persisted desired connection state (restore-on-start)
  - id: endpoints
    resource: src/IdNet.Client.Core/Web/Api/UpdatesApi.cs
    title: /api/update, /api/update/check, /api/update/run, /api/update/settings (client web UI)
  - id: apk
    resource: src/IdNet.Client.Droid/ApkUpdate.cs
    title: Android pure logic — announcement AND manifest offer selection (SelectOfferFromManifest), hash check, install-intent spec
  - id: apk-host
    resource: src/IdNet.Client.Droid/ApkUpdateHost.cs
    title: IClientUpdateHost behind the standard /api/update contract on Android (snapshot shape + run → system installer)
  - id: announcement
    resource: src/IdNet.Server/Program.cs
    title: updateAnnouncement provider (read of the current DownloadsState catalog) + PushUpdate — UpdateNotify broadcast on DownloadsState.Changed / PublicAddress.Changed
  - id: notify-frame
    resource: src/IdNet.Core/Protocol/Control.cs
    title: UpdateNotify control frame ("update-notify") — runtime announcement push, null = clear (plan update-push-on-publish)
  - id: dispatch
    resource: src/IdNet.Core/Mesh/MeshNode.cs
    title: SetUpdate / UpdateChanged — registration seed and live UpdateNotify share one deduped path
  - id: service-runtime
    resource: src/IdNet.Client.Windows/ServiceRuntime.cs
    title: the Windows service's SCM glue — RequestRestart self-stop, teardown watchdog, the (1066, specific 1) STOPPED shape
  - id: win-platform
    resource: src/IdNet.Client.Windows/WinPlatform.cs
    title: the Windows platform layer — install write retry, restart plan (recovery self-ensure + self-stop), ExitSelfGracefully
  - id: ui-updates-card
    resource: src/IdNet.Client.Core/Web/ui/src/pages/updates/UpdatesCard.tsx
    title: The Updates page's card (own nav tab since plan web-ui-dns-updates-pages) — polls GET /api/update, refetches on the SSE "update" frame
  - id: supervisor
    resource: src/IdNet.Client.Core/App/DesktopApp.cs
    title: Desired-state supervisor — generation-stamped retries of transient connect failures while desire stands (capped backoff via MeshNode.ReconnectBackoff), fatal-stop, budget-exhaustion hand-off from the in-session loop
  - id: engine-failure
    resource: src/IdNet.Client.Core/Tunnel/Engine.cs
    title: ConnectFailureInfo(Reason, Fatal) + ConnectFailed — typed outcome per failed connect attempt; only a HandshakeRejectedException (server dropped the handshake after m1) is fatal
---

# Purpose

Let a client replace its own binary with a newer build published on the server ([downloads endpoint](downloads-endpoint.md)) and restart into it. Two paths share one pipeline: a human pressing **Update** in the client web UI, and — only when explicitly opted in — an unattended auto update. Default everywhere is OFF: applying an update replaces this binary and restarts it, so nothing happens without a human or a service deploy deciding otherwise.

# Trust model (two trusted sources for the hash)

An update offer arrives from one of **two places**, each with its own integrity anchor; downloaded bytes are always verified against the SHA-256 that came WITH the offer — never against anything else:

- **Mesh announcement (while connected).** The hashes travel over the authenticated control channel: `registered.Update` (`{Version, BaseUrl, Artifacts:{platform→sha256}}`, wire names PascalCase as declared — normative shape in [PROTOCOL.md](../../core/PROTOCOL.md)) arrives inside the client's authenticated Noise IK session with the server (its node key and the server key, plan #17). Files themselves come from the unauthenticated public `/downloads` endpoint over plain HTTP. A MITM can swap files on that endpoint but cannot forge the authenticated answer, so any tamper is caught by the hash check and aborts.
- **Off-mesh manifest check (no session required, plan #28).** With no session to authenticate an announcement, the client fetches `{downloadsUrl}manifest.json` itself over **CA-validated HTTPS** — cleartext URLs are refused outright by the fetcher — and verifies the artifact against the sha256 read from that TLS-authenticated document. Here certificate validation replaces the control-channel trust; it works wherever the downloads endpoint sits behind a TLS reverse proxy ([off-mesh checks](#off-mesh-update-checks-plan-28), [web-admin-public-exposure](../../guides/web-admin-public-exposure.md)).

The server omits the announcement field when downloads are disabled, nothing is published, or the public address has not resolved yet; unknown fields are ignored in both directions. The announcement is always computed **from the CURRENT catalog** (the shared `DownloadsState` holder) — seeded into every registration AND pushed live to connected members (**Live push (`update-notify`)** below), so a release published through the admin UI switches what clients are offered without a server restart, and deleting the latest release falls back to the next-newest surviving version (the catalog's disk cross-check + newest-stamp fallback, [downloads endpoint](downloads-endpoint.md)).

# Off-mesh update checks (plan #28)

A client with **no mesh session** can still learn about updates and install them. One trigger loop lives in `DesktopApp` and serves desktop AND Android:

- **Triggers.** One check shortly after start while idle; then every ~6 h (`DesktopApp.DefaultOffMeshCheckInterval`, injectable for tests); once more right after each `Engine.SessionEnded` (registered AFTER the existing `Updates.Reset()` handler, so the wake lands on a cleared service). Suppressed entirely while a session is live (SessionStarted/SessionEnded bookkeeping), and triggers never stack: an in-flight check is skipped, not queued. Manual press: `POST /api/update/check` runs one immediate check when allowed and answers the SAME snapshot body as `GET /api/update`; while a session stands it performs no fetch at all and just returns the current snapshot unchanged. The Updates card carries a **check now** button (`#check-update`) beside the primary action.
- **Where it fetches.** From the profile-persisted `DownloadsUrl`: the server stamps `{request-scheme}://{request-host}/downloads/` into every minted config at `POST /api/clients` — the same request-origin derivation as join links (plan #13), so behind Nginx Proxy Manager + `--web-trust-proxy` this is automatically the public https origin — and clients persist it in their profiles on import (`Profile.DownloadsUrl`). Re-import or connect refreshes the active source without a restart; re-importing a config without the stamp clears it back to null.
- **Old profiles.** A profile imported before #28 has `DownloadsUrl = null`. The check then makes ONE best-effort fallback attempt against `https://{serverHost}/downloads/manifest.json`, which typically fails cert validation (the host is usually a bare IP) — that failure IS the designed silent UpToDate, and such profiles gain off-mesh updates only after re-importing a freshly minted config. A failed EXPLICIT source never falls through to the guess.
- **How it verifies.** Bounded HTTPS-only GET (15 s timeout) of `{downloadsUrl}manifest.json` → parsed with the shared model (`src/IdNet.Core/Updates/UpdateManifest.cs`, linked in `sources` — the very records the server's catalog serves) → `UpdateOffers.SelectOffer` resolves Latest-marker-else-newest-stamp, requires strictly newer than the current build (`AppVersion.Compare`) and an artifact for this platform key, and builds url = `{downloadsUrl}/{version}/{file}`. The landed offer is the SAME `Available(version, sha256, url)` record an announcement produces, so download→verify→install, staged-file discipline and auto-apply all work unchanged — the pipelines cannot tell the sources apart.
- **Silence rules.** Unreachable manifest, TLS failure, malformed JSON, no artifact for this platform, equal-or-older stamp → stay UpToDate silently (debug-level log at most, `update(off-mesh): …`). An off-mesh check NEVER puts the service into Error state.
- **Precedence.** An off-mesh landing never clobbers a standing offer whose stamp is strictly newer (silent keep); announcements still overwrite freely — they arrive on the authenticated channel.

On Android the same loop drives the APK flow instead: `AppHost` sets `DesktopApp.OffMeshChecker`, routing every trigger to `UpdateFlow.CheckOffMeshAsync`, which selects via pure `ApkUpdate.SelectOfferFromManifest` (platform key `android`; UpdateService's own RID selection returns null there) and lands through the identical pre-download → SHA-256 verify → PackageInstaller-prompt path. No cleartext exception was added anywhere by plan #28 — both production fetchers refuse any non-https URL before connecting.

# Live push (`update-notify`)

Plan update-push-on-publish: registration is only the **seed** — an already-connected client no longer waits for its next re-registration to hear about a new release. The server broadcasts `{"t":"update-notify","Announcement":{…}}` (same shape as `Registered.Update`, normative in [PROTOCOL.md](../../core/PROTOCOL.md)) to every live member via `PushUpdate` (`src/IdNet.Server/Program.cs`), triggered by:

- **publish / delete-latest fallback / downloads switched off** — the `DownloadsState.Changed` event (raised AFTER the catalog snapshot swaps, so the provider re-read sees fresh state);
- **public address learned late or moved** — `PublicAddress.Changed`, which null→announces or re-stamps every live offer's `BaseUrl`.

With downloads disabled there is no announcement provider and `PushUpdate` returns early on every event (startup behavior unchanged). On the client, `MeshNode` routes the frame through **the same `SetUpdate` as the registration seed** — deduped (`UpdateChanged`, hence a fresh offer pipeline, fires only when the value actually changed) with identical semantics; an omitted/null `Announcement` clears the offer (downloads switched off mid-session).

The desktop web UI rides this too: every observable move of `UpdateService` state (offer landed / error set-cleared / reset — its `StateChanged` event, silent on content-equal announcements) pushes a named SSE **`update`** frame carrying the current `GET /api/update` snapshot over `/api/events`; the Updates page's card bumps its store counter (`updateRev`) and refetches immediately instead of waiting for its 10 s poll — which stays as fallback while SSE is down.

# Update flow (desktop)

1. **Check.** An offer arrives from the announcement — seeded at registration and pushed live via `update-notify`, both through the same deduped path (`MeshNode.UpdateChanged` → `UpdateService.OnAnnouncement`, see [Live push](#live-push-update-notify)) — or, with no session standing, from an [off-mesh manifest check](#off-mesh-update-checks-plan-28); both land in the same state machine. Strictly-newer stamps only — `AppVersion.Compare` on the `YYYY.MM.DD.HHMMSS` stamp ("dev" and empty sort oldest, so a dev build is always offered updates). The client picks its own RID key from OS+arch (`linux-x64 | linux-arm64 | osx-arm64 | win-x64`; null — e.g. an Intel Mac — silently means up-to-date) and resolves the fixed file name for it (the publish-layout contract, ported into `ReleasePublisher.ArtifactNames`: `idnet-client-linux-x64` / `-linux-arm64` / `idnet-client-mac` / `idnet-client-win.exe` / `idnet-android.apk`). State is `{ UpToDate | UpdateAvailable(version, sha256, url) | Error(msg) }`; a session end resets it.
2. **Download + verify.** HTTP GET streamed to a temp file while hashing incrementally; the computed SHA-256 must equal the **offer's** hash for this RID (from the announcement or, off-mesh, from the TLS-fetched manifest) — mismatch / HTTP error / timeout deletes the temp and surfaces an actionable `Error`, installed binary untouched, offer survives for retry.
3. **Atomic replace + restart**, per platform (`IClientPlatform.InstallSelfUpdateAsync`; null = ok, non-null = human-readable error surfaced verbatim by the UI):
   - **Linux / macOS:** write `<path>.new` → chmod 0755 → rename over the original (atomic). Restart: Linux `systemctl restart --no-block <basename>.service` when that unit is active (`systemctl is-active`), else re-exec self with exactly the same args; macOS `launchctl kickstart -k system/network.idnet.mac` when the LaunchDaemon is loaded, else re-exec.
   - **Windows:** a running image cannot be replaced — rename the exe aside to `<exe>.old`, copy the staged file under the original name (rollback restores `.old` on any failure so the install path is never left empty); the write retries up to 3 attempts (rollback between attempts, ~1.5 s pause) against transient locks — e.g. an AV sharing violation on the install path — and only the final failure answers the actionable error naming the path. Before any rename-aside, `WarmProcessAssembly()` forces `System.Diagnostics.Process` into the loaded-assembly set — a single-file bundle can otherwise resolve that assembly lazily against the image path, and the first later use inside the restart plan would fail after the exe has already moved to `<exe>.old`. Restart: when the `idnet-client-win` service is running, the service stops ITSELF through the SCM — no `cmd`/console child process: it first re-runs the installer's exact recovery lines itself — `sc.exe failure …` and `sc.exe failureflag … 1` (idempotent, best-effort), then cancels its own stop token so the same graceful teardown as a manual `Stop-Service` runs, and the final STOPPED report carries the distinctive `ERROR_SERVICE_SPECIFIC_ERROR` (1066) + specific-1 failure shape so the SCM's configured recovery actions are intended to restart the new binary ~5 s later. Live 2026-10-18 verification showed the install and self-stop now work, but recovery did not fire while `FAILURE_ACTIONS_ON_NONCRASH_FAILURES` was false — hence the installer and the update path's recovery self-ensure now also run `sc.exe failureflag <service> 1` ([follow-up](windows-service-self-update-restart-followup.md)). A hung teardown is self-healing: a watchdog FailFasts the process after ~20 s and the recovery restarts it either way (plan windows-service-self-update-restart). Otherwise the new binary is relaunched interactively.
   - Every entry point runs `SelfInstall.CleanupLeftovers()` at startup, best-effort deleting a `<exe>.new`/`<exe>.old` from a crashed attempt. A non-writable install path (non-root/user installs) gets an actionable error naming the path and pointing at the manual fallback — download by hand from the public `/downloads` page; no setuid helpers exist.

# Manual vs auto

- **Manual:** the web UI's dedicated **Updates** page (`pages/updates/UpdatesCard.tsx`) polls `GET /api/update` (10 s interval; an SSE `update` frame triggers an immediate refetch with the poll as fallback — [Live push](#live-push-update-notify)) → `{ currentVersion, latestVersion?, state: "up-to-date"|"update-available"|"error", version?, url?, error?, autoUpdate }`; the Update button (enabled only on update-available) POSTs `/api/update/run`, which runs download→verify→install under a one-at-a-time gate — a repeat call while running gets an immediate 409. After a real install the response may never arrive: the process restarts, and the SPA reconnects to the new build. A plain **check now** button (`#check-update`) beside it POSTs `/api/update/check` — one immediate off-mesh check when allowed (no live session), its snapshot reply rendered straight into the card ([plan #28](#off-mesh-update-checks-plan-28)).
- **Auto (opt-in):** `autoUpdate` persisted at `~/.config/idnet/update-settings.json`, shape `{ "autoUpdate": false }` — 0600 + atomic tmp+move like its sibling stores; corrupt/absent file or key reads as OFF. The web toggle (`POST /api/update/settings { "autoUpdate": bool }`) writes **only this file**. For service installs: `--auto-update on|off` and env `IDNET_AUTO_UPDATE`; precedence for the EFFECTIVE value is **CLI flag > env > file**, resolved once at start-up — a deploy-time override visibly outvotes the UI without losing the flip on disk.
- With auto ON, an arriving offer (announcement or off-mesh manifest check) offering something newer triggers the pipeline unattended (also when flipping the toggle ON over a live offer); every step logs to AppLog (download start/url, bytes + hash-ok, install target — Linux/macOS log the exact restart command, the Windows service needs none: it stops itself and the SCM recovery restarts it) and any failure settles in Error state **without touching the tunnel/session or exiting**. Retries come with the next announcement — a live `update-notify` push or a re-registration — or the next scheduled [off-mesh check](#off-mesh-update-checks-plan-28).

# Restoring the connection across restarts

The connection is no longer tied to the update path at all — it is **desired state**: whether the user last WANTED to be connected, and with which profile. `DesktopApp.RequestConnect(Profile)` persists it synchronously at request time (`ConnectionStateStore.MarkConnected`, file `~/.config/idnet/connection-state.json`, shape `{ "connectOnStart": false, "profileId": null }`, 0600 + atomic tmp+move like its sibling stores; corrupt/absent file → defaults) — deliberately independent of `Engine.SessionStarted`, so a connect that passes request validation but fails later during the handshake still counts as "wanted" — kept alive by retries within this process lifetime (below) and restored again on every restart. An explicit disconnect clears it (`RequestDisconnect`), as does deleting the profile the desire names (deleting a different profile keeps the desire). A corrupt or absent file defaults to idle; the next save rewrites valid JSON over a corrupt file.

`ClientHost` calls `DesktopApp.TryRestoreConnection` once per start, which consumes the desire in interactive mode — crashes, OOM kills, reboots, external redeploys and self-update restarts alike, right before the web server starts so the UI's first state poll already shows connecting/connected. Unknown desired profile → cleared + logged, no connect. A failed connect request keeps the desire (the supervisor below retries it while this process lives; a fresh start would restore again) and the process stays up ("staying up — fix it in the web ui"). Service mode (`--config`) never restores: its unit connects via its own config, and the update pipeline (install/restart) touches no flag whatsoever — but that `--config` connect marks this same desire when it passes validation, so a failure later during registration self-heals within lifetime through the very same supervisor.

**Within-lifetime self-heal.** The desired state now heals itself while THIS process is alive too — transient failures no longer wait for the next restart. `DesktopApp` runs one long-lived, event-driven supervisor task (no busy polling) that keeps retrying as long as the persisted desire stands and failures are transient: it acts ONLY when the engine sits Idle AND not owned by an in-session auto-reconnect loop — so it never fights mid-budget re-establishment, taking over exactly where Engine's bounded loop gives up on budget exhaustion (`MeshNode.MaxReconnectAttempts` = 10 attempts) or was never armed at all (a first connect that failed). Retries pace with the same curve as in-session deaths (`2^(n−1)` s, cap 30 s — one policy paces every death), and each pending retry is stamped with a desire generation: any successful Connect request, explicit disconnect or deletion of the desired profile bumps it synchronously, so no backoff wait can outlive what the user last asked for. Only a handshake the server dropped right after m1 (`HandshakeRejectedException`, message "the server did not accept the connection — the device may be revoked, or the config is outdated / the server key changed; import a new config" — unknown/revoked client, wrong server key, replayed handshake; plan #17) classifies as fatal; that stops after one attempt per generation with its reason logged once (`desired connect will not retry (fatal): …`), while everything else — register silence past timeout, socket/DNS errors around dial/write/read, any other fault — retries until the desire stands no more. Each supervisor attempt logs `desired connect retry N after backoff — attempting`. The typed outcome rides Engine's new `ConnectFailed` event with a `(Reason, Fatal)` record; status-line wording stays byte-identical.

Without a `connection-state.json` there is no desire to restore: the first restart stays idle until the user connects once via the web UI. Unknown keys in `update-settings.json` are ignored on load and dropped on the next save.

# Android

An install **prompt**, never a silent install, driven by either source: the announcement's `android` key + `idnet-android.apk` while a session stands, or an [off-mesh manifest check](#off-mesh-update-checks-plan-28)'s `android` artifact with no session (`ApkUpdate.SelectOfferFromManifest`, riding the shared DesktopApp trigger loop through the `DesktopApp.OffMeshChecker` seam). A fresh undismissed offer is pre-downloaded to the app files dir and verified against the offer hash; Install streams the staged APK into a `PackageInstaller` session (`ApkInstaller.cs`) whose result broadcast (`InstallResultReceiver`) launches the system confirmation dialog on `STATUS_PENDING_USER_ACTION` and surfaces every failure (e.g. `STATUS_FAILURE_CONFLICT` for a differently-signed build) in the **Updates page** — **the user confirms in the system dialog**. Without the per-app "Install unknown apps" grant the settings page for that toggle opens instead. The earlier `ACTION_INSTALL_PACKAGE` + `IdnetUpdateProvider` content-URI intent was replaced: deprecated since API 29, it could end in a silent no-op with nothing to log. "Auto" = pre-download + persistent prompt (re-offered until installed or dismissed; dismissal is per-version and in-memory). Since plan android-web-ui-parity the whole surface lives behind the standard `/api/update` contract: `ApkUpdateHost : IClientUpdateHost` answers GET snapshots in the exact shape `UpdatesCard` renders and POST run stages the verified APK then opens the installer (`ApiDispatcher` hands it the shell context); desktop registers no host and keeps its self-replace pipeline byte-for-byte. A Play Protect rejection of a sideloaded build surfaces as an error while the offer stays live (`INSTALL_FAILED_VERIFICATION_FAILURE`, install cancelled → Install still pressable). The pure decision logic (`ApkUpdate.cs`: offer selection, hash check, install-status mapping) has no Android types and runs on the host test runner; `IdNet.Client.Core` itself is now consumed by the app directly (it multi-targets `net10.0-android`). The download is plain `http://` (see the announcement's `BaseUrl`), so the manifest sets `android:usesCleartextTraffic="true"` — without it Android (target SDK 28+) refuses the request with `CLEARTEXT communication … not permitted` and every Retry fails identically; transport security is not part of the trust model on that path — the announcement hash is (plan #28's off-mesh checks do NOT rely on this flag: their manifest fetch is HTTPS-only and its derived download URL comes from the stamped https origin). The download socket is also `VpnService.protect()`-ed (`UpdateFlow.ProtectSocket`, a `SocketsHttpHandler.ConnectCallback`): Android has no server escape route in full tunnel, so an unprotected GET to the server IP loops into the app's own tun and fails as `Connection failure`.
