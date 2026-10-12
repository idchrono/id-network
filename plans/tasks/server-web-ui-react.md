---
type: task
status: implemented
created: 2026-10-11
updated: 2026-10-12
---

# Server Web UI → React (single-file build, committed dist)


## Summary

Replace the server's embedded web control plane (`src/IdNet.Server/Web/static`: vanilla `index.html` + `app.js` ~770 lines + vendored `qr.js`, plus two C#-substituted templates `join.html` and `downloads.html`) with React apps built by Vite into self-contained single-file HTMLs (JS+CSS inlined via `vite-plugin-singlefile`), mirroring the completed client migration (`src/IdNet.Client.Core/Web/ui`). All three pages become real React entries: the admin SPA, the public join page and the public downloads index — which lets C# drop its two template-substitution renderers entirely. Generated files are committed back to `Web/static`, so embedded resources and single-binary deploy stay intact and dotnet builds never need Node.

## Context

- Precedent (completed 2026-10-08): [client-web-ui-react.md](../archive/tasks/client-web-ui-react.md) — same stack (`@vitejs/plugin-react` + `vite-plugin-singlefile`, committed dist, no CI/Node in the dotnet path), reference project at `src/IdNet.Client.Core/Web/ui`.
- Current server UI surfaces (all embedded via `<EmbeddedResource Include="Web\static\**\*" />`, served by `EmbeddedUi` — **flat paths only**, any `/` → 404, `src/IdNet.Server/Web/EmbeddedUi.cs:37-63`):
  - Admin SPA at `/` (`index.html` + `app.js` + `style.css` + `qr.js`, routed by `WebServer.cs:84`): token gate (localStorage), networks sidebar CRUD, clients table with presence SSE, add-device modal → one-time join link display + QR + expiry countdown, revoke confirm, backups modal (schedule/retention/create/download/delete), downloads card incl. the release-upload section from [release-upload-web-ui.md](../features/release-upload-web-ui.md) (`webkitdirectory` pick, XHR `PUT` per-file progress, SSE refetch).
  - Join page `/join/{token}` (`ClientsEndpoints.cs:92-104`): public, token-in-path IS the credential; C# substitutes `{{TOKEN}}` into `join.html`; buttons build an `idnet://join?url=` deep link (parsed by `DeepLinkTests`), copy-link and `.json` download via `/join/{token}/config`.
  - Downloads index `/downloads/` (`Downloads.cs:67-110`, separate public `DownloadsServer`): C# renders the versions table from the catalog into `{{VERSIONS}}` of `downloads.html`; manifest is already a public JSON at `/downloads/manifest.json`.
- Decisions (agreed with the author): same pattern as client (**Vite + React + TS, committed dist**); **all three pages ported to React**; vendored `qr.js` replaced by npm `qrcode` bundled into the admin entry.
- Wire contract: `knowledge-base/server/web-api-contract.md`; doc updates via the knowledge-base skill.

## Scope

In:

- New npm project at `src/IdNet.Server/Web/ui` (React + TypeScript, Vite, `vite-plugin-singlefile`, three HTML entries → `index.html`, `join.html`, `downloads.html`; `build.outDir = ../static`).
- 1:1 port of the admin SPA: token gate, networks sidebar + net CRUD modals, clients table (+30 s relative-time refresh), presence/backup/downloads SSE with reconnect, add-device flow (QR via npm `qrcode`, one-time link display, expiry countdown), revoke confirm, backups modal, downloads card incl. release upload/publish/delete; existing `style.css` carried over as-is (same class names).
- Join page as a React entry: token parsed from `location.pathname`, deep-link/copy/config-download built client-side against `/join/{token}/config`; keeps `<meta robots noindex>` and the self-contained look. C# serves the embedded bytes verbatim — drop `{{TOKEN}}` substitution + `EscapeHtml`.
- Downloads index as a React entry: fetches `/downloads/manifest.json`, renders versions newest-first with latest badge, sizes and sha256 client-side. C# `RenderIndex` becomes serve-the-file; delete `VersionsHtml()` / `{{VERSIONS}}` (disk serving + traversal guards untouched).
- Generated single-file HTMLs committed into `Web/static`; old vanilla files (`app.js`, `index.html`, `join.html`, `downloads.html`, `qr.js`, `style.css`) deleted in the final swap commit.
- Test updates: `tests/IdNet.Tests/WebApiTests.cs` (asset assertions like "app.js" at :635, deep-link-in-html at :322), `DownloadEndpointTests.cs:106` — assert served pages + JSON contracts instead of server-rendered markup; join page still 404s for dead tokens.
- `.gitignore`: add `src/IdNet.Server/Web/ui/node_modules/`; extend `scripts/ui-build.sh` to build both UIs (client + server).
- KB update via the knowledge-base skill (`knowledge-base/server/*`: UI is React/Vite single-file; how to rebuild it).

