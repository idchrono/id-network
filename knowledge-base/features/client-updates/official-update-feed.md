---
type: Component
title: Official update feed (GitHub Releases)
description: 'A release is built and published by GitHub Actions: pushing a version tag builds every release platform in one pass and publishes a GitHub Release whose signed manifest.json is the OFFICIAL UPDATE FEED — the ONLY update source: every client check and the server''s own self-update check fetch it and verify it against the built-in release key (UpdateFeeds.OfficialRoot + ReleasePublicKeyHex, the signature rule fail-closed; no announcement, no per-server key). This page also holds the manifest shape and the signature format (moved here from the retired downloads-endpoint page). The manifest carries absolute releases/download URLs (DownloadArtifact.Url); tools/IdNet.ReleaseManifest signs it in CI with the IDNET_RELEASE_SIGN_KEY secret; it lists the desktop/Android clients, the OpenWrt arm64 client and the Linux x64 server, and the static GitHub install scripts under install/ + INSTALL.md read it. The repository must stay public.'
tags: [client, server, updates, releases, ci, github-actions, security]
status: stable
generated: { by: agent/128-qwen4-35b-a3b, at: 2026-12-31T04:53:00+05:00 }
---

# Purpose

Release building and publishing runs on GitHub Actions: **pushing a version tag builds the release platforms and publishes a GitHub
Release whose signed `manifest.json` is the official update feed.** The official feed is the
**only update source** — one release path and one trust anchor:

- every desktop, Android and OpenWrt client checks `UpdateFeeds.OfficialRoot` unconditionally and verifies the
  manifest against the built-in release key ([client self-update](client-self-update.md));
- the server checks the same feed for its own artifact `server-linux-x64` and installs it from the admin web UI
  ([server self-update](../server-web-ui/server-self-update.md));
- the static install scripts in `install/` + [`INSTALL.md`](../../../INSTALL.md) install and re-install every platform
  from it.

The server hosts no client downloads, announces nothing about updates and has no signing key any more.

# The built-in facts (`UpdateFeeds`)

`src/IdNet.Core/Updates/UpdateFeeds.cs` holds the two facts every caller needs:

- **`OfficialRoot`** — `https://github.com/idchrono/id-network/releases/latest/download/`: GitHub serves the latest
  ORDINARY (stable) release's `manifest.json` asset there (302 → CDN; the default handlers follow the redirect).
  `releases/latest` skips prereleases, and the release workflow cuts releases only from `master` (a tag on `develop`
  or any other commit is refused without publishing) — so the official feed only ever points at **stable** builds.
- **`OfficialReleasePublicKeyHex`** — the public half of the project's release-signing key (minted once; the private
  half lives only in the CI secret `IDNET_RELEASE_SIGN_KEY` + an offline backup). Every official-feed manifest is
  signed with the matching seed in CI (`tools/IdNet.ReleaseManifest`).
- **`ReleasePublicKeyHex`** — the key every update manifest verifies against: `ReleasePublicKeyHexOverride ??
  OfficialReleasePublicKeyHex`. It replaces the older `PinFor(root, pinnedKeyHex)`, which resolved the release
  key for the official feed and the profile's pinned per-server key for every other root — there is no other root
  and no pin any more.
- **`ReleasePublicKeyHexOverride`** — the release-key hook: null in production; the suite cannot sign with the real
  release seed (never committed), so official-feed manifests are signed with the shared test key pair.
- **The test seam — `UpdateTestSupport`** (`src/IdNet.Core/Updates/UpdateTestSupport.cs`): the narrow PUBLIC,
  guarded entry — the only path tests have to the two internal hooks, `ReleasePublicKeyHexOverride` above and
  `UpdateHttp.FetchGuard`. `UseTestReleaseKey(publicKeyHex)` swaps the verifying key; `RefuseOfficialFeed(reason)`
  answers every fetch of the official-feed root with the refusal instead of touching the network. The suite's module
  initializer (`tests/Testing/TestReleaseKeyInit.cs`, linked into every test project that builds an app) installs
  both for every app it builds, keeping the suite off the real feed. Every entry refuses a caller outside a
  `*.Tests` assembly — a product assembly wiring it in fails loudly instead of silently overriding the feed's trust
  anchor — so the seam cannot become a runtime hole; a feed a test WANTS to serve rides the existing public seams
  (`UpdateHttp.FetchManifestAsync`'s `handler` parameter or the caller's manifest-fetcher seam), never this class.
  Because the seam is public, no test project needs an internals grant for the feed.
