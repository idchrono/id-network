---
type: Component
title: Public downloads endpoint (server artifact hosting)
description: 'The server''s one public HTTP surface: a static-only /downloads app on its own port serving client artifacts + manifest.json, with releases published and rolled back from the admin UI; since plan #28 clients also read the manifest directly (over TLS) for off-mesh update checks.'
tags: [server, updates, http, deployment]
status: stable
generated: { by: agent/llama-cpp-gmk-128/Qwen3.8-Flash-Next-UD-IQ4_XS, at: 2026-11-02T02:30:03Z }
sources:
  - id: plan-off-mesh-updates
    resource: https://github.com/idchrono/id-network/issues/28
    title: "Client updates without a mesh session"
  - id: endpoint
    resource: src/IdNet.Server/Web/Downloads.cs
    title: DownloadsServer — the second Kestrel app (routes + traversal guards)
  - id: manifest
    resource: src/IdNet.Core/Updates/UpdateManifest.cs
    title: Root manifest.json wire model (camelCase, nulls omitted) — relocated to IdNet.Core.Updates so server AND clients share one shape (+ UpdateOffers.SelectOffer for client offer selection)
  - id: catalog
    resource: src/IdNet.Server/Web/DownloadsCatalog.cs
    title: Catalog — manifest cross-checked against disk
  - id: state
    resource: src/IdNet.Server/Web/DownloadsState.cs
    title: Mutable catalog holder — hot reload after publish/delete
  - id: publisher
    resource: src/IdNet.Server/Web/ReleasePublisher.cs
    title: Publishing kernel — staging, streamed SHA-256, atomic move, manifest merge, prune-to-3, rollback
  - id: api
    resource: src/IdNet.Server/Web/DownloadsEndpoints.cs
    title: Admin read + write routes (PUT artifact, POST publish, DELETE version)
  - id: ui-card
    resource: src/IdNet.Server/Web/ui/src/components/DownloadsPage.tsx
    title: Admin Downloads card (React) — folder pick, per-file PUT progress, publish, delete-version
  - id: ui-index
    resource: src/IdNet.Server/Web/ui/src/downloads.tsx
    title: Public downloads index page (React/Vite single-file build) — fetches manifest.json client-side and renders versions/artifacts/sha256 with the latest badge
  - id: program
    resource: src/IdNet.Server/Program.cs
    title: Flag/env resolution (--dl, --dl-dir), holder + announcement wiring
  - id: deploy
    resource: scripts/deploy-server.sh
    title: Release staging (--publish-clients DIR, local-only) + default remote publish into the target's <dl-dir> on every server deploy
---

# Purpose

Host the client binaries so clients can self-update ([client self-update](client-self-update.md)). This is the server's **one and only public HTTP surface** by design: everything else (the admin UI) binds 127.0.0.1 exclusively and never will change. Artifacts are not secret, there is no auth here, and this endpoint itself authenticates nothing — integrity for clients comes from the SHA-256 hashes travelling over the authenticated control channel in `registered.Update` ([wire-protocol.md](../../core/wire-protocol.md), normative shape in [PROTOCOL.md](../../core/PROTOCOL.md)), or, since plan #28, from an off-mesh client reading `/downloads/manifest.json` itself over CA-validated TLS where a reverse proxy provides it ([off-mesh checks](client-self-update.md#off-mesh-update-checks-plan-28)); plain-HTTP reads of this endpoint carry no trust at all.

It is a **separate Kestrel app** (`DownloadsServer`, `src/IdNet.Server/Web/Downloads.cs`) — no admin route, middleware or token exists on it, so nothing of the loopback admin plane can leak onto the public port. It maps exactly three routes and nothing else:

