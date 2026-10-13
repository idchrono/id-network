---
type: Component
title: Client self-update & auto update
description: How desktop + Android clients check for, verify and atomically install new builds — hashes from the authenticated control channel, manual Update button vs opt-in autoUpdate (default off), one-shot reconnect after an update restart.
tags: [client, updates, security]
status: stable
generated: { by: agent/opencode-qwen3.8-flash, at: 2026-10-11T18:00:35Z }
sources:
  - id: service
    resource: src/IdNet.Client.Core/Updates/UpdateService.cs
    title: State machine + verified download pipeline (desktop)
  - id: support
    resource: src/IdNet.Client.Core/Updates/SelfUpdateSupport.cs
    title: SelfInstall / SelfRestart shared helpers (+ startup leftover cleanup)
  - id: settings
    resource: src/IdNet.Client.Core/Storage/UpdateSettings.cs
    title: update-settings.json — autoUpdate switch + one-shot was-connected marker
  - id: endpoints
    resource: src/IdNet.Client.Core/Web/UpdatesEndpoints.cs
    title: /api/update, /api/update/run, /api/update/settings (client web UI)
  - id: apk
    resource: src/IdNet.Client.Droid/ApkUpdate.cs
    title: Android pure logic — offer selection, hash check, install-intent spec
  - id: announcement
    resource: src/IdNet.Server/Program.cs
    title: updateAnnouncement provider — per-registration read of the current DownloadsState catalog
---

# Purpose

Let a client replace its own binary with a newer build published on the server ([downloads endpoint](downloads-endpoint.md)) and restart into it. Two paths share one pipeline: a human pressing **Update** in the client web UI, and — only when explicitly opted in — an unattended auto update. Default everywhere is OFF: applying an update replaces this binary and restarts it, so nothing happens without a human or a service deploy deciding otherwise.

# Trust model (why no TLS on downloads)

The **hashes travel ONLY over the authenticated control channel**: `registered.Update` (`{Version, BaseUrl, Artifacts:{platform→sha256}}`, wire names PascalCase as declared — normative shape in [PROTOCOL.md](../../core/PROTOCOL.md)) arrives under PSK/node-key authentication. Files themselves come from the unauthenticated public `/downloads` endpoint over plain HTTP. A MITM can swap files on that endpoint but cannot forge the authenticated answer, so any tamper is caught by the hash check and aborts: **integrity is hash-anchored to the announcement — never read `manifest.json` for verification** (the client doesn't fetch it at all). The server omits the field when downloads are disabled, nothing is published, or the public address has not resolved yet; old peers ignore unknown fields both directions. The announcement is computed **per registration from the CURRENT catalog** (the shared `DownloadsState` holder, `src/IdNet.Server/Program.cs`) — so a release published through the admin UI switches what the next registration is offered without a server restart, and deleting the latest release falls back to the next-newest surviving version (the catalog's disk cross-check + newest-stamp fallback, [downloads endpoint](downloads-endpoint.md)).

# Update flow (desktop)

1. **Check.** Registration delivers the announcement (`MeshNode.UpdateChanged` → `UpdateService.OnAnnouncement`). Strictly-newer stamps only — `AppVersion.Compare` on the `YYYY.MM.DD.HHMMSS` stamp ("dev" and empty sort oldest, so a dev build is always offered updates). The client picks its own RID key from OS+arch (`linux-x64 | linux-arm64 | osx-arm64 | win-x64`; null — e.g. an Intel Mac — silently means up-to-date) and resolves the fixed file name for it (the publish-layout contract, ported into `ReleasePublisher.ArtifactNames`: `idnet-client-linux-x64` / `-linux-arm64` / `idnet-client-mac` / `idnet-client-win.exe` / `idnet-android.apk`). State is `{ UpToDate | UpdateAvailable(version, sha256, url) | Error(msg) }`; a session end resets it.
2. **Download + verify.** HTTP GET streamed to a temp file while hashing incrementally; the computed SHA-256 must equal the **announcement's** hash for this RID — mismatch / HTTP error / timeout deletes the temp and surfaces an actionable `Error`, installed binary untouched, offer survives for retry.
3. **Atomic replace + restart**, per platform (`IClientPlatform.InstallSelfUpdateAsync`; null = ok, non-null = human-readable error surfaced verbatim by the UI):
   - **Linux / macOS:** write `<path>.new` → chmod 0755 → rename over the original (atomic). Restart: Linux `systemctl restart --no-block <basename>.service` when that unit is active (`systemctl is-active`), else re-exec self with exactly the same args; macOS `launchctl kickstart -k system/network.idnet.mac` when the LaunchDaemon is loaded, else re-exec.
   - **Windows:** a running image cannot be replaced — rename the exe aside to `<exe>.old`, copy the staged file under the original name (rollback restores `.old` on any failure so the install path is never left empty), then restart the `idnet-client-win` service (`sc stop/start`) or relaunch interactively.
   - Every entry point runs `SelfInstall.CleanupLeftovers()` at startup, best-effort deleting a `<exe>.new`/`<exe>.old` from a crashed attempt. A non-writable install path (non-root/user installs) gets an actionable error naming the path and pointing at the manual fallback — download by hand from the public `/downloads` page; no setuid helpers exist.

