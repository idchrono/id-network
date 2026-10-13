---
type: feature
status: completed
created: 2026-10-11
updated: 2026-10-11
---

# Publish Client Releases from the Admin Web UI

## Status: Completed (2026-10-11 — 018ee96)

## Summary

Replace the release-publishing half of `scripts/deploy-server.sh` (the rsync of client artifacts + jq merge of `manifest.json`) with an upload surface in the loopback admin UI: the operator builds locally (`scripts/build.sh`, unchanged as the build farm), then drags the staged release folder into the Downloads card of the web UI, and the server itself writes the version dir, computes SHA-256 while streaming, merges + prunes the root manifest, and hot-reloads the catalog so update announcements switch without a restart. This is the cheapest path to "releases load through the web interface" — no CI, no new secrets, no new inbound port — and its core (`ReleasePublisher`) is the reusable publishing kernel for the later CI-push (publish-token) and GitHub-import variants.

## Context

- Parent plan: [client-auto-update.md](client-auto-update.md) (implemented) — the downloads catalog, manifest shape and announcement field it shipped. This plan changes WHO publishes, not the artifact/announcement formats.
- Current publishing = `deploy-server.sh`: `stage_clients` (builds, lines ~345-386), `write_manifest` (~332-343), `publish_clients` — rsync into `<dl-dir>/<version>/`, prune to 3, jq-merge root manifest (~402-447). `--publish-clients DIR` already produces exactly the staged folder layout the UI will consume (artifacts + `manifest.json` + `.stamped`).
- Read-only today on purpose: `src/IdNet.Server/Web/DownloadsEndpoints.cs:8-9` ("deliberately no upload/delete surface in v1"); UI texts `static/app.js:563`, `582-583`, `626` say publishing happens by deploy-server.sh — all to be updated.
- Catalog is loaded ONCE at startup and shared by the public endpoint, the admin card and the registration announcement (`Program.cs:152-178`); `updateAnnouncement` is a closure over a concrete `latest` (`Program.cs:169-178`) — publishing without a mutable holder goes unseen until restart.
- Guards to reuse: `IsSafeName` (`DownloadsCatalog.cs:121`), manifest model `DownloadsManifest.cs`, latest-fallback recompute (`DownloadsCatalog.cs:76-88`), single-flight gate pattern (`BackupService.Running` → 409, `BackupsEndpoints.cs:69-77`), SSE channel (`EventsEndpoint`).
- Constraints that stay: web UI binds 127.0.0.1 only (`WebServer.cs:45`); the public `DownloadsServer` (`Downloads.cs:51`, AnyIP, maps ONLY /downloads/*) gains NO write route; artifacts live in `--dl-dir` OUTSIDE `<data>` (backups tar the whole data dir); Kestrel global 100 MB body limit (`WebServer.cs:46`) stays untouched.
- Wire/API conventions: `knowledge-base/server/web-api-contract.md`; doc updates via the `knowledge-base` skill.

## Scope

**In scope:**
1. `ReleasePublisher` (pure C#, no ASP.NET, temp-dir testable like `DownloadsCatalog`): staging, atomic move, SHA-256/size capture, manifest merge (port of the deploy-server.sh jq merge), prune-to-3 (port of `prune_sh`), reload trigger.
2. Admin endpoints (Bearer, loopback): `PUT /api/downloads/artifact/{version}/{name}` (raw body stream), `POST /api/downloads/publish {version}` (transactional finalize), `DELETE /api/downloads/{version}` (rollback: drop dir + manifest entry), publish status surfaced via `GET /api/downloads` + SSE event.
3. Mutable catalog holder in `Program.cs` shared by endpoint/card/announcement — announcement reads the CURRENT catalog per registration.
4. UI: "Upload release" section in the Downloads card — folder pick (`webkitdirectory`), auto-read of the folder's own `manifest.json` for cross-check, per-file upload progress, result table, delete-version button.
5. `scripts/deploy-server.sh`: client-artifact publishing OFF by default (`--no-clients` becomes the default; `--clients` keeps the old path during transition), `--publish-clients` stays as the local staging generator for the UI.
6. Contract/comment/doc updates: `DownloadsEndpoints.cs` header, UI texts, `knowledge-base/features/client-updates/*`, `web-api-contract.md`.

**Out of scope:** CI workflow / GitHub Releases import (future layer over the same publisher), a separate publish token (B), server self-update — uploading a new `idnet-server` binary + restart (D), resumable uploads, TLS on the admin surface, upload through the mesh.

## Acceptance Criteria

- [x] `ReleasePublisher` unit tests from a temp dir: happy publish; manifest merge keeps retained older versions + `latest` = new stamp; prune keeps exactly the newest 3 and never the fresh version; any artifact failure leaves catalog, manifest and `<dl-dir>` unchanged (staging cleaned).
- [x] Version accepted only as release-stamp shape (`YYYY.MM.DD.HHMMSS`) passing `IsSafeName`; artifact file name only from the whitelisted set (linux-x64 / linux-arm64 / mac / win / optional android APK) with the `platform_of` mapping ported to C#; unknown names/paths → 400, never composed into a path.
- [x] PUT streams to `<dl-dir>/.staging-<version>/` (no buffering), SHA-256 computed on the fly; POST publish moves atomically into `<dl-dir>/<version>/`; second concurrent publish → 409; publishing the already-published version → 409.
- [x] Optional client-side manifest cross-check: when the request carries expected `manifest.json` values, mismatched sha256/size aborts the publish.
- [x] After publish: `GET /api/downloads` and the public `/downloads/manifest.json` show the new version as latest WITHOUT a server restart; a registration reply received afterwards announces the new version + hashes (and after deleting the latest version, the catalog's latest-fallback kicks in).
- [x] All three endpoints are Bearer-gated like every `/api` route; unauthenticated → 401; public `DownloadsServer` route table unchanged (read-only).
- [ ] UI flow works through `ssh -L 8787:127.0.0.1:8787`: select the folder produced by `scripts/build.sh` / `deploy-server.sh --publish-clients`, upload all files with per-file progress, table shows the new version marked latest; delete button prunes a version. *(manual check — the code ships, the browser session against a live server has not been run)*
- [x] `deploy-server.sh vps` without flags deploys the server only; `--clients` still publishes the old way (exit after the transition); help text + usage reflect the new default.
- [ ] `dotnet test` green; `dotnet format` clean; `gitnexus detect_changes --scope all` clean before the final commit. *(format clean ✓; detect_changes ran complete with only intended in-plan surfaces affected — HIGH rating is the feature's breadth, no unexpected hits; test suite has ONE pre-existing unrelated failure, see Implementation Result)*

## Approach

1. **Server kernel first** (`Web/ReleasePublisher.cs`): ctor takes the downloads dir; methods `Stage(version, name, Stream) → (sha256, size)`, `Publish(version, expectedManifestJson?)`, `Delete(version)`. Manifest merge in `System.Text.Json` over the existing `DownloadsManifest` model (load-or-empty, replace/insert the version entry, keep only versions whose dirs survive prune, `latest` = the published one, sort+reverse — 1:1 with `deploy-server.sh:437-441`). Atomic writes: temp file + `File.Move(overwrite)` for `manifest.json`, same convention as the stores. Single-flight `bool Running` gate. Tests drive it from a temp dir, mirroring `DownloadsCatalog` tests.
2. **Endpoints** (`DownloadsEndpoints.cs`): three handlers following the existing `Authorized`/`ApiResults` shape; PUT reads `ctx.Request.Body` raw (no `EnableBuffering`), applies the name/version whitelist BEFORE touching disk; publish finalizes and reports the artifact table; DELETE refuses to remove the only version on disk (leave ≥1 or empty is fine — empty catalog is already a supported state).
3. **Mutable holder**: small `DownloadsState { DownloadsCatalog Current; void Reload(); event Action Changed; }` in `Program.cs` replacing the one-shot `dlCatalog`; `DownloadsServer`, `WebOptions` and the `updateAnnouncement` provider all read `state.Current` (provider was already re-evaluated per registration for the public address — extend the same per-call read to latest). `Publisher` reloads the state after publish/delete; a `Changed` event feeds a new SSE record so the UI refetches.
4. **UI**: extend the existing Downloads card in `static/app.js`: folder input (`webkitdirectory`), match picked files against the known artifact names, surface the detected version, optional local `manifest.json` cross-check in-browser (SHA-256 via WebCrypto) or server-side on publish — pick server-side to keep JS small; upload each file with `PUT` via `XMLHttpRequest` (needs `upload.onprogress`), then `POST publish`; disable buttons while running (pattern: backups "create now").
5. **Script**: flip the default (`CLIENTS=false`, opt-in `--clients`), keep `stage_clients` for `--publish-clients`; amend usage + the final summary block that currently advertises artifact publishing.
6. **Docs**: knowledge-base updates (feature docs + `web-api-contract.md` new `/api/downloads/*` write routes).
7. Before editing any symbol: gitnexus `impact` upstream (`DownloadsCatalog.Load`, `WebOptions`, `DownloadsEndpoints.Map`, `updateAnnouncement` wiring); commit with `detect_changes` gate.

## Risks & Open Questions

- `updateAnnouncement` closure freeze is load-bearing today ("can never disagree" invariant, `Program.cs:152-178`): the holder must preserve single-instance sharing, not re-`Load` from three places — cover with a test that endpoint/card/announcement agree after a publish.
- Different-filesystem case (`--dl-dir` on another mount): staging lives inside the dl dir to keep `Directory.Move` atomic — document; validate free space before accepting a 150 MB release? (open).
- Coexistence with the script's rsync publish during the transition window: two manifest writers, convergent because both merge-against-disk and the catalog re-checks disk — but `--clients` runs should be rare; drop the path in v2.
- Android APK in the whitelist: staged only when the toolchain is present — accept its upload unconditionally (yes, it rides the same shape) — confirm the `platform` key the client update logic expects (`android`).
- DELETE semantics for `latest`: relying on the catalog's fallback (`DownloadsCatalog.cs:76-88`) means a deleted-latest silently re-announces the next version — acceptable rollback story, call it out in the UI confirm dialog.
- No publish token yet: anyone holding the admin token can publish binaries that every `autoUpdate` client will install — same trust level as before (rsync needed ssh root), but the blast radius of a leaked token grows; revisit with B.

## Implementation Result

**Status:** completed · **Date:** 2026-10-11 · **Commit:** `018ee96`

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | ReleasePublisher kernel + unit tests | done | New `Web/ReleasePublisher.cs`: staging w/ streamed SHA-256, atomic move, jq-merge + prune-to-3 port, single-flight, typed 400/404/409 errors, `platform_of` whitelist, optional manifest cross-check; `DownloadsCatalog.IsSafeName` promoted to shared public helper; 20 temp-dir tests |
| 2 | Admin upload/publish/delete endpoints | done | `PUT /api/downloads/artifact/{version}/{name}` (raw body stream, per-request AllowSynchronousIO), `POST /api/downloads/publish {version, manifest?}` (cross-check mismatch → 400), `DELETE /api/downloads/{version}` (204/404/409-last); 503-when-unwired like backups; header comment rewritten; 12 HTTP tests + raw-socket traversal checks |
| 3 | Mutable catalog holder, hot-reload, SSE | done | `Web/DownloadsState.cs` (Current/Reload/Changed) — the only `DownloadsCatalog.Load` call sites; `Program.cs` wires publisher `onChanged: state.Reload`, announcement provider reads `state.Current` per registration; `DownloadsServer` renders the CURRENT catalog (route table untouched); SSE `downloads {versions, latest}` event; agreement tests publish + delete-latest-fallback + event firing |
| 4 | UI upload-release section | done | Downloads card: `webkitdirectory` folder pick (both release-folder layouts), 5-name whitelist, XHR `PUT` with per-file progress + Bearer header, `POST publish` carrying the folder's `manifest.json` for server-side cross-check, result table + refetch, `downloads` SSE listener, per-version delete with latest-fallback confirm; stale "deploy-server.sh publishes / no upload" copy removed |
| 5 | deploy-server.sh default flip | done | `CLIENTS=false` default, `--clients` legacy opt-in, `--no-clients` kept as explicit no-op; help + final summary point at the web UI card; `--publish-clients` unchanged; dry-run verified all three modes |
| 6 | knowledge-base docs pass | done | `features/client-updates/*` (publishing story + per-registration announcement), `server/web-api-contract.md` (3 write routes + SSE event + interface-map rows) + `server/server.md`, `guides/deploy-run.md`, index/README/log per skill; shapes verified against final code |

**Changed areas:** `IdNet.Server/Web` (new ReleasePublisher + DownloadsState; DownloadsEndpoints, WebServer/WebOptions, EventsEndpoint, Downloads, DownloadsCatalog), `Program.cs` wiring, admin UI `static/app.js`, `scripts/deploy-server.sh`, knowledge-base (8 files), tests (2 new files + UpdateAnnouncementWiringTests extended)
**Verification:** `dotnet test IdNet.slnx`: 873/874 passed — the single failure `DesktopWebApiTests.Index_And_Assets_Are_Served_From_The_Binary` PRE-DATES the run (same failure at baseline, before any task touched a file; client-side UI asset, unrelated to this plan). `dotnet format … whitespace/style --verify-no-changes` clean. `gitnexus detect_changes --scope all`: complete (not partial/truncated), affected surfaces exactly the intended ones (Serve/connectSse/openDownloads flows).
**Manual checks remaining:**
- Browser flow over `ssh -L 8787:127.0.0.1:8787`: pick a real `--publish-clients` folder, watch per-file progress, table marks the new version latest, delete a version via the confirm dialog.
- Live registration: a client (re)registering after a publish receives the new version announcement without a server restart (unit-level equivalent is automated).
