# idnet — Knowledge Base

Technical documentation for **idnet**, a lightweight self-hosted mesh VPN (a minimal Tailscale-alike) written in C# /
.NET 10. It joins several devices into one private IPv4 overlay (the `default` network, `100.64.0.0/16`) with
end-to-end encryption and NAT traversal through a small coordination + relay server you run on your own VPS. The
server hosts exactly one network, runs an embedded web admin UI (where devices are added and revoked) and an
always-on **embedded exit node** — the mesh's internet exit (NAT egress out the server). DNS is client-side: every
device resolves the `<name>.default.idnet` zone itself and chooses how foreign names leave ([client DNS
modes](features/system-dns/client-dns-modes.md)).

> This knowledge base describes the code as implemented in this repository. Where something is an MVP simplification or
> not yet built, it says so explicitly — do not assume production features that aren't documented here.

See [index.md](index.md) for a structured listing by category, or [log.md](log.md) for update history.

## Source layout (ground truth)

```
src/IdNet.Core/                  # shared library: protocol, crypto, mesh engine, coordination, OS networking
  AppVersion.cs
  Coordination/  CoordinationServer.cs Registry.cs NetworkStore.cs ClientStore.cs ClientConfig.cs JoinLinks.cs
  Crypto/        Crypto.cs Noise.cs CipherState.cs Identity.cs Obfuscation.cs
  Dns/           DnsServer.cs DohClient.cs DohProviders.cs MeshDeviceDirectory.cs TunDnsResponder.cs   # zone resolver + DoH stack + the Android in-tunnel responder
  Mesh/          MeshNode.cs AccessControl.cs TrafficStats.cs DataTransport.cs FlowKey.cs FragmentAffinity.cs   # FlowKey/FragmentAffinity: the per-flow app-gateway hook
  Net/           NetConfig.cs MacNetConfig.cs WinNetConfig.cs ExitNode.cs SocketMarking.cs
                 DnsRedirect.cs PfDnsRedirect.cs WinDnsOverride.cs WinResolverBind.cs PfNat.cs PfAppDirect.cs   # system-DNS redirection (Linux chain / macOS pf / Windows adapter override) + macOS exit NAT + macOS app-direct relay redirect
  Protocol/      Wire.cs Control.cs ControlCryptoStream.cs DataLinkFraming.cs IpPacket.cs
  Tun/           Tun.cs MacTun.cs WinTun.cs TunSelfTest.cs
  Logging/       LogLevel.cs LogEntry.cs IdNetLogging.cs StoreLog.cs CanonicalLogFormatter.cs DiagThrottle.cs ILogStore.cs LogPageQuery.cs   # Serilog engine + storage seam (day files deleted — plan sqlite-storage-and-server-dashboard)
  Settings/      SettingsStore.cs   # versioned JSON settings document (<data|config>/settings.json), atomic tmp+move
src/IdNet.Server/                # -> idnet-server: coordination + relay + embedded web UI + embedded exit node (Linux, loopback-only web)
  Program.cs EmbeddedExitNode.cs Net/GatewayIface.cs Net/PublicAddress.cs
  Backup/        BackupService.cs TarGz.cs
  Metrics/       TrafficPersister.cs HostMetrics.cs HostMetricsReporter.cs   # 60 s ledger→traffic_monthly flushes + whole-host /proc sampling
  Web/           WebServer.cs *Endpoints.cs DashboardEndpoint.cs Downloads.cs DownloadsManifest.cs DownloadsCatalog.cs DownloadsState.cs ReleasePublisher.cs EmbeddedUi.cs ApiResults.cs static/ (generated index/join/downloads.html) ui/ (React sources → scripts/ui-build.sh; ui/demo/ = dev-only fixture backend for npm run dev:demo)
src/IdNet.Storage/               # SQLite persistence behind the Core ILogStore seam: SqliteLogStore.cs MetricsStore.cs HostSampleStore.cs (WAL, shared <data|config>/idnet.db); referenced only by server/desktop hosts + tests — never Client.Core/Droid (no native libe_sqlite3 in the APK)
src/IdNet.Client.Core/           # everything the desktop clients share
  AppLog.cs DeepLink.cs ConfigPaths.cs IInstanceChannel.cs UnixInstanceChannel.cs WinInstanceChannel.cs
  App/           DesktopApp.cs ClientHost.cs        # orchestrator + binary host (one-shot commands, service mode, web UI)
                 HostCapabilities.cs AppVpnMembership.cs AppFlowGatewayResolver.cs   # app inventory / app routes / IAppFlowGateways / IAppLocalEgress seams + the pure Android VPN membership and the owner lookup (Android uid, macOS pid)
  Cli/           CliOptions.cs CliOutput.cs PeersCommand.cs AccessRulesCommand.cs ExitRulesCommand.cs PortForwardsCommand.cs DiagCommand.cs
  Diagnostics/   DiagModels.cs IDiagCheck.cs DiagContext.cs DiagRunner.cs DiagSuite.cs Checks/ (plan diagnostics-doctor-page — layered doctor checks; see features/diagnostics/)
  Platform/      IClientPlatform.cs IClientDiagnostics.cs    # the OS seam: TUN, routing, system DNS, exit-node role (+ read-only doctor probes on Linux/Mac/Win)
  Storage/       ProfileStore.cs StatsStore.cs AccessRuleStore.cs RoutingSettings.cs CapturedDomainsFile.cs UpdateSettings.cs
  Tunnel/        Engine.cs ClientDnsMode.cs DohProviderRoutes.cs ExitRoutingPolicy.cs DomainRulePatterns.cs IpDomainMap.cs DomainCaptureLog.cs
                 LocalExitRouter.cs PublicSuffixList.cs public_suffix_list.dat
  Updates/       UpdateService.cs SelfUpdateSupport.cs   # self-update state machine + verified download, atomic replace/restart helpers (plan client-auto-update)
  Web/           ClientWebServer.cs AspNetApiAdapter.cs Api/ (ClientApiRegistry + per-area handlers, OS-neutral) EmbeddedUi.cs ApiResults.cs static/ (generated SPA index.html) ui/ (React sources → scripts/ui-build.sh; ui/demo/ = dev-only fixture backend for npm run dev:demo)
src/IdNet.Client.Linux/          Program.cs LinuxPlatform.cs   # -> idnet-client-linux: TUN, ip routing, iptables
                                 LinuxRoutingOps.cs LinuxAppScopeWatcher.cs AppScopeName.cs AppGatewaySlots.cs LinuxDesktopAppInventory.cs RunCommand.cs   # per-app routing by app group (cgroup v2)
src/IdNet.Client.Mac/            Program.cs MacPlatform.cs     # -> idnet-client-mac: utun, ifconfig/route, pf
                                 MacSocketOwner.cs MacAppInventory.cs BinaryPlist.cs MacLocalRelay.cs   # app groups: PCB-list owner lookup (pid → bundle id / path), .app inventory, bplist reader, "this device" local relay
src/IdNet.Client.Windows/        Program.cs WinPlatform.cs     # -> idnet-client-win.exe: Wintun, IP Helper; plain net10.0, cross-builds anywhere
                                 ServiceRuntime.cs DesktopLogStorage.cs   # service entry + shared SqliteLogStore opener (<config dir>/idnet.db) used by both entry points
src/IdNet.Client.Droid/                 # .NET for Android client — WebView shell + thin VpnService over the shared Client.Core stack (AppHost, ApiDispatcher/EventBridge interception, AndroidPlatform, legacy migration, APK update flow) — see its README.md
src/IdNet.WebShared/logconsole/         # TypeScript modules shared by BOTH SPA builds via @shared alias (tsconfig paths + vite resolve.alias): types.ts / queryState.ts / highlight.ts / LogConsole.tsx (+ css) — the log search console (plan log-search-console); not a csproj, consumed at bundle time only
src/IdNet.WebShared/responsive/        # responsive.css (compact/medium zones, coarse-pointer sizing, sheets, card tables) + PageMenu.tsx (compact ☰ menu) — shared by BOTH SPAs via @shared, imported first by each entry; bundle-time only
tests/IdNet.Tests/               # xUnit: unit, contract, golden-vector and in-process end-to-end tests (one *Tests.cs per area)
scripts/
  build.sh ui-build.sh deploy-server.sh install-service-linux.sh install-service-macos.sh
  deploy-client-node.sh url-scheme.sh
  build.ps1 install-service-windows.ps1 url-scheme-windows.ps1   # Windows: cross-build (+wintun.dll), LocalSystem service, idnet:// scheme
```

## Quick start

```bash
dotnet build -c Release && dotnet test -c Release   # unit + in-process end-to-end tests

# server on a VPS (standalone binary under systemd; no PSK needed — clients are added in the web UI):
./scripts/build.sh && ./scripts/deploy-server.sh vps     # or locally: sudo scripts/install-service-linux.sh server
# the server IS the mesh's internet exit out of the box (embedded exit-node device; no exit host needed); DNS is per-client
# add a device in http://127.0.0.1:8787/  ->  open/scan the one-time join link on the device

# node (Linux, needs CAP_NET_ADMIN):
sudo idnet-client-linux --config office-phone.json --web off
```

See [node-agent.md](core/node-agent.md), [server.md](server/server.md) and [deploy-run.md](guides/deploy-run.md) for full details.
