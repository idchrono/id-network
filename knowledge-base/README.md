# idnet — Knowledge Base

Technical documentation for **idnet**, a self-hosted **Home Lab Network** written in C# / .NET 10. It joins the
devices of a home lab — servers, NAS boxes, workstations, laptops, phones — into one private IPv4 overlay (the
`default` network, `100.64.0.0/16`) with end-to-end encryption, every frame relayed through a small coordination + relay
server you run on your own host (typically a VPS). Clients exist for Linux, macOS, Windows and Android. The
server hosts exactly one network, runs an embedded web admin UI (where devices are added and revoked) and an
always-on **embedded exit node** — the mesh's internet exit (NAT egress out the server). DNS is client-side: every
device resolves the `<name>.default.idnet` zone itself and chooses how foreign names leave ([client DNS
modes](features/system-dns/client-dns-modes.md)).

> This knowledge base describes the code as implemented in this repository. Where something is an MVP simplification or
> not yet built, it says so explicitly — do not assume production features that aren't documented here.

See [index.md](index.md) for a structured listing by category, or [log.md](log.md) for update history.

## Source layout (ground truth)

```
package.json · package-lock.json # npm workspaces root of the web UIs (idnet-ui, private): workspaces = packages/ui + the two Web/ui apps — one lockfile, `npm ci` once at the root; scripts run Storybook (local only)
packages/ui/                     # @idnet/ui — shared UI kit workspace (#52): src/themes.css = the design-token home for both SPAs, src/ui.css = shared component rules incl. the ONE client-look .tab-bar nav strip + compact ☰ menu (#57, unified #60), src/components/ = Button/Input/Field/NavBar/Sparkline primitives (#60: NavBar unified TabBar + PageMenu; #61: Sparkline chart, its two .sparkline rules live in ui.css — both apps still render their own sparklines until a follow-up migrates them); source-only (exports → src), stories + README (the "add a primitive" recipe)
.storybook/                      # ONE local Storybook 10 for the kit + both apps — root `npm run storybook` (:6006), toolbar theme switch; not published, no CI
src/IdNet.Core/                  # shared library: protocol, crypto, mesh engine, coordination, OS networking
  AppVersion.cs
  Coordination/  CoordinationServer.cs Registry.cs NetworkStore.cs ClientStore.cs ClientConfig.cs JoinLinks.cs TrafficLedger.cs ServerKeyStore.cs   # ServerKeyStore: <data>/server-key.json
  Crypto/        Crypto.cs Noise.cs CipherState.cs Identity.cs NoiseIK.cs Elligator2.cs
                 SessionKeys.cs SessionCipher.cs DatagramPlane.cs ReplayWindow.cs Tai64N.cs   # client ↔ server session layer (core/PROTOCOL.md)
  Dns/           DnsServer.cs DohClient.cs DohProviders.cs MeshDeviceDirectory.cs TunDnsResponder.cs   # zone resolver + DoH stack + the Android in-tunnel responder
  Mesh/          MeshNode.cs AccessControl.cs InboundSourcePolicy.cs TrafficStats.cs DataTransport.cs FlowKey.cs FragmentAffinity.cs   # FlowKey/FragmentAffinity: the per-flow app-gateway hook; InboundSourcePolicy: inbound source-IP anti-spoofing
  Net/           NetConfig.cs MacNetConfig.cs WinNetConfig.cs ExitNode.cs SocketMarking.cs
                 DnsRedirect.cs PfDnsRedirect.cs WinDnsOverride.cs WinResolverBind.cs PfNat.cs PfAppDirect.cs   # system-DNS redirection (Linux chain / macOS pf / Windows adapter override) + macOS exit NAT + macOS app-direct relay redirect
                 Socks5Server.cs Socks5DestinationFilter.cs HttpProxyServer.cs   # mesh-IP proxies hosted by the server (server/socks-proxy.md)
                 PortForward.cs PortForwarder.cs   # mesh → LAN port-forward relay (features/port-forwarding/)
                 LinuxProbe.cs MacProbe.cs WinProbe.cs   # read-only OS probes behind IClientDiagnostics (doctor)
  Protocol/      Wire.cs Control.cs ControlSession.cs DataLinkFraming.cs IpPacket.cs LanCidr.cs   # ControlSession: Noise IK handshake + sealed control stream + rekey
  Tun/           Tun.cs MacTun.cs WinTun.cs TunSelfTest.cs
  Updates/       UpdateManifest.cs   # shared downloads-manifest wire model + UpdateOffers.SelectOffer / AnnouncedHashConflict — server catalog AND client update-source checks (features/client-updates/, plans #28, #38)
  Logging/       LogLevel.cs LogEntry.cs IdNetLogging.cs StoreLog.cs CanonicalLogFormatter.cs DiagThrottle.cs ILogStore.cs LogPageQuery.cs   # Serilog engine + storage seam
  Security/      Totp.cs            # RFC 6238 TOTP for the server admin second factor
  Settings/      SettingsStore.cs   # versioned JSON settings document (<data|config>/settings.json), atomic tmp+move
src/IdNet.Server/                # -> idnet-server: coordination + relay + embedded web UI + embedded exit node (Linux, loopback-only web)
  Program.cs EmbeddedExitNode.cs SecurityService.cs Net/GatewayIface.cs Net/PublicAddress.cs   # SecurityService: web-admin TOTP lifecycle, session store, login lockout
  Logging/       ServerLog.cs       # server log facade: live ring + SqliteLogStore
  Proxy/         ProxyConfig.cs ProxyService.cs   # SOCKS5/HTTP proxy settings + lifecycle (server/socks-proxy.md)
  Backup/        BackupService.cs TarGz.cs
  Metrics/       TrafficPersister.cs HostMetrics.cs HostMetricsReporter.cs   # 60 s ledger→traffic_monthly flushes + whole-host /proc sampling
  Web/           WebServer.cs *Endpoints.cs DashboardEndpoint.cs PublicDownloadsEndpoints.cs DownloadsCatalog.cs DownloadsState.cs ReleasePublisher.cs PublicDownloadsSource.cs
 ProxyTrust.cs EmbeddedUi.cs ApiResults.cs static/ (generated index/join/downloads.html) ui/ (npm workspace @idnet/server-ui — React sources → scripts/ui-build.sh; ui/demo/ = dev-only fixture backend for npm run dev:demo)
src/IdNet.Storage/               # SQLite persistence behind the Core ILogStore seam: SqliteLogStore.cs MetricsStore.cs HostSampleStore.cs (WAL, shared <data|config>/idnet.db); referenced only by server/desktop hosts + tests — never Client.Core/Droid (no native libe_sqlite3 in the APK)
src/IdNet.Client.Core/           # everything the desktop clients share
  AppLog.cs DeepLink.cs ConfigPaths.cs IInstanceChannel.cs UnixInstanceChannel.cs WinInstanceChannel.cs
  App/           DesktopApp.cs ClientHost.cs        # orchestrator + binary host (one-shot commands, service mode, web UI)
                 ClientSettings.cs ServiceArgs.cs ShutdownGuard.cs StartupLogLevel.cs
                 HostCapabilities.cs AppVpnMembership.cs AppFlowGatewayResolver.cs   # app inventory / app routes / IAppFlowGateways / IAppLocalEgress seams + the pure Android tunnel membership and the owner lookup (Android uid, macOS pid)
  Cli/           CliOptions.cs CliOutput.cs PeersCommand.cs AccessRulesCommand.cs ExitRulesCommand.cs PortForwardsCommand.cs DiagCommand.cs RouteModeCommand.cs
  Diagnostics/   DiagModels.cs IDiagCheck.cs DiagContext.cs DiagRunner.cs DiagSuite.cs Checks/   # layered doctor checks (features/observability/diagnostics-doctor.md)
  Platform/      IClientPlatform.cs IClientDiagnostics.cs    # the OS seam: TUN, routing, system DNS, exit-node role (+ read-only doctor probes on Linux/Mac/Win)
  Storage/       ProfileStore.cs StatsStore.cs AccessRuleStore.cs PortForwardStore.cs RoutingSettings.cs RouteMode.cs
                 CapturedDomainsFile.cs UpdateSettings.cs ConnectionStateStore.cs   # ConnectionStateStore: persisted desired connection state
  Tunnel/        Engine.cs ClientDnsMode.cs DohProviderRoutes.cs ExitRoutingPolicy.cs DomainRulePatterns.cs IpDomainMap.cs DomainCaptureLog.cs
                 LocalExitRouter.cs PublicSuffixList.cs public_suffix_list.dat
  Updates/       UpdateService.cs SelfUpdateSupport.cs   # self-update state machine (offers only from the update source's manifest, plans #38/#53) + verified download, atomic replace/restart helpers
  Web/           ClientWebServer.cs AspNetApiAdapter.cs Api/ (ClientApiRegistry + per-area *Api.cs handlers, OS-neutral) EventsEndpoint.cs EmbeddedUi.cs ApiResults.cs static/ (generated SPA index.html) ui/ (npm workspace @idnet/client-ui — React sources → scripts/ui-build.sh; ui/demo/ = dev-only fixture backend for npm run dev:demo)
src/IdNet.Client.Linux/          Program.cs LinuxPlatform.cs   # -> idnet-client-linux: TUN, ip routing, iptables
                                 LinuxRoutingOps.cs LinuxAppScopeWatcher.cs AppScopeName.cs AppGatewaySlots.cs LinuxDesktopAppInventory.cs RunCommand.cs   # per-app routing by app group (cgroup v2)
src/IdNet.Client.Mac/            Program.cs MacPlatform.cs     # -> idnet-client-mac: utun, ifconfig/route, pf
                                 MacSocketOwner.cs MacAppInventory.cs BinaryPlist.cs MacLocalRelay.cs   # app groups: PCB-list owner lookup (pid → bundle id / path), .app inventory, bplist reader, "this device" local relay
src/IdNet.Client.Windows/        Program.cs WinPlatform.cs     # -> idnet-client-win.exe: Wintun, IP Helper; plain net10.0, cross-builds anywhere
                                 ServiceRuntime.cs DesktopLogStorage.cs   # service entry + shared SqliteLogStore opener (<config dir>/idnet.db) used by both entry points
src/IdNet.Client.Droid/                 # .NET for Android client — WebView shell + thin VpnService over the shared Client.Core stack (AppHost, ApiDispatcher/EventBridge interception, AndroidPlatform, APK update flow) — see its README.md
src/IdNet.WebShared/logconsole/         # TypeScript modules shared by BOTH SPA builds via @shared alias (tsconfig paths + vite resolve.alias): types.ts / queryState.ts / highlight.ts / LogConsole.tsx (+ css) — the log search console; not a csproj, consumed at bundle time only; unchanged by the @idnet/ui kit (#52), which is the destination for new shared UI
src/IdNet.WebShared/responsive/        # responsive.css only (compact/medium zones, coarse-pointer sizing, sticky compact header, sheets, card tables) — shared by BOTH SPAs via @shared, imported first by each entry; bundle-time only (PageMenu.tsx moved to @idnet/ui, #57)
tests/IdNet.Tests/               # xUnit: unit, contract, golden-vector and in-process end-to-end tests (one *Tests.cs per area)
scripts/
  build.sh ui-build.sh deploy-server.sh install-service-linux.sh install-service-macos.sh   # ui-build.sh: one root npm ci (workspaces) + npm run build --workspace per UI
  deploy-client-node.sh url-scheme.sh open-firewall.sh   # open-firewall.sh: default-deny host firewall for the server VPS
  tests/open-firewall.test.sh
  build.ps1 install-service-windows.ps1 url-scheme-windows.ps1   # Windows: cross-build (+wintun.dll), LocalSystem service, idnet:// scheme
```

## Quick start

```bash
dotnet build -c Release && dotnet test -c Release   # unit + in-process end-to-end tests

# server on a VPS (standalone binary under systemd; no shared secret — it mints its own key, clients are added in the web UI):
./scripts/build.sh && ./scripts/deploy-server.sh vps     # or locally: sudo scripts/install-service-linux.sh server
# the server IS the mesh's internet exit out of the box (embedded exit-node device; no exit host needed); DNS is per-client
# add a device in http://127.0.0.1:8787/  ->  open/scan the one-time join link on the device

# node (Linux, needs CAP_NET_ADMIN):
sudo idnet-client-linux --config office-phone.json --web off
```

See [node-agent.md](core/node-agent.md), [server.md](server/server.md) and [deploy-run.md](guides/deploy-run.md) for full details.