| Route | Serves |
|---|---|
| `/downloads/` | embedded browsable index page (`Web/static/downloads.html`, a React/Vite single-file build committed from `ui/`) served verbatim — the shell fetches `/downloads/manifest.json` client-side and renders versions/artifacts/sha256 with a "latest" badge; no serve-time substitution anymore |
| `/downloads/manifest.json` | bytes of `<dl-dir>/manifest.json` verbatim (404 when absent) |
| `/downloads/{version}/{file}` | one artifact: streamed straight from disk with exact Content-Length; served via `Results.File(path, contentType, fileDownloadName)` with an explicit download name (the last validated segment), so every byte response carries `Content-Disposition: attachment; filename=<name>; filename*=UTF-8''<name>` (plain-token form + its RFC 5987 twin, exactly as ASP.NET serializes it) — without it browsers save extensionless artifacts as `<name>.txt` (issue #27). The index page's links additionally carry a plain `download` attribute for parity with the admin card. Programmatic consumers are unaffected (`fetch()` ignores Content-Disposition) |

**Path-traversal guard is two-layered:** every route segment must be a single name (no separators, no `.`/`..`, checked on the *decoded* value), and the resolved full path must stay inside `<dl-dir>` (`GetFullPath` containment). A traversal attempt or an unknown version/file answers 404 like anything else — never 500. Note that artifact bytes are served from disk regardless of the manifest (a corrupt/absent `manifest.json` does not stop files that exist); what the catalog gates is the index listing and, through it, both announcement surfaces — the per-registration seed and its live `update-notify` push ([client self-update](client-self-update.md#live-push-update-notify)) — so a client is only ever *offered* versions listed in the manifest **and** surviving on disk.

# Enabling & configuration

Disabled by default for manual runs (no listener at all unless enabled); installer-managed units set `IDNET_DL=1`. Resolution once per start-up (`src/IdNet.Server/Program.cs`), shared by endpoint + admin card + announcement through the ONE mutable holder `DownloadsState` (`src/IdNet.Server/Web/DownloadsState.cs` — its construction is the only `DownloadsCatalog.Load` call site), so they can never disagree; a publish/delete reloads the holder and all three surfaces see the new catalog without a restart:

| Setting | Flag | Env | Default |
|---|---|---|---|
| enable + port | `--dl [PORT]` | `IDNET_DL=1`, `IDNET_DL_PORT` | **8789** when enabled via env; off otherwise |
| artifacts dir | `--dl-dir DIR` | `IDNET_DL_DIR` | sibling of the data dir: `<parent-of-data>/idnet-downloads` — deliberately OUTSIDE `<data>` because backups tar the whole data dir |

The unit installed by `scripts/install-service-linux.sh server` carries `Environment=IDNET_DL=1 IDNET_DL_PORT=<port> IDNET_DL_DIR=/var/lib/idnet-downloads`, and the installer creates + chowns that dir to the service user. Open `<dl-port>/tcp` in the host firewall (`deploy-server.sh --firewall` does it) **and** in any cloud-provider firewall — see [deploy-run.md](../../guides/deploy-run.md).

# On-disk layout & manifest shape

```
<dl-dir>/
  manifest.json                      # rewritten atomically by the publisher on publish/delete (temp + File.Move)
  .staging-<version-stamp>/          # in-flight uploads, invisible to the catalog and the prune
  <version-stamp>/                   # dir name = release stamp YYYY.MM.DD.HHMMSS (lexicographically sortable)
    idnet-client-linux-x64 | idnet-client-linux-arm64 | idnet-client-mac | idnet-client-win.exe [idnet-android.apk]
```

File names stay unversioned; the version dir is the only place a version identifier lives. Root `manifest.json` (camelCase, nulls omitted — repo JSON convention):

```jsonc
{ "latest": "2026.10.08.153000",
  "versions": [ { "version": "2026.10.08.153000",
                  "artifacts": [ { "platform": "linux-x64", "file": "idnet-client-linux-x64",
                                   "sha256": "<hex>", "size": 123 } ] } ] }
```

Platform keys: `linux-x64 | linux-arm64 | osx-arm64 | win-x64 | android`. The sha256 is lowercase hex of the artifact bytes — it also rides in the authenticated announcement, and since plan #28 an off-mesh client uses these very hashes (from its TLS-fetched copy of this document) as its verification anchor. The wire records (`DownloadsManifest` / `DownloadVersionEntry` / `DownloadArtifact`) live in **`src/IdNet.Core/Updates/UpdateManifest.cs`** (`IdNet.Core.Updates`, relocated from the server so one shape serves both sides); companion `UpdateOffers.SelectOffer` does client-side offer selection over a parsed manifest with identical Latest-marker/newest-stamp semantics to the catalog rule below — minus the disk cross-check, which only the server can do.

**`DownloadsCatalog.Load(dir)`** reads that manifest and cross-checks every listed version dir + artifact file against disk: entries whose dir or files are gone drop out (an entry with zero surviving artifacts disappears entirely), hostile names (separators, `.`/`..`) are skipped before any disk access. Missing/corrupt manifest → empty catalog; the constructor never throws. Latest rule: `manifest.latest` wins when that version survives the cross-check — even over a newer stamp on disk; otherwise fall back to the newest surviving stamp by name.

# Publishing & retention (through the server API, from the admin UI)

The **admin-UI publishing path** (plan release-upload-web-ui) publishes **in-process from the loopback admin UI**: the operator builds locally with `scripts/build.sh` (or `scripts/deploy-server.sh --publish-clients DIR`, which stages + publishes to a LOCAL dir for offline/CI verification), then uploads the staged release folder in the Downloads card. Three Bearer-gated write routes (`src/IdNet.Server/Web/DownloadsEndpoints.cs`) drive one ASP.NET-free kernel (`src/IdNet.Server/Web/ReleasePublisher.cs`, temp-dir testable like the catalog):

1. **Stage** — `PUT /api/downloads/artifact/{version}/{name}` streams one artifact body into `<dl-dir>/.staging-<version>/`, SHA-256 computed chunk-by-chunk on the fly (nothing buffered; the only cap is Kestrel's global 100 MB request-body limit in `WebServer.cs`). `version` must be a release stamp (`YYYY.MM.DD.HHMMSS`) passing the shape regex AND `DownloadsCatalog.IsSafeName`; `name` must be on the artifact whitelist (`idnet-client-linux-x64 | idnet-client-linux-arm64 | idnet-client-mac | idnet-client-win.exe | idnet-android.apk`, with the script's `platform_of` mapping ported verbatim) — anything else is rejected with `400` BEFORE any disk touch, so a hostile path never reaches `Path.Combine`.
2. **Publish** — `POST /api/downloads/publish {version, manifest?}` finalizes a staged release: when `manifest` carries the staged folder's own `manifest.json`, every staged artifact is cross-checked against it (both directions; a mismatch is `400`, staging cleaned); the staging dir then moves atomically into `<dl-dir>/<version>/` (staging lives INSIDE the dl dir, so `Directory.Move` never crosses a filesystem boundary), version dirs are pruned to the newest **3** by ordinal stamp sort (the `prune_sh` port — never the fresh one), and the root `manifest.json` is rewritten 1:1 with the script's old jq merge: `{latest: <published version>, versions: [new entry + retained older entries whose dirs survived]}`, newest-first, written atomically (temp + `File.Move(overwrite)`). Single-flight like `BackupService`: a concurrent second publish → `409`, re-publishing an already-published version → `409`. A failed publish leaves catalog, manifest and `<dl-dir>` byte-identical.
3. **Rollback** — `DELETE /api/downloads/{version}` drops the version dir and its manifest entry; `latest` is left for the catalog's newest-surviving fallback to re-announce (deleting the latest silently re-offers the next-newest — the UI confirm dialog says so). Unknown version → `404`; removing the ONLY published release → `409`. A failing disk operation (recursive delete over a tree owned by another user, unwritable dl dir, manifest rewrite failure) surfaces as `500 {error}` carrying the OS reason via the kernel's typed `PublishStorageException` — never a bare 500.

After every successful publish/delete the kernel fires its `onChanged` hook: `DownloadsState.Reload()` swaps the catalog snapshot (public endpoint + card + announcement see it immediately — no restart) and the holder's `Changed` event surfaces on `GET /api/events` as a `downloads` SSE record so an open card refetches (contract: [web-api-contract.md](../../server/web-api-contract.md)). The same event also drives the control-channel push: `PushUpdate` (`src/IdNet.Server/Program.cs`) broadcasts an `update-notify` frame to every live mesh member, so connected clients learn a new offer — or the delete-latest fallback — without waiting for their next re-registration ([client self-update](client-self-update.md#live-push-update-notify)). All three write routes answer `503` until a `ReleasePublisher` is wired (the shipped server always wires it when `--dl` is on).

**Two publishing surfaces:** (1) **`deploy-server.sh <host>` publishes by default** — it stages all desktop
artifacts under one release stamp locally (the same build passes as `--publish-clients`; staging happens before the
server deploy, and a clean tree lets the deploy step reuse the staged linux-x64 `idnet-server` instead of compiling
twice), then, after the server is up, rsyncs the staged artifacts into `<dl-dir>/<stamp>/` on the target, prunes to
the newest **3** via the script's `prune_sh` port (never the fresh stamp) and rewrites the root `manifest.json` with
the same jq merge shape the publisher uses — the running server hot-reloads the new catalog. After the uploads the
script chowns `<dl-dir>` recursively back to the unit's `User=`: everything under it must belong to the SERVICE user or
its own admin surface breaks (a rollback over ssh-user-owned trees died in the recursive delete with a raw 500). The
prune runs through `$SUDO` for the same reason (retained dirs may be service-owned from UI publishes). `--no-clients` skips
staging + publishing; `--remove` / `--restore` never touch client artifacts. (2) **The admin web UI's Downloads
card** (loopback `PUT` + `POST publish`, cross-checked against the staged folder's own manifest): releases staged
locally by `scripts/build.sh` or `deploy-server.sh --publish-clients DIR` (local-only staging mode) are uploaded
through the card — useful for publishing from a machine that is not the deploy machine.

**Rollback & retention:** the newest 3 version dirs survive a publish (name order = chronological; a re-deployed older stamp still survives, exactly like the script), so an older release stays listed on the index page and served from its direct URL — rolling back is the card's **delete** on the bad release (or publishing the older folder again). Remember clients never downgrade: only a stamp strictly newer than their own triggers an update offer, so already-updated clients ignore older announcements.

# Admin view

The loopback admin UI has a read/write **Downloads** card. `GET /api/downloads` (Bearer-gated like every `/api` route) answers `{ enabled, dir, versions:[{ version, latest, artifacts:[{ platform, file, sha256, size }] }] }`, newest-first — read from the holder's CURRENT snapshot per request, so a publish appears without a refresh hack on the server side; when the endpoint is off it shows the resolved dir and how to enable it, with no publish surface. When on, the card adds the upload block (`static/app.js`): a `webkitdirectory` folder pick, stamp + whitelist review client-side (strays like `.stamped` or `idnet-server` are silently skipped), per-file `PUT` progress via `XMLHttpRequest.upload.onprogress` (fetch has none), the folder's `manifest.json` text sent along on the `POST publish` for the SERVER-side cross-check (no WebCrypto in the UI), and a per-version **delete** button. The `downloads` SSE event refetches an open card after any publish/delete.
