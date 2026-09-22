# idnet — Knowledge Base

Technical documentation for **idnet**, a lightweight self-hosted mesh VPN (a minimal Tailscale-alike) written in C# /
.NET 10. It joins several devices into private IPv4 overlays (base `default` network `100.64.0.0/16`, plus a `/24` in
`100.65.0.0/16` per created network) with end-to-end encryption and NAT traversal through a small coordination + relay server you run on
your own VPS. One server can host several independent networks, plus an embedded web admin UI (where devices are added
and revoked) and server-controlled DNS (the `<name>.<network>.idnet` zone + upstream forwarding, the mesh's resolver).

> This knowledge base describes the code as implemented in this repository. Where something is an MVP simplification or
> not yet built, it says so explicitly — do not assume production features that aren't documented here.

## Documents

| File | What's inside |
|---|---|
| [architecture.md](./architecture.md) | System overview, server + client binaries, components, the two planes (control/data), threading model, end-to-end packet flow |
| [crypto-and-handshake.md](./crypto-and-handshake.md) | Primitives and the XK-like authenticated key exchange: message bytes, key schedule, transport frames, replay protection |
| [wire-protocol.md](./wire-protocol.md) | UDP data-plane envelope + types; TCP control-plane framing + JSON messages; membership MAC (network PSK) + per-client record check |
| [server.md](./server.md) | Coordination server: registry, IP allocation, registration (per-client record required on every network), whoami/relay/punch-hints, per-network stealth, lifecycle |
| [node-agent.md](./node-agent.md) | Node agent: TUN device, session establishment, path selection & relay fallback, the `idnet-desktop` client around it |
| [deploy-run.md](./deploy-run.md) | Operational guide: run the server (no PSK needed), add clients in the web UI, join with `idnet-desktop --config`; the removed legacy flow |
| [containerization.md](./containerization.md) | Running in Docker/Podman: the two images (`idnet-server` non-root + `/data`, `idnet` client), compose profiles (`server`/`exit`/`node`), TUN-in-container semantics, podman caveats |
| [android-client.md](./android-client.md) | Android client: architecture, web-UI config import (the only join flow) |
| [desktop-client.md](./desktop-client.md) | Linux desktop client `idnet-desktop`: one process = profiles + local web UI + tray, or a headless service from `--config FILE`; local REST/SSE API contract |
| [macos-client.md](./macos-client.md) | macOS client `idnet-mac`: one self-contained binary = profiles + local web UI, or a headless launchd service from `--config FILE`; utun TUN (control socket) + ifconfig/route routing, full-tunnel /1 split |
| [security-and-limitations.md](./security-and-limitations.md) | Trust model, per-device node key + revocation, what is and isn't protected, known limitations, roadmap |
| [web-api-contract.md](./web-api-contract.md) | Web management API contract — REST/SSE JSON shapes (implemented in the server's `--web`), client add/list/revoke, DNS-by-name semantics |
| [PROTOCOL.md](./PROTOCOL.md) | Short byte-level protocol reference (golden-vector pinned) |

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

# server on a VPS (no PSK needed — clients are added in the web UI):
idnet-server --web
# add a device in http://127.0.0.1:8787/  ->  copy the generated config to the device

# node (Linux, needs CAP_NET_ADMIN):
sudo idnet-desktop --config office-phone.json --web off
```

See [node-agent.md](./node-agent.md), [server.md](./server.md) and [deploy-run.md](./deploy-run.md) for full details.
