# idnet — Knowledge Base

Technical documentation for **idnet**, a self-hosted **Home Lab Network** written in C# / .NET 10. It joins the
devices of a home lab — servers, NAS boxes, workstations, laptops, phones — into one private IPv4 overlay (the
`default` network, `100.64.0.0/16`) with end-to-end encryption, every frame relayed through a small coordination + relay
server you run on your own host (typically a VPS). Clients exist for Linux, macOS, Windows, Android and OpenWrt
routers (the router client is a full-tunnel gateway for its home LAN — [openwrt-client](clients/openwrt-client.md)). The
server hosts exactly one network, runs an embedded web admin UI (where devices are added and revoked) and an
always-on **embedded mesh node** (device `server`) — the admin UI's overlay host and the mesh's **built-in internet exit**: it advertises the
gateway claim on every registration and, once the operator approves its device record,
forwards and MASQUERADEs full-tunnel members' traffic out the server host. External `idnet-client-linux --exit-node`
hosts remain supported exits; a coordination-only server is an unapproved `server` record (the role goes inert, the
host plumbing stays). DNS is client-side and FIXED: every
device resolves the `<name>.default.idnet` zone itself and forwards foreign names through **this device's detected DNS
servers** ([client DNS egress](features/system-dns/client-dns-modes.md)).

> This knowledge base describes the code as implemented in this repository. Where something is an MVP simplification or
> not yet built, it says so explicitly — do not assume production features that aren't documented here.

See [index.md](index.md) for a structured listing by category and [glossary.md](glossary.md) for the canonical terms (one term per concept).

## Source layout (ground truth)

