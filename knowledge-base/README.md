# idnet — Knowledge Base

Technical documentation for **idnet**, a lightweight self-hosted mesh VPN (a minimal Tailscale-alike) written in C# /
.NET 10. It joins several devices into private IPv4 overlays (base `default` network `100.64.0.0/16`, plus a `/24` in
`100.65.0.0/16` per created network) with end-to-end encryption and NAT traversal through a small coordination + relay server you run on
your own VPS. One server can host several independent networks, plus an embedded web admin UI (where devices are added
and revoked) and server-controlled DNS (the `<name>.<network>.idnet` zone + upstream forwarding, the mesh's resolver).

> This knowledge base describes the code as implemented in this repository. Where something is an MVP simplification or
> not yet built, it says so explicitly — do not assume production features that aren't documented here.

See [index.md](./index.md) for a structured listing by category, or [log.md](./log.md) for update history.

## Source layout (ground truth)

```
src/IdNet.Core/     Crypto.cs Noise.cs CipherState.cs Identity.cs Wire.cs Control.cs Tun.cs Registry.cs ClientConfig.cs
                     NetworkStore.cs ClientStore.cs DnsServer.cs CoordinationServer.cs MeshNode.cs
                     NetConfig.cs   # shared TUN interface setup + full-tunnel policy routing (CLI + desktop)
src/IdNet.Server/   Program.cs   # -> idnet-server: serve (env-driven, no-args) + embedded web UI + DNS + exit node. Linux.
                      DnsStore.cs DnsController.cs   # the mesh's DNS: dns.json persistence + the runtime listener
src/IdNet.Server/Web/  WebServer.cs static/   # embedded web UI (Kestrel) + static SPA, token-gated
src/IdNet.Client.Core/  AppLog.cs DeepLink.cs ConfigPaths.cs IInstanceChannel.cs UnixInstanceChannel.cs WinInstanceChannel.cs   # process-wide log, idnet:// parsing, state dir (%LOCALAPPDATA%|~/.config/idnet), single-instance channel (UDS | named pipe)
                     App/DesktopApp.cs ClientHost.cs   # orchestrator + binary host (one-shot commands, service mode, web UI)
                     Tunnel/Engine.cs   # tunnel engine state machine (+ ConnectParams/TunnelState)
                     Storage/ProfileStore.cs StatsStore.cs AccessRuleStore.cs RoutingSettings.cs   # ~/.config/idnet persistence
                     Rules/DomainRules.cs ExtendedRules.cs   # extended-mode domain rules
                     Platform/IClientPlatform.cs   # the OS seam: TUN, routing, system DNS, extended mode
                     Cli/   Web/ClientWebServer.cs Web/static/   # shared CLI + local token-gated web UI (Kestrel) + SPA
 src/IdNet.Client.Linux/  Program.cs   # -> idnet-client-linux (the Linux client): the Linux layer of IdNet.Client.Core
                          LinuxPlatform.cs   # IClientPlatform impl: TUN, ip routing, iptables MASQUERADE
                          ExtendedMode/   # cgroup app marking + :53 DNS interception + domain rules (LinuxExtendedMode et al.)
 src/IdNet.Client.Mac/  Program.cs MacPlatform.cs   # -> idnet-client-mac (the macOS client): utun + ifconfig/route + /etc/resolver; no extended mode/tray by design, so nothing to group beyond the seam impl
 src/IdNet.Client.Windows/  Program.cs WinPlatform.cs   # -> idnet-client-win.exe (the Windows client): Wintun TUN + IP Helper routing (/1 split + escape); plain net10.0, cross-builds from any host; exit node refused by name
tests/IdNet.Tests/  HandshakeTests.cs IntegrationTests.cs ClientSplitIntegrationTests.cs RegistryContractTests.cs
                      NetworkStoreTests.cs ClientStoreTests.cs PerClientKeyTests.cs MultiNetworkTests.cs DnsServerTests.cs
                        DnsIntegrationTests.cs MultiNetworkDataPlaneTests.cs WebApiTests.cs ClientConfigTests.cs
                        LiveRegistryTests.cs DesktopWebApiTests.cs DesktopProfileTests.cs
                        MacTunFramingTests.cs MacNetConfigTests.cs MacPlatformTests.cs ControlClient.cs (shared test helper)
scripts/              build.sh deploy-server.sh install-service-linux.sh install-service-macos.sh deploy-desktop.sh
                      deploy-client-exit.sh deploy-client-node.sh url-scheme.sh
                      build.ps1 install-service-windows.ps1 url-scheme-windows.ps1   # Windows client: cross-build (+wintun.dll from wintun.net), LocalSystem service, idnet:// registry scheme
```

## Quick start

```bash
dotnet build -c Release && dotnet test -c Release   # unit + in-process end-to-end tests

# server on a VPS (standalone binary under systemd; no PSK needed — clients are added in the web UI):
./scripts/build.sh && ./scripts/deploy-server.sh vps     # or locally: sudo scripts/install-service-linux.sh server
# add a device in http://127.0.0.1:8787/  ->  open/scan the one-time join link on the device

# node (Linux, needs CAP_NET_ADMIN):
sudo idnet-client-linux --config office-phone.json --web off
```

See [node-agent.md](./node-agent.md), [server.md](./server.md) and [deploy-run.md](./deploy-run.md) for full details.
