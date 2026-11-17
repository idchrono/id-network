---
type: Component
title: Client self-update & auto update
description: How desktop and Android clients read new versions ONLY from the ONE persisted update source — the connected server's announced downloads root, refreshed by every announcement (connected or not; it triggers checks and the #210 trust gate: strict announcement binding or a pinned-key manifest signature, fail-closed with neither) — verify against the offer's SHA-256 and atomically install new builds; manual Update vs opt-in auto update (the desktop switch, with a deploy pin disabling it); desired-state reconnect across restarts.
tags: [client, updates, security]
status: stable
generated: { by: agent/qwen3.8-flash-next, at: 2026-11-17T05:30:00+05:00 }
sources:
  - id: issue-210
    resource: https://github.com/idchrono/id-network/issues/210
    title: 'Client updates: signed downloads manifest — offer/hash must be vouched, not self-attested (strict announcement binding + pinned-key signature, desktop and Android)'
  - id: update-signing
    resource: src/IdNet.Core/Updates/UpdateSigning.cs
    title: Ed25519 sign/verify over the canonical payload (manifest with Signature=null → ToJson UTF-8); TryVerify never throws
  - id: profile-pin
    resource: src/IdNet.Client.Core/Storage/ProfileStore.cs
    title: Profile.UpdateSignPublicHex — the persisted pinned update key (imported from config, refreshed by registration, never un-set by a keyless reply)
  - id: spec-215
    resource: https://github.com/idchrono/id-network/issues/215
    title: 'Self-installing client and server: install/update from the downloads page and retire the install/deploy scripts'
  - id: install-service
    resource: src/IdNet.Client.Core/Platform/ServiceInstall.cs
    title: install-service / uninstall-service — first install, in-place update (unit/args kept), version guard, join on first install, purge
  - id: issue-205
    resource: https://github.com/idchrono/id-network/issues/205
    title: 'Service mode re-imports --config on every start: a deleted profile is resurrected and auto-connected after self-update / restart'
  - id: issue-203-failure-reason
    resource: https://github.com/idchrono/id-network/issues/203
    title: "Update download failures hide the real reason behind .NET's generic wrapper (macOS report) — failure lines name the root cause and the URL"
  - id: spec-189
    resource: https://github.com/idchrono/id-network/issues/189
    title: "Strip the built-in internet exit: the server's embedded mesh node loses the gateway role (device exit-node → server)"
  - id: spec-156
    resource: https://github.com/idchrono/id-network/issues/156
    title: "Web UI: replace every on/off checkbox with the Storybook ui/Switch toggle"
  - id: issue-183
    resource: https://github.com/idchrono/id-network/issues/183
    title: 'Client web UI: Updates panel always visible — "Up to date", check and auto-update switch'
  - id: update-panel
    resource: src/IdNet.Client.Core/Web/ui/src/pages/updates/UpdatePanel.tsx
    title: The always-visible Connection Updates panel — state line + check, Install on an offer, and the desktop-only auto-update switch (#183)
  - id: plan-144
    resource: https://github.com/idchrono/id-network/issues/144
    title: 'Client web UI: rebuild the SPA with Storybook primitives'
  - id: plan-132-per-platform-retention
    resource: https://github.com/idchrono/id-network/issues/132
    title: "Client updates: per-platform offer selection — the newest entry carrying this platform's artifact wins, the latest marker is inert; strictly-newer unchanged (retained older artifact of a skipped platform is offered)"
  - id: plan-102-ui-copy-dedupe
    resource: https://github.com/idchrono/id-network/issues/102
    title: 'Client web UI: repeated section hints, double card titles and duplicated name columns (dedupe pass)'
  - id: plan-ui-audit-fixes
    resource: https://github.com/idchrono/id-network/issues/92
    title: 'Web UI audit fixes: the Updates card states its state once — the summary row carries it, the body keeps only the error line (#update-state)'
  - id: plan-updates-duplicate-button
    resource: https://github.com/idchrono/id-network/issues/90
    title: 'Updates tab: duplicate "update" button — the restored details-head #run-update next to "check now" is the single apply button; the summary-row CTA is removed'
  - id: plan-single-update-source
    resource: https://github.com/idchrono/id-network/issues/53
    title: "Single read-only update source: the connected server's announcement replaces the per-client source list (desktop + Android)"
  - id: plan-silent-state-traps
    resource: https://github.com/idchrono/id-network/issues/71
    title: 'Client UX 1/4: eliminate silent-state traps (Capture save, import burn, hero profile, deep link, bare start, cleanup-routing, update badge)'
  - id: plan-client-update-sources
    resource: https://github.com/idchrono/id-network/issues/38
    title: "Client update sources: persisted per-client source list, connected server auto-added, the selected source as the only origin of new versions (desktop + Android)"
  - id: plan-off-mesh-updates
    resource: https://github.com/idchrono/id-network/issues/28
    title: "Client updates without a mesh session"
  - id: manifest-model
    resource: src/IdNet.Core/Updates/UpdateManifest.cs
    title: Shared downloads-manifest wire model + UpdateOffers.SelectOffer + UpdateOffers.AnnouncedHashConflict (the announcement hash cross-check) — consumed by the server catalog AND both clients' source checks
  - id: update-check-loop
    resource: src/IdNet.Client.Core/App/DesktopApp.cs
    title: Update-check trigger loop — start / ~6 h (DefaultUpdateCheckInterval) / announcement / source change / manual press, regardless of session state; OnUpdateAnnouncement (record + SetSource + wake); OnUpdateSourceChanged → reset + wake; OffMeshChecker seam drives Android's APK check instead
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
    title: update-settings.json — the autoUpdate switch + the ONE announcement-fed update source (Source / SetSource / NormalizeSourceUrl / SourceChanged; shape { autoUpdate, source? }, legacy list keys ignored)
  - id: connection-state
    resource: src/IdNet.Client.Core/Storage/ConnectionStateStore.cs
    title: connection-state.json — the persisted desired connection state (restore-on-start)
  - id: endpoints
    resource: src/IdNet.Client.Core/Web/Api/UpdatesApi.cs
    title: /api/update, /api/update/check, /api/update/run, /api/update/settings (client web UI; the #38 /api/update/sources[/select|/remove] routes are gone — the snapshot carries source / sourceInsecure)
  - id: apk
    resource: src/IdNet.Client.Droid/ApkUpdate.cs
    title: Android pure logic — manifest offer selection (SelectOfferFromManifest), AnnouncedHashConflict (key android), hash check, install-intent spec
  - id: apk-host
    resource: src/IdNet.Client.Droid/ApkUpdateHost.cs
    title: IClientUpdateHost behind the standard /api/update contract on Android (snapshot shape incl. source / sourceInsecure + run → system installer)
  - id: update-flow
    resource: src/IdNet.Client.Droid/UpdateFlow.cs
    title: Android APK flow — CheckAsync(source, announcement, pinnedKeyHex), the #210 gate via ApkUpdate.VerifyOffer, RejectOffer on any rejection, offers bound to the source they came from
  - id: public-downloads-source
    resource: src/IdNet.Server/Web/PublicDownloadsSource.cs
    title: The server's public update source — announced BaseUrl = --public-url pin > settings.json publicDownloadsUrl > mesh root http://{overlayIp}:{web}/downloads/ > none; Changed → PushUpdate
  - id: announcement
    resource: src/IdNet.Server/Program.cs
    title: updateAnnouncement provider (PublicDownloadsSource.Announcement over the current DownloadsState catalog) + PushUpdate — UpdateNotify broadcast on DownloadsState.Changed / PublicDownloadsSource.Changed (stored value + mesh listener bind/rebind/stop)
  - id: plan-downloads-on-web-port
    resource: https://github.com/idchrono/id-network/issues/40
    title: Client updates 404 behind Nginx Proxy Manager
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
    title: The Updates page's card (own nav tab since plan web-ui-dns-updates-pages) — polls GET /api/update, refetches on the SSE "update" frame; mirrors every snapshot into the store's updateAvailable slice; the single apply button is the details-head #run-update next to "check now" (#90 correction)
  - id: update-badge
    resource: src/IdNet.Client.Core/Web/ui/src/components/UpdateBadge.tsx
    title: The Updates nav item's "new" chip (both NavBar forms), a store subscriber on updateAvailable (plan #71)
  - id: supervisor
    resource: src/IdNet.Client.Core/App/DesktopApp.cs
    title: Desired-state supervisor — generation-stamped retries of transient connect failures while desire stands (capped backoff via MeshNode.ReconnectBackoff), fatal-stop, budget-exhaustion hand-off from the in-session loop
  - id: engine-failure
    resource: src/IdNet.Client.Core/Tunnel/Engine.cs
    title: ConnectFailureInfo(Reason, Fatal) + ConnectFailed — typed outcome per failed connect attempt; only a HandshakeRejectedException (server dropped the handshake after m1) is fatal
---

# Purpose

Let a client replace its own binary with a newer build published at its update source — normally a server's [downloads endpoint](downloads-endpoint.md), directly or behind a TLS reverse proxy — and restart into it. Two paths share one pipeline: a human pressing **Update** in the client web UI, and — only when explicitly opted in — an unattended auto update. Default everywhere is OFF: applying an update replaces this binary and restarts it, so nothing happens without a human or a service deploy deciding otherwise.

# Install vs update

The product owns both ends (spec [#215](https://github.com/idchrono/id-network/issues/215)): a client is installed by its
own `install-service` verb — directly or through the `/downloads/` one-liner — and **re-running that same command is the
supported in-place update**: it compares the installed binary's `--version`, stops the service, replaces the bytes and
restarts, without rewriting the unit/plist/`service-args.json` (so a pinned `--web`/`--exit-node`/`--config` survives).
The retired shell installers and deploy scripts are gone; see [install and update](install-service.md). The rest of
this page describes the **running client's own** check/download/install pipeline (web-UI Update button and opt-in auto
update), which shares the atomic-replace and restart machinery with `install-service`.

# Trust model (one origin: the selected source's manifest)

Plan #38 replaced the two parallel offer feeds of plan #28 (announcement offers while connected, a config-stamped manifest while not) with **one**: the `manifest.json` of the ONE **update source** is the only place a new version can come from — on desktop and Android, with or without a mesh session. Since plan #53 that source is not chosen by hand: it is the connected server's announced downloads root, persisted (see [Update sources](#update-sources-plan-38)). Downloaded bytes are always verified against the SHA-256 that came WITH the offer, i.e. the hash listed in that manifest — never against anything else.

- **HTTPS source.** The manifest is read over CA-validated TLS, so certificate validation is the integrity anchor for the hashes (the normal setup behind a TLS reverse proxy — [web-admin-public-exposure](../../guides/web-admin-public-exposure.md)).
- **HTTP source.** Accepted (the fetchers take `http` and `https`), but a cleartext manifest and its hashes can be tampered with on the way — the Updates card marks the `http://` source with an **"HTTP — not protected by TLS"** badge. Since [#210](https://github.com/idchrono/id-network/issues/210) such a source only ever lands an offer through ONE of two vouches — the shared gate `UpdateOffers.VerifyOffer` (`src/IdNet.Core/Updates/UpdateManifest.cs`, desktop AND Android; the pre-#210 same-version-only hash cross-check `AnnouncedHashConflict` survives merely as its legacy hash-return helper):
  - **Strict announcement binding.** When the connected server's last announcement (`registered.Update` / `update-notify`, traveling inside the authenticated Noise IK session — normative shape in [PROTOCOL.md](../../core/PROTOCOL.md)) names exactly this update source as its `BaseUrl` (canonical URL comparison: scheme/host case, default port, one trailing slash — the announcement vouches for exactly that root and nothing else), it must agree with the offer completely: the announcement must speak of the offer's version AND carry the manifest's hash for this platform. A version the announcement does not speak of, a missing/blank platform entry, or a differing hash all reject the offer — even when the manifest carries a valid signature (binding outranks signatures; the hash arm keeps its exact legacy wording "update vX rejected: sha256 mismatch between the manifest at {source}/manifest.json (offer hash) and the connected server's announcement (announced hash) for {rid} — the source may have been tampered with; nothing was downloaded", naming the ANNOUNCED hash). A rejection lands `Error` and drops the standing offer and staged file from that source, so neither the Update button nor auto update can fetch anything; a later check whose manifest agrees again lands normally. The announcement stays recorded after a session ends.
  - **Signed manifest vs the pinned key.** When no announcement vouches for this root (off-mesh against a stale root, another server, the announcement speaks of nothing), the manifest must speak for itself: `manifest.json` carries a `signature` field — lowercase hex Ed25519 over the document's CANONICAL payload (the manifest re-serialized with `signature` set to null — compact camelCase JSON, UTF-8), produced by the server's per-deployment signing key ([downloads endpoint](downloads-endpoint.md#signed-manifests-210)) — verified against the key the client PINNED to its profile (below). A missing signature or one that does not verify rejects with `Error` naming the signature failure ("… the manifest at {source}/manifest.json carries no update signature / does not verify against this client's pinned update key — the source may have been tampered with; nothing was downloaded").
  - **Neither vouch → fail closed.** No vouching announcement AND no pinned key: nothing lands — "connect to your server once to learn it before accepting updates from this source; nothing was downloaded". The pre-#210 rule "an unannounced cleartext root is trusted on its own manifest's word" is GONE: the manifest is now evidence, never a vouch by itself. (Rollout order: server first, then clients — a #210 client whose server never announced or stamped a key can only update from roots its announcements vouched while it was connected.)

## Pinning the update key (#210)

The client-side trust anchor is a **profile field**, `Profile.UpdateSignPublicHex` in `profiles.json` (0600 like the rest of the store; empty = never learned):

- **Imported** from the join config: the server stamps `updateSignPublicHex` (its current signing key's public half, hex) into every `GET /join/{token}/config` document and into every `registered` as the optional trailing field `UpdateSignPublicHex` ([wire-protocol.md](../../core/wire-protocol.md)).
- **Refreshed by registration:** `MeshNode` learns the field on every (re)registration that carries one and raises `UpdateKeyLearned` on change (rotation follows the connection with zero user action); `Engine` surfaces it (`Engine.UpdateSignPublicHex` + the forwarded event) and `DesktopApp.PinLearnedUpdateKey` writes it onto the ACTIVE profile. **A registration that carries NO key never fires the event — absence is never an un-pin**: a keyless server reply cannot clear a stored pin, and an old profile without the field simply stays un-pinned (fail-closed, not broken).
- The value is exactly what the check gate verifies signatures against (desktop through `UpdateService.PinnedKeyProvider`, Android through `AppHost` handing `UpdateFlow.CheckAsync(…, pinnedKeyHex)` the active profile's key).

The **announcement is no longer an offer.** `UpdateService.OnAnnouncement` only records it (`LastAnnouncement`, public so Android can read it); what the client does with it is described under [Update sources](#update-sources-plan-38): store its root as THE update source and check at once. The server still omits the field when downloads are disabled, nothing is published, or no announced root resolves yet (no pin, no stored value and the embedded server node — and with it the web host's mesh listener — not up); unknown fields are ignored in both directions. It is computed **from the CURRENT catalog** (the shared `DownloadsState` holder) under the server's **public update source** (`PublicDownloadsSource.EffectiveBaseUrl`: `--public-url` / `IDNET_PUBLIC_URL` pin (renamed from `--public-downloads-url` by [#236](https://github.com/idchrono/id-network/issues/236)) > the admin-UI value in `<data>/settings.json` key `publicDownloadsUrl` > the **mesh root** `http://{overlayIp}:{web}/downloads/` while the mesh listener is bound > none — [server](../../server/server.md#public-update-source); since [#40](https://github.com/idchrono/id-network/issues/40) `/downloads/*` is served on the web port, [downloads endpoint](downloads-endpoint.md)) — seeded into every registration AND pushed live (**Live push** below). Old clients that still land announcement offers download from that `BaseUrl`.

**Off-mesh updates need a public source.** The mesh root is reachable only through the mesh: a client whose update source is the mesh root finds nothing while disconnected (the check fails quietly) and recovers once connected. To update clients from anywhere, set an HTTPS public source behind a reverse proxy (`--public-url`, or the admin Downloads page — [web-admin-public-exposure](../../guides/web-admin-public-exposure.md)); the server refuses a loopback host (`localhost`, `127.0.0.0/8`, `::1`) there.

# Update sources (plan #38)

Every client keeps ONE persisted **update source** — the downloads root that serves `manifest.json` — in `update-settings.json` next to the auto-update switch (`src/IdNet.Client.Core/Storage/UpdateSettings.cs`). Plan #53 replaced the #38 source list and its selection with this single value, fed exclusively by the connected server's announcement and persisted, so off-mesh checks (plan #28) keep working across restarts against the last known root:

```jsonc
{ "autoUpdate": false, "source": "https://vpn.example.com/downloads/" }
```

- **URL rule** (`UpdateSettings.NormalizeSourceUrl`): absolute `http`/`https` with a host, no user info, query or fragment; scheme and authority lower-cased (default port dropped), path case kept, exactly one trailing `/` — so `HTTPS://VPN.example.com/downloads` and `https://vpn.example.com/downloads/` are one source. Anything else is rejected (`ArgumentException`) — inside `SetSource` that means an unusable announced root changes nothing. The server normalizes its announced root by the same rule (`PublicDownloadsSource.TryNormalize`, pinned equal by a parity test), so the stored source equals the announced root.
- **Fed by every connect.** On every announcement from the live session (registration seed and `update-notify`), `DesktopApp.OnUpdateAnnouncement` records it, then calls `UpdateSettings.SetSource(BaseUrl)`: the announced root becomes THE source — connecting to a second server replaces the first server's root. An announcement with an absent or unusable root never clears a known source (logged at debug); the check still runs, and a server announcing nothing (downloads off) changes nothing. An announcement naming the already-stored root stays quiet.
- **A source change resets.** When the source actually moved, `UpdateSettings.SourceChanged` fires: the standing offer, "latest" and any staged file belonged to the old root — `UpdateService.Reset()` drops them and the loop checks the new source at once.
- **No list, no selection, no editing, no migration.** Plan #38's list — `manual`/`server` kinds keyed by `serverKey`, first-source auto-select, the one-time `Profile.DownloadsUrl` seeding (`SeedUpdateSourcesFromProfiles`, gone together with the legacy property) — is retired by #53. A file still carrying the legacy `sources`/`selectedSource` keys loads without error: the unknown keys are ignored and dropped on the next save (convention [#5](https://github.com/idchrono/id-network/issues/5)) — the first connect stores the new shape. With no source yet (never connected) no check fetches anything and the card says so.
- **Persistence.** Atomic tmp+move + 0600 like the sibling stores; a hand-edited bad root reads as none, never fatal; a corrupt or unreadable file falls back to the defaults (OFF, no source) and the next save rewrites valid JSON over it.

Web API (client, all answering the `GET /api/update` snapshot): plan #53 removed the source-editing routes — `POST /api/update/sources`, `/sources/select` and `/sources/remove` are gone (the desktop adapter answers its usual gone-route `405`, Android's dispatcher `404`), replacing `DesktopApp.SelectUpdateSourceAsync` and the snapshot's `sources`/`selectedSource` with `source` (the single update source, omitted while nothing has ever been announced) and `sourceInsecure` (true only while the source is an `http://` root, riding only with a source); the Updates card shows that one source read-only, and Android's `ApkUpdateHost` projects the same two fields.

# Update checks

One trigger loop lives in `DesktopApp` (`RunUpdateCheckLoopAsync`) and serves desktop AND Android. Every check reads the CURRENT source (`UpdateService.SourceProvider` = `UpdateSettings.Source`).

- **Triggers** — regardless of session state (plan #38 removed the session suppression and the reset on `SessionEnded`; a disconnect keeps a standing offer): one check at start; every ~6 h (`DesktopApp.DefaultUpdateCheckInterval`, injectable for tests); **immediately on every announcement** from the connected server (after its root was stored as the source — a release published on the server reaches connected clients at once instead of after the timer); immediately when the source changes; and on the manual press `POST /api/update/check` (the Updates card's **check now**, `#check-update`), which answers the SAME snapshot body as `GET /api/update`. Checks never stack: one runs at a time, an overlapping trigger is skipped, not queued (a wake landing during a running check buys exactly one more check, never a lost one).
- **What it fetches.** `{source}manifest.json` only — bounded GET (15 s timeout), `http` or `https`; no source yet = no fetch at all (debug log). There is no host-guess fallback any more. A source that changed while the fetch was in flight drops the result (the new source gets its own check).
- **How it selects.** Parsed with the shared model (`src/IdNet.Core/Updates/UpdateManifest.cs` — the very records the server's catalog serves) → `UpdateOffers.SelectOffer` resolves the offer **per platform** (plan [#132](https://github.com/idchrono/id-network/issues/132)): the newest entry carrying a usable artifact for this platform key — the `latest` marker plays no part — requires it strictly newer than the current build (`AppVersion.Compare`), and builds url = `{source}/{version}/{file}`; a release that skipped this platform no longer silences the client — its retained older artifact is the offer, download verified against that entry's own hash (the announcement cross-check speaks only about offers of the announcement's own version, so a retained older offer passes it). Then the [#210 trust gate](#trust-model-one-origin-the-selected-sources-manifest) (`UpdateOffers.VerifyOffer` — strict announcement binding for the announced root, else the manifest signature against the profile's pinned key, else fail-closed); then the offer lands as `Available(version, sha256, url)`. `LatestVersion` ("source latest" in the card — printed only while the summary does not already name that same version, plan [#102](https://github.com/idchrono/id-network/issues/102)) is the newest stamp seen in the update source's manifest (monotonic until a reset), whether or not it applies to this machine.
- **Silence rules.** Unreachable source, TLS failure, malformed JSON, no artifact for this platform, equal-or-older stamp → the offer stays exactly as it was, debug-level log at most (`update: …`) — and that debug line names the failure's ROOT reason (the innermost exception message, e.g. the rejected certificate or TLS alert), never .NET's generic `see inner exception` wrapper ([#203](https://github.com/idchrono/id-network/issues/203)). A check NEVER puts the service into Error state — except a trust-gate rejection above.

On Android the same loop drives the APK flow instead: `AppHost` sets `DesktopApp.OffMeshChecker = () => UpdateFlow.CheckAsync(app.UpdateSettings.Source, app.Updates.LastAnnouncement, pinnedKeyHex-from-the-active-profile)`, so every trigger runs the APK check — `{source}/manifest.json` only, pure `ApkUpdate.SelectOfferFromManifest` (platform key `android`; UpdateService's own RID selection returns null there), then the SAME #210 gate through the pure wrapper `ApkUpdate.VerifyOffer` (`UpdateOffers.VerifyOffer` with key `android` — strict binding, pinned-key signature, fail-closed) → `RejectOffer` on any rejection (error + standing offer + staged APK dropped) — and lands through the identical pre-download → SHA-256 verify → PackageInstaller-prompt path. The announcement itself no longer reaches `UpdateFlow` (the shared `DesktopApp` handler records + stores the source + wakes). Because `DesktopApp`'s reset only touches `UpdateService`, `UpdateFlow` remembers which source an offer came from and drops a standing offer / rejection error from a source that has since been replaced on the next check; a download that finishes after its offer was withdrawn or rejected is discarded.

# Live push (`update-notify`)

Plan update-push-on-publish: registration is only the **seed** — an already-connected client no longer waits for its next re-registration to hear about a new release. The server broadcasts `{"t":"update-notify","Announcement":{…}}` (same shape as `Registered.Update`, normative in [PROTOCOL.md](../../core/PROTOCOL.md)) to every live member via `PushUpdate` (`src/IdNet.Server/Program.cs`), triggered by:

- **publish / delete-latest fallback / downloads switched off** — the `DownloadsState.Changed` event (raised AFTER the catalog snapshot swaps, so the provider re-read sees fresh state);
- **public update source saved or cleared in the admin UI** — `PublicDownloadsSource.Changed` (plan #38; raised by the `<data>/settings.json` store for the `publicDownloadsUrl` key only), so every live member hears the new `BaseUrl` at once and refreshes its stored update source to the new root;
- **mesh listener bound, rebound to a new overlay IP, or stopped** — `WebServer.MeshListenerChanged` → `PublicDownloadsSource.MeshRootChanged` → the same `Changed` (issue #40; not raised during shutdown), which null→announces, re-stamps or clears the mesh-root `BaseUrl`. The server's public address no longer feeds the announcement, so `PublicAddress.Changed` pushes nothing any more.

With downloads disabled there is no announcement provider and `PushUpdate` returns early on every event (startup behavior unchanged). On the client, `MeshNode` routes the frame through **the same `SetUpdate` as the registration seed** — deduped (`UpdateChanged` fires only when the value actually changed) with identical semantics. Since plan #38 `UpdateChanged` does not land an offer: `DesktopApp.OnUpdateAnnouncement` records the announcement for the cross-check, stores its root as the update source and wakes an immediate check ([Update sources](#update-sources-plan-38)). An omitted/null `Announcement` (downloads switched off mid-session) is recorded as "nothing announced" and changes nothing — the standing source, and a standing offer from it, stay.

The desktop web UI rides this too: every observable move of `UpdateService` state (offer landed / error set-cleared / reset — its `StateChanged` event, silent on content-equal landings) pushes a named SSE **`update`** frame carrying the current `GET /api/update` snapshot over `/api/events`; the Updates page's card bumps its store counter (`updateRev`) and refetches immediately instead of waiting for its 10 s poll — which stays as fallback while SSE is down.

# Update flow (desktop)

1. **Check.** An offer arrives only from an [update check](#update-checks) of the update source's manifest — at start, ~6 h, on an announcement from the connected server, on a source change or on "check now"; announcements themselves never land one. Strictly-newer stamps only — `AppVersion.Compare` on the `YYYY.MM.DD.HHMMSS` stamp ("dev" and empty sort oldest, so a dev build is always offered updates). The client picks its own RID key from OS+arch (`linux-x64 | linux-arm64 | osx-arm64 | win-x64`; null — e.g. an Intel Mac — silently means up-to-date) and resolves the fixed file name for it (the publish-layout contract, ported into `ReleasePublisher.ArtifactNames`: `idnet-client-linux-x64` / `-linux-arm64` / `idnet-client-mac` / `idnet-client-win.exe` / `idnet-android.apk`). State is `{ UpToDate | UpdateAvailable(version, sha256, url) | Error(msg) }`; a session end no longer resets it — only a change of the update source does (plan #38).
2. **Download + verify.** HTTP GET streamed to a temp file while hashing incrementally; the computed SHA-256 must equal the **offer's** hash for this RID (the one listed in the update source's manifest) — mismatch / HTTP error / timeout deletes the temp and surfaces an actionable `Error`, installed binary untouched, offer survives for retry. A failed line names the ROOT cause: the innermost exception message (the rejected certificate, the TLS alert, DNS — never .NET's generic "The SSL connection could not be established, see inner exception." wrapper, a blank one rendering as the exception type; [#203](https://github.com/idchrono/id-network/issues/203) since 2026-11, mirroring the Android `UpdateFlow` convention), and the network-failure line carries the URL it failed on.
3. **Atomic replace + restart**, per platform (`IClientPlatform.InstallSelfUpdateAsync`; null = ok, non-null = human-readable error surfaced verbatim by the UI):
   - **Linux / macOS:** write `<path>.new` → chmod 0755 → rename over the original (atomic). Restart: Linux `systemctl restart --no-block <basename>.service` when that unit is active (`systemctl is-active`), else re-exec self with exactly the same args; macOS `launchctl kickstart -k system/network.idnet.mac` when the LaunchDaemon is loaded, else re-exec.
   - **Windows:** a running image cannot be replaced — rename the exe aside to `<exe>.old`, copy the staged file under the original name (rollback restores `.old` on any failure so the install path is never left empty); the write retries up to 3 attempts (rollback between attempts, ~1.5 s pause) against transient locks — e.g. an AV sharing violation on the install path — and only the final failure answers the actionable error naming the path. Before any rename-aside, `WarmProcessAssembly()` forces `System.Diagnostics.Process` into the loaded-assembly set — a single-file bundle can otherwise resolve that assembly lazily against the image path, and the first later use inside the restart plan would fail after the exe has already moved to `<exe>.old`. Restart: when the `idnet-client-win` service is running, the service stops ITSELF through the SCM — no `cmd`/console child process: it first re-runs the installer's exact recovery lines itself — `sc.exe failure …` and `sc.exe failureflag … 1` (idempotent, best-effort), then cancels its own stop token so the same graceful teardown as a manual `Stop-Service` runs, and the final STOPPED report carries the distinctive `ERROR_SERVICE_SPECIFIC_ERROR` (1066) + specific-1 failure shape so the SCM's configured recovery actions are intended to restart the new binary ~5 s later. Live 2026-10-18 verification showed the install and self-stop now work, but recovery did not fire while `FAILURE_ACTIONS_ON_NONCRASH_FAILURES` was false — hence the installer and the update path's recovery self-ensure now also run `sc.exe failureflag <service> 1` ([follow-up](windows-service-self-update-restart-followup.md)). A hung teardown is self-healing: a watchdog FailFasts the process after ~20 s and the recovery restarts it either way (plan windows-service-self-update-restart). Otherwise the new binary is relaunched interactively.
   - Every entry point runs `SelfInstall.CleanupLeftovers()` at startup, best-effort deleting a `<exe>.new`/`<exe>.old` from a crashed attempt. A non-writable install path (non-root/user installs) gets an actionable error naming the path and pointing at the manual fallback — download by hand from the public `/downloads` page; no setuid helpers exist.

# Manual vs auto

> **#144 UI, then #183:** the client SPA now uses `UpdatePanel` on Connection — **always visible** (plan [#183](https://github.com/idchrono/id-network/issues/183)): one state line + one `check` button (`#check-update` → `POST /api/update/check`, answered with the fresh snapshot) in every state — `up-to-date` reads "Up to date", an `error` shows the server wording verbatim (fallback "the last update check failed"), the pre-snapshot wait reads "checking…" with `check` disabled — while `state === "update-available"` the panel adds `Update available — v…` and the inline `Install` (`#run-update`, POST `/api/update/run`). It also carries the desktop-only **auto-update switch** (`#auto-update-switch`, described under *Auto (opt-in)* below) with its re-pull and pinned state. The 10 s poll / SSE refetch still mirrors `updateAvailable`; the old disclosure, sources block and nav `new` chip are gone. The API and auto-update pipeline below are unchanged.

- **Manual:** the web UI's dedicated **Updates** page (`pages/updates/UpdatesCard.tsx`) polls `GET /api/update` (10 s interval; an SSE `update` frame triggers an immediate refetch with the poll as fallback — [Live push](#live-push-update-notify)) → `{ currentVersion, latestVersion?, state: "up-to-date"|"update-available"|"error", version?, url?, error?, autoUpdate, source?, sourceInsecure? }` (`latestVersion` = newest stamp in the update source's manifest, shown as "source latest" only while the summary does not already print that version — plan [#102](https://github.com/idchrono/id-network/issues/102)); the single apply button is the **update** button (`#run-update`) in the details head next to "check now" — rendered always, enabled only on update-available, it POSTs `/api/update/run`, which runs download→verify→install under a one-at-a-time gate — a repeat call while running gets an immediate 409 (the plan #90 correction removed the plan-#71 summary-row CTA, so applying an announced update happens inside the expanded card; the nav-badge "new" chip still warns from every tab). The summary row carries only state text — the card's ONLY state line — "updates: checking…", "update available v<N>", "updates: last run failed — open for details", "updates: up to date" — and since plan [#92](https://github.com/idchrono/id-network/issues/92) the body repeats nothing: `#update-state` renders only in the error state, where the polled `error` text says more than the summary can; since plan [#102](https://github.com/idchrono/id-network/issues/102) the details head also dropped its `this build v… · ` prefix (the app header `#ver` names the running build exactly once) and prints `source latest v…` only when the summary does not already state that same version. After a real install the response may never arrive: the process restarts, and the SPA reconnects to the new build. A plain **check now** button (`#check-update`) in the details head POSTs `/api/update/check` — one immediate check of the update source, connected or not, its snapshot reply rendered straight into the card ([Update checks](#update-checks)). Inside the card's details the **Update sources** heading shows the single source as one read-only row (`#update-source`, mono URL) carrying the `HTTP — not protected by TLS` badge while it is an `http://` root — nothing to add, select or remove since plan #53; with no source yet `#update-no-source` says it appears once this client connects to a server that publishes updates ([Update sources](#update-sources-plan-38)). While an offer stands one more surface speaks from the same snapshot (plan #71): every fetched snapshot is mirrored into the SPA store (`updateAvailable`, dispatched by the card; a same-value dispatch stays silent, so the 10 s poll wakes nothing) — the **Updates** nav item then carries a "new" chip in BOTH NavBar forms (strip + ☰ sheet, `components/UpdateBadge.tsx`), flipping on and off live with the SSE `update` frame's refetch.
- **Auto (opt-in):** `autoUpdate` persisted at `~/.config/idnet/update-settings.json` (the same file as the [update source](#update-sources-plan-38)) — 0600 + atomic tmp+move like its sibling stores; corrupt/absent file or key reads as OFF. The desktop UI toggle is the **auto-update** `ui/Switch` (`#auto-update-switch`) at the bottom of the always-visible `UpdatePanel` ([#183](https://github.com/idchrono/id-network/issues/183), `autoUpdatePinned` in the snapshot): it POSTs `/api/update/settings { "autoUpdate": bool }` — which writes **only this file** — then re-pulls `GET /api/update` through the same `applyOffer` funnel, so the row always shows the EFFECTIVE value; a failed POST toasts the server wording verbatim and leaves the switch where it was. It is desktop-only: the shared SPA hides the row inside the Android WebView (`isNativeMode()` in `transport.ts`), where "auto" means the APK pre-download + system-install prompt below. The switch renders **disabled with a pinned hint** while a deploy pin stands: the snapshot carries `autoUpdatePinned: true` (`UpdatesApi.Snapshot` — the field rides only when `DesktopApp.AutoUpdateOverride` is non-null, JSON nulls omitted, so the unpinned golden is unchanged) beside the effective `autoUpdate`, because the pin outvotes the file; the unmounted legacy `pages/updates/UpdatesCard.tsx` keeps its own `#auto-update-toggle` line only as dead reference. For service installs: `--auto-update on|off` and env `IDNET_AUTO_UPDATE`; precedence for the EFFECTIVE value is **CLI flag > env > file**, resolved once at start-up — a deploy-time override visibly outvotes the UI without losing the flip on disk.
- With auto ON, an offer landing from a check of the update source triggers the pipeline unattended (also when flipping the toggle ON over a live offer); every step logs to AppLog (download start/url, bytes + hash-ok, install target — Linux/macOS log the exact restart command, the Windows service needs none: it stops itself and the SCM recovery restarts it) and any failure settles in Error state **without touching the tunnel/session or exiting**. Retries come with the next offer landing from a [check](#update-checks) — woken by an announcement (a live `update-notify` push or a re-registration), the ~6 h timer, a source change or "check now".

# Restoring the connection across restarts

The connection is no longer tied to the update path at all — it is **desired state**: whether the user last WANTED to be connected, and with which profile. `DesktopApp.RequestConnect(Profile)` persists it synchronously at request time (`ConnectionStateStore.MarkConnected`, file `~/.config/idnet/connection-state.json`, shape `{ "connectOnStart": false, "profileId": null }`, 0600 + atomic tmp+move like its sibling stores; corrupt/absent file → defaults) — deliberately independent of `Engine.SessionStarted`, so a connect that passes request validation but fails later during the handshake still counts as "wanted" — kept alive by retries within this process lifetime (below) and restored again on every restart. An explicit disconnect clears it (`RequestDisconnect`), as does deleting the profile the desire names (deleting a different profile keeps the desire). A corrupt or absent file defaults to idle; the next save rewrites valid JSON over a corrupt file.

`ClientHost` calls `DesktopApp.TryRestoreConnection` once per start, which consumes the desire in every mode — interactive and service alike ([#205](https://github.com/idchrono/id-network/issues/205)) — crashes, OOM kills, reboots, external redeploys and self-update restarts alike, right before the web server starts so the UI's first state poll already shows connecting/connected. Unknown desired profile → cleared + logged, no connect. A failed connect request keeps the desire (the supervisor below retries it while this process lives; a fresh start would restore again) and the process stays up ("staying up — fix it in the web ui"). Service mode restores the same way: the profile store is authoritative there and `--config` is a first-boot bootstrap only, so the standing desire is the service's reconnect mechanism — suppressed only on a start that just dialed the freshly imported `--config` profile; that `--config` connect marks this same desire when it passes validation, so a failure later during registration self-heals within lifetime through the very same supervisor. The update pipeline (install/restart) touches no flag whatsoever.

**Within-lifetime self-heal.** The desired state now heals itself while THIS process is alive too — transient failures no longer wait for the next restart. `DesktopApp` runs one long-lived, event-driven supervisor task (no busy polling) that keeps retrying as long as the persisted desire stands and failures are transient: it acts ONLY when the engine sits Idle AND not owned by an in-session auto-reconnect loop — so it never fights mid-budget re-establishment, taking over exactly where Engine's bounded loop gives up on budget exhaustion (`MeshNode.MaxReconnectAttempts` = 10 attempts) or was never armed at all (a first connect that failed). Retries pace with the same curve as in-session deaths (`2^(n−1)` s, cap 30 s — one policy paces every death), and each pending retry is stamped with a desire generation: any successful Connect request, explicit disconnect or deletion of the desired profile bumps it synchronously, so no backoff wait can outlive what the user last asked for. Only a handshake the server dropped right after m1 (`HandshakeRejectedException`, message "the server did not accept the connection — the device may be revoked, or the config is outdated / the server key changed; import a new config" — unknown/revoked client, wrong server key, replayed handshake; plan #17) classifies as fatal; that stops after one attempt per generation with its reason logged once (`desired connect will not retry (fatal): …`), while everything else — register silence past timeout, socket/DNS errors around dial/write/read, any other fault — retries until the desire stands no more. Each supervisor attempt logs `desired connect retry N after backoff — attempting`. The typed outcome rides Engine's new `ConnectFailed` event with a `(Reason, Fatal)` record; status-line wording stays byte-identical.

Without a `connection-state.json` there is no desire to restore: the first restart stays idle until the user connects once via the web UI. Unknown keys in `update-settings.json` are ignored on load and dropped on the next save.

# Android

An install **prompt**, never a silent install, driven only by the update source's manifest: an [update check](#update-checks)'s `android` artifact (`idnet-android.apk`, `ApkUpdate.SelectOfferFromManifest` + the [#210 trust gate](#trust-model-one-origin-the-selected-sources-manifest) via `ApkUpdate.VerifyOffer` (pinned key read from the active profile in `AppHost`), riding the shared DesktopApp trigger loop through the `DesktopApp.OffMeshChecker` seam) — connected or not; an announcement alone never produces a prompt. The single update source is the shared `DesktopApp` + `UpdateSettings` one — the connected server's announced root, refreshed on every connect (plan #53) — shown read-only in the same Updates card inside the WebView. A fresh undismissed offer is pre-downloaded to the app files dir and verified against the offer hash; Install streams the staged APK into a `PackageInstaller` session (`ApkInstaller.cs`) whose result broadcast (`InstallResultReceiver`) launches the system confirmation dialog on `STATUS_PENDING_USER_ACTION` and surfaces every failure (e.g. `STATUS_FAILURE_CONFLICT` for a differently-signed build) in the **Updates page** — **the user confirms in the system dialog**. Without the per-app "Install unknown apps" grant the settings page for that toggle opens instead. The earlier `ACTION_INSTALL_PACKAGE` + `IdnetUpdateProvider` content-URI intent was replaced: deprecated since API 29, it could end in a silent no-op with nothing to log. "Auto" = pre-download + persistent prompt (re-offered until installed or dismissed; dismissal is per-version and in-memory). Since plan android-web-ui-parity the whole surface lives behind the standard `/api/update` contract: `ApkUpdateHost : IClientUpdateHost` answers GET snapshots in the exact shape `UpdatesCard` renders and POST run stages the verified APK then opens the installer (`ApiDispatcher` hands it the shell context); desktop registers no host and keeps its self-replace pipeline byte-for-byte. A Play Protect rejection of a sideloaded build surfaces as an error while the offer stays live (`INSTALL_FAILED_VERIFICATION_FAILURE`, install cancelled → Install still pressable). The pure decision logic (`ApkUpdate.cs`: offer selection, hash check, install-status mapping) has no Android types and runs on the host test runner; `IdNet.Client.Core` itself is now consumed by the app directly (it multi-targets `net10.0-android`). The manifest fetch and the download may be plain `http://` (an `http://` source, e.g. a server's default mesh root `http://{overlayIp}:{web}/downloads/`), so the app manifest sets `android:usesCleartextTraffic="true"` — without it Android (target SDK 28+) refuses the request with `CLEARTEXT communication … not permitted` and every Retry fails identically; on such a source the integrity anchor is the [#210 trust gate](#trust-model-one-origin-the-selected-sources-manifest) — the vouching announcement, else the pinned-key signature, else nothing lands (the card's HTTP badge).
 The download socket is also `VpnService.protect()`-ed (`UpdateFlow.ProtectSocket`, a `SocketsHttpHandler.ConnectCallback`): Android has no server escape route in full tunnel, so an unprotected GET to the server IP loops into the app's own tun and fails as `Connection failure`.
