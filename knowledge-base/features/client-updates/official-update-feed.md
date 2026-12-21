---
type: Component
title: Official client update feed (GitHub Releases)
description: 'Since spec #378 a release is built and published by GitHub Actions: pushing a version tag builds every release platform in one pass and publishes a GitHub Release whose signed manifest.json is the OFFICIAL CLIENT UPDATE FEED. UpdateFeeds holds the three built-in facts — the feed root, the release-signing public key and the PinFor rule that feeds the #210 trust gate (the official feed verifies against the built-in release key, every other root against the profile pin, fail-closed unchanged). Clients with no announced source fall back to the feed (desktop + Android, behind the one-time feedEpoch migration); the manifest carries the additive DownloadArtifact.Url (absolute releases/download URLs, join fallback kept); tools/IdNet.ReleaseManifest signs the document in CI with the IDNET_RELEASE_SIGN_KEY secret. Since spec #386 the manifest also carries the OpenWrt arm64 client and the Linux x64 server (#394 retired the openwrt-x64 row — OpenWrt is arm64-only), and the static GitHub Release install scripts under install/ + INSTALL.md read releases/latest/download/manifest.json to install or update every platform. The server backend and routes are untouched — its /downloads/ surface stays legacy, while the public /downloads/ page UI changed to a release catalog only in #386 — and server updates stay operator-run.'
tags: [client, updates, releases, ci, github-actions, security]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-12-22T01:45:00+05:00 }
sources:
  - id: spec-394
    resource: https://github.com/idchrono/id-network/issues/394
    title: 'Retire the stale OpenWrt x64 surface — manifest-tool row, static install script, docs'
  - id: spec-388
    resource: https://github.com/idchrono/id-network/issues/388
    title: 'Rename the Android APK artifact to idnet-client-android.apk — the CI tool canonical table maps the new name to the unchanged android key; already-published releases are honoured as published'
  - id: spec-386
    resource: https://github.com/idchrono/id-network/issues/386
    title: 'Install by scripts from GitHub Releases: INSTALL.md and static bootstrap scripts, retire the /downloads page install block'
  - id: spec-378
    resource: https://github.com/idchrono/id-network/issues/378
    title: 'Releases via GitHub Actions: the official client update feed moves to GitHub Releases, verified by a built-in project release key'
  - id: update-feeds
    resource: src/IdNet.Core/Updates/UpdateFeeds.cs
    title: The built-in official feed — OfficialRoot + OfficialReleasePublicKeyHex + IsOfficial (the announcement binding's shared canonicalization) + PinFor (the ONE pin wrap both platforms apply before UpdateOffers.VerifyOffer) + the ReleasePublicKeyHexOverride test seam
  - id: manifest-url
    resource: src/IdNet.Core/Updates/UpdateManifest.cs
    title: DownloadArtifact.Url (the additive absolute artifact URL) + the ONE ArtifactUrl precedence rule shared by UpdateOffers.SelectOffer / NewestForPlatform + CanonicalRoot made internal so "is this root the official feed?" never drifts from the announcement binding
  - id: release-tool
    resource: tools/IdNet.ReleaseManifest/Program.cs
    title: The build-side manifest generator/signer — the canonical release artifact table (four desktop/Android clients + the OpenWrt arm64 client + server-linux-x64 since spec #386; #394 retired the openwrt-x64 row), sha256 + size of the released bytes, releases/download/<tag>/<file> URLs, UpdateSigning.Sign over the canonical payload, the IDNET_RELEASE_SIGN_KEY / --key-file seed
  - id: github-install-scripts
    resource: install/
    title: Static GitHub Release install bootstraps (spec #386) — install.sh (Linux x64/arm64 + macOS arm64), install.ps1 (Windows x64), install-server.sh (Linux server), install-openwrt.sh (OpenWrt arm64 — an x86_64 router is refused explicitly since #394): read releases/latest/download/manifest.json, select the platform entry, SHA-256 verify, hand over to install-service "$@"
  - id: install-doc
    resource: INSTALL.md
    title: The root install page (spec #386) — five copyable GitHub commands pinned to raw.githubusercontent.com/idchrono/id-network/master/install/, flag pass-through examples, re-run-updates rule, Android APK link, stable-only note
  - id: github-install-tests
    resource: tests/IdNet.Tests/GithubInstallTests.cs
    title: Docs-contract + static script assertions (README/INSTALL.md commands, raw paths exist, manifest URL equals UpdateFeeds.OfficialRoot + manifest.json, no {{…}} placeholders, install-service logic) plus scripts/tests/github-install.test.sh and .ps1 runtime harnesses
  - id: release-workflow
    resource: .github/workflows/release.yml
    title: The tag-triggered release workflow — the tag-shape guard (no 'v' prefix), the master→stable / develop→dev (prerelease) channel guard (the tagged commit must lie on one branch's first-parent chain), the dotnet + vitest + scripts/tests harness gates (SDK from global.json, Node 24), ONE build.sh --release pass, the manifest signing, gh release create release/* (dotfiles stay out; stable adds --latest, a dev tag --prerelease --latest=false)
  - id: issue-210
    resource: https://github.com/idchrono/id-network/issues/210
    title: 'Client updates: signed downloads manifest — offer/hash must be vouched, not self-attested (strict announcement binding + pinned-key signature, desktop and Android)'
  - id: plan-single-update-source
    resource: https://github.com/idchrono/id-network/issues/53
    title: "Single read-only update source: the connected server's announcement replaces the per-client source list (desktop + Android)"
---

# Purpose

Before spec [#378](https://github.com/idchrono/id-network/issues/378) a release was built on the operator's machine
(`scripts/build.sh --release`) and uploaded to the server (`scripts/update-server.sh` → `install-service` +
`publish-release`), and clients updated from the server's announced `/downloads/` root — a client that never connected
to a server had no source and checked nothing. This specification moves release building and publishing to GitHub
Actions: **pushing a version tag builds the release platforms and publishes a GitHub Release whose signed
`manifest.json` becomes the official client update feed.** Clients gain a built-in official feed root plus the
project's release-signing public key; `UpdateOffers.VerifyOffer` verifies the feed's manifest against that built-in
key, preserving the [#210](https://github.com/idchrono/id-network/issues/210) fail-closed trust gate. The server's
backend and routes are not touched — its `/downloads/` surface stays legacy
([downloads endpoint](downloads-endpoint.md)); since spec #386 the public `/downloads/` page UI is a release catalog only
and the install commands live in `INSTALL.md`. Server updates remain operator-run from the release assets (or the
`install-server.sh` one-liner in `INSTALL.md`, spec #386).

# The built-in facts (`UpdateFeeds`)

`src/IdNet.Core/Updates/UpdateFeeds.cs` — the single new product type; the ONE place that holds the three facts every
caller needs:

- **`OfficialRoot`** — `https://github.com/idchrono/id-network/releases/latest/download/`: GitHub serves the latest
  ORDINARY (stable) release's `manifest.json` asset there (302 → CDN; the clients' default handlers follow the
  redirect). `releases/latest` skips prereleases, and the release workflow marks a `develop`-tagged release as a
  prerelease — so the official feed only ever points at `master`-tagged **stable** builds (a `develop` tag publishes a
  dev release that stays out of the feed).
- **`OfficialReleasePublicKeyHex`** — the public half of the project's release-signing key (minted once; the private
  half lives only in the CI secret `IDNET_RELEASE_SIGN_KEY` + an offline backup). Every official-feed manifest is
  signed with the matching seed in CI (`tools/IdNet.ReleaseManifest`), and this is the key that verifies it when no
  server announcement vouches for the feed. Only the public half is ever committed.
- **`PinFor(root, pinnedKeyHex)`** — the verifying key for a manifest fetched at `root`: the official feed → the
  built-in release key; everything else → the profile's pinned deployment key (the #210 layer-2 pin, unchanged). This
  is the ONE wrap both platforms apply before `UpdateOffers.VerifyOffer` — the #210 gate layers themselves are
  untouched. `UpdateOffers.CanonicalRoot` was made internal so this rule shares ONE canonicalization with the
  announcement binding ("is this root the official feed?" can never drift from what an announcement compares —
  `IsOfficial` recognizes the root after scheme/host case, default port and trailing-slash canonicalization, so a root
  spelled differently is still the official feed; the manifest URL itself is a path ON the root, not the root).
- **`ReleasePublicKeyHexOverride`** — the house-style test seam: null in production; the suite cannot sign with the
  real release seed (never committed), so it swaps in the shared test key pair and signs the official-feed manifests
  with it.

# Client wiring (source fallback + the pin wrap)

Every check reads `UpdateSettings.Source ?? UpdateFeeds.OfficialRoot` — the announced source when one stands, the
built-in official feed when no server ever announced one (a fresh install, or the pre-feed migration dropped one):

- **Desktop.** `DesktopApp` wires `Updates.SourceProvider = () => UpdateSettings.Source ?? UpdateFeeds.OfficialRoot`,
  and `UpdateService.CheckAsync` passes `UpdateFeeds.PinFor(manifestBase, PinnedKeyProvider?.Invoke())` as the
  gate's verifying key. The constructor gained the `offMeshChecker` test seam (assigned BEFORE the trigger task starts,
  same discipline as `manifestFetcher`, so the start-of-life check already runs the host's checker).
- **Android.** `AppHost` wires `OffMeshChecker = () => UpdateFlow.CheckAsync(app.UpdateSettings.Source ??
  UpdateFeeds.OfficialRoot, app.Updates.LastAnnouncement, <the active profile's pinned key>)`, and `UpdateFlow`
  applies the same `PinFor` wrap before `ApkUpdate.VerifyOffer`. `ApkUpdate` itself is unchanged — it delegates to the
  shared `UpdateOffers`.

A client whose source came from a server announcement keeps the old behaviour exactly: join-shaped offer URLs (the
manifest carries no `Url`), strict announcement binding and the deploy-key signature gate. The official-feed manifest
fetches `{OfficialRoot}manifest.json`; the offer's download URL is the artifact's own `Url` (below), so the download
lands on GitHub's `releases/download/<tag>/<file>` endpoint, sha256-verified like any other.

# The one-time feed-epoch migration (`UpdateSettings.FeedEpoch`)

`update-settings.json`'s shape gained the additive `feedEpoch` marker (`{ "autoUpdate": bool, "source": url |
(omitted), "feedEpoch": 1 }`): a file a PRE-FEED build wrote carries a `source` with NO epoch (or one `< 1`), so
loading DROPS the announced source ONCE — the first check falls back to the built-in official feed — and stamps
`FeedEpoch = 1` immediately (persisted on the spot, observable on disk without waiting for any save). The next server
announcement re-sets the source through the existing `SetSource`. No `SourceChanged` fires: nothing re-selected the
source, the migration did (the trigger loop reads `SourceProvider` afresh on its next check). Every save stamps the
epoch; the unknown-keys-ignored convention keeps the key additive. Details:
[client self-update → Update sources](client-self-update.md#update-sources-plan-38).

# The wire field (`DownloadArtifact.Url`)

`DownloadArtifact` gained ONE additive field — `Url`, the absolute artifact URL the release publishes (GitHub serves
`releases/download/<tag>/<file>`, not a joinable tree):

- `null`/blank → the canonical payload bytes are UNCHANGED (existing signing goldens pass untouched) and clients join
  `{root}/{version}/{file}` as before — a new client reading an old server manifest offers correctly through the join
  fallback; old clients ignore the unknown field.
- Non-blank → it wins, trimmed but never rewritten. ONE precedence rule (`UpdateOffers.ArtifactUrl`, private) is
  shared by `SelectOffer` AND `NewestForPlatform`, so the diagnostic pick can never name a different URL than the
  offer.
- On the wire (`ToJson` / the canonical payload) `"url"` rides AFTER `"size"` (record declaration order) and is
  omitted when null — golden-pinned in `UpdateSigningTests` and `ReleaseManifestToolTests`. The URL rides INSIDE the
  signed content — a swapped URL fails verification like any other byte flip.
- The server's `ReleasePublisher` never writes `Url` (the server backend is untouched); only the official-feed manifests
  carry it.

# The CI signer (`tools/IdNet.ReleaseManifest`)

A build-side console tool (references `IdNet.Core`; NOT shipped, and the server's `ReleasePublisher.ArtifactNames` is
deliberately not referenced): walks a `scripts/build.sh --release` output directory, hashes every canonical RELEASE
artifact it finds and writes the signed `manifest.json` the GitHub Release carries.

- **The canonical release artifact table (`CanonicalReleaseArtifacts`) lives in the tool** — the four desktop/Android
  clients of spec #378: `idnet-client-linux-x64` → `linux-x64`, `idnet-client-mac` → `osx-arm64`,
  `idnet-client-win.exe` → `win-x64`, `idnet-client-android.apk` → `android` (renamed from `idnet-android.apk` by
  [#388](https://github.com/idchrono/id-network/issues/388) — the platform key stays `android`), plus spec
  [#386](https://github.com/idchrono/id-network/issues/386)'s additions: `idnet-client-openwrt-arm64` →
  `openwrt-arm64` and `idnet-server-linux-x64` → `server-linux-x64` — six rows now: [#394](https://github.com/idchrono/id-network/issues/394)
  retired the table's `openwrt-x64` row (no release since #387 carries the artifact, so the row was skipped with a
  warning on every #387-on release; the skip-with-warning loop stays for genuinely missing canonical platforms, and
  a complete #387-on directory is warning-free). linux-arm64 and server-linux-arm64 are out of the release by
  decision — a returning platform is a row here + a CI pass, nothing else. The additions are additive platform keys
  (old clients ignore unknown keys; the signing format is unchanged), and the OpenWrt client resolves its offers
  from the official feed under `openwrt-arm64`. The #388 rename is hard on
  this side too: a release directory still carrying the old file name skips the platform with the missing-name
  warning below, while ALREADY-PUBLISHED GitHub Releases keep their old asset and their signed manifest names it —
  clients honour those manifests as published (`Url`/`file`), so pre-rename releases keep offering and installing.
- **CLI:** `--dir <artifactDir> --version <tag> [--repo-base <url>] [--out <manifestPath>] [--key-file <path>]`. The
  signing seed comes from `--key-file` (a file whose trimmed content is the 64-hex seed) or, when that is not given,
  from the `IDNET_RELEASE_SIGN_KEY` env var (CI's secret); a wrong length or malformed hex is a hard error — signing
  with the wrong key would make every client reject the feed. Exit 0 on success, 1 with a stderr message on any
  failure.
- **What it writes:** one version entry (the release itself) carrying every canonical release artifact found — sha256 +
  size of the bytes ON DISK, and `Url = {repoBase}/releases/download/{version}/{file}` (`DefaultRepoBase` =
  `https://github.com/idchrono/id-network` when `--repo-base` is not given) — signed via `UpdateSigning.Sign` over the
  canonical payload, written as compact JSON (the repo's manifest convention) atomically (temp + move). A canonical
  name missing from the directory is skipped with a warning (the release simply does not carry that platform); an
  empty result is a hard error — there is nothing to publish (since #386 a server-only directory is a valid manifest,
  an unknown-artifacts-only directory is the hard error). `ReleaseManifestToolTests` pins the canonical bytes (six
  artifacts in the golden — #394 retired the openwrt-x64 row) and the signature verification (`InternalsVisibleTo IdNet.Tests`).

# The release workflow (`.github/workflows/release.yml`)

Trigger: `push: tags: ['[0-9]*']` with a guard that the tag matches `^\d{4}\.\d{2}\.\d{2}\.\d{4}$` — the tag IS the
version stamp, NO `v` prefix (clients compare stamps ordinally via `AppVersion.Compare`, and GitHub serves the assets
at `releases/download/<tag>/<file>`). **Channel guard:** the tagged commit must lie on `origin/master`'s first-parent
chain → a **stable** release, or on `origin/develop`'s → a **dev** prerelease (`git rev-list --first-parent`); any
other commit stops the run without publishing. First-parent, not ancestry: the `develop` → `master` release PR makes
every `develop` commit an ancestor of `master`, so `merge-base --is-ancestor` published a `develop` tag as stable. `ubuntu-latest` (every platform cross-compiles from Linux via
`scripts/build.sh`; no macOS/Windows runners needed), `permissions: contents: write`, a 60-minute job ceiling. Steps:
checkout (full history) + tag-shape guard → channel guard → setup-dotnet from the root `global.json` (the 10.0 SDK the
repository is developed on — before the pin the runner's preinstalled 11.x SDK built the release) +
`dotnet workload install android` → `dotnet test tests/IdNet.Tests -c Release` (the release gate; `TMPDIR` is pinned to
the runner-owned temp dir so the profile-store tests' 0700 chmod never lands on the root-owned `/tmp`) → setup-node 24 +
`npm ci` + the two vitest suites → `scripts/tests/run-all.sh` (the hermetic script harnesses, among them the install
bootstraps this feed serves) → ONE `./scripts/build.sh --release --version "$TAG" --android --out release` pass (RID
auto-detects linux-x64; macOS/Windows/Android ride the same pass; `--android` makes the APK mandatory) → the manifest
tool signs with `IDNET_RELEASE_SIGN_KEY` → `gh release create "$TAG" --latest release/*` (a **dev** tag gets `--prerelease --latest=false` instead).
Release assets: the 6 canonical artifacts — the 4 desktop/Android clients, the OpenWrt arm64 client and
`idnet-server-linux-x64` — (+ the original `idnet-server`) + `manifest.json`; `release/*` leaves dotfiles out, because
GitHub renames an asset whose name starts with a dot (`.release-stamp` used to land as `default.release-stamp`). A red
run publishes nothing (the publish is the last step): re-run the workflow on the same tag. **Server updates stay
operator-run** — the workflow does not deploy to the VPS; the one-command update is `install/install-server.sh` in
`INSTALL.md` ([deploy and run](../../guides/deploy-run.md#release-via-github-actions-the-official-client-update-feed-spec-378)).

Pull requests (and every push to `develop`) are verified by a separate `.github/workflows/ci.yml`: the same dotnet,
vitest and script-harness gates (plus the `install.ps1` harness on a Windows runner) and ONE
`build.sh --release --android` pass over every platform, but **NO manifest signing and NO release publishing** — a
release is cut only by this workflow's tag.

Prerequisite: the repository must be **public** — private-repo release assets are not downloadable without a token.
That flip is an operator action outside this implementation.

# Key lifecycle

The release key is minted ONCE (operator): generate a 32-byte Ed25519 seed, `UpdateSigning.PublicHex(seed)` → paste
the public half into `UpdateFeeds.OfficialReleasePublicKeyHex`; the seed goes into the GitHub secret
`IDNET_RELEASE_SIGN_KEY` plus an offline backup. Only the public half ever enters the repository.

- **Compromise:** a compromised release key means fleet-wide malicious updates — but note a compromised GitHub account
  breaks hosting anyway (and can exfiltrate the secret through an edited workflow), so the key's real value is feed
  portability and keeping the #210 invariant, not protection against account takeover.
- **Rotation:** the manifest carries a single `signature` field; a clean rotation needs a future build that follows a
  `nextKey` carrier. Decision: a long-lived key; rotation only through a multi-step migration (ship the `nextKey`-aware
  build first, rotate after adoption).

# GitHub install scripts (spec #386)

The official feed's signed manifest is also the source of the script install surface: the root
[`INSTALL.md`](../../../INSTALL.md) carries five copyable one-line commands pinned to
`https://raw.githubusercontent.com/idchrono/id-network/master/install/…`, backed by the self-contained static
bootstraps under `install/` — `install.sh` (Linux x64/arm64 + macOS Apple Silicon), `install.ps1` (Windows x64,
elevated PowerShell), `install-server.sh` (Linux server) and `install-openwrt.sh` (OpenWrt arm64, root shell — an
x86_64 router is refused explicitly since #394).
Each script reads `https://github.com/idchrono/id-network/releases/latest/download/manifest.json` — exactly
`UpdateFeeds.OfficialRoot + "manifest.json"` — selects the latest version entry's artifact for its platform (the
manifest table now carries the OpenWrt and server platform keys, above), refuses non-https URLs, verifies the
artifact's SHA-256 and hands over to the binary's own `install-service "$@"` (`$env:IDNET_JOIN` / `--dry-run` on
Windows; OpenWrt's host checks run before any download or host mutation). Re-running a command updates the install
in place; because the URL is `releases/latest`, the scripts only see stable (`master`) releases and fail closed with a
clear no-artifact message on platforms the official release does not carry (linux-arm64, server-linux-arm64).
The tests are `GithubInstallTests` (docs contract + static script assertions), `scripts/tests/github-install.test.sh`
(fake-`PATH` runtime harness for the three POSIX scripts, with the `IDNET_INSTALL_TEST_ROOT` fixture seam) and
`scripts/tests/github-install.test.ps1` (PowerShell 7 harness) — CI runs both (`script-tests` through
`scripts/tests/run-all.sh`, `script-tests-windows` on a Windows runner), the release gate the POSIX one. Full contract:
[install and update](install-service.md#github-release-install-scripts-and-installmd-spec-386).

# What stays legacy

- **The server backend and routes are untouched** — `PublicDownloadsSource`, `DownloadsState`, `ReleasePublisher`,
  `/api/downloads*` and the legacy `GET /downloads/install*.sh` routes keep their exact behaviour
  ([downloads endpoint](downloads-endpoint.md), [install and update](install-service.md)). The only `src/IdNet.Server`
  changes in spec #386 are on the public `/downloads/` page UI: its install block was removed (`downloads.tsx`, its
  vitest test, the Storybook composite and the regenerated `downloads.html` bundle) so the page is a release catalog
  only, and the install commands live in `INSTALL.md`.
- **Server updates remain operator-run** — from the release's `idnet-server-linux-x64` asset, the `install-server.sh`
  one-liner in `INSTALL.md`, or the existing `scripts/update-server.sh` flow — the workflow never deploys to the VPS.
- **Announced sources keep their exact behaviour** — strict announcement binding + the deploy-key signature gate; the
  existing announcement/join tests stay green without edits.
- **Forks:** the built-in constant points at the `idchrono/id-network` repository — users of a fork who never connect
  their own server receive the official updates; a fork edits the constant.

# Limits & notes

- **linux-arm64 is out of the release** (by decision; `server-linux-arm64` too): such a machine checking the official
  feed finds no artifact for its platform key → silently up-to-date with the recorded
  [#301](https://github.com/idchrono/id-network/issues/301) `no-artifact` outcome ("no client build is published for
  this machine's platform"). Returning the platform is one CI pass + a manifest entry (+ a row in the tool's table),
  with no client or wire change; the GitHub install scripts fail closed with a no-artifact message on such hosts.
- **Self-contained per-release manifest** (no rolling merge across releases, deferred): a release that skips a
  platform leaves that platform's users without an offer until the next release.
- **Trust anchor of the static scripts is GitHub over HTTPS:** the POSIX/PowerShell scripts verify the artifact's
  SHA-256 from the manifest but cannot feasibly verify the manifest's Ed25519 signature in portable shell; the same
  GitHub trust boundary already covers the raw script itself and release hosting. The scripts are pinned to the
  `master` branch (stable, matching `releases/latest`) — their raw URLs resolve once the scripts land on `master`;
  every refusal names the releases page (`https://github.com/idchrono/id-network/releases/latest`).
- **Reversibility:** removing `UpdateFeeds` + the URL precedence returns to server-only updates; the `feedEpoch`
  marker is harmless.