- `IsOfficial(root)` (internal) recognizes the root after the shared `UpdateOffers.CanonicalRoot` canonicalization
  (scheme/host case, default port, trailing slash).

# Who reads the feed

- **Desktop / OpenWrt.** `UpdateService.SourceProvider` is `() => UpdateFeeds.OfficialRoot` (only tests move it), and
  `UpdateService.CheckAsync` calls `UpdateOffers.VerifyOffer(…, announcement: null, UpdateFeeds.ReleasePublicKeyHex)`.
- **Android.** `AppHost` wires `DesktopApp.OffMeshChecker = () => UpdateFlow.CheckAsync(UpdateFeeds.OfficialRoot)`, and
  `UpdateFlow` runs `ApkUpdate.VerifyOffer(…, announcement: null, UpdateFeeds.ReleasePublicKeyHex)`.
- **Server.** `ServerUpdateService.CheckAsync` fetches the same root and verifies the same way for the platform key
  `server-linux-x64` (`server-linux-arm64` on an arm64 host, which the release does not carry).
- **Install scripts.** `install/install*.sh|ps1` read `OfficialRoot + "manifest.json"` (below).

The manifest is fetched through the shared bounded GET `UpdateHttp.FetchManifestAsync` (15 s, 2 MiB cap) and offers
download through `UpdateHttp.DownloadVerifiedAsync` (streamed, SHA-256 verified against the manifest) — both in
`IdNet.Core`, so the clients and the server share one implementation. The offer's download URL is the
artifact's own `Url`, so downloads land on GitHub's `releases/download/<tag>/<file>`.

# Manifest shape