# Manual vs auto

- **Manual:** the Connection page's Updates card polls `GET /api/update` → `{ currentVersion, latestVersion?, state: "up-to-date"|"update-available"|"error", version?, url?, error?, autoUpdate }`; the Update button (enabled only on update-available) POSTs `/api/update/run`, which runs download→verify→install under a one-at-a-time gate — a repeat call while running gets an immediate 409. After a real install the response may never arrive: the process restarts, and the SPA reconnects to the new build.
- **Auto (opt-in):** `autoUpdate` persisted at `~/.config/idnet/update-settings.json`, shape `{ "autoUpdate": false, "autoConnectOnce": false }` — 0600 + atomic tmp+move like its sibling stores; corrupt/absent file or key reads as OFF. The web toggle (`POST /api/update/settings { "autoUpdate": bool }`) writes **only this file**. For service installs: `--auto-update on|off` and env `IDNET_AUTO_UPDATE`; precedence for the EFFECTIVE value is **CLI flag > env > file**, resolved once at start-up — a deploy-time override visibly outvotes the UI without losing the flip on disk.
- With auto ON, an arriving announcement offering something newer triggers the pipeline unattended (also when flipping the toggle ON over a live offer); every step logs to AppLog (download start/url, bytes + hash-ok, install target, restart command) and any failure settles in Error state **without touching the tunnel/session or exiting**. Retries come with the next registration/reconnect.

# Reconnecting after an update restart

Service installs reconnect for free (`Restart=always` / Automatic + `--config …`). Interactive mode uses a one-shot was-connected marker: right before every update-triggered install (manual button and auto path share this exit step) `"autoConnectOnce": true` is persisted — *before* the install, since a successful replace kills the process mid-call; if the install errors instead, the marker is discarded again. The next start consumes it atomically (`ConsumeAutoConnectOnce`) → connects once with the previously active profile; a second start sees nothing and stays idle (service mode consumes-and-clears without acting).

# Android

The announcement's `android` key + `idnet-android.apk` drive an install **prompt**, never a silent install: while connected, a fresh undismissed offer is pre-downloaded to the app files dir and verified against the announcement hash; Install streams the staged APK into a `PackageInstaller` session (`ApkInstaller.cs`) whose result broadcast (`InstallResultReceiver`) launches the system confirmation dialog on `STATUS_PENDING_USER_ACTION` and surfaces every failure (e.g. `STATUS_FAILURE_CONFLICT` for a differently-signed build) in the update row — **the user confirms in the system dialog**. Without the per-app "Install unknown apps" grant the settings page for that toggle opens instead. The earlier `ACTION_INSTALL_PACKAGE` + `IdnetUpdateProvider` content-URI intent was replaced: deprecated since API 29, it could end in a silent no-op with nothing to log. "Auto" = pre-download + persistent prompt (re-offered until installed or dismissed; dismissal is per-version and in-memory). The pure decision logic (`ApkUpdate.cs`: offer selection, hash check, install-status mapping) has no Android types and is source-linked into the host test project — reuse of `IdNet.Client.Core` was rejected because its AspNetCore framework reference is not consumable from a net10.0-android app. The download is plain `http://` (see the announcement's `BaseUrl`), so the manifest sets `android:usesCleartextTraffic="true"` — without it Android (target SDK 28+) refuses the request with `CLEARTEXT communication … not permitted` and every Retry fails identically; transport security is not part of the trust model, the announcement hash is. The download socket is also `VpnService.protect()`-ed (`UpdateFlow.ProtectSocket`, a `SocketsHttpHandler.ConnectCallback`): Android has no server escape route in full tunnel, so an unprotected GET to the server IP loops into the app's own tun and fails as `Connection failure`.