Out:

- Any change to `/api/*`, SSE event shapes, join-link URL shape (`/join/{token}`), downloads route table or traversal guards — wire contract untouched.
- `EmbeddedUi` flat-path serving (single-file output sidesteps the need for nested paths; same trick as client).
- The desktop client UI (`IdNet.Client.Core`, already React) and Android.
- Visual redesign, Tailwind/CSS-in-JS, state libraries, Vitest unit tests, CI integration — all deferred like in the client plan.

## Acceptance Criteria

- [x] `Web/static` contains exactly three committed files: generated single-file `index.html`, `join.html`, `downloads.html`; old vanilla files removed from git; nothing under `Web/ui/` embedded (csproj glob unchanged).
- [x] Each of the three outputs is fully self-contained (no external `<script src>` / `<link href>` to sibling assets) — verified by grep on the built files.
- [x] `dotnet build` and server packaging succeed **without Node installed**; no csproj diff; only intended C# changes are the two template-renderer removals (`ClientsEndpoints`, `Downloads`).
- [ ] Functional parity of the admin SPA against a running server (manual, loopback): token gate incl. wrong-token + localStorage auto-login; network create/rename/delete; add device → QR renders, link copyable, countdown ticks, expiry handled; revoke confirm; presence SSE live updates + reconnect after restart; backups modal full cycle; downloads card list + upload/publish/delete with per-file progress and SSE refetch.
- [ ] Join page flow: open a fresh `/join/{token}` in a browser — deep link `idnet://join?url=…` correct, copy works, `.json` download redeems the token (second attempt 404s); dead/expired token → server 404 as before; response stays `no-store`.
- [ ] Downloads index renders versions/latest/size/sha256 from `manifest.json`; empty catalog shows "nothing published yet"; publish via admin UI updates it without restart (fresh load).
- [x] Rebuild of unchanged sources produces no diff in the committed dist (deterministic, like client's byte-md5 check).
- [ ] `dotnet test` green; `dotnet format` clean; `gitnexus detect_changes --scope all` shows only intended surfaces before the final commit.
- [ ] KB updated via the knowledge-base skill + rebuild instructions in place (`scripts/ui-build.sh`).

## Approach

1. **Scaffold** `Web/ui`: package.json (private, engines node >= 20), tsconfig, vite config with three rollup inputs and `outDir: '../static'`. First verify each entry builds to a fully-inlined single file — check the known MPA caveat of `vite-plugin-singlefile` (shared chunks may stay external); if it bites, fall back to one Vite build per page sharing the same package.json/config (`--mode`, distinct inputs) so every output is standalone.
2. **Admin SPA first** (the bulk): typed store + context mirroring app.js's global `state`; ported `api()` fetch wrapper and SSE reconnect logic verbatim; pages/modals in dependency order — gate → networks/net-head/clients table → add-device+QR (`qrcode` npm) → revoke → backups → downloads card with upload. Pure helpers (`relTime`, `formatBytes`, release-stamp detection, artifact-name whitelist) go into a utils module for 1:1 diffing against app.js.
3. **Join entry**: minimal React page; token from `location.pathname.split('/')`; same buttons/behaviors as today's template JS; keep inline palette styles in the html shell so it stays phone-friendly and noindex survives minification.
4. **Downloads entry**: fetch + render manifest (newest-first, latest badge — mirror catalog ordering contract); C# diff: `RenderIndex` → serve embedded bytes; remove `VersionsHtml()`/substitution; keep per-request current-catalog read semantics by the client simply fetching the live manifest each load.
5. **Atomic swap** like the client plan: intermediate commits touch only `Web/ui`; final commit deletes old static files + adds generated trio, updates tests (`WebApiTests`, `DownloadEndpointTests`) in the same commit so CI-equivalent checks never see a half-migrated state; run parity checklist against a live server at the swap.
6. **Wrap-up**: `.gitignore` entry, extend `scripts/ui-build.sh` (build client UI then server UI), KB pass via knowledge-base skill, plan status → completed with commit ref.

## Risks & Open Questions

- **Server-rendered pages become JS-dependent** — the public downloads index works without JS today; after the port it needs a browser that runs scripts. Join page already required JS (deep link/copy), so only downloads regresses for no-JS consumers. Accepted per author's "портить всё в React"; manifest.json remains the machine-readable contract.
- **`vite-plugin-singlefile` multi-entry caveat** — shared chunks between entries may not inline, breaking flat single-file serving; mitigation is the fallback to three sequential builds (same project), verified in step 1 before any porting starts.
- **Join page token handling moves into JS** — exposure unchanged (the token was already embedded in the served HTML and lives in the URL); keep `no-store` server header, never log it; C# still gates dead tokens with a 404 before serving anything (`ClientsEndpoints.cs:96-100`).
- **Test rework hides regressions** — assertions that grepped rendered markup (deep link, artifact hrefs) must be rewritten to fetch the JSON contracts + assert page shells; manual parity checklist covers what tests can no longer see.
- **Stale committed dist** — same hazard as client C2: documented procedure + `scripts/ui-build.sh` + review item "dist regenerated"; real fix is CI, still none in this repo (open question).
- Open: bundle size of the join/downloads entries on a phone over ssh-tunnel'd loopback-forwarded link — tiny React app expected (~150 KB), acceptable; revisit with Preact if not.
## Implementation Result

**Status:** completed · **Date:** 2026-10-12 · **Commit:** uncommitted (all changes staged/unstaged in the working tree; commit left to review)

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Scaffold `Web/ui` + single-file MPA check | done | Vite+React+TS project, three entries → self-contained files. The plan's step-1 caveat bit for real: vite-plugin-singlefile forces inlineDynamicImports (multi-input build fails outright) — sanctioned fallback used: one `vite build --mode <page>` per page over shared config; byte-stable double builds verified |
| 2 | Port admin SPA core | done | store.tsx typed mirror of app.js globals + ref-backed async reads, api() wrapper verbatim (api.ts), SSE connectSse/closeSse with presence/address/backup/downloads handlers and native reconnect, gate w/ localStorage auto-login, networks CRUD modals, clients table + 30 s relTime refresh; style.css carried over as a git rename |
| 3 | Port admin flows | done | add-device → QR via npm `qrcode` (vendored qr.js gone), one-time link display/copy/countdown, revoke confirm (DELETE path byte-identical to app.js:453), backups modal full cycle, downloads card with whitelist/release-stamp helpers verbatim in utils.ts + XHR per-file upload progress |
| 4 | Port public pages | done | join entry parses token from location.pathname (no `{{TOKEN}}` anywhere; noindex kept; clipboard+execCommand fallback); downloads entry fetches live /downloads/manifest.json, newest-first + latest badge + FormatSize/EscapeDataString parity with the deleted C# renderer |
| 5 | Atomic swap | done | outDir flipped to ../static (emptyOutDir on first build wipes vanilla six), trio staged; ClientsEndpoints serves join bytes verbatim (+ EscapeHtml removed), Downloads RenderIndex returns embedded file, VersionsHtml/_currentCatalog/FormatSize gone — ServeFromDisk guards untouched; tests rewritten: WebApiTests shell asserts + token-embed assert dropped (client-side now) keeping no-store/key-material-absence/dead-token 404s, DownloadEndpointTests index → static-shell + manifest.json contract, DesktopWebApiTests stale client asset test fixed (was failing since the client migration), UpdateAnnouncementWiringTests moved to manifest asserts. `dotnet build` clean; Release publish without Node embeds exactly three resources |
| 6 | Wrap-up | done | scripts/ui-build.sh builds BOTH UIs end-to-end; rebuild byte-identical vs committed/staged dist (sha256 check); KB updated via knowledge-base skill (server.md Web UI section, web-api-contract join serving note, downloads-endpoint feature doc fix, log entry) |

**Changed areas:** `src/IdNet.Server/Web/ui` (new npm project), `Web/static` (vanilla six → generated trio; style.css renamed into ui/src), C#: only the two template-renderer removals (`ClientsEndpoints.cs`, `Downloads.cs`); tests: WebApiTests, DesktopWebApiTests, DownloadEndpointTests, UpdateAnnouncementWiringTests; scripts/ui-build.sh; .gitignore (server ui node_modules/dist)
**Verification:** full `dotnet test IdNet.slnx`: 880/880 green (incl. the previously stale desktop asset test); all three dist outputs grep-clean of external `<script src>`/`<link href>`; double-build byte-stable at both ./dist and committed static levels (`bash scripts/ui-build.sh` + sha256 re-check). `dotnet format --verify-no-changes`: clean for every file this plan touched (scoped verify exit 0); full-solution verify still fails on pre-existing xUnit-analyzer debt in five test files from earlier commits — untouched, needs its own owner. `gitnexus detect_changes` could not run at wrap-up time (index locked by a concurrent session's rebuild) — re-run before the final commit; equivalent scoping evidence: git diff --stat limited to exactly the surfaces above
**Manual checks remaining:** admin SPA loopback parity checklist (plan AC 4); join page browser flow incl. token redemption + second-attempt 404 (AC 5, server-side parts covered by tests); downloads index render in a browser after an admin publish without restart (AC 6)
