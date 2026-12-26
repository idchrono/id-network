---
type: Guide
title: Deploy and run
description: 'End-to-end deployment: server install (INSTALL.md one-liner or install-service by hand), the GitHub Actions release (the official update feed — the only update source since spec #461; the one-time manifest-key and APK release keystore mint, spec #405), VPS hardening, client join, verification, revocation, transport and log-level choice, backups, update/rollback (the server updates itself from the web UI), and the one-time move to GitHub-only updates (#461).'
tags: [deployment, operations, guide, systemd, sudo, firewall, hardening]
status: stable
generated: { by: agent/qwen4-35b-a3b, at: 2026-12-26T09:47:19Z }
sources:
  - id: spec-587
    resource: https://github.com/idchrono/id-network/issues/587
    title: 'Server UI: eslint is not gated anywhere — the workspace has no lint script, so its lint debt stays invisible and grows'
  - id: spec-576
    resource: https://github.com/idchrono/id-network/issues/576
    title: 'CI docs: the runner documentation still described the retired single self-hosted runner — resync with the github-runner fleet'
  - id: spec-559
    resource: https://github.com/idchrono/id-network/issues/559
    title: 'Client UI: `eslint src` fails on develop — prefer-const error and exhaustive-deps warning, and lint is not in CI'
  - id: spec-575
    resource: https://github.com/idchrono/id-network/issues/575
    title: 'scripts/build.sh: fetch_wintun'"'"'s wget fallback has no timeouts — a stalled wintun.net download hangs the build until the 30-minute job timeout'
  - id: spec-504
    resource: https://github.com/idchrono/id-network/issues/504
    title: 'Tests: temp-file classes fail without a TMPDIR pin — state files sit directly in the root-owned /tmp — give each test its own owned subdir'
  - id: spec-463
    resource: https://github.com/idchrono/id-network/issues/463
    title: 'Docs: INSTALL.md, README.md and deploy-run.md imply the install scripts verify the release — state that they check SHA-256 only'
  - id: spec-497
    resource: https://github.com/idchrono/id-network/issues/497
    title: 'Release: drop the develop→prerelease channel — only master tags publish, and the two existing prereleases are deleted'
  - id: spec-444
    resource: https://github.com/idchrono/id-network/issues/444
    title: 'Install: install-service and restore report success while the unit crash-loops — check the unit stays running, exit 1 with a journalctl hint'
  - id: spec-443
    resource: https://github.com/idchrono/id-network/issues/443
    title: 'Install: uninstall-service --purge-data leaves pre-restore copies behind and claims the key is gone — purge them, name kept archives'
  - id: spec-441
    resource: https://github.com/idchrono/id-network/issues/441
    title: 'Install: systemd Environment= values and the web.env token are written unescaped — quote and %-escape them, refuse control characters'
  - id: spec-426
    resource: https://github.com/idchrono/id-network/issues/426
    title: 'Release: a v-prefixed tag starts no release run, so the tag guard never reports it — also trigger on v[0-9]* and state the format'
  - id: spec-425
    resource: https://github.com/idchrono/id-network/issues/425
    title: 'CI: run scripts/tests/*.test.sh, the PowerShell install harness and shellcheck on every pull request — repair the red build-release test'
  - id: spec-424
    resource: https://github.com/idchrono/id-network/issues/424
    title: 'Scripts: documented open-firewall.sh commands omit --tcp/--udp and sudo drops $SSH_CONNECTION — fix them, refuse an unknown SSH port'
  - id: spec-423
    resource: https://github.com/idchrono/id-network/issues/423
    title: 'Scripts: the pre-commit hook re-stages whole files and commits unstaged edits — refuse partially staged files the formatter would touch'
  - id: spec-405
    resource: https://github.com/idchrono/id-network/issues/405
    title: 'Release APKs are debug-signed with a new key per build, so no Android install can update in place — one persistent release keystore (IDNET_ANDROID_KEYSTORE_B64 / IDNET_ANDROID_KEYSTORE_PASS secrets, the pinned certificate SHA-256 committed in release.yml), build.sh --sign-android + the post-publish signer check, versionCode from the version stamp, the one-time uninstall of debug-signed installs'
  - id: spec-409
    resource: https://github.com/idchrono/id-network/issues/409
    title: 'A saved bind address the host cannot bind crash-looped the whole server — PUT /api/settings/bind refuses an address this host does not carry (and the node''s own overlay IP, and :: without IPv6) when it is saved, and a boot that cannot bind the saved address falls back to loopback with one Error line instead of exiting 1'
  - id: spec-461
    resource: https://github.com/idchrono/id-network/issues/461
    title: 'GitHub Releases as the only update source — publish-release, update-server.sh and the server downloads gone; the server runs as root by default and updates itself from the Maintenance page; the ordered 3-step rollout, the leftovers to delete, the public-repository requirement'
  - id: server-update-service
    resource: src/IdNet.Server/Updates/ServerUpdateService.cs
    title: The server's own self-update from the official feed (spec #461)
  - id: spec-394
    resource: https://github.com/idchrono/id-network/issues/394
    title: 'Retire the stale OpenWrt x64 surface — manifest-tool row, static install script, docs'
  - id: spec-395
    resource: https://github.com/idchrono/id-network/issues/395
    title: 'Split the CI PR gate into parallel jobs (dotnet tests / web UI / release build) — three parallel gates + the verify aggregator (the single required status check), NuGet cache, concurrent vitest suites, workflow-level concurrency group'
  - id: spec-388
    resource: https://github.com/idchrono/id-network/issues/388
    title: 'Rename the Android APK artifact to idnet-client-android.apk — the build artifact lists carry the new name'
  - id: spec-386
    resource: https://github.com/idchrono/id-network/issues/386
    title: 'Install by scripts from GitHub Releases: INSTALL.md and static bootstrap scripts, retire the /downloads page install block'
  - id: spec-380
    resource: https://github.com/idchrono/id-network/issues/380
    title: 'OpenWrt client (idnet-client-openwrt) — build.sh --release also emits the musl idnet-client-openwrt-arm64/-x64 artifacts, and the /downloads/install-openwrt.sh bootstrap installs/updates the router client over https'
  - id: spec-387
    resource: https://github.com/idchrono/id-network/issues/387
    title: 'Drop the OpenWrt x64 release artifact — publish arm64 only (build.sh --release emits idnet-client-openwrt-arm64 only; x86_64 routers are refused by the bootstrap)'
  - id: spec-378
    resource: https://github.com/idchrono/id-network/issues/378
    title: 'Releases via GitHub Actions: the official client update feed moves to GitHub Releases, verified by a built-in project release key — the server is untouched; server updates stay manual from the release assets'
  - id: release-workflow
    resource: .github/workflows/release.yml
    title: The tag-triggered release workflow — tag-shape guard (no 'v' prefix; the trigger also admits v[0-9]* tags, only so the guard can refuse them visibly — #426), a stable-only channel guard (releases are cut only from master — the tagged commit must lie on origin/master's first-parent chain; a tag on develop or any other commit is refused without publishing; ancestry would make a develop tag stable once the release PR merged), a pinned gh CLI install for the publish step (the fleet does not guarantee gh on PATH — a sha256-checked tarball into a runner-owned dir, skipped when gh is already present), dotnet + vitest + scripts/tests harness gates (SDK from global.json, Node 24), the APK release keystore decoded from IDNET_ANDROID_KEYSTORE_B64 (missing → the run fails), ONE build.sh --release --android --sign-android pass (an empty committed IDNET_ANDROID_CERT_SHA256 fails it closed), the keystore deleted (if always), ReleaseManifest signing, gh release create release/* --latest (dotfiles stay out; every release is an ordinary/stable one); a red run publishes nothing and is re-run on the same tag
  - id: ci-workflow
    resource: .github/workflows/ci.yml
    title: 'The verification workflow (pull requests, every push to develop, manual dispatch) — five parallel gates (dotnet-tests: android workload + NuGet-cached dotnet test; web-ui-tests: both vitest suites concurrently on Node 24 + both eslint gates (#559 client-ui, #587 server-ui); release-build: android workload + ONE build.sh --release pass over every release platform; script-tests: scripts/tests/run-all.sh + shellcheck --severity=warning over every tracked shell script; script-tests-windows: the install.ps1 harness) fanned into the verify aggregator, which the repository ruleset requires for merges into develop and master; SDK from global.json; per-job timeouts; NO manifest signing and NO release publishing'
  - id: sdk-pin
    resource: global.json
    title: The .NET SDK pin both workflows and local builds resolve — 10.0.100 with rollForward latestFeature (the newest installed 10.0.x, never the runner's preinstalled 11.x)
  - id: script-harness-runner
    resource: scripts/tests/run-all.sh
    title: Runs every hermetic scripts/tests/*.test.sh harness and fails when any fails — the script-tests CI gate and a release gate
  - id: release-tool
    resource: tools/IdNet.ReleaseManifest/Program.cs
    title: The build-side official-feed manifest generator/signer — canonical release artifact table (4 desktop/Android clients + the OpenWrt arm64 client + server-linux-x64 since spec #386; #394 retired the openwrt-x64 row), sha256 of the released bytes, IDNET_RELEASE_SIGN_KEY seed; not shipped
  - id: spec-337
    resource: https://github.com/idchrono/id-network/issues/337
    title: 'Network settings reset — cleanup-routing runs the one shared NetworkReset.Run sequence (drain, guard lift, exit-node NAT in both modes, leftover probe) that the web UI Diagnostics → Network settings action runs too'
  - id: spec-334
    resource: https://github.com/idchrono/id-network/issues/334
    title: "Server: restore the always-on embedded exit node — the server is the mesh's built-in internet exit once its `server` record is approved; install-service persists forwarding in /etc/sysctl.d/90-idnet-server.conf and uninstall-service reverts it"
  - id: spec-319
    resource: https://github.com/idchrono/id-network/issues/319
    title: 'Service host-state cleanup — the routing/DNS drain runs on EVERY service start (--config, Windows --service, or a Unix parent PID 1), the Linux stop hook becomes ExecStopPost="<target>" cleanup-routing --keep-leak-guard and installed legacy units are migrated at service start'
  - id: spec-320
    resource: https://github.com/idchrono/id-network/issues/320
    title: "build.sh verifies the wintun download; update-server.sh prunes only what it staged"
  - id: spec-315
    resource: https://github.com/idchrono/id-network/issues/315
    title: 'Server safety — the server address is auto-detected by the IP-echo probe only (no client-traffic source); one startup Warn when nothing is known'
  - id: issue-322
    resource: https://github.com/idchrono/id-network/issues/322
    title: 'macOS: serve the session resolver on loopback:53 and point the system DNS at it so domain rows see real traffic — the DNS-redirection sentence names the active-service override instead of a pf block'
  - id: spec-254
    resource: https://github.com/idchrono/id-network/issues/254
    title: "macOS leak guard, DNS redirect and exit NAT load runtime pf anchors under com.apple/* — cleanup-routing flushes them and only strips a pre-#254 /etc/pf.conf marker block"
  - id: spec-252
    resource: https://github.com/idchrono/id-network/issues/252
    title: "Remove the built-in Let's Encrypt subsystem — the --tls-* deploy pins and the public :443/:80 host are gone (a unit still passing the pins exits 2 → install-service --force), the unit's bind-capability grant leaves on that rewrite, and open-firewall.sh keeps no 80/443 pair"
  - id: spec-236
    resource: https://github.com/idchrono/id-network/issues/236
    title: "Server CLI slim-down — deploy surface sync: install-service renders --web-port and writes IDNET_WEB_TRUST_PROXY as Environment=; bind/trust-proxy/public-IP/downloads edited in the Web UI (settings.json); --log-level default warn; update-server.sh --keep-stage + post-publish artifact pruning; breaking for old units that pass the removed flags"
  - id: spec-234
    resource: https://github.com/idchrono/id-network/issues/234
    title: 'Downloads page: downloadable server binary + one-command server install — build.sh --release also emits idnet-server-linux-x64/-arm64, and the /downloads/install-server.sh bootstrap installs/updates the server over https'
  - id: spec-220
    resource: https://github.com/idchrono/id-network/issues/220
    title: 'Join/config fetch: reject plain-http URLs to non-private addresses (TLS-or-LAN transport guard)'
  - id: issue-205
    resource: https://github.com/idchrono/id-network/issues/205
    title: 'Service mode re-imports --config on every start: a deleted profile is resurrected and auto-connected after self-update / restart'
  - id: spec-202
    resource: https://github.com/idchrono/id-network/issues/202
    title: "Deploy scripts: git-keyed build reuse (client .idnet-client.built marker), RID-honest pre-seed (.server.<rid> stashes), --no-macos/--no-windows deploy builds; guarded by scripts/tests/deploy-build.test.sh"
  - id: spec-189
    resource: https://github.com/idchrono/id-network/issues/189
    title: "Strip the built-in internet exit: the server's embedded mesh node loses the gateway role (device exit-node → server)"
  - id: plan-132-per-platform-retention
    resource: https://github.com/idchrono/id-network/issues/132
    title: "Client updates: the publisher retains one latest artifact per platform and skips a byte-identical publish (nothing changed → no upload, no stamp, manifest untouched)"
  - id: plan-server-ux-silent-state-traps
    resource: https://github.com/idchrono/id-network/issues/81
    title: "Server UX 1/4: eliminate silent-state traps — generated server admin code persisted 0600 to <data>/web-token (Warn names the path, never printed)"
  - id: plan-downloads-on-web-port
    resource: https://github.com/idchrono/id-network/issues/40
    title: Client updates 404 behind Nginx Proxy Manager
  - id: plan-per-client-keys
    resource: https://github.com/idchrono/id-network/issues/17
    title: "Per-client keys: replace the network pre-shared key with Noise IK client↔server sessions (import-only profiles)"
  - id: spec-215
    resource: https://github.com/idchrono/id-network/issues/215
    title: 'Self-installing client and server: install/update from the downloads page and retire the install/deploy scripts'
  - id: server-install
    resource: src/IdNet.Server/Install/ServerInstallService.cs
    title: idnet-server install-service / uninstall-service — root by default (#461; --run-as for a service user), data dir, 0600 web.env (token via stdin), systemd unit with ReadWritePaths= for the root unit, enable/start; re-run = in-place update
  - id: restore-command
    resource: src/IdNet.Server/Install/RestoreCommand.cs
    title: idnet-server restore — host-side restore (stop, safety copy, extract, chown, start)
  - id: plan-join-link-origin
    resource: https://github.com/idchrono/id-network/issues/13
    title: 'Server web: build the join-link URL from the request origin so it works behind Nginx Proxy Manager'
  - id: logging-engine
    resource: src/IdNet.Core/Logging/IdNetLogging.cs
    title: IDNET_LOG_LEVEL, default debug, console minimum max(info, level), flag-over-env resolution
  - id: server-program
    resource: src/IdNet.Server/Program.cs
    title: server --log-level / IDNET_LOG_LEVEL; masked admin code log lines, weak-code Warn, forwarded-headers trust list (plan admin-public-exposure-hardening; the flag became the trust-proxy setting in #236)
  - id: client-cli
    resource: src/IdNet.Client.Core/Cli/CliOptions.cs
    title: desktop client --log-level / IDNET_LOG_LEVEL

  - id: open-firewall-script
    resource: scripts/open-firewall.sh
    title: default-deny host firewall run on the target — ufw (ssh plain allow first, idnet ports, in on idnetE* — no downloads port since #40, --trust-proxy → web port, default deny incoming / allow outgoing, enable last), else firewalld permanent rules + trusted zone + rich rules, else a manual note; --dry-run (plan vps-external-security-hardening); --tcp/--udp required, an unknown ssh port refused instead of a 22 fallback, run without an outer sudo — it elevates each firewall call itself (#424)
  - id: build-script
    resource: scripts/build.sh
    title: --release emits the canonical client AND server artifact names + .release-stamp; the git-keyed reuse markers live here now (spec #215, server names spec #234); the APK's release signing from IDNET_ANDROID_* inputs, --sign-android + the apksigner signer check and the versionCode derived from the version stamp (spec #405)
  - id: plan-remove-compat
    resource: https://github.com/idchrono/id-network/issues/5
    title: Remove all backward-compatibility and migration code
  - id: issue-192-server-web-host
    resource: https://github.com/idchrono/id-network/issues/192
    title: 'Server web UI: opt-in bind address with deploy and firewall support (replaced by the Web UI bind setting in #236 — no deploy flag anymore)'
---

# Deploy and run

How to run the server (the standalone **`idnet-server` binary under systemd** — the only deploy form), add clients,
and join nodes. Both binaries come from [`scripts/build.sh`](../../scripts/build.sh) (`artifacts/idnet-server`,
`artifacts/idnet-client-linux`, plus `artifacts/idnet-client-android.apk`) — they bundle the .NET runtime, so target hosts need
no dependencies installed. Clients are added through the server's **web UI** rather than by distributing a shared
secret.

> **TL;DR flow:** install the server with `INSTALL.md`'s `install-server.sh` one-liner (or scp a built
> `idnet-server` and run its `install-service`; no secret to supply — the server mints its own key) → open the web UI → **Add device** → a **one-time join link** + QR appear → open/scan the link (phone:
> "Open in idnet app"; Linux: `idnet-client-linux --config <link>`). This is the ONLY join flow — every device is a
> per-client record minted by the server; a config without a node key is refused. The deployed server
> gives you coordination, relay and the admin UI in one SSH trip; the web UI also answers on the mesh
> via its own `server` node, and that node is the mesh's built-in internet exit — always claiming the gateway
> role, effective once you approve its device in the web UI (Devices). Releases ALSO ride GitHub Actions: pushing a
> version tag on a commit of `master`'s first-parent chain builds every platform and publishes a GitHub Release whose
> signed `manifest.json` is the official update feed (spec #378; releases are cut only from `master` — a tag on
> `develop` or any other commit is refused without publishing) — since spec #461 the **only**
> update source: clients update from it by themselves and the server updates itself from the web UI's **Server
> updates** card; pull requests get a verification build + tests with no publishing
> ([Release via GitHub Actions](#release-via-github-actions-the-official-client-update-feed-spec-378)). Moving an
> existing deployment over is a one-time, ordered step:
> [Moving to GitHub-only updates](#moving-to-github-only-updates-spec-461).

## 0. Build (any dev machine)

```bash
# both binaries (self-contained single-file):
./scripts/build.sh                            # -> artifacts/idnet-server + artifacts/idnet-client-linux (+ idnet-client-android.apk when an android toolchain is present; --android / --no-android)
# or the release layout (canonical names + .release-stamp) — what the release workflow builds:
./scripts/build.sh --release --out release
# version is YYYY.MM.DD.HHMMSS, stamped inside each binary via InformationalVersion (not in the file name);
# pin with --version V or $BUILD_VERSION if you want reproducible builds.
```

The APK a local build produces is signed with this machine's **SDK debug key** — fine for sideloading onto your own
test device, never for distribution: it cannot update a phone that runs a release APK, nor can a release update it
([APK signing](#apk-release-signing-spec-405)). `build.sh` release-signs the APK instead when all three signing inputs
are set (`IDNET_ANDROID_KEYSTORE`, `IDNET_ANDROID_KEY_ALIAS`, `IDNET_ANDROID_KEYSTORE_PASS`; some but not all is
refused before anything is published), and `--sign-android` makes that mandatory — the release workflow's mode. Every
APK build passes a versionCode derived from the version stamp (`-p:ApplicationVersion`); a version that is no
`YYYY.MM.DD.HHMM[SS]` stamp (`--version dev`) gets versionCode 1 with a note, and is refused under `--sign-android`.

## Release via GitHub Actions (the official client update feed, spec #378)

Pushing a version tag builds every release platform in ONE pass and publishes a GitHub Release whose signed
`manifest.json` becomes the **official update feed** — the built-in root (`UpdateFeeds.OfficialRoot`) every client
and, since spec #461, the server itself check — the only update source ([official update feed](../features/client-updates/official-update-feed.md)).
A release is cut **only from `master`**: a tag on a commit of `master`'s first-parent chain publishes the **stable**
release (the one `releases/latest` serves); a tag on `develop` — or any other commit — is refused without publishing
(there is no prerelease/dev channel).
Pull requests instead get a **verification build + tests with no publishing** — `.github/workflows/ci.yml`, which also
re-verifies `develop` on every push (post-merge, and it seeds the default-branch caches every PR run can restore) and
runs on manual dispatch: since [#395](https://github.com/idchrono/id-network/issues/395) the gates run as parallel
jobs — `dotnet-tests` (the android workload + the TMPDIR-pinned `dotnet test` behind a NuGet cache; #395 first shipped
this gate without the workload, but the suite's restore graph walks `IdNet.Client.Core`'s android TFM — no RID in this
job, so both TFMs sit in the graph — and restore fails NETSDK1147 without it, so the step is back), `web-ui-tests`
(both vitest suites concurrently, Node 24, then the two eslint gates — `npm run lint --workspace
@idnet/client-ui` (#559) and `npm run lint --workspace @idnet/server-ui` (#587): the lint debt grew invisible while
it lived outside CI),
`release-build` (the android workload + the verification build),
`script-tests` (`scripts/tests/run-all.sh` — every hermetic `scripts/tests/*.test.sh` harness: the `build.sh
--release` layout, the GitHub Release install bootstraps, `open-firewall.sh`, the `.githooks/pre-commit` hook (#423);
the server-rendered bootstrap and `update-server.sh` harnesses were deleted with their subjects in #461 — the job
runs on Node 24 via `setup-node` since #567, when `ui-compare.test.sh` — the hermetic harness of the visual-check
`--compare` machinery — made the harness set node-dependent; the runner's job PATH carries no node otherwise — plus
`shellcheck --severity=warning` over `.githooks/pre-commit`, `install/*.sh`, `scripts/*.sh` and
`scripts/tests/*.sh` (#425; the server-rendered templates under `src/IdNet.Server/Web/installers/` hold placeholders
that are not valid shell until rendered, so they stay out of scope, and shellcheck ships with the runner host)
and `script-tests-windows` (the `install.ps1` harness on a Windows runner) — fanned into the `verify` aggregator (it
fails on any gate result other than success; a new gate only joins its `needs`). The four Linux test/build gates
(`dotnet-tests`, `web-ui-tests`, `release-build`, `script-tests`) and the `verify` aggregator run on the repository's
**self-hosted runner fleet** through `runs-on: [self-hosted, linux, x64, idnet]` — the `idnet` label matches every
runner of the fleet (`github-runner-1..4` at the time of writing, all online; the live source is the runners API,
`gh api repos/idchrono/id-network/actions/runners`), each labelled `self-hosted`, `Linux`, `X64`, `idnet`. GitHub
assigns each queued job to an idle runner, so the Linux gates run in parallel — wall-clock is bounded by the slowest
gate while runners are idle, not the sum of the gates (the single-runner shape that queued the gates behind each
other was retired on 2026-12-24, when its registration was deleted). `script-tests-windows` stays on GitHub-hosted
`windows-latest` (no Windows self-hosted runner exists), while `verify` (a pure `jq` pass over `toJSON(needs)` — no
checkout and none of the host's caches; `jq` ships with the host) runs on `idnet` too since it only starts after
every gate finished. `release.yml` also runs on the `idnet` fleet (`runs-on: [self-hosted, linux, x64, idnet]`): it
only triggers on a tag push, never on an untrusted fork PR, and uses the runner host's persistent caches.
**The fleet image does not guarantee CLI tools on PATH** — `gh` was absent (the `2026.12.25.2110` release run built
every artifact and signed the manifest, then died at `gh release create` with `gh: command not found`) — so a
workflow that needs a tool installs its own pinned copy instead of assuming the host provides it: the pattern PR
#574 established in `release.yml` (a sha256-checked gh tarball installed only when PATH lacks `gh`). Since
the repository is public, the fork-PR approval policy is `all_external_contributors`: a workflow from a fork PR runs
only after the maintainer approves it, never automatically on the host. **Caches live on each runner host's own
persistent directories, not the GitHub Actions cache**, so a run on a warm host costs almost no dependency traffic:
`dotnet-tests` has no `actions/cache` step for NuGet — `~/.nuget/packages` persists across jobs on the host and
`dotnet test` restores from the local global-packages folder, whereas the GitHub cache used to download its ~135 MB
archive into that same folder on every run (and upload a fresh one whenever the key changed). `web-ui-tests` pins
`NPM_CONFIG_CACHE=$RUNNER_WORKSPACE/.npm-cache` (via `GITHUB_ENV`, runner-neutral instead of a hard-coded host path)
and does **not** use `setup-node`'s `cache: npm`: the
GitHub cache would fetch (and re-upload on a miss) a ~50 MB archive per run, while the local cache dir — populated by
the job's first `npm ci`, never the developer's multi-gigabyte `~/.npm` — already holds every package, and
`npm ci --prefer-offline --no-audit --no-fund` installs from it without registry or audit round-trips (a package
missing from the cache is still fetched). History: before the cache dir was pinned, `setup-node` keyed this host's
cache by `/home/idchrono/.npm` (the cache version hashes the absolute cache path, so the GitHub-hosted cache under
`/home/runner` never restored) and its post step tried to upload that whole 6.6 GB cache (2.5 GB compressed, which
stalled the queued gates; the run was cancelled). Both android-workload steps run `dotnet workload list` first and
call `dotnet workload install android` only when the workload is missing: the persistent SDK in `~/.dotnet` already
carries it, and a bare install queries the workload feed for updates on every run. No workflow uses the GitHub Actions
cache any more — `release.yml` runs on the same fleet and pins the same `$RUNNER_WORKSPACE/.npm-cache` per host; the
node cache entries the earlier self-hosted runs created were deleted. The repository ruleset (`develop` +
`master`, no bypass actors) requires `verify` from GitHub Actions for every merge — a repository setting, which the
workflow cannot enforce itself — so every PR, the release's `develop` → `master` PR and the `master` → `develop` sync
PR included, merges only once its CI run is green (repository auto-merge is off), and renaming the job blocks every
merge until the ruleset names the new check.
The .NET SDK comes from the root `global.json` (10.0.100, `rollForward: latestFeature`), which `setup-dotnet` installs
and the CLI honours — without it the runner's newest preinstalled SDK (11.x) silently built everything. Every job has
a `timeout-minutes` ceiling; the `concurrency` group cancels superseded PR runs and never a `develop` run.
Wall-clock is bounded by the slowest gate while the fleet's runners are idle (the dotnet suite dominates, ~6 min);
with more gates queued than idle runners, the surplus waits for a runner to free up.
`release-build` runs `scripts/build.sh --release --android`; its `fetch_wintun` download bounds the `curl` transfer with
`--connect-timeout 30 --max-time 120` and the `wget` fallback with `--connect-timeout=30 --read-timeout=30 --tries=2`
([#575](https://github.com/idchrono/id-network/issues/575) — the unbounded fallback held the 2026-12-25 `release-build`
to its full 30-minute job timeout on a stalled `wintun.net` response), so a stalled `wintun.net` response fails the
gate instead of holding its runner (and the gates queued behind it when no idle runner is left).
The workflow does not deploy to the VPS: a running server finds the release itself (its ~6 h check, or **check now**
on the Maintenance page's **Server updates** card) and installs it on the admin's press
([server self-update](../features/server-web-ui/server-self-update.md)); a host that cannot self-update is updated
with `INSTALL.md`'s `install-server.sh` or the release's `idnet-server-linux-x64` asset.

**One-time key mint (operator).** Generate a 32-byte Ed25519 seed, take its public half
(`UpdateSigning.PublicHex(seed)`) and paste it into `UpdateFeeds.OfficialReleasePublicKeyHex`; the seed goes into the
GitHub secret `IDNET_RELEASE_SIGN_KEY` plus an offline backup — only the public half ever enters the repository.
The repository is public — a prerequisite of the feed: private-repo release assets are not downloadable without a
token, and since #461 there is no fallback source: a private repository would leave every client and the server with
no update path.

**One-time APK release keystore mint (operator, spec [#405](https://github.com/idchrono/id-network/issues/405)).**
Every published APK is signed with ONE persistent release key, so installed phones update in place (Android refuses an
update signed by any other key). Mint it once, beside the manifest key:

```bash
keytool -genkeypair -v -keystore idnet-release.p12 -storetype PKCS12 -alias idnet-release \
        -keyalg RSA -keysize 4096 -validity 10000 -dname "CN=idnet release"
base64 -w0 idnet-release.p12                                  # -> the secret IDNET_ANDROID_KEYSTORE_B64
keytool -list -v -keystore idnet-release.p12 -alias idnet-release   # -> the certificate's SHA256: line
```

1. Store the base64 text as the GitHub Actions secret **`IDNET_ANDROID_KEYSTORE_B64`** and the keystore password as
   **`IDNET_ANDROID_KEYSTORE_PASS`** (PKCS12 has one password; the key alias is fixed in the workflow as
   `idnet-release`).
2. Keep `idnet-release.p12` and its password in the **offline backup next to the manifest seed**. A lost keystore
   forces the one-time uninstall below on every phone again; a leaked one lets someone sign APKs that install over
   users' builds — the in-app updater still installs only what a manifest signed by the release key offers (the
   [#210 trust gate](../features/client-updates/client-self-update.md#trust-model-one-origin-the-official-feeds-manifest)),
   so the APK key alone cannot push an update.
3. **Commit the certificate's SHA-256** as `IDNET_ANDROID_CERT_SHA256` in `.github/workflows/release.yml` (the build
   step's `env:`; public, colons and upper case accepted). The workflow **fails closed** while the value is empty
   (`::error::IDNET_ANDROID_CERT_SHA256 in .github/workflows/release.yml is empty …`) — no APK is published whose
   signer nothing pins. Minted 2026-12-22: the digest is committed and both secrets exist.

Until the secrets exist a release run stops at the keystore step (`::error::the secret IDNET_ANDROID_KEYSTORE_B64 … is
not set`) and publishes nothing. The workflow reads the digest from the **tagged commit**, so the first release-signed
release is a tag on a commit that already carries it: a re-run on the same tag recovers a missing secret, but a tag
whose commit has the empty digest stays red — tag a newer commit. `ci.yml` stays secret-free: its `release-build`
gate builds a debug-signed APK.

Per release:

```bash
# the tag IS the version stamp — YYYY.MM.DD.HHMM, NO 'v' prefix (clients compare stamps ordinally,
# and GitHub serves the assets at releases/download/<tag>/<file>). Tag a commit of master's first-parent chain
# — normally the branch tip, a PR merge commit; releases are cut only from master, so the guard refuses a tag
# on develop or any other commit.
git tag 2027.01.15.1200 && git push origin 2027.01.15.1200
```

A `v`-prefixed tag starts the workflow but fails at the tag-shape guard: the trigger admits `v[0-9]*` only so the
guard can refuse it visibly (#426) — before that, a `v…` tag started no run at all, and the guard's error could never
fire. The run goes red with `release tag 'v…' must match YYYY.MM.DD.HHMM with no 'v' prefix` and publishes nothing;
delete the tag (`git push --delete origin <tag>`) and push the bare one.

`.github/workflows/release.yml` then runs on the tag on the `idnet` runner fleet (`[self-hosted, linux, x64, idnet]` — every platform cross-compiles from Linux via
`scripts/build.sh`): tag-shape guard (`^\d{4}\.\d{2}\.\d{2}\.\d{4}$`) → **channel guard** (`git rev-list
--first-parent origin/master`: the tagged commit must lie on `origin/master`'s first-parent chain — releases are cut
only from master; a tag on `develop`'s chain, or anywhere else, stops the run without publishing; first-parent, not
ancestry, because the `develop` → `master` release PR makes every `develop` commit an ancestor of `master` — and the
sync PR the reverse — so a plain-ancestry check would publish a `develop` tag, or a re-run of one, as stable) →
the pinned gh CLI step (a sha256-checked tarball of gh 2.108.0 installed into a runner-owned dir via `GITHUB_PATH`
only when `PATH` lacks `gh` — the fleet does not guarantee it; it runs before the guards, so a bad install fails the
run before the build starts) → `dotnet test tests/IdNet.Tests -c Release` + the two vitest suites +
`scripts/tests/run-all.sh` (the release gate — the SDK from `global.json`, Node 24; `TMPDIR` is pinned to the
runner-owned temp dir as a belt-and-braces — since [#504](https://github.com/idchrono/id-network/issues/504) every
state-file test fixture creates its own owned subdirectory under the temp root (`TestTempDir`), so the stores' 0700
dir chmods never target the temp root itself and the suite passes pinned or unpinned) → the APK release
keystore is decoded from `IDNET_ANDROID_KEYSTORE_B64` into `$RUNNER_TEMP/idnet-release.p12` under `umask 077` (an
unset secret or an empty result → `::error::`, the run fails) → ONE
`./scripts/build.sh --release --version "$TAG" --android --sign-android --out release` pass (the 6 canonical
release artifacts: 4 desktop/Android clients, the OpenWrt arm64 client, `idnet-server-linux-x64`; the signing inputs
come from the step's `env:` — `IDNET_ANDROID_KEY_ALIAS: idnet-release`, the password from `IDNET_ANDROID_KEYSTORE_PASS`,
the pinned `IDNET_ANDROID_CERT_SHA256`, empty → the step fails before building) → the keystore file is deleted
(`if: always()`) →
`tools/IdNet.ReleaseManifest` signs `manifest.json` with `IDNET_RELEASE_SIGN_KEY` (sha256 + size of the released bytes,
absolute `releases/download/<tag>/<file>` URLs) → `gh release create "$TAG" --latest release/*` (every release is an
ordinary/stable one — there is no prerelease channel) — the release carries the 6 canonical artifacts (+ the original `idnet-server`) + `manifest.json`;
`.release-stamp` stays out (GitHub renames an asset whose name starts with a dot, so it used to land as a meaningless
`default.release-stamp`). A red run publishes nothing — `gh release create` is the last step — so a gate that failed
on a flake is recovered by re-running the workflow on the same tag (Actions → the run → Re-run jobs); no new tag.

Notes: **stable only** — every release is cut from `master` and is an ordinary release, which `releases/latest` (the
official feed's root) serves; there is no prerelease/dev channel — a tag on `develop` or any other commit is refused
without publishing, so the official feed only ever points at stable builds; **linux-arm64 and
server-linux-arm64 are out of the release by decision** (returning one is one CI pass + a manifest entry + a row in
the tool's table, nothing else — such machines record the `no-artifact` outcome and silently stay up-to-date); the
release key is long-lived — a clean rotation needs a future `nextKey`-aware build (the manifest carries a single
`signature` field), so rotation is a multi-step migration. The signed manifest is also what the GitHub install scripts
read: the root `INSTALL.md` and `install/install*.sh|ps1` (spec #386) download the latest release's artifact for the
host, verify its SHA-256 and run its `install-service` ([install and update](../features/client-updates/install-service.md#github-release-install-scripts-and-installmd-spec-386)).

### APK release signing (spec #405)

- **What `--sign-android` guarantees.** `build.sh` refuses, before any `dotnet publish`, a missing signing input
  (naming it), a keystore path that is no readable file, or a version that is no `YYYY.MM.DD.HHMM[SS]` stamp. The
  passwords reach MSBuild only in its `env:NAME` form (`-p:AndroidSigningStorePass=env:IDNET_ANDROID_KEYSTORE_PASS`,
  `-p:AndroidSigningKeyPass=env:IDNET_ANDROID_KEY_PASS` — the key password defaults to the keystore password), never
  on a command line or in the log; that form supports only the `apk` package format, hence
  `-p:AndroidPackageFormats=apk`. After the publish the newest `$sdk/build-tools/*/apksigner verify --print-certs`
  checks the APK: a `CN=Android Debug` signer, or a `Signer #1 certificate SHA-256 digest` other than
  `IDNET_ANDROID_CERT_SHA256`, is refused and leaves no `idnet-client-android.apk` in `--out`.
- **versionCode.** The version stamp read as a mixed-radix number, seconds dropped:
  `((((Y−2024)×12 + (M−1))×31 + (D−1))×24 + H)×60 + Min` — `2026.12.21.0620` → `1591580`. Every digit stays below its
  radix, so the code grows with the stamp (across a year end too) without calendar arithmetic; Android can now order
  builds. Results outside 1…2,100,000,000 are refused. The csproj's `ApplicationVersion` `1` is only the IDE default.
- **Self-built APKs conflict with release installs.** An APK built on any machine without the release keystore — the
  SDK debug key, or any other key — carries a different signer: Android refuses it as an update of a release-signed
  install (`STATUS_FAILURE_CONFLICT`, shown on the app's Updates page as "conflicts with the installed app — usually a
  different signing key; uninstalling idnet deletes this device's profile, so reinstalling needs a new join link from
  your server"), and a later release refuses to update it in turn. Phones must therefore install **the release's own
  APK** (`idnet-client-android.apk` from the [latest release](https://github.com/idchrono/id-network/releases/latest));
  self-built APKs are for test devices only ([Android test device](android-test-device.md)).
- **One-time switch from debug-signed releases.** Every release before the first release-key-signed one
  (`2026.12.21.0620` and `2026.12.21.1958`) was debug-signed with a key minted per run, so a phone running one of
  them must **uninstall idnet once** before installing a release-key-signed APK. Uninstalling deletes the device's
  profile and node key (`android:allowBackup="false"`), so issue a new join link from the web UI and delete the old
  device there ([`INSTALL.md`](../../INSTALL.md) carries the same note). Later releases update in place from the
  app's **Updates** page.

## 1. Install the clients

The primary path is [`INSTALL.md`](../../INSTALL.md) on GitHub: one copyable command per platform — `install.sh` for
Linux (x64/arm64) and macOS Apple Silicon, `install.ps1` for Windows x64 (elevated), `install-server.sh` for the Linux
server and `install-openwrt.sh` for OpenWrt (arm64, root shell — an x86_64 router is refused explicitly since #394) —
pinned to the stable `master` branch. Each static
script reads `https://github.com/idchrono/id-network/releases/latest/download/manifest.json`, verifies the artifact's
sha256 and runs the binary's own `install-service`, which installs the client as a system service or updates an
existing install in place; re-running the same command updates it
([install and update](../features/client-updates/install-service.md)). The server hosts no downloads since spec #461
(its `/downloads/` page and `/downloads/install*.sh` routes are gone). A manual
`scp` of the built binary still works for a machine with no GitHub access (`chmod +x` it there; `--config <link>` to
enrol).

## 2. Start the server (on the VPS)

Open **both** TCP and UDP for the control/data ports in your firewall (defaults `7443`) — `scripts/open-firewall.sh` does it on the
host as part of a default-deny setup, see [Host hardening](#host-hardening-server-vps). The server needs **no
shared secret** to admit clients (they are minted in the admin UI): on first start it mints its own X25519 key
(`<data>/server-key.json`) and every client authenticates it in a per-client session handshake — see
[Per-client session keys](#per-client-session-keys-server-key-file-and-reissuing-configs).

Install the server with the `INSTALL.md` one-liner — it reads the official release manifest, verifies the
`idnet-server-linux-x64` artifact and runs its `install-service` (flags after `sh -s --`):

```bash
curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install-server.sh | sudo sh
curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install-server.sh | sudo sh -s -- --force --web-port 8787
```

or by hand from a local build (a host with no GitHub access):

```bash
./scripts/build.sh --release --out release          # server (idnet-server + copied idnet-server-linux-x64/-arm64) + desktop clients under canonical names (one Linux RID per pass)
scp release/idnet-server root@1.2.3.4:/tmp/
ssh root@1.2.3.4 'sudo /tmp/idnet-server install-service'                    # root unit, data dir, enable + start
```

`scripts/update-server.sh` and `idnet-server publish-release` were deleted by spec
[#461](https://github.com/idchrono/id-network/issues/461): the server hosts no client artifacts, so there is nothing
to publish to it.

- **`install-service`** (`src/IdNet.Server/Install/ServerInstallService.cs`) does what the deleted shell installer did:
  copies the binary to `/usr/local/bin/idnet-server`, runs the service **as root by default** since #461 (no service
  account; `chown -R root:root` of the data dir — `--run-as USER` keeps an unprivileged account, which can check for
  updates but not install them), creates `/var/lib/idnet` + `bundle-extract`, the optional `/etc/idnet/web.env` (0600;
  the token comes from `--web-token-stdin` — or `--web-token-file` — never argv, #211), the `idnet-server.service` unit
  (rendered by the shared `IdNet.Core.Install.SystemdUnit`; the root unit carries `ReadWritePaths=<prefix>` so the
  server can replace its own binary), then `daemon-reload` + `enable --now` and a post-start health check (#444): a
  bounded `is-active` poll, then two `systemctl show` samples five seconds apart that must agree on `active/running`
  with the same `MainPID` and `NRestarts` — a unit that never activates, or that crash-loops in between, fails the run
  (exit 1, stderr names `journalctl -u <unit>`) instead of printing the success line.
  `--web-port [PORT]` / `--web-port off`, `--trust-proxy` (repeatable), `--tcp`, `--udp`, `--data`, `--run-as`,
  `--prefix`, `--unit`, `--force`, `--dry-run`; the retired `--dl` / `--no-dl` / `--dl-dir DIR` are accepted and
  ignored with a warning. Re-running it **updates the binary and restarts the service while keeping state, unit and
  env file**; `uninstall-service` removes it, and `--purge-data` (#443) also deletes `/etc/idnet`, the state dir the
  installed unit runs (its `--data` unless `--data` is given), every `<data>.pre-restore-*` restore safety copy and
  every `.<name>.restore-*` staging leftover — keeping and naming the archives of an external backup dir as credential
  copies — and exits 1 naming every path it could not delete
  ([install and update](../features/client-updates/install-service.md#server-install--update)).
- **One `--release` pass covers the server and one Linux RID's clients**; a second pass
  (`--release -r linux-arm64 --out release`) adds that client and merges `.release-stamp`. macOS/Windows cross-builds
  ride the first pass as before — and since spec #380 the OpenWrt musl cross-build (`idnet-client-openwrt-arm64`,
  `linux-musl-arm64`; arm64-only since #387 dropped the x64 build) rides every pass too (`--no-openwrt` skips it),
  its `openwrt-arm64` key joining `.release-stamp`. Reuse markers (server binary + release stamp) now live in `build.sh`, keyed by the
  clean HEAD commit. The pass also **copies** `idnet-server` to the canonical artifact name for its RID
  (`idnet-server-linux-x64` / `idnet-server-linux-arm64`, spec #234) — a copy, not a rename, so `install-service` still
  finds the plain `idnet-server` in the release dir; the merged `.release-stamp` RID set then carries the `server-*`
  names alongside the client ones.
On the target itself `./idnet-server install-service` re-runs the same install/update path (`--dry-run` previews). The unit runs as **root**
by default since #461 (no key file to supply — see above), confined by the unit: the capability bounding set is
`CAP_NET_ADMIN` alone, `NoNewPrivileges=true`, `ProtectSystem=full` + `ProtectHome=true` with `ReadWritePaths=` for the
binary's directory only, and `DeviceAllow=/dev/net/tun rw` for the embedded mesh node (the server's one mesh member —
device `server`). The server always joins its own mesh as the mesh's **built-in internet
exit** ([#334](https://github.com/idchrono/id-network/issues/334)): the gateway claim is advertised on every
registration and the host forwards + MASQUERADEs the mesh's internet traffic, but the role is effective only after
the operator approves the `server` device in the web UI (Devices) — the same #213 toggle that later revokes it (the
coordination-only control). The web UI answers on its overlay IP either way. External exit-role clients remain a
supported alternative or addition
([External exit gateway & full tunnel via services](#external-exit-gateway--full-tunnel-via-services) below).

- **Forwarding persistence.** `install-service` writes the server's own `/etc/sysctl.d/90-idnet-server.conf`
  (`net.ipv4.ip_forward=1`, 0644, idempotent) and applies the runtime value best-effort; `uninstall-service` removes
  that drop-in, reverts `net.ipv4.ip_forward=0` only when it existed (its presence is the ownership proof) and then
  drains the `IDNET`/`IDFWD` chains — all after `systemctl disable --now`. The file is deliberately not the client's
  `/etc/sysctl.d/90-idnet.conf`, so a client uninstall on the same host cannot remove the server's persistence.
  `install-service --exit-node` remains the CLIENT role's separate drop-in (below).
- **VPS sizing**: relay traffic crosses the server once per hop like any relay design, and once the built-in exit is
  approved its full-tunnel traffic is decrypted and NATed here as well (one extra decrypt/NAT per frame for those
  flows). The per-minute stats counters
  (debug lines in `<data>/idnet.db` and the admin Logs tab while the [log level](#log-level) is `debug`), the
  `[server-node] nat on: …` startup line and [`GET /api/server/mesh`](../server/web-api-contract.md#get-apiservermesh--the-embedded-nodes-status-and-exit-admin)
  show whether the node is up and its NAT installed.

- The **server address** stamped into new configs (their `server` field) is auto-detected by an IP-echo probe only —
  client traffic is never a source ([#315](https://github.com/idchrono/id-network/issues/315)); pin it on the Web UI
  `server access` card (`PUT /api/settings/public-ip`, live) or with env `IDNET_PUBLIC_IP` when auto-detection cannot
  work (CGNAT, no egress). Without egress and without a pin the address stays unknown: the server logs one startup Warn
  (`public address: unknown — set the public IP on the Server access card (or IDNET_PUBLIC_IP); …`) and new configs
  fall back to the address you browse the admin UI from.
- The web UI **binds the host's loopback by default** (127.0.0.1:8787) — reach it with `ssh -L 8787:127.0.0.1:8787 vps`
  (deliberately never public by default). Moving the bind off loopback is a **Web UI setting** since
  [#236](https://github.com/idchrono/id-network/issues/236) (the `server access` card bind section writes `webHost` into
  `<data>/settings.json`; it applies on the NEXT `systemctl restart idnet-server` — there is no bind flag or env — and
  refuses on save any address this host does not carry, the embedded node's own overlay IP and `::` without IPv6, so a
  typo or a vanished LAN address cannot be saved in the first place, [#409](https://github.com/idchrono/id-network/issues/409));
  if a saved non-loopback address stops binding anyway (a moved DHCP lease, a removed interface) the next start does **not** exit 1:
  it logs one Error `web bind: cannot listen on <ip>:<port> (<reason>) — serving the admin ui on 127.0.0.1; …`, serves on
  loopback instead and the card shows the `bind failed` notice with the reason until a new address is saved and the
  server restarted —
  plain HTTP, so front it with TLS and keep 2FA on, and remember a
  default-deny `scripts/open-firewall.sh` still keeps the port closed unless you allow it. Since plan
  [#83](https://github.com/idchrono/id-network/issues/83) the startup banner itself spells the recipe under the
  `web ui` line: `(remote access: ssh -L <port>:127.0.0.1:<port> <host>  then open http://127.0.0.1:<port>)`, with
  `<host>` a literal the operator replaces. The pinned admin token is the only guard; pin one at install with
  `--web-token-stdin` / `--web-token-file` (sent over ssh stdin, never argv/logs) — on the target it lands in
  **`/etc/idnet/web.env`** (`0600 root:root`, written atomically); units read it via `EnvironmentFile=-/etc/idnet/web.env`,
  so it appears in no `ExecStart` / `ps` anymore. The token is written byte-identical `IDNET_WEB_TOKEN=<token>`
  unquoted unless it holds whitespace, a quote, a backslash, a backtick or `$` — then it is double-quoted with
  backslash escapes for exactly those four characters (the set systemd's env-file parser unescapes inside double
  quotes), so the pinned code survives the round trip; a token or a `--data`/`--trust-proxy` value carrying a control
  character is refused at parse time (exit 2), nothing installed (#441).
  Without a pinned code the server generates one, logs it **masked**
  in every log line (`admin code: S3cr…` — first 4 chars + …) and persists it 0600 to **`<data>/web-token`** (one
  startup `Warn` names the path; the file is re-minted on every unpinned start —
  [#81](https://github.com/idchrono/id-network/issues/81)): still pin your own to keep one code across restarts. An operator-supplied code under 16 chars warns once at startup (≥32 random recommended).
  Exposing the UI publicly over HTTPS is documented in
  [web-admin-public-exposure](web-admin-public-exposure.md) — **Nginx Proxy Manager** in front of the loopback port
  (the built-in TLS path was removed in [#252](https://github.com/idchrono/id-network/issues/252); the guide's
  removal note covers the upgrade). Trusted proxies are set per deploy with repeatable
  `idnet-server install-service --trust-proxy <IP|CIDR>` — on a `--force` unit rewrite they land in one
  `Environment=IDNET_WEB_TRUST_PROXY=…` line (the runtime list is edited live on the Web UI `server access` card).
- **Backups** are a server feature in the web UI (schedule/retention, Create now, Download) — the archive is a
  full credential dump of `/var/lib/idnet` (0600, sha-256 in the listing) except deliberate exclusions: the backup
  directory itself, root-level `security.json` (the TOTP secret; restoring brings the web admin up with 2FA OFF —
  re-enroll via the Security tab or `--web-totp-reset`), the root-level `tls/` directory (leftover keys from the
  removed built-in TLS feature), the root-level `bundle-extract/` directory (a regenerable single-file payload extract
  cache, never a credential, [#248](https://github.com/idchrono/id-network/issues/248)), any stray `*.tmp` file at
  any depth (the stores write atomically via tmp+rename, so a leftover is never the live copy), and the live SQLite
  store `idnet.db*` (logs + traffic/host metrics; a hot WAL database cannot be archived consistently), so a restored
  node comes up with **empty logs and empty dashboard history**. Restore it with
  `sudo idnet-server restore idnet-backup-….tar.gz` on the host (stop → safety-copy the data dir to
  `/var/lib/idnet.pre-restore-<stamp>` → extract → fix ownership → start).
- **Update** = the Maintenance page's **Server updates** card since #461: the server checks the official feed at
  start and every ~6 h (or on **check now**), and **Update** downloads the release, verifies it against the
  release-key-signed manifest, replaces the binary and exits in order — systemd's `Restart=always` starts the new
  build, every client reconnects ([server self-update](../features/server-web-ui/server-self-update.md)). It needs the
  root unit started by systemd; otherwise the card shows why and `INSTALL.md`'s `install-server.sh … --force` command.
  Re-running `idnet-server install-service` (or the one-liner) still updates in place: the binary is replaced and the
  service restarted; the unit, `/var/lib/idnet` and the token already in `/etc/idnet/web.env` are kept
  (`--web-token-stdin` replaces it). Add `--force` to rewrite the unit from changed `--web-port`/`--trust-proxy`/`--run-as`
  flags (and re-own the data dir for the unit's user) — without it the existing service definition stays authoritative. **Breaking since [#236](https://github.com/idchrono/id-network/issues/236):**
  an existing unit whose `ExecStart` passes a removed flag (`--web`, `--web-host`, the trust-proxy/public-IP/networks/downloads/token
  flags) exits 2 after the binary update — the supported fix is one re-run of `install-service --force` (the self-update path of [#215](https://github.com/idchrono/id-network/issues/215));
  everything those flags carried lives in `settings.json` / the `Environment=` lines of the rewritten unit.
  **Breaking since [#252](https://github.com/idchrono/id-network/issues/252):** the built-in TLS flags
  (`--tls-domain` / `--tls-email` / `--tls-ca-staging`) are gone — a unit still passing them exits 2 the same way;
  re-run `install-service --force` and follow the guide's
  [removal note](web-admin-public-exposure.md#removing-the-built-in-tls-spec-252) (the stored update source and the
  leftover `<data>/tls/`).
  Publishing a release is the GitHub Actions release (spec #378 — push a version tag; see
  [Release via GitHub Actions](#release-via-github-actions-the-official-client-update-feed-spec-378)) — the only
  publishing path since #461. The version stamp lives inside the binary
  (`InformationalVersion`, `YYYY.MM.DD.HHMMSS`), not an image tag — build with a pinned `$BUILD_VERSION` for
  reproducible stamps; rollback is a re-run built from the older source state (data — the server key included — and web token survive).
  Clients update themselves independently of server deploys: every client checks the official update feed at start,
  every ~6 h and on "check now", whether connected or not; the server announces nothing any more
  ([official update feed](../features/client-updates/official-update-feed.md), [client self-update](../features/client-updates/client-self-update.md)).
  Upgrading a host deployed before issue #40: the separate downloads port is removed — delete the stale `ufw` rule for
  it (`sudo ufw delete allow 8789/tcp`) and any NPM `location /downloads/` that proxied to it
  ([web-admin-public-exposure](web-admin-public-exposure.md#npm-hardening-advanced-tab)).

  `--remove [--purge-data]` tears the unit down (+ optionally `/etc/idnet`, `/var/lib/idnet`).

## 3. Add a client (in the web UI)

In the browser: **Add device** → enter a name → the server mints the
device's X25519 node key, stores the record, and shows a **one-time join link**
(`{scheme}://{host}/join/<token>` — the origin you opened the admin UI on: `http://127.0.0.1:8787/…` through the
`ssh -L` tunnel, `https://<domain>/…` behind the [reverse proxy](web-admin-public-exposure.md)) with a **QR code** and a live expiry countdown. The link is the credential
(it hands over the device's private key): 128-bit random token, **single-use** (the first import burns it), **valid
10 minutes**, never persisted or logged. The admin UI no longer shows the key itself — only the link.

- **phone**: scan the QR (camera → browser → join page) → tap **"Open in idnet app"** → the profile is imported; press
  Connect.
- **Linux desktop**: open the link in a browser → "Open in idnet app" (after `scripts/url-scheme.sh`), or headless:
  `idnet-client-linux --config <link>`.
- **headless**: `--config <link>` (fetches the config over HTTP and burns the link), or the join page's
  "Download config (.json)" as the file fallback.

Since [#220](https://github.com/idchrono/id-network/issues/220) a plain-`http://` link is fetched only when its host is a
**private** address — loopback / `localhost`, RFC1918, link-local, or the CGNAT overlay space `100.64.0.0/10` (so joining over
the mesh at `http://100.64.x.y:8787/join/…` keeps working); any other host over plain http is refused before a request is
sent. For a server not behind TLS with no mesh or LAN path, put it behind the [reverse proxy](web-admin-public-exposure.md)
— or, understanding the cleartext key hand-over, pass `--allow-insecure-config-url` (env `IDNET_ALLOW_INSECURE_CONFIG_URL`):
CLI-only, one `Warn` per fetch, and the desktop web UI import and Android offer no such override.

Treat the link like the old config file — credential material, never log it. An expired/used link of a device that
has **never connected** is recoverable: **regenerate join link** on its Devices row (burns the old link, fresh
working one — plan [#81](https://github.com/idchrono/id-network/issues/81), [contract](../server/web-api-contract.md#post-apiclientsclientidjoin-link--re-issue-or-replace-a-join-link-81-197-iclientadminrotateclientidentity)).
Since plan [#197](https://github.com/idchrono/id-network/issues/197) the same action also recovers a device that has
**already connected** and lost its config (wiped phone, reinstalled OS, leaked config): the row asks first, then replaces
the device's identity — the previous config stops working immediately (its next handshake is refused), the live session
is dropped, and the device stays offline until it imports the new link, while its `clientId`, name and overlay IP are kept. There is no need to revoke and re-add.

## 4. Join a node (on each device, Linux)

Needs **root or CAP_NET_ADMIN** — the agent creates the TUN interface and edits routes itself (`ip addr/link/route`).
`--config` takes the one-time **join link** (or a saved config FILE); the link carries the device key + the server's
public key, so nothing else is needed:

```bash
sudo idnet-client-linux --config 'https://admin.example.com/join/AbC…' --web off
# log shows, e.g.: mesh up: idnet0 = 100.64.x.y/16
```

To avoid `sudo` entirely, grant just what's needed once per binary:

```bash
sudo setcap cap_net_admin+ep ~/bin/idnet-client-linux  # then run it unprivileged
```

## 5. Verify the mesh

From any member, ping another node's overlay address (the `100.64.x.y` printed at join time):

```bash
ping 100.64.x.y        # traffic is encrypted end-to-end; direct if possible, else via server relay
ip addr show idnetN    # this host's mesh IP
```

## Revoke a client

In the web UI, **Revoke** on a client row: the server marks the record revoked, drops the live session, and silently
drops the device's next handshake (server log `refused silently — client revoked (c-…)`; the device shows "the server
did not accept the connection — … import a new config"). Any **unspent join link** of the device dies with it (revocation is
checked when the link is redeemed); the record stays for the audit trail (and its name can be re-minted).

## One network, web UI and DNS

### The single `default` network

The server hosts exactly ONE network — the implicit **`default`** (`100.64.0.0/16`); there is no network management
(create/rename/delete are gone from the API and the web UI) and no per-network anything. Every client joins
`default`; `<data>/networks.json` holds only its id / name / subnet:

- Client configs carry `network: "default"` (the wire field stays); a `Register` naming another network is refused
  silently.
- An older `networks.json` (created network rows, or the removed network-secret field) loads and is rewritten at boot
  to the single current row; old `clients.json` rows (extra `network` field) deserialize-tolerated. See
  [security-and-limitations.md](../core/security-and-limitations.md) for what the single network changes in the trust model.

### DNS (client-side; fixed egress since #352)

The server serves no DNS — there is no `:53` on the embedded node, no `Register.Dns` capability, no DNS push on the
wire, and no `--doh-url` / `IDNET_DOH_URL` flag. DNS egress is FIXED client-side
([#352](https://github.com/idchrono/id-network/issues/352); [client DNS egress](../features/system-dns/client-dns-modes.md)):
every non-exit session runs a zone-only resolver (`*.idnet` → overlay IP from its live peer list; the
device-name conventions below still hold), forwards foreign names through **this device's detected DNS servers** (the
`system` chain alias, expanded at connect) and redirects the machine's system DNS at it (Linux `IDNETDNS` iptables chain, macOS active-service DNS override with the
resolver on loopback:53, Windows adapter
DNS override; Android points the tunnel's resolver at the in-tunnel responder). There is no mode to pick and nothing stored — failures degrade to the engine-internal `system` shape
automatically, with a log line.
- Device name = config `name` (web "Add device"), sanitized to a DNS label (lowercase, non-alnum → `-`, ≤ 63 chars); a
  collision resolves to `<name>-<nodeId[:6]>` for the later joiner, so both names stay resolvable. The
  plain name is stable per device across restarts (re-claim, like IP leases).

## Per-client session keys: server key file and reissuing configs

Since [#17](https://github.com/idchrono/id-network/issues/17) every client talks to the server through its own Noise
IK session ([PROTOCOL.md](../core/PROTOCOL.md#session-layer-client--server)); there is no network-wide secret.

- **The server key file.** On first start the server mints an X25519 keypair into **`<data>/server-key.json`**
  (`/var/lib/idnet/server-key.json` on a deployed host; mode 0600, written atomically) and loads it on every later
  start. The startup log prints its public half: `server key : <64 hex>   (minted now|loaded — server-key.json; …)`.
  Every minted config / join link carries that public key as `serverPubHex`. A corrupt file is a startup error (exit 2)
  — the server never re-mints silently, because a new key invalidates every issued config. Backups include the file,
  so restoring a backup keeps every config working.
- **Losing the key** (data dir lost without a backup) = every device needs a new config. **A stolen key** lets the
  thief pose as the server to clients: restore from a trusted state or delete the file (a new key is minted), then
  reissue every config. Treat backups as secret — they contain this key
  ([residual risks](../core/security-and-limitations.md#residual-risks-of-the-session-layer)).
- **No key flags.** `--psk-file` / `--psk-hex` and the old network-secret file are removed: as the first argument
  the server rejects them as unknown options (exit 2); later on a command line the server does not validate flags, so
  an old unit line would start and ignore them — re-run `idnet-server install-service` to rewrite the unit. The
  binary no longer takes or writes them (`install-service --psk-file` is an unknown option), and an old
  `/etc/idnet/psk.hex` on a deployed host is simply unused (`--remove --purge-data` deletes `/etc/idnet`).
- **One-time step when upgrading to this release: reissue every device's config.** Configs issued before #17 carry no
  `serverPubHex`, so they cannot connect (the client refuses them with `profile '<name>': missing or malformed server key — import a
  fresh config from the server's web ui`; there is no compatibility mode). For **every** device: in the web UI **Revoke** it and **Add device**
  again (or create a new join link for it), then import the new link / config on the device. Plan a maintenance
  window: all devices must be reissued at once. The embedded server node re-registers by itself. The same step applies
  whenever the server key changes.
- **Serve the join link over TLS.** A join link delivers the device's private key and the server public key; over plain
  HTTP an on-path attacker can read it or swap `serverPubHex` for its own key. Hand links out through the `ssh -L`
  tunnel or publish the web UI behind a TLS reverse proxy ([web-admin-public-exposure](web-admin-public-exposure.md)).

## Moving to GitHub-only updates (spec #461)

Since spec [#461](https://github.com/idchrono/id-network/issues/461) the [official update feed](../features/client-updates/official-update-feed.md)
(the project's GitHub Releases) is the only update source: the server no longer hosts client downloads, announces no
update root and mints no update-signing key, and it updates itself from the Maintenance page's **Server updates**
card ([server self-update](../features/server-web-ui/server-self-update.md)). A deployed pre-#461 client, however,
stores the root its server last announced and keeps polling it — once the server stops serving `/downloads/`, that
client would never find a new build. The move is therefore **one ordered, one-time operator step**:

1. **Merge and tag a release** (the first #461 build). GitHub publishes the new GitHub-only clients and server.
2. **Before upgrading the server, publish that same release one last time through the CURRENT server's upload** —
   the Downloads card or `idnet-server publish-release` of the old build. Connected clients self-update to the new
   build as before; on its first load the `update-settings.json` `feedEpoch 2` migration drops the stored server
   source, and from then on the client checks GitHub only
   ([client self-update](../features/client-updates/client-self-update.md#update-source-the-official-feed-spec-461)).
3. **Only then update the server once by hand** with `INSTALL.md`'s `install-server.sh`, passing `--force` plus the
   flags the host was installed with — `--force` rewrites the unit from the flags given:

   ```bash
   curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install-server.sh | sudo sh -s -- --force --web-port 8787 --trust-proxy 172.31.99.0/24
   ```

   The rewritten unit runs as **root** with `ReadWritePaths=` for the binary's directory, and `--force` re-owns the
   data dir (`chown -R root:root`) before writing it, so a host that ran as `idnet` keeps reading its 0600 state; a
   backup dir configured outside the data dir (the `directory` in `<data>/backups.json`) is re-owned too, but never
   recursively — only the dir itself and the `idnet-backup-*.tar.gz` archives directly in it — so backups keep writing;
   a backup dir that contains the data dir (or a filesystem root) is skipped with a note ([install and update](../features/client-updates/install-service.md#server-install--update)). From then on the
   **Server updates** card installs new releases. An old deploy command's `--dl` / `--no-dl` / `--dl-dir` are
   accepted with a warning.

**Stranded devices.** A device that missed step 2 — offline, or never connected during it — and every pre-#378 client
(which does not know the official feed at all) never update by themselves: reinstall them once with the `INSTALL.md`
one-liner (on Android, the APK from the [latest release](https://github.com/idchrono/id-network/releases/latest)).

**Leftovers safe to delete** after step 3: the old downloads dir `/var/lib/idnet-downloads` (or wherever
`IDNET_DL_DIR` pointed) and the retired signing key `<data>/update-sign-key.json`. Nothing reads either any more. The
retired `settings.json` keys (`downloadsEnabled`, `downloadsDir`, `publicDownloadsUrl`) drop by themselves on the
next settings save. A unit that still carries `--public-url` or `IDNET_DL`, `IDNET_DL_DIR`, `IDNET_PUBLIC_URL`,
`IDNET_DL_PORT` keeps starting but logs one "… is ignored: the server no longer hosts client downloads …" Warn per
input at **every** start until step 3's `--force` rewrite removes them. A reverse-proxy `location /downloads/` (the
[public-exposure guide](web-admin-public-exposure.md)) can go too — the path now answers `404`.

**The repository must stay public.** Release assets of a private repository are not downloadable without a token, and
there is no fallback source any more: every client and the server would record `unreachable` on every check.

**Recovering from a bad server build.** The self-update has no automatic rollback: a new binary that crash-loops
leaves the server down. Download the previous release's `idnet-server-linux-x64` asset from the
[releases page](https://github.com/idchrono/id-network/releases) and run `sudo ./idnet-server-linux-x64 install-service`
on the host — it replaces the binary and keeps the unit, the data and the token.

## One-time steps when upgrading to the 2026-10-31 release

This release ([#5](https://github.com/idchrono/id-network/issues/5)) reads, writes and accepts only the current shapes
— no settings migration, old-flag tolerance or older-build cleanup runs any more. Do these once by hand:

- **Upgrade every peer together** (server and all clients): the protocol now requires the fields current builds always
  send (`Register.Network`, `Registered.DataToken`), so a mixed fleet does not connect.
- **Reinstall services whose arguments carry a removed flag** — a client with `--stealth` (launchd plist, Windows
  `service-args.json`) or a server unit with `--verbose` exits with a usage error (exit 2). Re-run `install-service`
  on that host (client or server) to rewrite the service definition; drop `IDNET_VERBOSE` from server environments (it
  is ignored).
- **Linux hosts that ran builds from before 2026-10-27:** reboot once, or delete the old-build rules by hand
  (`sudo ip rule del fwmark 0x4945 priority 101 lookup 200`, plus any `to <LAN CIDR> priority 98 lookup main` rule
  without a fwmark) — `cleanup-routing` removes only the current rule forms. The tunnel-subnet rules that also live at
  101 are current; leave those.
- **Leak-guard debris after a killed guarded client (plan [#123](https://github.com/idchrono/id-network/issues/123)):**
  a client killed while its guard stood leaves the OS internet block in place — deliberately strict (the block IS the
  leak prevention). Restore internet the honest way in the UI (**Disconnect**), or drain the leftovers with
  `idnet-client-linux cleanup-routing` (same command on the other desktop builds): Linux deletes the `IDNETGUARD`/
  `IDNETGUARD2` and `IDNETGUARD6`/`IDNETGUARD62` chains (both atomic-rotation slots of each family, #246) and their
  OUTPUT jumps, macOS flushes its pf anchors and strips any pre-#254 `/etc/pf.conf`
  marker block, Windows deletes the
  `idnet leak guard` rule group and restores the pre-guard profile policy from the snapshot file. Reboot semantics
  differ: Linux/macOS blocks do not survive reboot (plain internet returns until the next guarded connect), the Windows
  policy flip DOES survive until cleanup/restore. Since [#319](https://github.com/idchrono/id-network/issues/319) the manual
  `cleanup-routing` is drain **plus guard lift** (`--keep-leak-guard` drains the routing and keeps the block — that is what
  the Linux unit's `ExecStopPost` stop hook runs, so crash/`restart`/self-update restarts no longer fail open until the next
  start re-arms); the routing/DNS drain itself runs automatically on **every service start** before connecting — keyed on
  the service shape (`--config` present, the Windows `--service` entry, or a Unix parent PID 1), not on `--config`, which
  #277 scrubs after the first boot — and that automatic drain never touches the guard. Since [#337](https://github.com/idchrono/id-network/issues/337)
  the manual command runs the one shared `NetworkReset.Run` sequence, which the web UI's **Diagnostics → Network settings**
  action runs too (idle only, desktops with the teardown privilege), and it also tears down the **exit-node NAT** — in both
  modes, `--keep-leak-guard` included, because that NAT is crash debris rather than state a standing connect desire owns.
- **Re-enter settings on devices that never ran a migrating build:** a desktop that skipped the 2026-09-27 build loses
  its per-profile LAN subnets and DNS choice, an Android phone upgrading straight from the pre-SPA APK loses its
  profiles, rules and port forwards, and a `routing.json` still carrying a top-level `AllowedApps` list, ungrouped exit
  rules or a bygone `RouteMode` value (`apps|domains`, later `full|mesh`) reads as defaults — the keys are ignored and
  vanish on the next save. Re-create what matters in the web UI.
- Container installs are no longer converted by the scripts: every host must already run the binary deploy with
  `/etc/idnet/web.env`.

## Log level

Every node keeps `debug | info | warn | error` lines; the effective level is the minimum written to its SQLite log
store, ring and web UI Logs view ([file logging](../features/observability/file-logging.md#levels)). Resolution:
`--log-level LEVEL` flag, else env **`IDNET_LOG_LEVEL`**, else the persisted setting (`settings.json` under the data
dir on the server / config dir on a client), else the built-in default — **`warn` on the server** (quiet out of the box
since [#236](https://github.com/idchrono/id-network/issues/236)) and **`debug` on the client binaries**
(`AppLog.ClientDefaultLevel`). An invalid flag/env value refuses to
start (usage error, exit 2). The stdout/stderr mirror — what journald sees — never carries debug (minimum `info`, or
the configured level if higher), so read debug lines from the Logs UIs or the database.

**The level is realtime**: each side's Web UI Logs view has a level selector (`PUT /api/logs/level`) that takes effect
without a restart and persists to settings.json — surviving reboots as long as no flag/env overrides it (a startup
flag/env wins for the whole boot and the UI says so with a warning). Use the env/flag route below when you want a
setting that survives even UI changes and re-deploys pinned in the unit.

**The server ships quiet; debug is opt-in.** With no setting the server keeps only warn/error in its log store and Logs
view (journald still sees info+) — the stabilization-period `debug` default is gone on the server (#236; the earlier
plan to raise the code default to `info` was superseded by choosing `warn` outright). When diagnosing a node, flip its
level live from its web UI (persists; nothing to restart) or pin it with the env/flag route below; the client
binaries still default to `debug` while they stabilize.

| node | how to set the level |
|---|---|
| server (systemd) | drop-in so re-deploys keep it: `sudo systemctl edit idnet-server` → `[Service]` / `Environment=IDNET_LOG_LEVEL=info`, then `sudo systemctl restart idnet-server` (or add `--log-level info` to `ExecStart` for a manual run) |
| Linux desktop client (systemd) | same drop-in on `idnet-client-linux`: `Environment=IDNET_LOG_LEVEL=info`; foreground runs: `--log-level info` or the env |
| macOS client | `--log-level info` on the command line, or `IDNET_LOG_LEVEL` in the environment of the process (e.g. the LaunchDaemon's `EnvironmentVariables`) |
| Windows service | add `"--log-level","info"` to the generated `service-args.json` beside the exe (re-running the installer regenerates the file, dropping the edit), or set the service's own environment: `reg add HKLM\SYSTEM\CurrentControlSet\Services\idnet-client-win /v Environment /t REG_MULTI_SZ /d IDNET_LOG_LEVEL=info`; restart the service |
| Android | no flag/env and nothing persists: the in-app Logs view can move the level for the current run only; the default changes only with a release |

Diagnostics follow the log level only — there is no separate verbose switch (`--verbose` is an unknown option).

## Notes & troubleshooting

- **`ssh user … is not root and has no passwordless sudo`** → the deploy script's pre-flight probe (section
  "Remote host permissions"); fix the target's sudoers, or deploy as `root@<host>`. Typing the pinned code with a stray
  character glued to it (e.g. `…f1c0'Z` through `--web-token-stdin`) silently changes the token — drop it.
- **Ports**: the VPS must accept inbound TCP *and* UDP on the control/data ports. Clients only make outbound
  connections. Behind a router/NAT, forward **both protocols** — forwarding only TCP is a classic trap: presence/join
  work (control plane is TCP) but no traffic ever flows (`ip -s link show <tun>` RX stays 0 on the gateway; overlay
  pings fail). Verify with `sudo tcpdump -ni any udp port 7443` while a client sends something. (Nodes on the
  [tcp transport](#tcp-data-plane-transport) need only the TCP port — their whole data plane rides it.)
- **Revoked device / outdated config / changed server key** → the server drops the handshake silently and the node never
  gets an overlay IP; the client shows "the server did not accept the connection — the device may be revoked, or the
  config is outdated / the server key changed; import a new config" and stops retrying. The server logs the reason
  (`tcp: … refused silently — <reason>` and `[mesh] ! refused … : <reason>`; a wrong server key logs `handshake failed (…)
  — closing silently`). Revoke + re-add the device and import the new config.
- **NAT type does not matter for the relay**: frames go client → server → client, so a client needs only outbound UDP to
  the server's port (or the [tcp transport](#tcp-data-plane-transport)); only same-subnet peers take the [#178 LAN-direct
  lane](../core/PROTOCOL.md#lan-direct-data-plane-plan-178), and that needs no NAT traversal either — one shared LAN. The server's
  per-minute `udp: rx=… relayed=… dropped=…` debug line shows relaying; `dropped=` growth means it has no known
  endpoint/link for the destination yet.
- **Server restart**: live membership and sessions are in-memory; all nodes re-register with a fresh handshake
  automatically on their next activity. `server-key.json`/`clients.json`/`networks.json` persist under
  `/var/lib/idnet`, so the key and the records survive and configs keep working. tcp-transport nodes
  re-open their data-link with the new registration's token on their own.

### TCP data-plane transport

Each client chooses its data-plane transport (plan tcp-data-transport): **`udp`** (default — UDP to the server, which
relays every frame) or **`tcp`** — every mesh frame of that client rides ONE TCP connection (the
*data-link*) to the server's existing control port (`7443/tcp`, no extra port or firewall rule) and is relayed by the
server exactly like UDP frames. udp and tcp clients interoperate freely; the server needs no
configuration (a current server always offers data-links; an older server simply leaves tcp-configured clients on UDP —
the desktop log then shows `mesh up: … · tcp→udp (server lacks data-link)`).

- **When to use tcp**: only where UDP is the problem — UDP blocked or policed, aggressive UDP NAT timeouts, a UDP
  forward you can't fix. It is a manual "UDP is bad here" switch; there is no automatic UDP→TCP fallback.
- **TCP-over-TCP caveat**: on randomly lossy links inner TCP flows can do WORSE than over UDP (the outer TCP stream
  blocks every peer behind one lost segment — head-of-line — and both layers retransmit). All of a client's peers
  share its one link.
- **Server load**: the transport does not change WHAT transits the VPS (every client's relayed traffic does, either way —
  only #178 LAN-direct frames skip it, and those exist only between same-subnet udp clients); tcp adds one TCP connection
  per tcp client and the TCP stream processing. Watch bandwidth/CPU; the server logs `data-link: rx=… relayed=… dropped=…` every minute and the admin UI's
  clients table marks online tcp clients with a `tcp` badge.
- **How to set it**: desktop — Connection page transport selector (or `"Transport": "tcp"` in
  `~/.config/idnet/routing.json`, `/root/.config/idnet/` for the service), or `--transport udp|tcp` for one run
  (works with `--exit-node`); Android — the **TCP transport** checkbox. Applies at the next connect. Confirm with the
  `mesh up: … · tcp` log line (desktop) / `transport=tcp` (Android) and the heartbeat's `transport=tcp`.

## Remote host permissions (sudo requirement)

Every install (`idnet-server install-service`, or the client's `install-service` behind the install command from
`INSTALL.md`) registers a **systemd system unit**, so it needs a target with systemd (`/run/systemd/system` present — containers
without it fail) and **root** (the command refuses a non-root run; run it via `sudo`). A non-root SSH session is fine as
long as `sudo -n true` succeeds: an interactive password prompt cannot be answered in a non-tty provisioning step, and
`sudo -n` is exactly what distinguishes the two. On Fedora/RHEL the wheel group grants
sudo *with* a password by default, so a fresh Fedora Server user needs an explicit NOPASSWD grant:

```bash
ssh <user>@<host>
groups                                              # wheel present? else: su -c 'usermod -aG wheel <user>'
echo "$USER ALL=(ALL) NOPASSWD: ALL" | sudo tee /etc/sudoers.d/idnet-deploy
sudo chmod 440 /etc/sudoers.d/idnet-deploy
sudo visudo -c                                      # syntax check — a broken file locks out sudo
sudo -n true && echo OK                             # must print OK; this is the script's own probe
```

Alternatives to granting NOPASSWD: deploy as `root@<host>`, or log in to the host and run the install command
interactively with `sudo`. Debian/Ubuntu cloud images ship `<user> ALL=(ALL) NOPASSWD:ALL` in
`/etc/sudoers.d/90-cloud-init-users`, which is why the check normally passes there and surprises on Fedora.

## Host hardening (server VPS)

Installing idnet does not make the rest of the VPS safe. A fresh cloud image typically ships with
no firewall (`INPUT ACCEPT`), root + password SSH (cloud-init's `/etc/ssh/sshd_config.d/50-cloud-init.conf` sets
`PasswordAuthentication yes`) and, on some providers, `unattended-upgrades` removed. Do the steps below once per host,
in this order: patching first (later steps then run on a patched openssh/openssl), then SSH, then the firewall. The
commands target Debian/Ubuntu (Ubuntu 24.04 tested); `<host>` is your server, the example values (`7443`, web
port `8787`, NPM subnet `172.31.99.0/24`, mesh TUN `idnetE0`) are the defaults / a typical layout.
Plan vps-external-security-hardening has the audit behind it.

### Lockout safety (before every SSH or firewall step)

- Keep a **second root SSH session open** for the whole step and log in from a **new** terminal to test; close the
  spare session only after the new login works.
- Take a **provider snapshot** of the VPS (cloud panel) and a root-only copy of `/var/lib/idnet` (and `/opt/npm` if
  you run Nginx Proxy Manager).
- Make sure the provider's **web/VNC console** works — it is the way back in when SSH is cut off. From the console:
  `ufw disable` undoes the firewall, `rm /etc/ssh/sshd_config.d/00-hardening.conf && systemctl reload ssh` undoes the
  SSH change.
- Before SSH goes key-only, every machine you log in from needs a key in `/root/.ssh/authorized_keys`
  (`ssh-copy-id root@<host>`); review that file and remove keys you don't recognize.

### Patching: unattended-upgrades with automatic reboot

```bash
sudo apt-get update
sudo apt-get install -y unattended-upgrades
sudo dpkg-reconfigure -f noninteractive -plow unattended-upgrades
cat /etc/apt/apt.conf.d/20auto-upgrades     # must contain: APT::Periodic::Update-Package-Lists "1"; APT::Periodic::Unattended-Upgrade "1";
sudo tee /etc/apt/apt.conf.d/52idnet-reboot >/dev/null <<'EOF'
Unattended-Upgrade::Automatic-Reboot "true";
Unattended-Upgrade::Automatic-Reboot-Time "04:00";
EOF
sudo DEBIAN_FRONTEND=noninteractive apt-get -y -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold full-upgrade
sudo reboot
```

- `52idnet-reboot` sorts after the package's `50unattended-upgrades`, so its values win. With it, a security update
  that needs a reboot (kernel, libc, systemd) reboots the host at 04:00 **server time**; the mesh drops for about a
  minute and every node reconnects on its own.
- After the reboot: `uname -r` shows the new kernel; `systemctl is-active idnet-server` (plus `docker npm-hostloop` if
  you run [NPM in Docker](web-admin-public-exposure.md#nginx-proxy-manager-in-docker-bridge-network)) → `active`;
  `apt list --upgradable 2>/dev/null | grep -c -- -security` → `0`; `systemctl is-enabled unattended-upgrades` → `enabled`.

### SSH: key-only + fail2ban

sshd keeps the **first** value it reads for each keyword, and Ubuntu's `/etc/ssh/sshd_config` includes
`/etc/ssh/sshd_config.d/*.conf` at its top in name order. So a drop-in named `00-…` wins over both cloud-init's
`50-cloud-init.conf` and `PermitRootLogin yes` in the main file (check `grep -n '^Include' /etc/ssh/sshd_config` shows
the include before any other setting).

```bash
sudo tee /etc/ssh/sshd_config.d/00-hardening.conf >/dev/null <<'EOF'
PasswordAuthentication no
KbdInteractiveAuthentication no
PermitRootLogin prohibit-password
X11Forwarding no
MaxAuthTries 3
LoginGraceTime 20
EOF
sudo sshd -t && sudo systemctl reload ssh    # the unit is "sshd" on Fedora/RHEL
sudo sshd -T | grep -Ei '^(passwordauthentication|kbdinteractiveauthentication|permitrootlogin|x11forwarding|maxauthtries|logingracetime) '
# expect: passwordauthentication no, kbdinteractiveauthentication no, permitrootlogin without-password
#         (= prohibit-password), x11forwarding no, maxauthtries 3, logingracetime 20
```

From a **new** terminal on your machine: `ssh root@<host> true` still works with your key, and a password-only attempt
is refused before any password prompt:

```bash
ssh -o PubkeyAuthentication=no -o PreferredAuthentications=password root@<host>
# root@<host>: Permission denied (publickey).
```

fail2ban bans sources that keep failing SSH auth. `backend = systemd` reads sshd's journal (no dependency on
`/var/log/auth.log`); `ignoreip` keeps loopback and the mesh overlay range (`100.64.0.0/10`) from ever being banned.
Successful key logins never count, so the short sessions of an rsync + ssh install are safe.

```bash
sudo apt-get install -y fail2ban python3-systemd
sudo tee /etc/fail2ban/jail.local >/dev/null <<'EOF'
[DEFAULT]
ignoreip = 127.0.0.1/8 ::1 100.64.0.0/10
bantime = 1h
bantime.increment = true
findtime = 10m
maxretry = 5

[sshd]
enabled = true
backend = systemd
EOF
sudo systemctl enable --now fail2ban && sudo systemctl restart fail2ban
sudo fail2ban-client status sshd             # jail active, "Currently banned" grows on an internet-facing host
```

If a machine of yours with a static address could keep failing auth (a stale key in a script), add that address to
`ignoreip` too.

### Firewall: `scripts/open-firewall.sh` is default-deny

[`scripts/open-firewall.sh`](../../scripts/open-firewall.sh) is streamed to the target over ssh stdin (`sh -s -- --tcp 7443 --udp 7443 …`,
no copy left behind) **after** the install and the first start, so the mesh TUN already exists. Run it as root, or as a
user with passwordless sudo — the script elevates each firewall call itself, and an outer `sudo` would drop `$SSH_CONNECTION`.
It turns the host firewall into **default-deny incoming** with exactly this allow-set:

```bash
ssh root@<host> 'sh -s -- --tcp 7443 --udp 7443' < scripts/open-firewall.sh                                   # no reverse proxy
ssh root@<host> 'sh -s -- --tcp 7443 --udp 7443 --trust-proxy 172.31.99.0/24' < scripts/open-firewall.sh       # + dockerized NPM → admin web port
ssh root@<host> 'sh -s -- --tcp 7443 --udp 7443 --web-allow 192.168.1.0/24' < scripts/open-firewall.sh         # LAN admin bind + the matching allow
```

ufw (preferred when installed) — the rules in the order they are applied:

| # | ufw command | why |
|---|---|---|
| 1 | `ufw allow <ssh-port>/tcp` | **first**, so the session running the script is never cut off. Port = the last field of `$SSH_CONNECTION` in the **non-sudo** shell (ssh-config aliases and `--port` work), or `--ssh-port`; when neither is there the script refuses (exit 2) before any firewall call — an outer `sudo` drops `$SSH_CONNECTION`, which is why the commands above run it without one. A plain allow, **not** `ufw limit`: a deploy opens dozens of short un-multiplexed ssh sessions and `ufw limit` drops a source after 6 connections in 30 s — it would lock out your own deploy. Brute force is handled by key-only auth + fail2ban (above) |
| 2 | `ufw allow <tcp>/tcp` · `ufw allow <udp>/udp` | idnet control / data ports — `--tcp` / `--udp` are **required** (no default): the server's ports, `7443` unless `install-service` was given others |
| 3 | `ufw allow in on idnetE0` | everything from mesh peers: the admin web UI on the overlay IP, ping. One rule per `idnetE*` interface present; when none exists yet, `idnetE0` with a note |
| 4 | `ufw allow proto tcp from <cidr> to any port <web-port>` | one per `--trust-proxy` value — a reverse proxy whose traffic reaches the loopback admin port, e.g. [NPM in Docker](web-admin-public-exposure.md#nginx-proxy-manager-in-docker-bridge-network) — and one per `--web-allow` value, the firewall-only allow for a non-loopback bind (the Web UI bind setting; it grants no forwarded-header trust) |
| 5 | `ufw default deny incoming` · `ufw default allow outgoing` | the policy; the routed (FORWARD) policy is left untouched — FORWARD is already `DROP` with idnet's/Docker's own jumps |
| 6 | `ufw --force enable` | **last**, when every allow is in place |

There is no downloads-port rule (the server hosts no downloads since #461; before that they rode the web port since
issue #40); an old unit's `IDNET_DL_PORT` env is accepted and ignored with one startup Warn. A rule for the removed downloads port left on an older host is not deleted by the
script — remove it by hand (`sudo ufw delete allow 8789/tcp`).

- **firewalld** (when ufw is absent): the same set as permanent rules — one `--add-port` call for ssh + idnet
  ports, the TUN(s) into the
  `trusted` zone, a rich rule per `--trust-proxy` / `--web-allow` (`ipv4`/`ipv6` by the value),
  then `--reload`; the public zone is already default-deny. **Neither**: the script prints what to open and exits 0.
- **Idempotent**: re-running `scripts/open-firewall.sh` (every redeploy) adds no duplicate rules — ufw/firewalld skip existing ones.
  A rule you added by hand stays.
- **Docker-published ports bypass ufw.** A `ports:` mapping (e.g. NPM's `80:80` / `443:443`) is DNATed in the nat
  table and goes through FORWARD/`DOCKER-USER`, never ufw's INPUT chain — so 80/443 of a dockerized proxy stay
  reachable without a rule, and **any port you publish in compose is public whatever ufw says**: bind admin-ish ports
  to loopback (`127.0.0.1:8123:81`). A proxy that is *not* in Docker (native nginx, `network_mode: host`) needs
  `sudo ufw allow 80/tcp && sudo ufw allow 443/tcp` by hand.
- **Embedded server node**: its mesh socket's ephemeral UDP port needs no rule — it rides a loopback data-link, and
  every member reaches it through the server relay (a mesh member is never on the server's LAN; LAN-direct does not apply).
- **Cloud firewall**: still open the idnet ports (and 80/443 for a reverse proxy) in the
  provider's firewall if it
  has one — `scripts/open-firewall.sh` only manages the host.
- **Preview** without changing anything — the script has its own `--dry-run` (it prints every `ufw`/`firewall-cmd`
  call it would make):

```bash
ssh root@<host> 'sh -s -- --tcp 7443 --udp 7443 --trust-proxy 172.31.99.0/24 --dry-run' < scripts/open-firewall.sh
# drop --dry-run to apply it; --ssh-port N overrides the detected port, --web-port N the 8787 default
```

Verify with `sudo ufw status verbose` (`Status: active`, `deny (incoming), allow (outgoing)`, the rules above), a new
SSH login, mesh peers still reaching the admin UI on the overlay IP, and a full-tunnel client still egressing.
The rules persist across reboots (ufw is enabled at boot).

## Run the client as a systemd service (Debian/Ubuntu)

The desktop client installs itself: `sudo idnet-client-linux install-service [--join URL|FILE]` copies the binary to
`/usr/local/bin/idnet-client-linux`, writes and enables `idnet-client-linux.service`, and starts it. Re-running the same
command updates the binary in place (the unit and its arguments are never rewritten); `--dry-run` prints the plan and the
unit text without touching the system. The primary path is still the GitHub Release one-liner from `INSTALL.md`
(`install/install.sh`), which downloads the release and checks the download against the manifest's SHA-256, then calls
exactly this verb ([install and update](../features/client-updates/install-service.md)).

```bash
sudo ./idnet-client-linux install-service --join 'https://<server>/join/<token>'   # first install + enrolment
# --join is bootstrap-only (#205): once a profile is stored, profiles.json is authoritative and the config is never re-read
sudo ./idnet-client-linux install-service                                          # update in place
sudo ./idnet-client-linux uninstall-service [--purge-data]                         # stop/disable/remove
```

Notes:
- The unit runs as root by default because the client creates a TUN device and edits routes (`CAP_NET_ADMIN`), and it
  drops `/etc/modules-load.d/idnet.conf` so the `tun` module loads at boot. `--exit-node` additionally persists
  `net.ipv4.ip_forward=1` in `/etc/sysctl.d/90-idnet.conf`.
- With `--join` the unit's `--config` carries the config / join link — the whole credential. The import happens only on
  first boot (empty profile store, [#205](https://github.com/idchrono/id-network/issues/205)); later starts and updates
  never re-read it (the stored profile stays as it is — #351: one profile per device, a re-import replaces it; a one-time link is burned once), and reconnect is the store's
  desired-state restore. Without it the client starts web-UI driven (import a link in the UI).
- The unit sets `KillSignal=SIGINT` so `systemctl stop` triggers the graceful Ctrl+C shutdown path, and
  `ExecStopPost="<binary>" cleanup-routing --keep-leak-guard` — quoted like `ExecStart`, and since
  [#319](https://github.com/idchrono/id-network/issues/319) it DRAINS THE ROUTING BUT KEEPS THE LEAK GUARD: a stop,
  crash or self-update restart must not restore plain internet while the connect desire still stands; the next service
  start drains the routing debris itself. A unit installed by an older build (the legacy `<binary> cleanup-routing`
  line) is rewritten in place by the running service at its next start — only that line, the unit stays 0600, one
  best-effort `daemon-reload` — and `uninstall-service` drains routing + guard after `disable --now`
  ([install-service](../features/client-updates/install-service.md)).
- **The service is assumed to be the machine's only client** (#319 accepted exposure): the single-instance guard rides a
  PER-USER control socket (`~/.config/idnet/ctl.sock`), so a root service start cannot see another account's
  interactive desktop client, and its automatic start-time drain tears through that session's live routing/DNS state
  (the kernel state is machine-wide) — and if the service starts with no wanted connection, #319's start rule lifts
  that desktop session's standing leak guard too. Running an elevated interactive client of another account alongside
  the service on one machine is not supported.

### External exit gateway & full tunnel via services

The deployed server already carries the **built-in exit** ([#334](https://github.com/idchrono/id-network/issues/334) —
approve its `server` device in Devices). These services add an external gateway where you want one (e.g. a separate
VPS you trust with egress), or consumers that use whichever approved gateway they select. Both are the same
`install-service` verb with or without `--exit-node`:

```bash
# egress host (e.g. a spare VPS): advertises as the mesh's exit + enables forwarding/NAT automatically
sudo ./idnet-client-linux install-service --join /etc/idnet/gw.json --exit-node
# a consumer node — every connection routes all of its traffic through the mesh's advertised exit (dropped while
# none is up); the unit adds ExecStopPost="<binary>" cleanup-routing --keep-leak-guard
sudo ./idnet-client-linux install-service --join /etc/idnet/office.json
```

A consumer node on another machine can be provisioned over one ssh call with the public GitHub bootstrap
(spec #386: `install/install.sh` reads the official release manifest, downloads the current release and checks it
against the manifest's SHA-256, then installs the service unenrolled or with a one-time join link):

```bash
ssh <host> 'curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install.sh | sudo sh -s -- --join "<link>"'
# or scp a locally built client and run it: sudo ./idnet-client-linux install-service --join <link>
```

An OpenWrt router (24.10+, aarch64 — releases carry arm64 only since #387) provisions the same way with its own GitHub bootstrap
(`install/install-openwrt.sh`) — it checks the release
floor, architecture and dependencies before any download or host change, verifies the artifact and installs the procd service
([OpenWrt client](../clients/openwrt-client.md), #380):

```bash
ssh root@router 'curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install-openwrt.sh | sh -s -- --join "<link>" --web-host 192.168.1.1'
```

The server-hosted commands (`/downloads/install.sh?base=…`, `/downloads/install-openwrt.sh?base=…`) are gone with the
server's downloads (#461) — use the GitHub bootstraps above.

The role is part of the service arguments (`--exit-node`); changing it means re-installing with or without the flag (or
editing the unit), because an update deliberately never rewrites the service definition. `--exit-node` writes
`/etc/sysctl.d/90-idnet.conf` (`ip_forward=1`) so forwarding survives reboots; the node itself installs idempotent
MASQUERADE/FORWARD rules for the overlay space at startup. The exit node sees tunneled plaintext — only run it on hosts
you trust, and do **not** put an exit-role client on the server host: the built-in exit and a client exit own the same
`IDNET`/`IDFWD` chains, so either teardown removes the other's rules. See
[node-agent.md](../core/node-agent.md#exit-node--full-tunnel) for how routing and loop-avoidance work.
