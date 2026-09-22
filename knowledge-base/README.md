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
src/IdNet.Desktop/  Program.cs   # -> idnet-desktop (the Linux client): profiles + local web UI + tray, or headless service from --config FILE
src/IdNet.Desktop/  DesktopApp.cs Engine.cs ProfileStore.cs Tray.cs AppLog.cs
src/IdNet.Desktop/Web/  ClientWebServer.cs static/   # local token-gated web UI (Kestrel) + static SPA
src/IdNet.Mac/      Program.cs   # -> idnet-mac: profiles + local web UI, or headless launchd service from --config FILE
src/IdNet.Mac/      MacApp.cs Engine.cs ProfileStore.cs AppLog.cs   # Darwin glue: Engine uses MacTun (Core)
src/IdNet.Mac/Web/  ClientWebServer.cs static/   # local token-gated web UI (Kestrel) + static SPA
tests/IdNet.Tests/  HandshakeTests.cs IntegrationTests.cs ClientSplitIntegrationTests.cs RegistryContractTests.cs
                     NetworkStoreTests.cs ClientStoreTests.cs PerClientKeyTests.cs MultiNetworkTests.cs DnsServerTests.cs
                      DnsIntegrationTests.cs MultiNetworkDataPlaneTests.cs WebApiTests.cs ClientConfigTests.cs
                      LiveRegistryTests.cs DesktopWebApiTests.cs DesktopProfileTests.cs MacAppTests.cs
                      MacTunFramingTests.cs MacNetConfigTests.cs ControlClient.cs (shared test helper)
Dockerfile              # -> idnet (client) image
Dockerfile.server       # -> idnet-server image (non-root, /data, healthcheck)
compose.yaml scripts/container.sh   # container profiles (server|exit|node), docker or podman. Linux only.
```

## Quick start

```bash
dotnet build -c Release && dotnet test -c Release   # unit + in-process end-to-end tests

# server on a VPS (container-only; no PSK needed — clients are added in the web UI):
./scripts/container.sh build --server && ./scripts/container.sh serve
# add a device in http://127.0.0.1:8787/  ->  open/scan the one-time join link on the device

# node (Linux, needs CAP_NET_ADMIN):
sudo idnet-desktop --config office-phone.json --web off
```

See [node-agent.md](./node-agent.md), [server.md](./server.md) and [deploy-run.md](./deploy-run.md) for full details.