```
INSTALL.md # the root install page: five copyable GitHub Release install/update commands (Linux x64/arm64 + macOS Apple Silicon, Windows x64, Linux server, OpenWrt arm64), flag pass-through examples, re-run-updates rule, Android APK link, stable-only note
install/ # static self-contained GitHub Release bootstraps (install.sh, install.ps1, install-server.sh, install-openwrt.sh): read releases/latest/download/manifest.json, select the platform entry, SHA-256 verify, hand over to install-service "$@"; install-openwrt.sh checks the router before any download/host change
global.json                      # the .NET SDK pin: 10.0.100 + rollForward latestFeature (the newest installed 10.0.x, never 11.x) — local builds, IDEs and both workflows (setup-dotnet global-json-file) resolve the same SDK
package.json · package-lock.json # npm workspaces root of the web UIs (idnet-ui, private): workspaces = packages/ui + the two Web/ui apps — one lockfile, `npm ci` once at the root; scripts run Storybook (local only)
packages/ui/ # @idnet/ui — the shared UI kit workspace and the ONLY home of web-UI primitives: src/themes.css = the one design-token home for both SPAs (incl. --w-card 480px), src/ui.css = every shared component rule by zone (base/type · token gate · header + .net-head · table · card/modal · toasts · nav strip + compact ☰ menu · Sparkline · P1 atoms · forms · P3 status · P4 containers · P5 overlays — the P6 shell renders off the gate/header rules), src/responsive.css = the compact/medium/touch zones, src/components/ = the primitives (AppHeader, TokenGate, Modal/Confirm/useConfirm, Toasts/useToasts, Overlay, Banner, Card/Section/SectionHead, Table/Th/Tr/Td/TrSection, TableWrap, Badge/ApplyBadge/Dot/ConnState/StatTile, Select/Textarea/Checkbox/FieldRow/SettingLine/ReadOnlyLine, Icon/IconButton, ChipGroup, CopyButton, MonoBlock, Text/Hint/Spinner/EmptyState/ModalFooter, ShaCell, Button/Input/Field/NavBar/Sparkline), src/logconsole/ = LogConsole/LogManagement + queryState/highlight/types (LogConsole.css stays component-local), src/format.ts = fmtBytes/fmtRate/relTime; source-only (exports → src, the three stylesheets), one *.stories.tsx per component + README (the "add a primitive" recipe + the anti-divergence rule: one primitive = one look, no app-side geometry overrides)
.storybook/                      # ONE local Storybook 10 for the kit + both apps — root `npm run storybook` (:6006), toolbar theme switch; the sidebar is exactly one ui/<Name> entry per primitive (42 titles), every state × both themes; not published, no CI
.github/workflows/ release.yml # the tag-triggered release workflow: runner-env cache pins via `GITHUB_ENV` (`TMPDIR`, `NPM_CONFIG_CACHE`, `IDNET_WINTUN_CACHE_DIR=$RUNNER_WORKSPACE/.cache/wintun`, `GH_CACHE_DIR=$RUNNER_WORKSPACE/.cache/gh`) → checkout (full history) → the pinned gh CLI install (`scripts/ensure-gh.sh` — sha256-checked tarball, host-cached, only when PATH lacks `gh`) → tag-shape guard (no 'v' prefix) → stable-only channel guard (releases are cut only from master — the tagged commit must lie on origin/master's first-parent chain; a tag on develop or any other commit is refused without publishing) → dotnet + vitest + scripts/tests harness gates (SDK from global.json, Node 24) → the APK release keystore decoded from IDNET_ANDROID_KEYSTORE_B64 (unset → the run fails) → ONE build.sh --release --android --sign-android pass (signer pinned by the committed IDNET_ANDROID_CERT_SHA256 — empty fails closed) → keystore deleted → ReleaseManifest signs manifest.json (IDNET_RELEASE_SIGN_KEY) → gh release create release/* --latest (dotfiles stay out; the official client update feed — every release is an ordinary/stable one, there is no prerelease/dev channel); a red run publishes nothing — re-run it on the same tag
                                 ci.yml # the verification workflow (pull requests, every push to develop, manual dispatch): five gates (dotnet-tests: a per-project matrix — one job per test project under `tests/`, fail-fast: false — the android workload step only in the jobs whose restore graph walks Client.Core's android TFM, NuGet-cached dotnet test · web-ui-tests: both vitest suites concurrently on Node 24 + both eslint gates · release-build: android workload + ONE build.sh --release pass over every platform · script-tests: scripts/tests/run-all.sh + shellcheck --severity=warning over every tracked shell script · script-tests-windows: the install.ps1 harness on a Windows runner) fanned into the verify aggregator — required by the repository ruleset for merges into develop and master; the Linux gates and the verify aggregator run on the self-hosted `idnet` runner fleet (`[self-hosted, linux, x64, idnet]` — GitHub assigns each queued job to an idle runner, so the gates run in parallel) and cache in each host's persistent dirs, not the GitHub Actions cache (no actions/cache NuGet step: global packages in ~/.nuget/packages; web-ui-tests pins `NPM_CONFIG_CACHE` to the runner-owned `$RUNNER_WORKSPACE/.npm-cache` via `GITHUB_ENV` and runs `npm ci --prefer-offline --no-audit --no-fund` with no setup-node `cache: npm`; release-build pins `IDNET_WINTUN_CACHE_DIR` to `$RUNNER_WORKSPACE/.cache/wintun` — the verified wintun.dll cache outlives the wiped checkout; android workload installed only when missing) and only script-tests-windows stays on GitHub-hosted windows-latest (release.yml also runs on the `idnet` fleet, pins the same host caches and adds the gh tarball cache under `$RUNNER_WORKSPACE/.cache/gh`); SDK from global.json; per-job timeouts; superseded PR runs cancelled, develop runs never; NO manifest signing and NO release publishing
src/IdNet.Core/                  # shared library: protocol, crypto, mesh engine, coordination, OS networking
  AppVersion.cs
  Coordination/  CoordinationServer.cs Registry.cs NetworkStore.cs ClientStore.cs ClientConfig.cs JoinLinks.cs TrafficLedger.cs ServerKeyStore.cs ReplayFloorStore.cs   # ServerKeyStore: <data>/server-key.json; ReplayFloorStore: <data>/replay-floor.json — the persisted handshake replay table
  Crypto/        Crypto.cs Noise.cs CipherState.cs Identity.cs NoiseIK.cs Elligator2.cs
                 SessionKeys.cs SessionCipher.cs DatagramPlane.cs ReplayWindow.cs Tai64N.cs   # client ↔ server session layer (core/PROTOCOL.md)
  Dns/ DnsServer.cs DnsForwarder.cs DnsForwarderGrammar.cs DohClient.cs PlainDnsClient.cs DohProviders.cs MeshDeviceDirectory.cs TunDnsResponder.cs DnsResolution.cs DnsInFlightLimiter.cs # zone resolver + mixed DoH/plain forwarder stack + the Android in-tunnel responder; DnsResolution: the provenance of DnsServer.ResolveAsync (route trace)
  Mesh/ MeshNode.cs MeshNodeContext.cs PeerDirectory.cs EgressRouter.cs ExitProber.cs DataLinkPump.cs ControlPlaneLink.cs RoutePolicy.cs InboundSourcePolicy.cs TrafficStats.cs DataTransport.cs FlowKey.cs FragmentAffinity.cs RouteTrace.cs FlowTap.cs # MeshNode.cs: façade over the collaborators (context/directory/egress-router/exit-prober/data-link-pump/control-plane); RoutePolicy: the ONE compiled routing table; FlowKey/FragmentAffinity: the per-flow app-identity hooks; InboundSourcePolicy: inbound source-IP anti-spoofing; RouteTrace/FlowTap: the walk recorder + RouteExplanation and the one-shot flow tap behind MeshNode.ExplainRoute / ArmFlowTap (route trace)
  Net/           NetConfig.cs MacNetConfig.cs WinNetConfig.cs ExitNode.cs SocketMarking.cs
                 PfAnchor.cs PfLeakGuard.cs DnsRedirect.cs PfDnsRedirect.cs WinDnsOverride.cs WinResolverBind.cs MacDnsOverride.cs MacResolverBind.cs PfNat.cs PfAppDirect.cs   # system-DNS redirection (Linux chain / Windows adapter override / macOS active-service DNS override with the loopback:53 ladder) + macOS runtime pf anchors (leak guard / exit NAT share PfAnchor: com.apple/000.idnet*; the retired DNS anchor is only flushed) + macOS exit NAT + the cleanup-only macOS app-direct pf marker pair
                 LinuxProbe.cs MacProbe.cs WinProbe.cs   # read-only OS probes behind IClientDiagnostics (doctor)
  Protocol/      Wire.cs Control.cs ControlSession.cs DataLinkFraming.cs IpPacket.cs Ipv4Cidr.cs   # ControlSession: Noise IK handshake + sealed control stream + rekey
  Tun/           Tun.cs MacTun.cs WinTun.cs TunSelfTest.cs
  Updates/ UpdateManifest.cs UpdateFeeds.cs UpdateSigning.cs UpdateHttp.cs SelfReplace.cs UpdateTestSupport.cs # shared manifest wire model (DownloadArtifact.Url additive) + UpdateOffers.SelectOffer / VerifyOffer + the built-in official update feed (UpdateFeeds: OfficialRoot + ReleasePublicKeyHex — the one verifying key) + Ed25519 manifest signatures + the shared manifest fetch / verified download (UpdateHttp) and write-new + rename-over replace (SelfReplace) + the guarded public test-support seam (UpdateTestSupport: UseTestReleaseKey / RefuseOfficialFeed — the only public path to the two internal feed test hooks, caller-assembly gated to *.Tests) — every client's checks AND the server's own self-update (features/client-updates/, features/server-web-ui/server-self-update.md)
  Maintenance/ TempFiles.cs # shared temporary-debris scanner: a declared TempFilesSource (root, patterns, dirs-vs-files, stale floor, live paths) → Inspect sums / Clean deletes on ONE selection, failures reported never thrown — powers the client start sweep and both hosts' storage cards
  Web/ SecurityHeaders.cs # the baseline security-header trio (X-Frame-Options / X-Content-Type-Options / Referrer-Policy, deliberately no CSP) both embedded web servers emit on every response
  Logging/       LogLevel.cs LogEntry.cs IdNetLogging.cs StoreLog.cs CanonicalLogFormatter.cs DiagThrottle.cs ILogStore.cs LogPageQuery.cs   # Serilog engine + storage seam
  Security/      Totp.cs            # RFC 6238 TOTP for the server admin second factor
  Settings/      SettingsStore.cs   # versioned JSON settings document (<data|config>/settings.json), atomic tmp+move
src/IdNet.Server/                # -> idnet-server: coordination + relay + embedded web UI + embedded mesh node (the built-in internet exit; effective once approved in Devices) (Linux, loopback-by-default web)
  Program.cs ServerCli.cs EmbeddedServerNode.cs SecurityService.cs Net/ServerNodeIface.cs Net/PublicAddress.cs # SecurityService: web-admin TOTP lifecycle, session store, login lockout; ServerCli: pure `--web-port` parser (default 8787) extracted from Program.cs
 Logging/       ServerLog.cs       # server log facade: live ring + SqliteLogStore
  Backup/        BackupService.cs TarGz.cs
  Maintenance/ TempFilesService.cs # the server's declared debris classes (backup .part, data-dir *.tmp) behind GET /api/temp + POST /api/temp/clean; DirectoryOverlap.cs — the rule between the data and backup dirs
  Updates/ ServerUpdateService.cs # the server's own self-update: check of the official feed for server-linux-*, verified download, SelfReplace, ordered shutdown into systemd's restart
  Metrics/       TrafficPersister.cs HostMetrics.cs HostMetricsReporter.cs   # 60 s ledger→traffic_monthly flushes + whole-host /proc sampling
  Web/           WebServer.cs *Endpoints.cs DashboardEndpoint.cs ServerUpdateEndpoints.cs
 ProxyTrust.cs EmbeddedUi.cs ApiResults.cs static/ (generated index/join.html + favicon.ico, served flat — /favicon.ico included) ui/ (npm workspace @idnet/server-ui — React sources → scripts/ui-build.sh; ui/demo/ = dev-only fixture backend for npm run dev:demo, now covering the mock's whole state matrix and the public join routes; only page components — every primitive AND every style comes from @idnet/ui, no page stylesheet)
src/IdNet.Storage/               # SQLite persistence behind the Core ILogStore seam: SqliteLogStore.cs MetricsStore.cs HostSampleStore.cs (WAL, shared <data|config>/idnet.db); referenced only by server/desktop hosts + tests — never Client.Core/Droid (no native libe_sqlite3 in the APK)
src/IdNet.Client.Core/           # everything the desktop clients share
  AppLog.cs DeepLink.cs ConfigPaths.cs IInstanceChannel.cs UnixInstanceChannel.cs WinInstanceChannel.cs
  App/           DesktopApp.cs ClientHost.cs        # orchestrator + binary host (one-shot commands, service mode, web UI)
                 ClientSettings.cs ServiceArgs.cs ShutdownGuard.cs StartupLogLevel.cs
                 StartupWarnings.cs VersionInfo.cs # start-time capability/exposure lines (stderr, once) + the --version --verbose environment block
                 HangWatchdog.cs                   # the hang watchdog: a dedicated monitor thread sampling the resolver's DNS query counter + thread-pool latency probes; a sustained stall is logged and the process exited so the supervisor restarts it (features/observability/hang-watchdog.md)
                 HostCapabilities.cs AppVpnMembership.cs AppFlowGatewayResolver.cs   # app inventory / app routes / IAppFlowGateways / IAppLocalEgress seams + the pure Android tunnel membership and the owner lookup (Android uid, macOS pid)
  Cli/           CliOptions.cs CliOutput.cs CliUsage.cs PeersCommand.cs RulesCommand.cs DiagCommand.cs
                 OneShotClient.cs StatusCommand.cs ConnectCommand.cs DisconnectCommand.cs # shared running-instance plumbing + the status/connect/disconnect one-shots
  Diagnostics/   DiagModels.cs IDiagCheck.cs DiagContext.cs DiagRunner.cs DiagSuite.cs Checks/ Trace/   # layered doctor checks (features/observability/diagnostics-doctor.md); Trace/: RouteTracer + records, host/probe seams, report builder (features/observability/route-trace.md)
  Platform/      IClientPlatform.cs IClientDiagnostics.cs    # the OS seam: TUN, routing, system DNS, exit-node role (+ read-only doctor probes on Linux/Mac/Win)
  Storage/       ProfileStore.cs StatsStore.cs RoutingSettings.cs
                 UpdateSettings.cs ConnectionStateStore.cs   # ConnectionStateStore: persisted desired connection state
  Tunnel/        Engine.cs AppRouting.cs ClientDnsMode.cs DirectEndpointRoutes.cs DohProviderRoutes.cs EgressRefusal.cs IpDomainMap.cs
                 LocalExitRouter.cs # EgressRefusal: the block rows' TCP RST / ICMP admin-prohibited answers (SYN-acknowledging RST)
  Updates/ UpdateService.cs SelfUpdateSupport.cs # self-update state machine (offers only from the official feed's manifest) + verified download, atomic replace/restart helpers
  Maintenance/   TempFilesService.cs   # the client's declared debris classes (downloaded updates, exe replace siblings, state-dir *.tmp) behind GET /api/temp + POST /api/temp/clean
  Web/ ClientWebServer.cs AspNetApiAdapter.cs Api/ (ClientApiRegistry + per-area *Api.cs handlers, OS-neutral) EventsEndpoint.cs EmbeddedUi.cs ApiResults.cs static/ (generated SPA index.html) ui/ (npm workspace @idnet/client-ui — React sources → scripts/ui-build.sh; ui/demo/ = dev-only fixture backend for npm run dev:demo; only page-level components + page-layout CSS — every primitive comes from @idnet/ui)
src/IdNet.Client.Linux/          Program.cs LinuxPlatform.cs   # -> idnet-client-linux: TUN, ip routing, iptables
                                 LinuxRoutingOps.cs LinuxAppScopeWatcher.cs AppScopeName.cs AppGatewaySlots.cs LinuxDesktopAppInventory.cs RunCommand.cs   # per-app routing by app assignment (cgroup v2)
src/IdNet.Client.OpenWrt/ Program.cs OpenWrtPlatform.cs # -> idnet-client-openwrt-arm64 (linux-musl, OpenWrt 24.10+, aarch64-only): the router client — full-tunnel gateway for the home LAN on the shared Client.Core
                                 OpenWrtGateway.cs OpenWrtDns.cs OpenWrtSystemDns.cs OpenWrtService.cs # the LAN truth (the router's LAN-side subnets feed the MASQUERADE and the prio-96 LAN bypass), LAN MASQUERADE + FORWARD leak guard (fw4 flow-offload snapshot/restore, fw4 idnet zone + lan→idnet forwarding), dnsmasq upstream chain, operator-upstream (dnsmasq/https-dns-proxy) + WAN resolver detection, procd/UCI lifecycle renderers
src/IdNet.Client.Mac/            Program.cs MacPlatform.cs     # -> idnet-client-mac: utun, ifconfig/route, pf
                                 MacSocketOwner.cs MacAppInventory.cs BinaryPlist.cs MacLocalRelay.cs   # per-app routing: PCB-list owner lookup (pid → bundle id / path), .app inventory, bplist reader, "this device" userspace termination relay
                                 LocalTcpFlow.cs BpfDevice.cs BpfFraming.cs   # termination TCP core (two sequence spaces) + /dev/bpf WAN egress (routing-table bypass) + Ethernet frame builders/parsers + next-hop resolution
src/IdNet.Client.Windows/        Program.cs WinPlatform.cs     # -> idnet-client-win.exe: Wintun, IP Helper; plain net10.0, cross-builds anywhere
                                 ServiceRuntime.cs DesktopLogStorage.cs   # service entry + shared SqliteLogStore opener (<config dir>/idnet.db) used by both entry points
src/IdNet.Client.Droid/                 # .NET for Android client — WebView shell + thin VpnService over the shared Client.Core stack (AppHost, ApiDispatcher/EventBridge interception + the Android-free DownloadBridge.cs /__idnet/dl-* blob-save store, AndroidPlatform, APK update flow) — see its README.md
tests/                         # ten per-product xUnit v3 test projects — one per product project (IdNet.Core.Tests, IdNet.Storage.Tests, IdNet.Server.Tests, IdNet.Client.Core.Tests, IdNet.Client.{Linux,Mac,Windows,OpenWrt,Droid}.Tests, IdNet.ReleaseManifest.Tests); each references only its own product project; tests of Core's code live in IdNet.Core.Tests (ownership by where the code lives), and IdNet.Core's `InternalsVisibleTo` set is pinned by `tests/Testing/TestProjectBoundaryGuard.cs` — the own pair plus the three test projects whose remaining Core-internal usages have no relocation-clean path (IdNet.Client.Core.Tests — DohClient's internal handler ctor for the Engine DNS-mode matrix + the MeshNode Engine-shaped local-egress cases · IdNet.Server.Tests — CoordinationServer.AcceptCall's accepted-connection count in the missing-tun proof · IdNet.Client.Mac.Tests — PfAnchor.DefaultTempDirectory in the root-pin test); the set's target is the own pair alone; shared test infrastructure Compile-linked from tests/Testing/ (plain sources, never a helper assembly); fixtures live with their owners (Client.Core.Tests/goldens — the API-contract goldens · Core.Tests/Vectors — the NoiseIK + peer-handshake vectors · Client.Mac.Tests/Fixtures — the mac-pcblist vectors); the suite's contract — the hang net, the meaningfulness rubric and the source guards — is guides/testing.md
  Directory.Build.props        # the shared test baseline (xunit.v3 + Microsoft.NET.Test.Sdk + coverlet + the global `using Xunit`; Exe output for the v3 runner, the VSTest path kept via IsTestingPlatformApplication=false), chain-importing the root Directory.Build.props
  Testing/                     # the shared test sources (ControlClient, TestClientApp, TestTempDir, TestManifests, MutatableClock, Wait, TimingBudget, TestTimeouts, the source guards …), linked into the projects that use them
packaging/openwrt/ # manual ipk recipes (no opkg feed hosting): idnet-client-openwrt/Makefile (musl binary + opkg deps)
scripts/
  build.sh ensure-gh.sh ui-build.sh url-scheme.sh open-firewall.sh # build.sh: also cross-compiles the OpenWrt musl RID (linux-musl-arm64, --no-openwrt skips); the APK is release-signed from IDNET_ANDROID_* inputs (--sign-android makes it mandatory + the apksigner signer check), else debug-signed, with a versionCode derived from the version stamp; ensure-gh.sh: release.yml's pinned gh CLI install (sha256-checked tarball, host-cached under GH_CACHE_DIR, only when PATH lacks gh); ui-build.sh: one root npm ci (workspaces) + npm run build --workspace per UI; open-firewall.sh: default-deny host firewall for the server VPS
  tests/run-all.sh   # runs every tests/*.test.sh harness (hermetic: fakes on PATH, no network, no root; Linux bash) — CI's script-tests job and the release gate call it
  tests/build-release.test.sh tests/ensure-gh.test.sh tests/open-firewall.test.sh tests/github-install.test.sh tests/pre-commit.test.sh
  tests/github-install.test.ps1   # the install.ps1 harness (PowerShell 7) — CI's script-tests-windows job
  build.ps1 url-scheme-windows.ps1 # Windows: cross-build (+wintun.dll), idnet:// scheme (install/deploy live in the binaries)
tools/IdNet.ReleaseManifest/ # the build-side official-feed manifest generator/signer (canonical release artifact table: 4 desktop/Android clients + the OpenWrt arm64 client + server-linux-x64 — the openwrt-x64 row is retired, sha256 of the released bytes, IDNET_RELEASE_SIGN_KEY seed); referenced by its test project (`tests/IdNet.ReleaseManifest.Tests`) only, never shipped and not referenced by the server
```

Anything shared between the two SPAs lives in `@idnet/ui` — nowhere else — and the two apps' `style.css` files
keep only page-level layout (zero rules duplicated with the kit sheets).

## Quick start

```bash
dotnet build -c Release && dotnet test -c Release   # unit + in-process end-to-end tests

# server on a VPS (standalone binary under systemd; no shared secret — it mints its own key, clients are added in the web UI):
./scripts/build.sh --release --out release && scp -r release/. vps:/opt/idnet/   # then on the VPS: sudo ./idnet-server install-service (or INSTALL.md's install-server.sh one-liner; later releases install from the web UI's Server updates card)
# the server joins its own mesh as the `server` device (web UI on the overlay) and is the mesh's built-in exit — approve that device in Devices to make it effective; external `--exit-node` hosts also work; DNS is per-client
# add a device in http://127.0.0.1:8787/  ->  open/scan the one-time join link on the device

# node (Linux, needs CAP_NET_ADMIN):
sudo idnet-client-linux --config office-phone.json --web off
```

See [node-agent.md](core/node-agent.md), [server.md](server/server.md) and [deploy-run.md](guides/deploy-run.md) for full details.
