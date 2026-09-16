# idnet — Knowledge Base

Technical documentation for **idnet**, a lightweight self-hosted mesh VPN (a minimal Tailscale-alike) written in C# / .NET 10. It joins several devices into private IPv4 overlays (legacy `100.64.0.0/16`, plus a `/24` in `100.65.0.0/16` per created network) with end-to-end encryption and NAT traversal through a small coordination + relay server you run on your own VPS. One server can host several independent networks, plus an embedded web admin UI and a DNS-by-name zone (`<name>.<network>.idnet`).

> This knowledge base describes the code as implemented in this repository. Where something is an MVP simplification or not yet built, it says so explicitly — do not assume production features that aren't documented here.

## Documents

| File | What's inside |
|---|---|
| [architecture.md](./architecture.md) | System overview, components, the two planes (control/data), threading model, end-to-end packet flow |
| [crypto-and-handshake.md](./crypto-and-handshake.md) | Primitives and the XK-like authenticated key exchange: message bytes, key schedule, transport frames, replay protection |
| [wire-protocol.md](./wire-protocol.md) | UDP data-plane envelope + types; TCP control-plane framing + JSON messages |
| [server.md](./server.md) | Coordination server: registry, IP allocation, whoami/relay/punch-hints, lifecycle |
| [node-agent.md](./node-agent.md) | Node agent: TUN device, session establishment, path selection & relay fallback, CLI + env vars |
| [deploy-run.md](./deploy-run.md) | Operational guide: run the server and join nodes using standalone `build.sh` artifacts |
| [containerization.md](./containerization.md) | Running in Docker/Podman: image, compose profiles (`server`/`exit`/`node`), TUN-in-container semantics, PSK handling, podman caveats |
| [security-and-limitations.md](./security-and-limitations.md) | Trust model, what is and isn't protected, known limitations, roadmap |
| [web-api-contract.md](./web-api-contract.md) | Web management API contract — REST/SSE JSON shapes (implemented in `serve --web`), device invites, DNS-by-name semantics (implemented in `serve --dns`) |

## Source layout (ground truth)

```
src/IdNet.Core/     Crypto.cs Noise.cs CipherState.cs Identity.cs Wire.cs Control.cs Tun.cs Registry.cs NetworkStore.cs DnsServer.cs CoordinationServer.cs MeshNode.cs
src/IdNet.Cli/      Program.cs        # single CLI for BOTH roles: `serve` (server, optional --web/--networks/--dns) | `init` / `up` (client). Linux only.
src/IdNet.Cli/Web/  WebServer.cs static/   # embedded web UI (Kestrel) + static SPA, token-gated
tests/IdNet.Tests/  HandshakeTests.cs IntegrationTests.cs RegistryContractTests.cs NetworkStoreTests.cs MultiNetworkTests.cs DnsServerTests.cs DnsIntegrationTests.cs MultiNetworkDataPlaneTests.cs WebApiTests.cs LiveRegistryTests.cs ControlClient.cs (shared test helper)
Dockerfile compose.yaml scripts/container.sh   # container image + profiles (server|exit|node), docker or podman. Linux only.
```

## Quick start

```bash
dotnet build -c Release && dotnet test -c Release   # unit + in-process end-to-end tests
# server on a VPS:
idnet serve --tcp 7443 --udp 7443 --psk-file /etc/idnet-psk.hex
# node (Linux, needs CAP_NET_ADMIN):
IDNET_PSK_FILE=/etc/idnet-psk.hex idnet up --server vps.example.com
```

See [node-agent.md](./node-agent.md) and [server.md](./server.md) for full details.
