---
type: Component
title: Public downloads endpoint (server artifact hosting)
description: 'The server''s one unauthenticated HTTP surface: static-only /downloads/* routes on the web port (loopback host + mesh listener, outside the 2FA gate) serving client + server artifacts + manifest.json, with releases published and rolled back from the admin UI; since plan #38 a client''s update source''s manifest.json is its offer feed, and the root the server announces is its configurable public update source — since spec #378 the built-in official update feed (the project''s GitHub Releases) is the fallback a client checks when no source was ever announced; this endpoint keeps its exact behaviour for announced sources. Since spec #386 the public /downloads/ page is a release catalog only (the install block is gone — INSTALL.md and the static GitHub Release scripts under install/ are the script install surface); the legacy /downloads/install*.sh routes stay served unchanged.'
tags: [server, updates, http, deployment]
status: stable
generated: { by: agent/qwen4-35b-a3b, at: 2026-12-21T15:21:00+05:00 }
sources:
  - id: spec-388
    resource: https://github.com/idchrono/id-network/issues/388
    title: 'Rename the Android APK artifact to idnet-client-android.apk — the release-dir layout + stage whitelist carry the new name under the unchanged android manifest key; already-published version dirs are honoured as published'
  - id: spec-386
    resource: https://github.com/idchrono/id-network/issues/386
    title: 'Install by scripts from GitHub Releases: INSTALL.md and static bootstrap scripts, retire the /downloads page install block'
  - id: spec-380
    resource: https://github.com/idchrono/id-network/issues/380
    title: 'OpenWrt client (idnet-client-openwrt) — the additive openwrt-arm64/openwrt-x64 whitelist + manifest keys and the /downloads/install-openwrt.sh bootstrap (InstallerScripts.OpenWrtPlatforms / RenderOpenWrt)'
  - id: spec-387
    resource: https://github.com/idchrono/id-network/issues/387
    title: 'Drop the OpenWrt x64 release artifact — publish arm64 only (the x64 name/key leave the stage whitelist, the manifest keys, the bootstrap offers and the admin-card mirror)'
  - id: spec-378
    resource: https://github.com/idchrono/id-network/issues/378
    title: 'Releases via GitHub Actions: the official client update feed moves to GitHub Releases, verified by a built-in project release key — the server is untouched; its /downloads/ surface stays legacy'
  - id: spec-320
    resource: https://github.com/idchrono/id-network/issues/320
    title: "build.sh verifies the wintun download; update-server.sh prunes only what it staged"
  - id: spec-315
    resource: https://github.com/idchrono/id-network/issues/315
    title: 'Server safety — /downloads/{version}/{file} serves only (version, file) pairs the catalog lists (live catalog, else a fresh DownloadsCatalog.Load); the downloads dir may not overlap the data dir or the backup dir (PUT /api/downloads/config 400)'
  - id: spec-236
    resource: https://github.com/idchrono/id-network/issues/236
    title: "Server CLI slim-down — live downloads enable/dir switch (GET/PUT /api/downloads/config on DownloadsRuntime; enable mints the update-sign key only if absent, never overwrites), routes mapped always answering 404 while off, hourly stale-.staging-* sweep, staging-only DELETE, undeleted[] surfacing, --public-url rename"
  - id: issue-234
    resource: https://github.com/idchrono/id-network/issues/234
    title: 'Downloads page: downloadable server binary + one-command server install — the /downloads/install-server.sh bootstrap, the server-* platform keys and the idnet-server-linux-x64/-arm64 artifact names'
  - id: issue-210
    resource: https://github.com/idchrono/id-network/issues/210
    title: 'Client updates: signed downloads manifest — manifest.json gains the signed signature field; per-deployment key minted into <data>/update-sign-key.json (0600), corrupt = hard error'
  - id: update-signing-key-store
    resource: src/IdNet.Core/Updates/UpdateSigningKeyStore.cs
    title: LoadOrMint of the per-deployment Ed25519 signing key (0600, never silently re-minted) + Sign of the canonical payload
  - id: spec-189
    resource: https://github.com/idchrono/id-network/issues/189
    title: "Strip the built-in internet exit: the server's embedded mesh node loses the gateway role (device exit-node → server)"
  - id: plan-132-per-platform-retention
    resource: https://github.com/idchrono/id-network/issues/132
    title: "Client updates: retain one latest artifact per platform; per-platform offer selection; skip no-change publishes (409 nothing-changed / stale-stamp, manifest ∩ disk merge trim, prune only at publish)"
  - id: plan-114-one-copyable-downloads-row
    resource: https://github.com/idchrono/id-network/issues/114
    title: 'Server Downloads: one copyable URL row per screen (the #dl-public-link row alone copies the effective root; pinned field echoes nothing) + dev:demo GET /api/downloads/source fixture with announced and pinned variants'
  - id: plan-103-dedupe-server-ui-copy
    resource: https://github.com/idchrono/id-network/issues/103
    title: "Server web UI dedupe: the admin downloads tab names the artifacts dir once and the update-source paragraph leads with the manifest fact"
  - id: plan-server-ux-dedupe-round2
    resource: https://github.com/idchrono/id-network/issues/92
    title: "Web UI audit fixes: all three sha256 cells (admin Downloads + Backups tables, public index) are the kit ShaCell — toast via onCopied on the admin pages, self-flipping label on the public page; the public index gained a <600 px block so the release table scrolls inside itself"
  - id: sha-cell
    resource: packages/ui/src/components/ShaCell.tsx
    title: kit ShaCell — 16-char mono prefix + copy of the FULL 64-char hash through kit copyText (execCommand fallback included); onCopied absent → the label flips to "copied" for 1500 ms itself
  - id: plan-server-ux-dedupe-glossary
    resource: https://github.com/idchrono/id-network/issues/84
    title: "Server UX 4/4: dedupe texts and columns, one glossary, honest hierarchy — public index leads with the latest release (older versions behind a closed details toggle, sha256 cells on a 16-char prefix + copy button + title); admin card orders upload → versions → update source, update-source section says one thing once"
  - id: plan-server-ux-mesh-tiles
    resource: https://github.com/idchrono/id-network/issues/83
    title: "Server UX 3/4: add what's missing — public index marks the visitor's-platform artifact (client-side detection, never a wrong mark) + install note; staging leftover inventory on GET /api/downloads + >24 h startup prune; join page links the index as the not-installed fallback"
  - id: plan-server-ux-actions
    resource: https://github.com/idchrono/id-network/issues/82
    title: "Server UX 2/4: from state to action — the enabled Downloads tab leads with the copyable public /downloads/ link (pin > announced, own-origin fallback); the effective-root line is copyable too"
  - id: plan-server-ux-silent-state-traps
    resource: https://github.com/idchrono/id-network/issues/81
    title: "Server UX 1/4: eliminate silent-state traps — public index distinguishes fetch failure (server unreachable + retry) from an empty catalog; admin card unlocks after publish, delete-release busy while in flight, version shown per artifact row in compact mode"
  - id: plan-downloads-on-web-port
    resource: https://github.com/idchrono/id-network/issues/40
    title: Client updates 404 behind Nginx Proxy Manager
  - id: plan-client-update-sources
    resource: https://github.com/idchrono/id-network/issues/38
    title: "Client update sources: persisted per-client source list, connected server auto-added, the selected source as the only origin of new versions (desktop + Android)"
  - id: public-downloads-source
    resource: src/IdNet.Server/Web/PublicDownloadsSource.cs
    title: The public update source — the announced BaseUrl (pin > settings.json publicDownloadsUrl > mesh root) + loopback-host rejection + its Changed push trigger
  - id: plan-off-mesh-updates
    resource: https://github.com/idchrono/id-network/issues/28
    title: "Client updates without a mesh session"
  - id: endpoint
    resource: src/IdNet.Server/Web/PublicDownloadsEndpoints.cs
    title: PublicDownloadsEndpoints — the three /downloads routes + traversal guards, mapped by WebServer.MapRoutes (replaces the deleted Downloads.cs app)
  - id: web-server
    resource: src/IdNet.Server/Web/WebServer.cs
    title: Web host — loopback + mesh listener sharing MapRoutes; MeshUrl / MeshListenerChanged feed the mesh root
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
    title: Publishing kernel — staging, streamed SHA-256, atomic move, per-platform retention (`RetainPerPlatform`, plan #132), manifest merge trimmed to surviving files, nothing-changed/stale-stamp 409 rejects, rollback; EnumerateStaging (the leftover inventory) + the >24 h stale-staging prune at construction and on the hourly sweep (plan #83, extended by spec #236), staging-only-version DELETE, Undeleted report (spec #236)
  - id: api
    resource: src/IdNet.Server/Web/DownloadsEndpoints.cs
    title: Admin read + write routes (PUT artifact, POST publish, DELETE version) + GET/PUT /api/downloads/source; GET /api/downloads carries the additive `staging` array (plan #83)
  - id: ui-card
    resource: src/IdNet.Server/Web/ui/src/components/DownloadsPage.tsx
    title: Admin Downloads card (React) — folder pick, per-file PUT progress, publish, delete-version, "update source for clients" section, #dl-staging leftovers line (plan #83); plan #84 section order intro → upload release → versions → update source, and one hint per meaning in the source section; spec #234 — the upload whitelist copy reads "client or server artifacts"
  - id: ui-index
    resource: src/IdNet.Server/Web/ui/src/downloads.tsx
    title: Public downloads index page (React/Vite single-file build) — fetches manifest.json client-side; plan #84 renders the LATEST release first with older ones in a closed "older versions (N)" details, sha256 cells on the kit ShaCell (16-char prefix + self-flipping copy, full hash in the title) since plan #92 — which also added the <600 px table-scrolls-inside-itself block — plus the "your device" chip on the visitor-platform artifact and the `server-*` artifact rows in the release tables — the platform cell renders the manifest key verbatim (the key IS the distinction), and `detectPlatform` never resolves a browser to a `server-*` platform. Spec #386 retired the spec #215/#234/#380 install/update block (InstallPanel, installRows, isSecureInstallContext, InstallRow, secureOverride, the https-only hint and the ?demo-https=1 demo escape): the page renders only the header and release panels in every state; install commands live in INSTALL.md
  - id: program
    resource: src/IdNet.Server/Program.cs
    title: Flag/env resolution (env IDNET_DL hard-overrides the settings switch, IDNET_DL_PORT port values ignored; IDNET_DL_DIR > settings dir; runtime flag --public-url pin), live holder DownloadsRuntime + announcement wiring (spec #236)
---

# Purpose

Host the client binaries so clients can self-update ([client self-update](client-self-update.md)). This is the server's **one and only unauthenticated HTTP surface** by design: every other route on the web host needs the admin token (and the 2FA session once enrolled). Artifacts are not secret, there is no auth here, and this endpoint itself authenticates nothing — integrity for clients comes from the SHA-256 hashes listed in `manifest.json` itself, read by each client from its **update source** — the only client-side offer feed since plan #38, connected or not ([client self-update](client-self-update.md#update-checks)) — with ONE built-in exception since spec [#378](https://github.com/idchrono/id-network/issues/378): a client whose settings carry no announced source checks the built-in **official update feed** (the project's GitHub Releases, signed with the project's release key) instead ([official update feed](official-update-feed.md)). This endpoint and its publisher are untouched by #378 — an announced source keeps exactly this behaviour, and server updates stay operator-run from GitHub (the release's `idnet-server-linux-x64` asset or the `install-server.sh` one-command in [INSTALL.md](../../../INSTALL.md), spec #386). Read over CA-validated TLS (this endpoint behind a reverse proxy, [web-admin-public-exposure](../../guides/web-admin-public-exposure.md)) those hashes are as trustworthy as the certificate; read over plain HTTP they are protected only when the source is the connected server's own announced root, whose authenticated `registered.Update` / `update-notify` hashes ([wire-protocol.md](../../core/wire-protocol.md), normative shape in [PROTOCOL.md](../../core/PROTOCOL.md)) cross-check the manifest's ([trust model](client-self-update.md#trust-model-one-origin-the-selected-sources-manifest)); anything else over plain HTTP carries no trust beyond the client's "not protected by TLS" badge.

Since [#40](https://github.com/idchrono/id-network/issues/40) it is **part of the web host** — no separate app and no own port (the former second Kestrel app `DownloadsServer` in `Downloads.cs`, bound to all interfaces on its own port, is deleted). `PublicDownloadsEndpoints.Map` (`src/IdNet.Server/Web/PublicDownloadsEndpoints.cs`) is called from `WebServer.MapRoutes`, so the same routes exist on both web listeners: the loopback host `127.0.0.1:<web>` — and therefore on any reverse proxy forwarding to the web port (a standard Nginx Proxy Manager proxy host serves `https://<domain>/downloads/` with no extra location) — and the mesh listener `http://<overlayIp>:<web>/downloads/` on the embedded server node's overlay IP while that node is up. They are **unauthenticated**: no token is checked and the 2FA session gate (`AuthEndpoints.IsGatedPath`) gates only `/api/*`. Since #236 the routes are **mapped whenever the web host runs** and each handler answers `404` while the live enable flag is off or no dir is set — enabling via `PUT /api/downloads/config` makes them answer on the next request, no re-map. The routes:

| Route | Serves |
|---|---|
| `/downloads/` | embedded browsable index page (`Web/static/downloads.html`, a React/Vite single-file build committed from `ui/`) served verbatim — the shell fetches `/downloads/manifest.json` client-side and renders versions/artifacts/sha256 with a "latest" badge; no serve-time substitution anymore. Since plan [#84](https://github.com/idchrono/id-network/issues/84) the page is deliberately **not a 1:1 port** of the old server-rendered catalog ("noise wins over 1:1 port"): the **latest release leads** the page while everything older sits in one closed-by-default `<details id="downloads-older">` — "older versions (N)" — toggle (browser-native, no page weight; older sections render with the same markup, badge and chip included). Each sha256 cell shows the admin table's **16-char prefix** + `…`, with the full hash as the cell `title` and a **copy** button that puts the whole 64-char hash on the clipboard; the cell is the kit **`ShaCell`** atom shared with the admin tables (plan [#92](https://github.com/idchrono/id-network/issues/92)) — this page passes no `onCopied`, so the button's own label flips to "copied" once the write resolves and nothing else is imported beyond the kit's `themes.css` (no app stylesheet, no toasts: join.tsx's dependency-light idiom). Its three states are honest (plan [#81](https://github.com/idchrono/id-network/issues/81)): a **failed fetch** reads `server unreachable — check your connection.` with a **retry** button (`#downloads-error`/`#downloads-retry`) — a network blip is not an empty catalog; a 404/absent or corrupt manifest still reads the "nothing published yet" empty state (the server answered; the catalog model never throws). Since plan [#83](https://github.com/idchrono/id-network/issues/83) the page also helps the visitor pick: the artifact row matching the **visitor's platform** carries a "your device" chip — `detectPlatform(navigator.userAgent, navigator.platform)` maps the browser strings onto exactly the manifest's platform tokens (`android` first — Android UAs carry "Linux" too; `osx-arm64` for every Mac, the only mac artifact shipped; `win-x64`; `linux-x64`/`linux-arm64` from the UA-spelled arch) — and anything the heuristics cannot pin down (Linux of unknown arch, Windows-on-ARM with no arm artifact, iOS with nothing shipped, unrecognized browsers) shows **no chip**: a false "this one!" is worse than no mark. Since spec #386 the page is a **release catalog only**: neither the spec #215/#234/#380 install/update panel nor the older install-note line renders — no `#downloads-install-panel`/`#downloads-install*` ids, no copyable install command, no https-only hint, no `?demo-https=1` demo escape — the install commands live in [INSTALL.md](../../../INSTALL.md) and the static scripts under `install/`. Detection is client-side only; the page never learns anything about the visitor server-side |

## Install bootstraps (specs #215, #234, #380)

Four legacy server-rendered routes turn the announced downloads root into a one-command installer — the public page no
longer links them since spec #386 (its install block is gone; the primary script install surface is
[INSTALL.md](../../../INSTALL.md) and the static GitHub Release scripts under `install/`, see
[install and update](install-service.md#github-release-install-scripts-and-installmd-spec-386)):
`GET /downloads/install.sh` (POSIX `sh`,
Linux + macOS), `GET /downloads/install.ps1` (Windows) — since spec
[#234](https://github.com/idchrono/id-network/issues/234) — `GET /downloads/install-server.sh` (POSIX `sh`, Linux only:
systemd is the only server service) and — since spec
[#380](https://github.com/idchrono/id-network/issues/380) — `GET /downloads/install-openwrt.sh` (POSIX `sh`, OpenWrt
24.10+ on aarch64 only — x86_64 refused explicitly since #387). All take `?base=<https downloads root>` — the page supplies
its own `location.origin + "/downloads/"`, and the server validates the value (absolute https, a host, no userinfo /
query / fragment, exactly one trailing slash) because `Request.Scheme` behind a proxy without the trust-proxy setting would
read `http`; a bad base is `400`. The reply is `text/plain; charset=utf-8` with `Cache-Control: no-store`.

The renderer bakes the **current offer per platform** — version, absolute artifact URL and sha256 — resolved from the
`DownloadsState` snapshot with `UpdateOffers.SelectOffer(manifest, base, platform, currentVersion: "")` (the same
newest-carrying-that-platform rule clients apply): `linux-x64`, `linux-arm64`, `osx-arm64` and `win-x64` for the client
bootstraps, and — spec #234 — `server-linux-x64` / `server-linux-arm64` (`InstallerScripts.ServerPlatforms`, rendered by
`RenderServer` through the same POSIX substitution as `RenderUnix`), and — spec #380, arm64-only since
[#387](https://github.com/idchrono/id-network/issues/387) — `openwrt-arm64`
(`InstallerScripts.OpenWrtPlatforms`, rendered by `RenderOpenWrt` through the same substitution), each platform resolving
its OWN newest release. The
unix scripts carry an `OFFER_<PLATFORM>_{VERSION,URL,SHA256}` table (the server one an `OFFER_SERVER_LINUX_*_…` pair, the
OpenWrt one an `OFFER_OPENWRT_*_…` pair),
detect `uname -s/-m`, and the PowerShell one carries the `win-x64` triple.

The bootstraps carry no install logic of their own: after a `curl`/`wget` download and a `sha256sum`/`shasum` (or
`Get-FileHash`) check against the baked hash they exec `install-service` — the binary installs itself
([install and update](install-service.md)). A hash mismatch, an unsupported OS, a platform with no published offer, or
a non-root/non-admin run all abort **before** anything is executed. The server bootstrap
(`src/IdNet.Server/Web/installers/install-server.sh`) is the same idiom pointed at `idnet-server`: after the download
it verifies the sha256 and runs the binary's own `install-service "$@"` (the EXIT trap removes the temp file when it returns) — install flags arrive after `sh -s --`
(`… | sudo sh -s -- --web-port 8787 --run-as idnet`); re-running the command after publishing a new release is the supported
one-command server update (unit and `web.env` kept) — see [install-service → Legacy page bootstraps](install-service.md#legacy-page-bootstraps-and-the-https-rule).
**The public page no longer renders the install block (spec #386).** Spec #215's `InstallPanel` and the #234/#380 rows
(with the https-only gate, the `#downloads-install-insecure` hint and the dev-only `?demo-https=1` escape) were removed
from `downloads.tsx`; the page is a release catalog only. The four routes above keep their exact behaviour unchanged and
remain reachable by direct URL for legacy callers — each still takes `?base=<https root>` and bakes the current offer per
platform (`linux-x64`/`linux-arm64`/`osx-arm64`/`win-x64`, `server-linux-x64`/`server-linux-arm64`,
`openwrt-arm64` — arm64-only since #387), validates the base, checks the sha256 and hands over to `install-service "$@"`. The
OpenWrt legacy template (`src/IdNet.Server/Web/installers/install-openwrt.sh`, `InstallerScripts.RenderOpenWrt` over
`OpenWrtPlatforms`) checks the 24.10+ floor, the architecture and the host dependencies before it downloads, refuses an
x86_64 router explicitly since #387 ("x86_64 targets are no longer published — arm64 only"), verifies
the sha256 and hands over to `idnet-client-openwrt install-service "$@"`.

| `/downloads/manifest.json` | bytes of `<dl-dir>/manifest.json` verbatim (404 when absent) |
| `/downloads/install.sh` | spec #215: the rendered POSIX install/update bootstrap (Linux + macOS), `?base=<https root>` required |
| `/downloads/install.ps1` | spec #215: the rendered PowerShell install/update bootstrap (Windows), same `base` rule |
| `/downloads/install-server.sh` | spec #234: the rendered POSIX server install/update bootstrap (Linux x64/arm64 only), same `base` rule — verifies the server binary and hands over to its own `install-service` |
| `/downloads/install-openwrt.sh` | spec #380: the rendered POSIX OpenWrt install/update bootstrap (OpenWrt 24.10+, aarch64 only — x86_64 refused explicitly since #387), same `base` rule — checks the release floor/arch/dependencies, verifies the artifact and hands over to `idnet-client-openwrt install-service` |
| `/downloads/{version}/{file}` | one **published** artifact — only a `(version, file)` pair the catalog lists ([#315](https://github.com/idchrono/id-network/issues/315), see the guard below); anything else is `404`. Streamed straight from disk with exact Content-Length; served via `Results.File(path, contentType, fileDownloadName)` with an explicit download name (the last validated segment), so every byte response carries `Content-Disposition: attachment; filename=<name>; filename*=UTF-8''<name>` (plain-token form + its RFC 5987 twin, exactly as ASP.NET serializes it) — without it browsers save extensionless artifacts as `<name>.txt` (issue #27). The index page's links additionally carry a plain `download` attribute for parity with the admin card. Programmatic consumers are unaffected (`fetch()` ignores Content-Disposition) |

**Phone widths (plan [#92](https://github.com/idchrono/id-network/issues/92)).** The page's inline stylesheet carries a
`max-width: 599.98px` block: the release `<table>` turns into `display: block; overflow-x: auto` — the table scrolls **inside
itself** instead of forcing the document wider than the viewport — and the `white-space: nowrap` rules on `th` / `.num` /
`.sha` come off, so `th` wraps and `.sha`'s `word-break: break-all` finally wraps the 16-char prefix. Pure CSS, no markup
change, so the served file stays a static single-file build.

**Path-traversal guard is two-layered:** every route segment must be a single name (no separators, no `.`/`..`, checked on the *decoded* value), and the resolved full path must stay inside `<dl-dir>` (`GetFullPath` containment). A traversal attempt or an unknown version/file answers 404 like anything else — never 500.

**Only published artifacts are public** ([#315](https://github.com/idchrono/id-network/issues/315)). An artifact route
also needs the catalog to list that exact `(version, file)` pair (ordinal names, as clients read them from
`manifest.json`). The catalog already cross-checks the manifest against disk, and clients fetch nothing but
`manifest.json` and the artifacts it lists. `ServeArtifact` asks the live in-memory catalog
(`DownloadsState.Current`) first. On a miss it loads a fresh `DownloadsCatalog.LoadQuiet(<dl-dir>)` — silent, no Warn per anonymous request — so an external publish
(rsync, a manual copy) is public at once, before the debounced file watcher reloads the holder. That costs one extra
`manifest.json` read per such request until the reload. A pair neither catalog lists answers `404` even when the file
is on disk: uploads in `.staging-<version>/`, any other subfolder dropped under `<dl-dir>` (a backup dir there, say)
and an unlisted file in a published version folder. A corrupt or absent `manifest.json` therefore stops every artifact
download, not only the listing. `manifest.json` and the install bootstraps are served as before. The catalog also gates
the index listing and both announcement surfaces — the per-registration seed and its live `update-notify` push
([client self-update](client-self-update.md#live-push-update-notify)) — so a client is only ever *offered* versions
listed in the manifest **and** surviving on disk.

# Enabling & configuration

Off by default for manual runs; **live-switched since [#236](https://github.com/idchrono/id-network/issues/236)** — the enable flag and the artifacts dir are no longer boot-only flags but settings the Downloads card edits without a restart (`GET/PUT /api/downloads/config`), while env stays the boot hard-override; installer-managed units pin `IDNET_DL=1`. Downloads ride on the web host, so they need it: enabled (env or settings) with the web ui off logs one warning and runs with downloads off (an existing unit must not restart-loop). The `DownloadsRuntime` (`src/IdNet.Server/Web/DownloadsState.cs`) owns the live state — enable, dir, and the ONE mutable catalog holder `DownloadsState` it wraps (its construction is the only `DownloadsCatalog.Load` call site), shared by endpoint + admin card + announcement so they can never disagree; a publish/delete/toggle/dir switch reloads the holder and all surfaces follow without a restart:

| Setting | Env (boot hard-override) | Settings (live, Web UI) | Default |
|---|---|---|---|
| enable (on/off) | `IDNET_DL=1` (needs the web ui) | `downloadsEnabled` — `PUT /api/downloads/config`, flips the public routes, write routes, source routes and the announcement per request | off; served on the web port. A port value from older units (`IDNET_DL_PORT`) is accepted and ignored with one warning `IDNET_DL_PORT is ignored: /downloads is served on the web port` |
| artifacts dir | `IDNET_DL_DIR` | `downloadsDir` — live switch, the catalog reloads through `DownloadsState.Migrate` | sibling of the data dir: `<parent-of-data>/idnet-downloads` — deliberately OUTSIDE `<data>` because backups tar the whole data dir. Since [#315](https://github.com/idchrono/id-network/issues/315) `PUT /api/downloads/config` refuses (`400 "bad 'dir' — <reason>"`, nothing saved or switched) a dir that overlaps the data dir (the data dir, a dir inside it, or a parent of it) or the effective backup dir; a value already persisted only logs a boot Warn ([directory rules](../../server/server.md#directory-rules-315)) |
| announced root (pin) | `--public-url URL` / `IDNET_PUBLIC_URL` | — (the stored source lives under [Public update source](#public-update-source); the pin overrides it read-only) | unset — the admin-UI value in `<data>/settings.json`, else the mesh root `http://{overlayIp}:{web}/downloads/` |

The unit installed by `idnet-server install-service` carries `Environment=IDNET_DL=1 IDNET_DL_DIR=/var/lib/idnet-downloads` (not set when the web ui is off — `--web-port off`), and the installer creates + chowns that dir to the service user. No firewall port is opened for downloads: connected clients reach the mesh listener through the mesh TUN, everyone else goes through the reverse proxy in front of the web port — see [deploy-run.md](../../guides/deploy-run.md).

# On-disk layout & manifest shape

```
<dl-dir>/
  manifest.json                      # rewritten atomically by the publisher on publish/delete (temp + File.Move)
  .staging-<suffix>/                 # in-flight uploads AND interrupted-upload debris — invisible to the catalog, so never served publicly (#315); reported by GET /api/downloads' `staging` array, and dirs untouched >24 h are deleted at server start (plan #83)
  <version-stamp>/                   # dir name = release stamp YYYY.MM.DD.HHMMSS (lexicographically sortable)
    idnet-client-linux-x64 | idnet-client-linux-arm64 | idnet-client-mac | idnet-client-win.exe [idnet-client-android.apk]
    idnet-client-openwrt-arm64   # spec #380 — the musl OpenWrt client rides the SAME release dirs (build.sh --release); arm64-only since #387 (older version dirs may still carry the x64 bytes)
    idnet-server-linux-x64 | idnet-server-linux-arm64   # spec #234 — the server binaries ride the SAME release dirs (build.sh --release copies them)
```

File names stay unversioned; the version dir is the only place a version identifier lives. Since [#388](https://github.com/idchrono/id-network/issues/388) the Android artifact is published as `idnet-client-android.apk` (renamed from `idnet-android.apk`; the manifest platform key stays `android`). The rename is hard — the whitelist takes the new name only, so an upload of the old name is a `400` — but already-published version dirs keep their old file under the old name and their manifest entries survive the disk cross-check, so the catalog and every client honour the published `{version}/{file}` as-is; nothing rewrites an old release dir. Root `manifest.json` (camelCase, nulls omitted — repo JSON convention):

```jsonc
{ "latest": "2026.10.08.153000",
  "versions": [ { "version": "2026.10.08.153000",
                  "artifacts": [ { "platform": "linux-x64", "file": "idnet-client-linux-x64",
                                   "sha256": "<hex>", "size": 123 } ] } ],
  "signature": "<hex ed25519>" }      // spec #210 — written by the publisher whenever a signing key is wired; absent on a pre-#210 document (clients then rely on the announcement vouch only)
```

Platform keys: `linux-x64 | linux-arm64 | osx-arm64 | win-x64 | android` plus spec [#234](https://github.com/idchrono/id-network/issues/234)'s `server-linux-x64 | server-linux-arm64` and spec [#380](https://github.com/idchrono/id-network/issues/380)'s `openwrt-arm64` (arm64-only — [#387](https://github.com/idchrono/id-network/issues/387) removed the `openwrt-x64` key; old releases carrying it keep their bytes, and old clients ignore the unknown keys; the OpenWrt client resolves its offer under `openwrt-arm64`, selected from the `linux-musl-arm64` runtime identifier by `UpdateService.LinuxRidFor` — a `linux-musl-x64` runtime no longer resolves a platform (null → the `no-artifact` state of #301) — while a glibc Linux runtime keeps the unchanged `linux-*` keys). The client and server key families are **disjoint by construction**: a client resolves its offer strictly under its own RID key, no client key ever matches a `server-*` entry and no browser string detects to one, so a release carrying the server artifacts changes nothing about client offer selection — the `server-*` rows are additional table rows on the public page, nothing more. The sha256 is lowercase hex of the artifact bytes — it also rides in the authenticated announcement (only as a cross-check since plan #38), and every client verifies downloads against these very hashes from its update source's copy of this document. The wire records (`DownloadsManifest` / `DownloadVersionEntry` / `DownloadArtifact`) live in **`src/IdNet.Core/Updates/UpdateManifest.cs`** (`IdNet.Core.Updates`, relocated from the server so one shape serves both sides); since spec [#378](https://github.com/idchrono/id-network/issues/378) `DownloadArtifact` carries one additive field — `Url`, the absolute artifact URL: the server's publisher never writes it (null → the canonical payload bytes are unchanged, so this endpoint's documents and their goldens are untouched), the official GitHub-release feed's manifests carry it (`releases/download/<tag>/<file>`), and `SelectOffer`/`NewestForPlatform` prefer it over the `{version}/{file}` join ([official update feed](official-update-feed.md)); companion `UpdateOffers.SelectOffer` does client-side offer selection over a parsed manifest — **per platform** since plan [#132](https://github.com/idchrono/id-network/issues/132): the offer is the newest entry carrying a usable artifact for the client's platform (the `latest` marker plays no part; the strictly-newer rule is unchanged), so a release that skipped a platform no longer hides that platform's retained older artifact; and `UpdateOffers.VerifyOffer` is the client's [#210 trust gate](client-self-update.md#trust-model-one-origin-the-selected-sources-manifest) (strict announcement binding, then manifest signature vs the key the root resolves to — the profile pin, or the built-in release key for the official feed since #378 — else fail-closed).

## Signed manifests (#210)

The manifest is no longer self-attested over plain HTTP. The server mints a **per-deployment Ed25519 signing key** at first need — `UpdateSigningKeyStore.LoadOrMint(<data>/update-sign-key.json)`, mode **0600**, raw 32-byte seed JSON (`{"seed":"<64 hex>"}`):

- **Mint:** once, when downloads are enabled — server start with the switch on, a live enable through the Downloads card, or `publish-release` — no ceremony, no flags (#236: every enable mints the key only if **absent** and never touches an existing file; a live enable over a corrupt key file answers `500 cannot enable downloads: …`). The key lives in the **data dir, deliberately OUTSIDE the served `<dl-dir>`**, and startup logs its public half (`update-sign-key: <hex> …`).
- **Corrupt/invalid key file = hard error** (`InvalidDataException`) at load — never silently re-minted (a silent re-mint would strand every pinned client; fix the file or accept a deliberate rotation).
- **Publish signs:** `ReleasePublisher` (ctor `signingKeyPath`) signs every manifest it writes — the `signature` field covers the CANONICAL payload: the document with `signature` set to null, serialized compact camelCase (`ToJson`), UTF-8 (`UpdateSigning.CanonicalPayload`). Every publish/delete rewrite re-signs; `Delete` (rollback) re-signs too. `publish-release` runs as root and chowns the key file back to the unit's `User=` alongside `<dl-dir>`.
- **Distribution & rotation:** the public half travels to clients via the join config (`updateSignPublicHex`) and every `registered` (`UpdateSignPublicHex`) — clients pin it in their profile, so rotating = replace the key file + restart, and every client re-pins on its next registration until the next publish (documents signed with the old key are then refused — a documented fail-closed window; publish again to recover).
- **Keyless server:** with downloads off no key exists and manifests carry no `signature` (the field is omitted); the clients then have nothing to pin and unannounced roots fail closed (fail-closed rules: [client self-update](client-self-update.md#trust-model-one-origin-the-selected-sources-manifest)). A `ReleasePublisher` asked to publish with NO key wired throws before touching disk (keyless wiring is a programming error, not a legacy mode).

**`DownloadsCatalog.Load(dir)`** reads that manifest and cross-checks every listed version dir + artifact file against disk: entries whose dir or files are gone drop out (an entry with zero surviving artifacts disappears entirely), hostile names (separators, `.`/`..`) are skipped before any disk access. Missing/corrupt manifest → empty catalog; the constructor never throws. Latest rule: `manifest.latest` wins when that version survives the cross-check — even over a newer stamp on disk; otherwise fall back to the newest surviving stamp by name.

# Publishing & retention (through the server API, from the admin UI)

The **admin-UI publishing path** (plan release-upload-web-ui) publishes **in-process from the loopback admin UI**: the operator builds locally with `scripts/build.sh --release` and uploads the release folder in the Downloads card (the same folder `idnet-server publish-release` consumes; `publish-release --dl-dir DIR` is the local/CI variant). Three Bearer-gated write routes (`src/IdNet.Server/Web/DownloadsEndpoints.cs`) drive one ASP.NET-free kernel (`src/IdNet.Server/Web/ReleasePublisher.cs`, temp-dir testable like the catalog):

1. **Stage** — `PUT /api/downloads/artifact/{version}/{name}` streams one artifact body into `<dl-dir>/.staging-<version>/`, SHA-256 computed chunk-by-chunk on the fly (nothing buffered; the only cap is Kestrel's global 100 MB request-body limit in `WebServer.cs`). `version` must be a release stamp (`YYYY.MM.DD.HHMMSS`) passing the shape regex AND `DownloadsCatalog.IsSafeName`; `name` must be on the artifact whitelist (`ReleasePublisher.ArtifactNames`: `idnet-client-linux-x64 | idnet-client-linux-arm64 | idnet-client-mac | idnet-client-win.exe | idnet-client-android.apk | idnet-client-openwrt-arm64` plus spec #234's `idnet-server-linux-x64 | idnet-server-linux-arm64`, with the script's `platform_of` mapping ported verbatim and extended with the `server-*` and — spec #380 — the `openwrt-arm64` key; spec #388 renamed the android entry to `idnet-client-android.apk` under the unchanged `android` key — the old name is no longer accepted for new uploads; #387 removed the x64 OpenWrt name, so staging the old `idnet-client-openwrt-x64` is a 400 now) — anything else is rejected with `400` BEFORE any disk touch, so a hostile path never reaches `Path.Combine`.
2. **Publish** — `POST /api/downloads/publish {version, manifest?}` finalizes a staged release: when `manifest` carries the staged folder's own `manifest.json`, every staged artifact is cross-checked against it (both directions; a mismatch is `400`, staging cleaned); the staging dir then moves atomically into `<dl-dir>/<version>/` (staging lives INSIDE the dl dir, so `Directory.Move` never crosses a filesystem boundary), **per-platform retention** runs (plan [#132](https://github.com/idchrono/id-network/issues/132): newest→oldest over the version dirs, for every whitelisted artifact name only the copy inside the newest dir carrying it survives — a partial publish replaces only the platforms it carries, and dirs left without files are removed; the fresh version never loses its bytes), and the root `manifest.json` is rewritten `{latest: <published version>, versions: [new entry + retained older entries TRIMMED to the artifact files that survived on disk — an entry with zero survivors drops out]}`, newest-first, written atomically (temp + `File.Move(overwrite)`). Two rejections arrive as `409` BEFORE anything moves, staging dir and all surviving bytes preserved: a stamp older than the newest published (`version <stamp> is older than the newest published release <newest>`) and a publish whose staged artifacts are all byte-identical (SHA-256) to their platform's retained latest (`staged artifacts are identical to the published ones — nothing to publish`; retained latest = manifest ∩ disk, so a missing/corrupt manifest or a staged platform with no retained copy counts as a difference). Single-flight like `BackupService`: a concurrent second publish → `409`, re-publishing an already-published version → `409`. A failed publish leaves catalog, manifest and `<dl-dir>` byte-identical.
3. **Rollback** — `DELETE /api/downloads/{version}` drops the version dir and its manifest entry; `latest` is left for the catalog's newest-surviving fallback to re-announce (deleting the latest silently re-offers the next-newest — the UI confirm dialog says so). Unknown version → `404`; removing the ONLY published release → `409`. A version that exists **only** as an interrupted `.staging-<version>/` dir is deleted the same way (#236 — an aborted upload's bytes stop being 404-proof). A failing disk operation (recursive delete over a tree owned by another user, unwritable dl dir, manifest rewrite failure) surfaces as `500 {error}` carrying the OS reason via the kernel's typed `PublishStorageException` — never a bare 500.

**Staging leftovers (plan [#83](https://github.com/idchrono/id-network/issues/83), extended by
[#236](https://github.com/idchrono/id-network/issues/236)).** An upload is a single streamed
PUT, so a `.staging-*` dir nobody is streaming into can only be debris — its in-memory staged records died with the
process that made it. Three surfaces keep that invisible damage from accumulating: **`ReleasePublisher.EnumerateStaging(dl-dir)`** inventories every `.staging-*` dir with the
recursive sum of its bytes (suffix minus the prefix — a release stamp when the upload was for one, the raw suffix
otherwise; release stamps newest-first, raw suffixes after; never throws — an unreadable dir contributes its partial
sum, the numbers are a report, not an integrity claim), and `GET /api/downloads` answers it additively as
`staging: [{version, sizeBytes}]` — always present, `[]` when nothing is left, scanned statically so it works even
with no publisher wired. And the publisher **deletes `.staging-*` dirs whose last write is over 24 h old** — at
construction (server start) **and on an hourly sweep while it lives** (#236: a weakly-held timer; the whole sweep
stands down while a publish is in flight and never touches a staging dir this process still holds an integrity record
for, so it cannot race or eat a retryable upload) —
logging `pruned stale staging dir <name> (… bytes, last write …)` at Info — or a
Warn carrying the OS reason if a dir refuses to die; a dir touched within the window survives — an upload may still be
streaming into
it. Nothing outside the `.staging-` prefix is ever named. What a best-effort delete cannot remove — the >24 h prune's
victim as well as a retention-pass artifact tree owned by another user — is recorded in the publisher's
`Undeleted` list and surfaced additively on `GET /api/downloads` as **`undeleted: [paths]`** (#236) with a
`#dl-undeleted` warn line on the Downloads card ("could not delete: … — clean these paths up by hand"), never
silently. The tab renders the staging inventory as a dim
`#dl-staging` line — "staged uploads: `<version>` (`<size>`) … — kept for a publish in progress or its retry; abandoned
ones are listed on the temporary-files card below, and dirs older than a day are pruned automatically on restart" —
deliberately with **no delete button for unknown suffixes**: a live upload is indistinguishable from
debris at rest, so removal stays the server's job; a leftover whose name is a release stamp can be removed through
`DELETE /api/downloads/{version}` (contract:
[`GET /api/downloads`](../../server/web-api-contract.md#get-apidownloads--catalog-read)).

After every successful publish/delete the kernel fires its `onChanged` hook: `DownloadsState.Reload()` swaps the catalog snapshot (public endpoint + card + announcement see it immediately — no restart) and the holder's `Changed` event surfaces on `GET /api/events` as a `downloads` SSE record so an open card refetches (contract: [web-api-contract.md](../../server/web-api-contract.md)). The same event also drives the control-channel push: `PushUpdate` (`src/IdNet.Server/Program.cs`) broadcasts an `update-notify` frame to every live mesh member, so connected clients learn a new offer — or the delete-latest fallback — without waiting for their next re-registration ([client self-update](client-self-update.md#live-push-update-notify)). All three write routes answer `503` while downloads are off — the runtime only wires a `ReleasePublisher` while enabled (#236; a host without the runtime at all keeps the older `"publishing is not wired on this server"` answer).

**Publishing surfaces (spec #215):** (1) **`idnet-server publish-release <dir>`** is the product path: it feeds a
canonical release directory (produced by `scripts/build.sh --release`) through the same `ReleasePublisher` as the
admin UI — per-platform retention, merged `manifest.json`, `nothing changed` → exit 0, stale/duplicate stamps → exit 1
— then chowns `<dl-dir>` back to the unit's `User=`. The running server hot-reloads the catalog through the
`DownloadsState` watcher, so the release is announced without a restart. The old shell deploy's nothing-changed gate
lives in the command: an already-published version with identical bytes exits 0 before staging (the kernel's `Stage`
would refuse it), while a same-version with different bytes is the kernel's "already published" refusal. (2) **The
admin web UI's Downloads card** (loopback `PUT` + `POST publish`, cross-checked against the staged folder's own
manifest): a folder built by `scripts/build.sh` is uploaded through the card — useful from a machine that is not the
deploy machine. Both surfaces share one kernel, so the retention/manifest semantics cannot drift.

**Rollback & retention (plan #132):** across the whole dl root exactly **one latest artifact per platform** survives — the copy inside the newest version dir carrying it — so version dirs are whatever platforms no newer release replaced; an older release stays listed (trimmed to its surviving files) on the index page and served from its direct URL, and rolling back a platform means deleting the bad release so its retained predecessor becomes newest again. Retention runs ONLY at publish. The dl dir is the ONE canonical copy of the bytes: since
[#236](https://github.com/idchrono/id-network/issues/236) the `scripts/update-server.sh` wrapper deletes its staging
copies (the files it staged in the remote target dir, by name since #320 + the local `artifacts/release-<version>/`) right after a successful `publish-release`
(`--keep-stage` opts out). Remember clients never downgrade: only a stamp strictly newer than their own triggers an update offer — and since plan #132 each platform's clients resolve their offer independently, so a client whose platform a newer release skipped keeps being offered its own retained latest.

# Admin view

The loopback admin UI has a read/write **Downloads** card. `GET /api/downloads` (Bearer-gated like every `/api` route) answers `{ enabled, dir, versions:[{ version, latest, artifacts:[{ platform, file, sha256, size }] }], staging:[{ version, sizeBytes }], undeleted:[paths] }`, newest-first — read from the holder's CURRENT snapshot per request, so a publish appears without a refresh hack on the server side (`staging` — the interrupted-upload inventory above, rendered by the card as the `#dl-staging` line when non-empty; `undeleted` — #236's could-not-delete report, rendered as the `#dl-undeleted` warn line **in every state**, above the endpoint row, because cleanup debris exists whether or not the endpoint serves). The card leads (both states, #236) with the live **endpoint row**: an enable/disable switch (`#dl-enabled`) and the artifacts-dir input (`#dl-dir`) saved through `PUT /api/downloads/config` — off shows no publish surface until the switch opens the routes; when on, the card carries the upload block, the versions catalog and the **update source for clients** section (see [Public update source](#public-update-source)) — in plan #84's frequency-of-use order: upload first, catalog next, the set-once source last; the upload block
 (`static/app.js`): a `webkitdirectory` folder pick, stamp + whitelist review client-side (strays like `.stamped` or the un-renamed `idnet-server` are silently skipped; since spec #234 the canonical `idnet-server-linux-x64`/`-arm64` names are whitelisted client-side too — `ARTIFACT_NAMES` in `ui/src/utils.ts` stays in lockstep with `ReleasePublisher.ArtifactNames`; the #380 follow-up added the OpenWrt names in the same array order and #387 removed the x64 one from both lists in lockstep, so the card's client-side review admits `idnet-client-openwrt-arm64` like every other whitelisted name — an OpenWrt-only folder reviews, uploads and publishes as its own release — and skips the x64 name as a stray again), per-file `PUT` progress via `XMLHttpRequest.upload.onprogress` (fetch has none), the folder's `manifest.json` text sent along on the `POST publish` for the SERVER-side cross-check (no WebCrypto in the UI), and a per-version **delete** button. The `downloads` SSE event refetches an open card after any publish/delete.

The enabled card is ordered by frequency of use: **upload release** first, the versions catalog (table + `#dl-staging` line), and the set-once **update source for clients** last. A **public downloads link** row (#82, made the screen's single copyable render of the effective root by #114) used to lead the card; it was **removed by request** after #155 — the update-source section is the only surface, with no separate copy row — the on-but-empty catalog line accordingly reads "pick a staged release folder **above**" (plan [#103](https://github.com/idchrono/id-network/issues/103): that line names no dir — the intro states the artifacts dir once — and the update-source paragraph opens with the manifest fact instead of paraphrasing its own heading). Plan [#114](https://github.com/idchrono/id-network/issues/114) then made that row the enabled tab's **single copyable render** of the effective root (decision 3 of [#104](https://github.com/idchrono/id-network/issues/104)) — the update-source section's own *clients get:* line and its copy button are gone; the section is controls and hints only.

# Public update source

The root the server announces to clients as `BaseUrl` (`registered.Update` / `update-notify`) — and therefore the root every connected client auto-adds as its `server` update source ([client self-update](client-self-update.md#update-sources-plan-38)) — is the server's **public update source** (`src/IdNet.Server/Web/PublicDownloadsSource.cs`, plan #38). Since #236 its routes exist whenever the web host runs (Bearer-gated admin; 503 while downloads are off). Effective value, re-read per registration:

1. the deploy-time pin `--public-url URL` / env `IDNET_PUBLIC_URL` (flag wins; blank env = unset; a malformed value or a loopback host fails startup with exit 2 + usage; given with downloads off → one Warn, ignored; renamed from `--public-downloads-url` by #236);
2. else the value saved from the admin UI, stored normalized in `<data>/settings.json` under the key `publicDownloadsUrl` (a hand-edited invalid or loopback value reads as unset);
3. else the **mesh root** `http://{overlayIp}:{web}/downloads/` (`WebServer.MeshUrl` + `/downloads/`) while the web host's mesh listener is bound — reachable only by clients that are connected;
4. else nothing: no `Update` field is sent while the embedded server node is not up.

Pin and stored value follow the client's URL rule (absolute `http`/`https`, no user info/query/fragment, lower-cased scheme + authority, trailing `/`) plus one server-only rule: a **loopback host** (`localhost`, `127.0.0.0/8`, `::1`) is refused — "use this page's address" over an `ssh -L` tunnel would otherwise announce `http://localhost:8787/downloads/` to every client. The mesh root is not normalized. Saving or clearing the stored value, and every mesh listener bind / rebind to a new endpoint / stop (`WebServer.MeshListenerChanged` → `PublicDownloadsSource.MeshRootChanged`; not during shutdown), pushes `update-notify` with the new `BaseUrl` to every live member (`PublicDownloadsSource.Changed` → `PushUpdate`), so connected clients move their server entry in place and check the new root at once. A change of the server's public address no longer re-announces anything. Typical value: `https://<domain>/downloads/` behind Nginx Proxy Manager — the standard proxy host already forwards `/downloads/` to the web port, so a root taken from the admin page's own origin serves by construction. **Off-mesh updates need such a public source**: with only the mesh root, clients find updates only while connected (since spec #378 a client that never heard of a server checks the built-in official update feed instead — [official update feed](official-update-feed.md); this sentence is about the SERVER's source only).

Admin surface: `GET /api/downloads/source` → `{ publicUrl?, effectiveBaseUrl?, pinned }` and `PUT /api/downloads/source { "publicUrl": string | null }` (null/blank clears; 400 for a malformed URL or one naming a loopback host; 409 while pinned; 503 with downloads off — [web-api-contract](../../server/web-api-contract.md#get--put-apidownloadssource--public-update-source)). The Downloads card's **update source for clients** section (`UpdateSourceSection` in `DownloadsPage.tsx`, endpoint-on branch only) opens with the manifest explanation, then the URL field seeded from the stored value, **use this page's address** (fills `${location.origin}/downloads/`), save and clear; while pinned the field shows no value at all (disabled, placeholder in place) under a note naming `--public-url` / `IDNET_PUBLIC_URL` (plus the ignored stored value) — the hint and the disabled controls carry the state; 400/409 errors appear inline. The admin-SPA demo backend (`npm run dev:demo`) answers `GET /api/downloads/source` from fixtures — the announced mesh root by default, the pinned variant with `IDNET_UI_DEMO_PINNED=1` ([server](../../server/server.md)). Its hints carry **one line per meaning** (#84): while nothing is set and the mesh default itself is cleartext — which it is, `http://<overlayIp>:<web>/downloads/` — a single warn line (`#dl-source-http-warning`) states both halves, "nothing set: the default is this server's mesh address on the web port, reachable only by clients that are already connected — and over plain http the manifest and the artifacts travel unencrypted, so clients could install binaries an attacker swapped on the way; set a public https address."; a typed or pinned `http://` value warns on its own ("plain http: … prefer an https address."), and the dim `#dl-source-default` mesh-default hint shows only when that default is *not* cleartext — the two never stack. The startup banner prints `updates    : announcing v… from <root>  (pinned by --public-url | set in the web ui | mesh address)`, or `updates    : v… ready, announced once the server node is up …` while there is no root yet; above it `downloads : http://127.0.0.1:<web>/downloads/   dir: …`.
