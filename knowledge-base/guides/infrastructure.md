---
type: Guide
title: Project infrastructure
description: 'The project infrastructure in one place — repository map, toolchain pins, build, style gates, test suite, web-UI tooling, the CI and release pipelines, the official update feed and the runtime deployment shape — with the rules every agent follows when touching any of it.'
tags: [infrastructure, build, ci, releases, deployment, agents]
status: stable
generated: { by: agent/128-qwen4-35b-a3b, at: 2027-01-01T15:05:44+00:00 }
---

# Project infrastructure

One map of everything the project runs on: the repository layout, the pinned toolchains, how binaries are built, how
every change is verified, how releases are cut and distributed, and the shape the software takes on a deployed host.
This document is the entry point for **any agent** asked to work on the build, CI, release or deployment
infrastructure — read it first and follow the [agent rules](#rules-for-an-agent) at the end.

Deep detail lives in the documents it links to: [deploy and run](deploy-run.md) (deployment mechanics, release
publishing, VPS hardening, backups, updates), [testing the suite](testing.md) (the suite's honesty contract) and
[change risk assessment](change-risk.md) (risk classification before editing). The repo-wide agent instructions
(workflow skills, code style, web-UI demo rules, knowledge-base rules, work tracking) live in
[`AGENTS.md`](../../AGENTS.md) and bind equally — nothing here overrides them.

## Repository map

| path | what it is |
|---|---|
| `AGENTS.md` | the auto-loaded agent instructions — the entry point every agent harness reads |
| `README.md` | the project overview and the component table |
| `INSTALL.md` | the install/update surface: one copyable command per platform |
| `IdNet.slnx` | the solution — every product and test project |
| `Directory.Build.props` | the shared build baseline (chain-imported by the test projects too) |
| `global.json` | the .NET SDK pin — see [toolchain pins](#toolchain-pins) |
| `package.json` + `package-lock.json` | the npm workspaces root of the three web-UI workspaces — one lockfile, `npm ci` once at the root |
| `.editorconfig` | the code style (`dotnet format` enforces it) |
| `.githooks/` | the pre-commit hook — enable per clone: `git config core.hooksPath .githooks` |
| `.github/workflows/` | `ci.yml` (verification) and `release.yml` (publishing) |
| `.storybook/` | the one local Storybook for the kit + both apps (:6006, never published, no CI) |
| `install/` | the static GitHub Release bootstraps: `install.sh`, `install.ps1`, `install-server.sh`, `install-openwrt.sh` |
| `knowledge-base/` | **all** project documentation, this file included — never a parallel `docs/` or `knowledge/` tree |
| `packaging/openwrt/` | the manual ipk recipes for the OpenWrt client (no opkg feed hosting) |
| `scripts/` | `build.sh` (+ `build.ps1`), `ui-build.sh`, `ensure-gh.sh`, `open-firewall.sh`, `url-scheme*.sh`, the visual-check scripts, and `tests/` (the hermetic script harnesses) |
| `src/` | the product projects — table below |
| `tests/` | the ten per-product test projects + `Testing/` (the shared test sources) |
| `tools/IdNet.ReleaseManifest` | the build-side signer of the update feed's `manifest.json` — referenced by its test project only, never shipped |

The file-level source layout is the ground truth in [`knowledge-base/README.md`](../README.md) ("Source layout").

| product project | binary / role |
|---|---|
| `src/IdNet.Core` | shared library — protocol, crypto, the `MeshNode` engine, the coordination server, DNS, OS networking |
| `src/IdNet.Server` | **`idnet-server`** — coordination + relay + embedded web admin UI + embedded mesh node (the built-in exit) |
| `src/IdNet.Storage` | SQLite persistence (server and desktop clients; never Client.Core/Droid) |
| `src/IdNet.Client.Core` | the OS-neutral client — profiles, tunnel `Engine`, traffic rules, CLI, local web UI |
| `src/IdNet.Client.Linux` | **`idnet-client-linux`** — TUN, `ip` routing, iptables, per-app routing (cgroup v2) |
| `src/IdNet.Client.Mac` | **`idnet-client-mac`** — utun, `ifconfig`/`route`, pf, launchd |
| `src/IdNet.Client.Windows` | **`idnet-client-win.exe`** — Wintun, IP Helper routing, LocalSystem service |
| `src/IdNet.Client.Droid` | the Android app — a WebView shell over the shared client stack |
| `src/IdNet.Client.OpenWrt` | **`idnet-client-openwrt-arm64`** — the router client (linux-musl, aarch64-only) |
| `packages/ui` | `@idnet/ui` — the shared web-UI kit, the ONLY home of web-UI primitives |

## Toolchain pins

- **.NET SDK** — `global.json`: `10.0.100`, `rollForward: latestFeature`, `allowPrerelease: false` — the newest
  installed 10.0.x, never 11.x. Local builds, IDEs and both workflows resolve the same SDK
  (`setup-dotnet`'s `global-json-file: global.json`); without the pin the runner's newest preinstalled SDK silently
  builds everything.
- **Node** — root `package.json` `engines: node >=20`; CI and the visual-check scripts run the **Node 24**
  development baseline (Node 20 reached end of life in April 2026).
- **npm workspaces** — `packages/ui` (`@idnet/ui`), `src/IdNet.Client.Core/Web/ui` (`@idnet/client-ui`),
  `src/IdNet.Server/Web/ui` (`@idnet/server-ui`). One lockfile at the repo root; `npm ci` once at the root installs
  everything.
- **Storybook 10** — the one local instance for the kit + both apps, root `npm run storybook` (:6006).
- **Android** — the .NET Android workload, installed on demand (`dotnet workload list` first, `install` only when
  missing — the self-hosted SDK keeps it between runs).

## Build

[`scripts/build.sh`](../../scripts/build.sh) builds the self-contained single-file binaries — no .NET install on any
target. Default output `./artifacts` (`--out DIR`):

| artifact | notes |
|---|---|
| `idnet-server` | copied to the canonical `idnet-server-linux-x64` name under `--release` |
| `idnet-client-linux` | canonical `idnet-client-linux-x64` under `--release` |
| `idnet-client-mac` | osx-arm64, cross-compiles anywhere (`--no-macos` skips) |
| `idnet-client-win.exe` | win-x64, ONE file — `wintun.dll` fetched from wintun.net at build time and embedded (`--no-windows` skips); the fetch needs curl/wget + unzip |
| `idnet-client-openwrt-arm64` | linux-musl, aarch64-only, rides every pass (`--no-openwrt` skips) |
| `idnet-client-android.apk` | when an android toolchain is present; `--android` makes it mandatory, `--no-android` skips |

- **Version stamp** `YYYY.MM.DD.HHMMSS` inside each binary via `InformationalVersion` (never in the file name);
  precedence `--version` > `$BUILD_VERSION` env > `$(date +%Y.%m.%d.%H%M%S)`.
- **`--release`** emits the publishable GitHub Release layout: canonical artifact names + `.release-stamp`; two passes
  (one per Linux RID) accumulate in the dir. This is exactly what `release.yml` runs.
- **APK signing.** Without inputs the APK is debug-signed (local sideloading only). `--sign-android` makes release
  signing mandatory: every `IDNET_ANDROID_*` input must be set (missing ones are refused before any publish), the
  version stamp derives the `versionCode` (mixed-radix, seconds dropped), and after the publish
  `apksigner verify --print-certs` must show the pinned `IDNET_ANDROID_CERT_SHA256` — a debug-signed or mismatched
  signer is refused and leaves no APK. Passwords reach MSBuild only as `env:` names, never argv or logs.
- **wintun fetch discipline.** `fetch_wintun` bounds the transfer (`--connect-timeout 30 --max-time 120`), verifies
  the DLL against `WINTUN_DLL_SHA256` (a mismatch is deleted and re-fetched, never reused) and honors
  `IDNET_WINTUN_CACHE_DIR` — the cache that survives the runner's wiped checkout.
- Other flags: `--framework-dependent`, `-r RID`, `--trim`, `--no-compress`, `-h`.
- Windows hosts: [`scripts/build.ps1`](../../scripts/build.ps1) cross-builds (with wintun) and
  `scripts/url-scheme-windows.ps1` registers the `idnet://` scheme.
- **Web UI bundles**: [`scripts/ui-build.sh`](../../scripts/ui-build.sh) regenerates the committed single-file pages
  (`src/IdNet.Server/Web/static/{index,join}.html` and the client's `static/index.html`) — one root `npm ci` +
  `npm run build` per UI workspace; it keeps `favicon.ico` in place itself. Run it after ANY web UI change.

## Style and pre-commit

- Style is defined in `.editorconfig`: spaces only, 4-space indent for C#, braces required on single-line bodies
  (`IDE0011 = error`).
- [`.githooks/pre-commit`](../../.githooks/pre-commit) runs two `dotnet format` passes over the solution —
  `whitespace` then `style` — and re-stages the files it fixed. It **refuses** a commit with a partially staged
  `.cs`/build/style file (stage the whole file or move the unstaged part aside — **never `git stash`**: the stash
  stack is shared by every worktree). Enable per clone: `git config core.hooksPath .githooks`.
- A commit touching no `.cs`/build file skips the formatter entirely.

## Test infrastructure

- **Ten per-product xUnit v3 projects** under `tests/` — one per product project
  (`IdNet.Core.Tests`, `IdNet.Storage.Tests`, `IdNet.Server.Tests`, `IdNet.Client.Core.Tests`,
  `IdNet.Client.{Linux,Mac,Windows,OpenWrt,Droid}.Tests`, `IdNet.ReleaseManifest.Tests`). Each references only its
  own product project; shared test infrastructure is Compile-linked from `tests/Testing/` (plain sources, never a
  helper assembly). `IdNet.Core`'s `InternalsVisibleTo` set is pinned at exactly its own pair — tests reach Core's
  internal hooks through narrow guarded public test-support seams instead.
- **Commands** (the source of truth for what CI runs):

  ```bash
  dotnet test IdNet.slnx -c Release                      # the whole .NET suite
  dotnet test tests/<Project>.Tests -c Release           # one project alone
  npm run test --workspace @idnet/client-ui             # vitest suite 1
  npm run test --workspace @idnet/server-ui             # vitest suite 2
  npm run lint --workspace @idnet/client-ui             # eslint gate 1
  npm run lint --workspace @idnet/server-ui             # eslint gate 2
  bash scripts/tests/run-all.sh                         # every hermetic script harness
  pwsh -NoProfile -File scripts/tests/github-install.test.ps1   # the install.ps1 harness (Windows)
  shellcheck --severity=warning .githooks/pre-commit install/*.sh scripts/*.sh scripts/tests/*.sh
  ```

- **Fixtures live with their owners**: `tests/IdNet.Client.Core.Tests/goldens` (API-contract goldens),
  `tests/IdNet.Core.Tests/Vectors` (the NoiseIK vectors), `tests/IdNet.Client.Mac.Tests/Fixtures` (the mac-pcblist
  vectors).
- **Concurrency**: tests request OS-assigned ephemeral ports (0) and read the bound port from the live object, so
  test processes may run concurrently across worktrees; only build/test/restore runs of several agents on ONE tree
  serialize on shared build outputs. State-persisting tests put their files in a self-created owned subdirectory of
  the temp root (`TestTempDir`) — the state stores chmod the directory holding their file.
- The suite's honesty contract — the per-test hang net, the meaningfulness rubric, the source guards, the
  test-support seams, the seeded fuzz harness — is [testing](testing.md).

## Web UI tooling

- **Demo mode** — both SPAs and the server's public join page carry a dev-only fixture backend
  (`IDNET_UI_DEMO=1`, the Vite plugin answers `/api/*` from `demo/fixtures.ts`):
  `npm run dev:demo --workspace @idnet/client-ui -- --port 5201 --strictPort` (sign in with `?token=demo`) and
  `npm run dev:demo --workspace @idnet/server-ui -- --port 5202 --strictPort` (token `demo`). Deterministic data,
  switchable state via the `IDNET_UI_DEMO_*` env knobs; `npm run build` / `npm test` never load it. The full switch
  table and the demo rules are in [`AGENTS.md`](../../AGENTS.md) ("Web UI demo mode").
- **Storybook** — root `npm run storybook` (:6006): one entry per primitive, every state × both themes; the page
  composites live under each app's `storybook/` folder.
- **Visual checks** — `node scripts/ui-visual-check.mjs` (client) and
  `node scripts/ui-visual-check-server.mjs` (server) capture the screens at 1440 and 390 px from the running demo
  into `.tmp/docs/design/…` (task scratch under the ignored `.tmp/`, never committed). The `--compare <ref>` mode
  pixel-diffs the current tree's demo against a target ref's own demo — the mechanical check for "no visible change"
  criteria. The compare machinery has a hermetic harness: `scripts/tests/ui-compare.test.sh`.
- **Rules**: every interface is composed of `@idnet/ui` primitives; a primitive that does not match is rewritten
  rather than wrapped; no page-level stylesheet (the server's `page-style-guard.test.ts` fails if one returns).

## Continuous integration (`.github/workflows/ci.yml`)

Verification for every pull request, every push to `develop` and manual dispatch — the gates prove a change green
without publishing anything (`permissions: contents: read`).

| job | what it runs | runner |
|---|---|---|
| `dotnet-tests` | the ten per-product projects as a matrix — one job each, `fail-fast: false`; the android workload step only in the five jobs whose restore graph walks Client.Core's android TFM; `TMPDIR` pinned to the runner-owned temp dir | `idnet` fleet |
| `web-ui-tests` | both vitest suites concurrently, then the two eslint gates; `npm ci --prefer-offline --no-audit --no-fund` from the host-persistent npm cache; Node 24 | `idnet` fleet |
| `release-build` | ONE `./scripts/build.sh --release --android --out release` pass over every platform, no signing, no publishing | `idnet` fleet |
| `script-tests` | `bash scripts/tests/run-all.sh` + `shellcheck --severity=warning` over every tracked shell script (the server-rendered installer templates are out of scope — not valid shell until rendered); Node 24 for the ui-compare harness | `idnet` fleet |
| `script-tests-windows` | the `install.ps1` harness | GitHub-hosted `windows-latest` (no Windows self-hosted runner exists) |
| `verify` | the aggregator — red whenever any gate ends with anything other than success; a new gate only joins its `needs` | `idnet` fleet |

- **`verify` is the one pass/fail verdict** — the repository ruleset requires it for every merge into `develop` and
  `master` (the `develop` → `master` release PR and the `master` → `develop` sync PR included). **Keep the job
  name**: the ruleset matches the check by it. Repository auto-merge is off — PRs wait for the run (~6 min).
- **Runners**: every Linux job runs on the self-hosted **`idnet` fleet** (`runs-on: [self-hosted, linux, x64, idnet]`;
  live source: `gh api repos/idchrono/id-network/actions/runners`). GitHub assigns each queued job to an idle runner,
  so the gates run in parallel. Fork PRs need maintainer approval before reaching the host
  (`all_external_contributors`).
- **Caches live on each runner host's persistent directories, not the GitHub Actions cache** — no workflow uses
  `actions/cache`: NuGet restores from `~/.nuget/packages`; `NPM_CONFIG_CACHE=$RUNNER_WORKSPACE/.npm-cache`;
  `IDNET_WINTUN_CACHE_DIR=$RUNNER_WORKSPACE/.cache/wintun`; `GH_CACHE_DIR=$RUNNER_WORKSPACE/.cache/gh` (job-level env
  pins via `GITHUB_ENV` — it cannot reference the runner context). The fleet image does NOT guarantee CLI tools on
  PATH — a workflow that needs one installs its own pinned copy (`scripts/ensure-gh.sh`).
- `concurrency` cancels superseded PR runs and never a `develop` run; every job carries a `timeout-minutes` ceiling.

## Releases (`.github/workflows/release.yml`)

The tag IS the version stamp and the only publishing path — pushing a tag builds every platform in ONE pass and
publishes a GitHub Release whose signed `manifest.json` becomes the official update feed.

- **Tag shape**: `YYYY.MM.DD.HHMM` (UTC), **no `v` prefix** — clients compare stamps ordinally. `v`-prefixed tags
  start the run only so the tag-shape guard can refuse them with a red run instead of silence; a refused `v…` tag is
  deleted (`git push --delete origin <tag>`) and the bare one pushed.
- **Releases are cut only from `master`**: the tagged commit must lie on `origin/master`'s first-parent chain (not
  mere ancestry — the release PRs make every other branch's commits ancestors too). A tag on `develop` or any other
  commit is refused without publishing; there is no prerelease/dev channel.
- **The run, in order**: runner-env pins (`TMPDIR`, npm/wintun/gh caches) → checkout (full history) →
  `scripts/ensure-gh.sh` (pinned gh CLI, sha256-checked, host-cached, only when PATH lacks it) → tag-shape guard →
  channel guard → `dotnet test IdNet.slnx -c Release` → both vitest suites → `scripts/tests/run-all.sh` → APK keystore
  decoded from `IDNET_ANDROID_KEYSTORE_B64` into `$RUNNER_TEMP` under `umask 077` → ONE
  `build.sh --release --version "$TAG" --android --sign-android` pass → keystore deleted (`if: always()`) →
  `tools/IdNet.ReleaseManifest` signs `manifest.json` with `IDNET_RELEASE_SIGN_KEY` →
  `gh release create "$TAG" --latest release/*` (dotfiles stay out).
- **A red run publishes nothing** — `gh release create` is the last step — so a flake is recovered by re-running the
  workflow on the same tag (no new tag).
- **The six canonical release artifacts**: `idnet-client-linux-x64`, `idnet-client-mac`, `idnet-client-win.exe`,
  `idnet-client-android.apk`, `idnet-client-openwrt-arm64`, `idnet-server-linux-x64` (plus the original
  `idnet-server`). linux-arm64 and server-linux-arm64 are out of the release by decision.
- **Secrets**: `IDNET_ANDROID_KEYSTORE_B64` + `IDNET_ANDROID_KEYSTORE_PASS` (the persistent APK release key — every
  published APK is signed with the ONE key so installed phones update in place) and `IDNET_RELEASE_SIGN_KEY` (the
  32-byte Ed25519 seed signing the feed manifest). The one committed pin is the **public** `IDNET_ANDROID_CERT_SHA256`
  in `release.yml` — empty fails the run closed. Minting and the full mechanics:
  [deploy and run → Release via GitHub Actions](deploy-run.md#release-via-github-actions-the-official-client-update-feed).

## The official update feed and distribution

- The **official update feed** is the project's GitHub Releases — the built-in root (`UpdateFeeds.OfficialRoot`) and
  the built-in release public key (`ReleasePublicKeyHex`) every client carries. It is the **only** update source:
  clients self-update from it (start, ~6 h, "check now"), and the server updates itself from the web UI's **Server
  updates** card. The manifest's Ed25519 signature is verified by every installed client; the static install scripts
  verify only the artifact's SHA-256 (portable shell and PowerShell 5.1 carry no Ed25519 verifier).
- **Install surface**: [`INSTALL.md`](../../INSTALL.md) + the `install/` bootstraps — each reads
  `releases/latest/download/manifest.json`, selects the platform entry, verifies the SHA-256 and hands over to the
  binary's own `install-service` (re-running the same command is the supported update). Android installs the release
  APK manually.
- **The repository must stay public** — private-repo release assets are not downloadable without a token and there is
  no fallback source: a private repository would leave every client and the server with no update path.

## Runtime infrastructure (the deployed shape)

The full deployment walkthrough, hardening, backups and recovery are in
[deploy and run](deploy-run.md); this is the shape an agent must not contradict.

### The server (`idnet-server`, the only deploy form: a standalone binary under systemd)

- `install-service` copies the binary to `/usr/local/bin/idnet-server`, writes the `idnet-server.service` unit and
  enables + starts it. The unit runs as **root** by default, confined: `CAP_NET_ADMIN` alone, `NoNewPrivileges`,
  `ProtectSystem=full` + `ProtectHome=true` with `ReadWritePaths=` for the binary's directory,
  `DeviceAllow=/dev/net/tun rw` for the embedded mesh node. Re-running it updates in place (state, unit and token
  kept; `--force` rewrites the unit from the flags given).
- **Ports**: TCP **and** UDP `7443` (control + data; a tcp-transport client's whole data plane rides the TCP port);
  web admin on `127.0.0.1:8787` by default — deliberately never public by default, reached via `ssh -L`; the bind is
  a Web UI setting, and the built-in TLS serves https on the same port with the operator's own PEM pair. The old
  downloads port (8789) is removed — a leftover firewall rule for it is deleted by hand.
- **State** under `/var/lib/idnet`: `server-key.json` (0600, the server's X25519 key — never re-minted silently;
  losing it invalidates every issued config), `clients.json`, `networks.json`, `settings.json`, `idnet.db` (SQLite
  WAL — logs + traffic/host metrics), `web-token` (0600 when unpinned), `tls/`. `/etc/idnet/web.env` (0600) carries
  the pinned admin token; `/etc/sysctl.d/90-idnet-server.conf` persists `ip_forward`.
- **One network**: the implicit `default` (`100.64.0.0/16` IPv4 + a random UULA /48 IPv6); every client joins it,
  members are reached by overlay IP or `<name>.default.idnet`.
- The server joins its own mesh as the embedded `server` device — the mesh's **built-in exit**: the gateway claim is
  advertised on every registration, effective once the operator approves the device in Devices (the same toggle
  revokes it — the coordination-only control).
- **Backups** are web-UI managed (schedule/retention, opt-in passphrase encryption → the sealed
  `.tar.gz.idnetenc` shape); an archive is a credential dump (the server key rides inside) — treat it as secret;
  restore is manual (`idnet-server restore`).
- **Self-update**: the **Server updates** card checks the official feed at start and every ~6 h; one confirmed press
  downloads, verifies, replaces the binary and exits in order into systemd's `Restart=always`. No automatic rollback —
  a bad build is recovered by re-running the previous release's `idnet-server-linux-x64` asset's `install-service`.
- **Host firewall**: [`scripts/open-firewall.sh`](../../scripts/open-firewall.sh) turns the host default-deny with
  exactly the allow-set (ssh first, idnet ports, the mesh TUN(s), per trusted-proxy/web-allow CIDRs), ufw or
  firewalld, idempotent, `--dry-run` preview. Cloud-provider firewalls are separate.

### The clients

- Every platform installs through its binary's own `install-service` / `uninstall-service` verbs (systemd on Linux,
  LaunchDaemon on macOS, a Windows service, procd/UCI on OpenWrt); re-running installs updates the binary in place —
  the service definition is deliberately never rewritten by an update.
- Paths: desktop config under `~/.config/idnet/` (`profiles.json`, `routing.json`, the per-user control socket;
  `/root/.config/idnet/` for the service), binary at `/usr/local/bin/`, `/etc/modules-load.d/idnet.conf` (the `tun`
  module), `/etc/sysctl.d/90-idnet.conf` (exit-node role only). Each desktop client serves its local web UI on
  `127.0.0.1:8788` (token printed at startup).
- The client unit sets `KillSignal=SIGINT` and `ExecStopPost="<binary>" cleanup-routing --keep-leak-guard` — a stop,
  crash or self-update restart must not restore plain internet while the connect desire still stands.

## GitHub repository and work tracking

- **`idchrono/id-network`** (public — see the feed rule above). Features, tasks and bugs are GitHub Issues on the
  board [Project #1 `id-network`](https://github.com/users/idchrono/projects/1), managed only through the `gh` CLI
  by the workflow skills (no GitHub MCP server). There is no `plans/` directory.
- **Branches**: `develop` is the integration branch (CI re-verifies every push to it); `master` is the stable branch
  (releases are cut only from its first-parent chain). Release PRs (`develop` → `master`) and sync PRs
  (`master` → `develop`) wait for `verify` like every other PR.
- Releases, CI runs and issues are the record of "what changed when" — the knowledge base holds current state only.

## Rules for an agent

The mandatory rules for any agent touching this infrastructure — they bind on top of
[`AGENTS.md`](../../AGENTS.md), which they do not override:

1. **Read before you touch.** Any change under `scripts/`, `.github/workflows/`, `.githooks/`, `install/`,
   `tools/IdNet.ReleaseManifest`, `global.json`, the npm workspace roots or the deployment surface is infrastructure
   work: read this document end to end, then classify the change per [change-risk](change-risk.md) — build, release
   and platform wiring are HIGH-base risk (platform integration).
2. **Never weaken a gate.** Do not rename, skip or relax the `verify` aggregator or any CI job — the ruleset matches
   `verify` by name and a rename blocks every merge. A new gate joins `verify`'s `needs`; it never replaces it.
3. **Release discipline.** Never tag `develop` or any non-master commit; never use a `v` prefix; never publish by
   hand — `release.yml` on a master tag is the only publishing path. A red run is re-run on the same tag.
4. **Secrets.** Never commit a secret, a keystore or a key file — secrets ride GitHub Actions secrets only
   (`IDNET_ANDROID_KEYSTORE_B64`, `IDNET_ANDROID_KEYSTORE_PASS`, `IDNET_RELEASE_SIGN_KEY`). The one committed pin,
   `IDNET_ANDROID_CERT_SHA256` in `release.yml`, is public and must stay non-empty (empty fails the run closed).
   Never log or argv-pass passwords, tokens or passphrases.
5. **The repository stays public.** The update feed has no fallback source; making the repo private breaks every
   client's and the server's update path.
6. **Workflow-authoring discipline.** New or edited workflow jobs: pin the SDK via `global.json`, run on the `idnet`
   fleet (Linux) with `timeout-minutes`, pin runner-owned cache dirs via `GITHUB_ENV` (no GitHub Actions cache),
   install any CLI tool you need with a pinned, sha256-checked copy (the fleet image guarantees nothing on PATH),
   and keep `TMPDIR` pointed at a runner-owned directory wherever the test suite runs.
7. **Verify before "done".** Report a change as done only with the gates it touches green locally — the commands in
   [test infrastructure](#test-infrastructure) mirror what CI runs; UI changes additionally follow the
   demo-mode rules in [`AGENTS.md`](../../AGENTS.md) (checked in the demo at 1440 and 390 px, bundles regenerated
   with `scripts/ui-build.sh`).
8. **Docs discipline.** Every infrastructure fact lands in `knowledge-base/` (current state only — no issue
   references, no history), `index.md` lists it, and this document's map stays true; a stale reference is fixed in
   the same change.
9. **Git hygiene.** The pre-commit hook is enabled per clone (`git config core.hooksPath .githooks`); `.cs` and
   build/style files are staged whole; never `git stash`. Parallel agents on one tree serialize on shared build
   outputs; separate worktrees run tests concurrently.