The wire records live in `src/IdNet.Core/Updates/UpdateManifest.cs` (`DownloadsManifest` / `DownloadVersionEntry` /
`DownloadArtifact`; camelCase, nulls omitted — the repo's JSON convention):

```jsonc
{ "latest": "2027.01.15.1200",                       // optional; offer selection ignores it (per-platform rule below)
  "versions": [ { "version": "2027.01.15.1200",
                  "artifacts": [ { "platform": "linux-x64", "file": "idnet-client-linux-x64",
                                   "sha256": "<lowercase hex>", "size": 123,
                                   "url": "https://github.com/idchrono/id-network/releases/download/2027.01.15.1200/idnet-client-linux-x64" } ] } ],
  "signature": "<lowercase hex Ed25519>" }
```

- **Platform keys:** clients `linux-x64 | linux-arm64 | osx-arm64 | win-x64 | android | openwrt-arm64`, server
  `server-linux-x64 | server-linux-arm64`. The client and server key families are disjoint: a client resolves its
  offer strictly under its own key, so a release carrying the server artifact changes nothing for clients. The
  current release carries `linux-x64`, `osx-arm64`, `win-x64`, `android`, `openwrt-arm64` and `server-linux-x64`.
- **`sha256`** — lowercase hex of the artifact bytes; every download is verified against it. **`size`** — the declared
  bytes (a download stops beyond `size` + 1 MiB; 0 =
  unknown, no cap).
- **`url`** — the absolute artifact URL. GitHub serves `releases/download/<tag>/<file>`, not a joinable
  tree, so the official manifests always carry it. One precedence rule (`UpdateOffers.ArtifactUrl`, private) is shared
  by `SelectOffer` and `NewestForPlatform`: a non-blank `url` wins (trimmed, never rewritten); null/blank falls back to
  the join `{root}/{version}/{file}`. On the wire `url` rides after `size` and is omitted when null, so a document
  without URLs has unchanged canonical bytes. The URL is inside the signed content.
- **Offer selection** (`UpdateOffers.SelectOffer`) is **per platform**: the newest entry carrying a usable artifact for the
  caller's key, strictly newer than the running build (`AppVersion.Compare`); the `latest` marker plays no part.
  `NewestForPlatform` is the same pick without the version gate — the `not-newer` diagnostic, never a download source.

# The signature

`manifest.json` is never self-attested. Its `signature` field is a lowercase hex Ed25519 signature over the document's
**canonical payload** (`UpdateSigning.CanonicalPayload`): the manifest with `signature` set to null, serialized as
compact camelCase JSON (`ToJson`), UTF-8. `UpdateSigning.Sign` / `TryVerify` are the only surface; a golden test pins
the payload bytes so signer and verifier cannot drift.

The gate is `UpdateOffers.VerifyOffer` (desktop, OpenWrt, Android and the server alike). Every caller
passes **no announcement** and `UpdateFeeds.ReleasePublicKeyHex`, so only its signature layer is reachable:

- no `signature` → rejected: "update vX rejected: the manifest at {root}/manifest.json carries no update signature — …;
  nothing was downloaded";
- a signature that does not verify → rejected: "update vX rejected: the update signature on the manifest at
  {root}/manifest.json does not verify against the built-in release key — the source may have been tampered with;
  nothing was downloaded";
- a rejection lands `error` and nothing downloads (fail-closed).

The announcement-binding layer and the empty-key arm ("… no release key is built into this build, so the manifest at
{root}/manifest.json cannot be verified; nothing was downloaded") stay in the code but no caller reaches them.

# The CI signer (`tools/IdNet.ReleaseManifest`)

A build-side console tool (references `IdNet.Core`; not shipped). It walks a `scripts/build.sh --release` output
directory, hashes every canonical release artifact it finds and writes the signed `manifest.json` the GitHub Release
carries. The name→platform map lives only here since the server's release hosting is gone.

- **The canonical release artifact table (`CanonicalReleaseArtifacts`)** — six rows: `idnet-client-linux-x64` →
  `linux-x64`, `idnet-client-mac` → `osx-arm64`, `idnet-client-win.exe` → `win-x64`, `idnet-client-android.apk` →
  `android` (renamed from `idnet-android.apk` — the key
  stays `android`), `idnet-client-openwrt-arm64` → `openwrt-arm64` and `idnet-server-linux-x64` → `server-linux-x64`
  (the `openwrt-x64` row is retired). Linux-arm64 and server-linux-arm64 are out of the release by decision — a returning
  platform is a row here + a CI pass, nothing else. Already-published releases keep their assets and signed manifests,
  and clients honour them as published.
- **CLI:** `--dir <artifactDir> --version <tag> [--repo-base <url>] [--out <manifestPath>] [--key-file <path>]`. The
  seed comes from `--key-file` (trimmed 64-hex content) or the `IDNET_RELEASE_SIGN_KEY` env var (CI's secret); a wrong
  length or malformed hex is a hard error. Exit 0 on success, 1 with a stderr message on any failure.
- **What it writes:** one version entry carrying every canonical artifact found — sha256 + size of the bytes on disk,
  `Url = {repoBase}/releases/download/{version}/{file}` (`DefaultRepoBase` = `https://github.com/idchrono/id-network`) —
  signed via `UpdateSigning.Sign`, compact JSON, written atomically (temp + move). A missing canonical name is skipped
  with a warning; an empty result is a hard error. `ReleaseManifestToolTests` pins the canonical bytes (six artifacts)
  and the signature verification.

# The release workflow (`.github/workflows/release.yml`)

Trigger: `push: tags: ['[0-9]*', 'v[0-9]*']` with a guard that the tag matches `^\d{4}\.\d{2}\.\d{2}\.\d{4}$` — the tag IS the
version stamp, NO `v` prefix (clients compare stamps ordinally via `AppVersion.Compare`, and GitHub serves the assets
at `releases/download/<tag>/<file>`). A `v`-prefixed tag starts a run that fails at this guard — the trigger admits it
only so the refusal is visible (before that, a `v…` tag started no run at all and the guard's error could never
fire) — delete it (`git push --delete origin <tag>`) and push the bare tag. **Channel guard:** releases are cut only
from `master` — the tagged commit must lie on `origin/master`'s first-parent chain (`git rev-list --first-parent`); a
tag on `develop` or any other commit stops the run without publishing (there is no prerelease/dev channel).
First-parent, not ancestry: the `develop` → `master` release PR makes every `develop` commit an ancestor of `master`,
so a plain-ancestry check would publish a `develop` tag as stable.
The job runs on the repository's self-hosted `idnet` fleet (`[self-hosted, linux, x64, idnet]` — every platform
cross-compiles from Linux via `scripts/build.sh`), `permissions: contents: write`, a
60-minute job ceiling. Steps: the runner-env pins via `GITHUB_ENV` (`TMPDIR`, `NPM_CONFIG_CACHE`,
`IDNET_WINTUN_CACHE_DIR=$RUNNER_WORKSPACE/.cache/wintun`, `GH_CACHE_DIR=$RUNNER_WORKSPACE/.cache/gh`) → checkout
(full history) → the pinned gh CLI install (`scripts/ensure-gh.sh` — after checkout because the script lives in the
repo; a bad install fails the run before any build) → tag-shape guard → channel guard → setup-dotnet from the root
`global.json` + `dotnet workload install android` → `dotnet test IdNet.slnx -c Release` — the ten per-product
test projects under `tests/` (`TMPDIR` pinned to the runner-owned temp dir) → setup-node 24 + `npm ci` + the two
vitest suites → `scripts/tests/run-all.sh` (the hermetic
script harnesses: the `build.sh --release` layout, the GitHub install bootstraps, `open-firewall.sh`, the gh CLI
install (`scripts/ensure-gh.sh`)) → the APK release
keystore decoded from the `IDNET_ANDROID_KEYSTORE_B64` secret (unset → `::error::`, the run fails) → ONE
`./scripts/build.sh --release --version "$TAG" --android --sign-android --out release` pass (signer pinned by the
committed `IDNET_ANDROID_CERT_SHA256`; empty → the step fails before building) → the keystore file deleted
(`if: always()`) → the manifest tool signs with
`IDNET_RELEASE_SIGN_KEY` → `gh release create "$TAG" --latest release/*` (every release is an ordinary/stable one).
Release assets: the 6 canonical artifacts (+ the original `idnet-server`) + `manifest.json`;
`release/*` leaves dotfiles out, because GitHub renames an asset whose name starts with a dot (`.release-stamp` used to
land as `default.release-stamp`). A red run publishes nothing (the publish is the last step): re-run the workflow on
the same tag. The workflow never deploys to the VPS: the server installs a new release from its own
[Server updates card](../server-web-ui/server-self-update.md) (or `install/install-server.sh` in `INSTALL.md`).

Pull requests (and every push to `develop`) are verified by a separate `.github/workflows/ci.yml`: the same dotnet,
vitest and script-harness gates (plus the `install.ps1` harness on a Windows runner, and the two eslint gates —
`npm run lint --workspace @idnet/client-ui` and `npm run lint --workspace @idnet/server-ui`, which `release.yml` does
not run) and ONE
`build.sh --release --android` pass over every platform, but **NO manifest signing, NO APK release signing (its APK
is debug-signed — `ci.yml` holds no secrets) and NO release publishing**.

# Hard requirement: a public repository

Release assets of a private repository do not download without a token. Every client check, the server's own check
and the install scripts fetch `releases/latest/download/*` anonymously, so **the repository must stay public**: if it
went private, every check would record `unreachable` and no device would update. There is no second update
path to fall back on.

# Key lifecycle

The release key is minted ONCE (operator): generate a 32-byte Ed25519 seed, `UpdateSigning.PublicHex(seed)` → paste
the public half into `UpdateFeeds.OfficialReleasePublicKeyHex`; the seed goes into the GitHub secret
`IDNET_RELEASE_SIGN_KEY` plus an offline backup. Only the public half ever enters the repository. It is the
single trust anchor of every device: there is no per-server key to fall back on.

- **Compromise:** a compromised release key means fleet-wide malicious updates — but a compromised GitHub account
  breaks hosting anyway (and can exfiltrate the secret through an edited workflow), so the key's real value is feed
  portability and keeping the invariant, not protection against account takeover.
- **Rotation:** the manifest carries a single `signature` field; a clean rotation needs a future build that follows a
  `nextKey` carrier. Decision: a long-lived key; rotation only through a multi-step migration (ship the `nextKey`-aware
  build first, rotate after adoption).

# Release secrets

| Secret | What it holds | Read by | Public counterpart in the repository |
|---|---|---|---|
| `IDNET_RELEASE_SIGN_KEY` | the release key's 32-byte Ed25519 seed (64 hex) | `tools/IdNet.ReleaseManifest` — signs `manifest.json` | `UpdateFeeds.OfficialReleasePublicKeyHex` |
| `IDNET_ANDROID_KEYSTORE_B64` | base64 of the APK release keystore `idnet-release.p12` (PKCS12, alias `idnet-release`) | the keystore step → `$RUNNER_TEMP/idnet-release.p12` (`umask 077`, deleted `if: always()`) → `build.sh --sign-android` | `IDNET_ANDROID_CERT_SHA256` in `release.yml` (the certificate's SHA-256) |
| `IDNET_ANDROID_KEYSTORE_PASS` | that keystore's password (PKCS12 has one; it also serves as the key password) | `build.sh`, handed to MSBuild only as `env:IDNET_ANDROID_KEYSTORE_PASS` | — |

All three are minted once by the operator ([deploy-run](../../guides/deploy-run.md#release-via-github-actions-the-official-client-update-feed))
and kept in the offline backup together; a missing APK secret or an empty committed digest fails the release closed
— nothing is published. The APK key is not a trust anchor of updates (the manifest signature is): it only decides
whether Android installs a release over the phone's current install in place
([client self-update](client-self-update.md#android)). A lost APK keystore forces every phone through the one-time
uninstall + re-join again; scoping these secrets to a separate job is tracked separately.

# GitHub install scripts

The root [`INSTALL.md`](../../../INSTALL.md) carries five copyable one-line commands pinned to
`https://raw.githubusercontent.com/idchrono/id-network/master/install/…`, backed by the self-contained static
bootstraps under `install/` — `install.sh` (Linux x64/arm64 + macOS Apple Silicon), `install.ps1` (Windows x64,
elevated PowerShell), `install-server.sh` (Linux server) and `install-openwrt.sh` (OpenWrt arm64, root shell — an
x86_64 router is refused explicitly). Each script reads
`https://github.com/idchrono/id-network/releases/latest/download/manifest.json` — exactly
`UpdateFeeds.OfficialRoot + "manifest.json"` — selects the latest version entry's artifact for its platform, refuses
non-https URLs, verifies the artifact's SHA-256 and hands over to the binary's own `install-service "$@"`.
Re-running a command updates the install in place; the scripts only see stable (`master`) releases and fail closed
with a no-artifact message on platforms the release does not carry. They are also the reinstall path for a device
that cannot update itself (an older client, or one that missed the rollout —
[deploy and run](../../guides/deploy-run.md#moving-to-github-only-updates)). Tests: `GithubInstallTests`,
`scripts/tests/github-install.test.sh` and `scripts/tests/github-install.test.ps1`. Full contract:
[install and update](install-service.md#github-release-install-scripts-and-installmd).

# Limits & notes

- **linux-arm64 is out of the release** (by decision; `server-linux-arm64` too): such a machine finds no artifact for
  its key → silently up-to-date with the recorded
  `no-artifact` outcome. Returning the platform is one CI pass + a manifest entry + a row in the tool's table.
- **Self-contained per-release manifest** (no rolling merge across releases): a release that skips a platform leaves
  that platform's users without an offer until the next release.
- **Trust anchor of the static scripts is GitHub over HTTPS:** the scripts verify the artifact's SHA-256 from the
  manifest but not the manifest's Ed25519 signature (not feasible in portable shell).
- **Forks:** the built-in constants point at the `idchrono/id-network` repository; a fork edits `UpdateFeeds` (root
  and key). A fork's own server cannot announce another feed.
