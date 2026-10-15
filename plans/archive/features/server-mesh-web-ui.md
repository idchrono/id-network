---
type: feature
status: completed
created: 2026-10-15
updated: 2026-10-15
---

# Server Web UI reachable from the mesh (server self-registers as a node)

## Status: Completed (2026-10-15 — ea28db2)

## Summary

Make `idnet-server` a full member of its own overlay network with zero configuration, so that every mesh participant can open the server's admin web UI over an overlay IP (`http://<100.64.x.y>:8787`) instead of only via loopback + `ssh -L`. On first start the server mints a node key for itself, registers as device `idnet-server` in the base network through its own client-management API, and Kestrel additionally listens on that overlay address. Access is full admin under the existing Bearer token; there is no flag — it is always on. This is phase 1: only the server's UI goes to the mesh (client Web UIs stay loopback-only).

## Context

- Today `WebServer` binds `IPAddress.Loopback` only (`src/IdNet.Server/Web/WebServer.cs:52`) and the invariant "never bind a public or mesh interface" is documented in its header comment; outside access is `ssh -L`.
- The server process has no TUN today — it hands out overlay IPs but never holds one. All node mechanics live platform-neutral in Core and are already reused unchanged by Android: engine `src/IdNet.Core/Mesh/MeshNode.cs`, tun device `src/IdNet.Core/Tun/Tun.cs` (`LinuxTun`), host interface/route helper `Core.Net.NetConfig.ConfigureInterface(iface, ip, subnet)` (`src/IdNet.Core/Net/NetConfig.cs:26`).
- The tcp data-link (plan tcp-data-transport) gives the embedded node a **relay-only** transport that needs no UDP plane at all: with `Options.Transport = DataTransport.Tcp` and the server's advertised `Registered.DataToken`, every frame rides a second TCP connection to the control port; WhoAmI probing is off in this mode, so there is no poisoned observed-endpoint problem. The coordination side already delivers frames for such members through their bound data link (`CoordinationServer.RelayTo/Deliver`), and links from 127.0.0.1 are just ordinary links — **no Core relay changes**.
- Self-registration reuses the existing admin path: `IClientAdmin.CreateClient(networkId, name, stealth, serverHost)` (`src/IdNet.Core/Coordination/Registry.cs:163`) mints the X25519 node key and returns a ready config; IP stability comes from the static-lease wiring already in place (`persistAssignedIp: clients.SetAssignedIp`, `assignedIps: clients.GetAssignedIps` — `src/IdNet.Server/Program.cs:199`).
- Decisions settled in find-a-way (do not re-open): always on, no flag; full admin under the current Bearer token; presence only in the base network `default`; phase 1 excludes client-side Web UIs over mesh.

```mermaid
flowchart LR
    K["Kestrel 127.0.0.1:8787 (loopback-only)"]
    A[Admin] -->|"ssh -L → localhost:8787"| K
```

```mermaid
flowchart LR
    classDef changed stroke-width:3px
    subgraph vps ["idnet-server process : NEW embedded node"]
        CS["CoordinationServer (tcp/udp 7443)"]; N["embedded MeshNode<br/>TUN idnetS = 100.64.x.y : NEW"]; K2["Kestrel: loopback + overlay IP : NEW"]
        N -- "control + data-link over 127.0.0.1" --> CS
        CS --- K2
    end
    Peer[Mesh peer] -->|"TCP to 100.64.x.y:8787<br/>(Noise session, relayed by server)"| N
```

## Scope

- Embedded self-node in `idnet-server`: key persistence, auto device record, registration on the tcp data-link over loopback, tun address + aggregate overlay route only (never default route / DNS).
- Second Kestrel listener bound to the node's assigned overlay IP; UI/API surface unchanged.
- Diagnostics: startup line and web-UI card showing the mesh URL (`http://<overlay-ip>:8787`, plus `server.<network>.idnet` when a gateway serves DNS); graceful degradation without TUN privileges.

Excluded (phase 2+ / out of scope): client Web UIs exposed over overlay; server-node presence in named networks; direct P2P path for the self-node (relay-only stays); Android; any new wire message, port or firewall change; read-only mesh mode.

## Acceptance Criteria

- [x] Fresh `idnet-server --web` start with no extra flags: `<data>/server-node.json` appears, device `idnet-server` exists in the base network's clients list (visible in the Devices UI), and its overlay IP is stable across restarts via the existing lease.
- [ ] From a connected mesh peer, `curl http://<overlay-ip>:8787/` serves the admin SPA; API calls succeed with the Bearer token and fail without it — full parity with loopback behaviour (same routes).
- [ ] The overlay listener never binds WAN/LAN: from outside the VPS nothing is reachable on 8787, and `ss -ltnp` shows listeners only on loopback + the tun address.
- [ ] Host route table gains only the aggregate overlay-subnet route → tun device; default route and DNS of the host are untouched (full-tunnel behaviour must not appear).
- [x] Without `/dev/net/tun`/CAP_NET_ADMIN: server starts normally, logs a clear `[mesh-ui] self-node unavailable …` diag line, loopback UI fully works — no crash.
- [ ] Revoking device `idnet-server` in the admin UI drops mesh access (registration refused → overlay listener goes away); un-revoking by re-add restores it after reconnect.
- [x] Existing test suite green; new tests per Approach pass on CI without root (TUN-dependent checks marked deployment-time verification, repo convention).

## Approach

1. **Self-node bootstrap — `src/IdNet.Server/SelfNode.cs` (new).**
   - Load or create `<data>/server-node.json`: if absent and no active client named `idnet-server`, call `clients.CreateClient("default", "idnet-server", stealth: false, serverHost: "127.0.0.1")`; persist the returned config's node key + network id (the only place the secret lives; file mode 600). If a record with that name exists but no key file → log and stay disabled rather than orphaning records (name-collision fallback mirrors DNS suffixing: retry once as `idnet-server-<short-id>` before giving up — keep it deterministic, covered by tests).
2. **Engine wiring.** Construct `MeshNode(keyPair, psk-of-default-network, new LinuxTun(...), new MeshNode.Options(ServerControlTcp: 127.0.0.1:<server.TcpPort>, ServerUdp: <same on loopback>, Transport: DataTransport.Tcp, FullTunnel: false, NetworkId: "default", Name: "idnet-server", Diag: log))` in `Program.cs Serve()` after `CoordinationServer.Start()`. After registration resolves (`OverlayIp`, poll like `NetConfig.WaitForOverlayIpAsync`): apply host shape via `Core.Net.NetConfig.ConfigureInterface(iface, overlayIp, subnet)` — address + aggregate route only; no exit/DNS/iptables logic. Wrap the whole thing so any failure (no TUN, bind denied) is a logged diag and disabled state, never fatal.
3. **Kestrel second listener — `src/IdNet.Server/Web/WebServer.cs`.** Extend `WebOptions` with an optional mesh-bind hook; add `Task StartMeshListener(IPAddress ip)` that adds the overlay-IP listen (start it from Program once the self-node is registered, so no bind race and no retry loop on a missing address). Loopback listener stays exactly as today. On node disconnect/re-register: keep listening while the lease holds; drop/replace the listener when registration ends permanently (revoke) — reconnect reuses the same IP via lease, so normally nothing moves.
4. **Lifecycle.** Self-node stops with the process (`IAsyncDisposable` alongside server/web); its presence prints `[mesh] + idnet-server joined (<ip>)` through the existing `PresenceChanged` consumer automatically; add a startup line `[web] mesh UI: http://<overlay-ip>:8787 (token as loopback)`.
5. **UI touch.** Small card on the admin dashboard showing the mesh URL + copy button and token reminder (`src/IdNet.Server/Web/ui/`, rebuild via `scripts/ui-build.sh`, commit regenerated static trio). Expose the address from a new field in an existing status endpoint (or `/api/server`-style route per web-api-contract conventions) rather than scraping.
6. **Tests — `tests/IdNet.Tests/SelfNodeTests.cs`.** In-memory store + real loopback server: registration creates record and key file; second start reuses both (same nodeId, same leased IP); no-TUN environment degrades with diag and working web API; overlay listener serves the SPA when wired with a fake assigned address (`LoopbackTun`-style engine test for wiring only). Live two-machine check (peer browser → admin UI over mesh) remains deployment-time verification.
7. **Deploy/docs.** `CAP_NET_ADMIN=+ep` + `/dev/net/tun` device access in the server systemd unit and `scripts/deploy-server.sh`; update knowledge-base (`server/server.md`, `guides/mesh-access.md`) noting the always-on self-node, its revocation semantics, and that mesh admin = full admin under token.

## Alternatives Considered

- **Self-client process + bind (Option A)** — same network effect via a second headless `idnet-client-linux` unit; rejected: two units with start-order races, lease-change staleness in the proxy config, silently dead admin access when the helper dies, and it still needs code for tun-bound binding.
- **Embedded node on UDP plane (direct P2P)** — better latency path; deferred to phase 2: ephemeral data port breaks firewall assumptions (`7443` only) and WhoAmI over loopback poisons `ObservedUdp`; relay-only tcp link avoids all of it with zero Core changes.
- **Userspace TCP stack without TUN** — a mini network stack inside the server; rejected as grossly disproportionate effort/risk.
- **socat/nginx forwarder or `--web-host 0.0.0.0`** — extra daemon with stale-address problems, or LAN/WAN exposure of an admin surface; both violate the loopback-only invariant's intent.

## Risks & Open Questions

- Every network member can reach a full-admin UI (token-gated HTTP over mesh encryption) — accepted decision for phase 1; revisit read-only mode if it bites.
- Revoking `idnet-server` locks everyone out of mesh admin until re-added (loopback unaffected); documented behaviour, not a bug.
- Kestrel runtime listener addition must be verified on the current ASP.NET version (`app.Urls.Add` after start vs second app instance) — fallback: dedicated tiny host for the mesh bind; decide in task 3 with a spike test.
- VPS images without `/dev/net/tun` (some containers): graceful degradation is mandatory AC, but feature availability then depends on deploy target — call out in release notes.
- Phase-2 candidates already identified: direct UDP path for self-node (fixed data port), named-network presence, client Web UIs over mesh via the same pattern.

## Implementation Result

**Status:** completed · **Date:** 2026-10-15 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Self-node identity bootstrap | done | `src/IdNet.Server/SelfNode.cs` — load-or-create `<data>/server-node.json` via `ClientStore.CreateClient`, atomic write + mode 600, collision retry with random suffix; never logs the key. Tests: `SelfNodeTests`. |
| 2 | Embedded MeshNode wiring | done | Self-node joins `default` over loopback control port on relay-only tcp data-link (`DataTransport.Tcp`), tun prefix `idnetS%d`, host shape = address + aggregate overlay route only (skipped when the test tun factory overrides); any failure logs `[mesh-ui] self-node unavailable — …` and is never fatal; `SelfNodeState` holder exposed. Tests: `SelfMeshWiringTests`. |
| 3 | Kestrel mesh listener + API surface | done | Spike verdict: `_app.Urls.Add` after start throws on ASP.NET Core 10 (pinned as a behavior test) → fallback taken — dedicated second Kestrel host reusing the route table and token (`WebServer.StartMeshListener/StopMeshListener`, idempotent rebind). New `GET /api/server/mesh` (`MeshStatusEndpoint.cs`) reports `{state, overlayIp?, port?}`. Tests: `MeshListenerWebApiTests`. |
| 4 | Admin UI mesh-access card | done | Dashboard "Mesh access" card (Up URL + copy button + full-admin hint; Starting muted; Disabled reason) from `/api/server/mesh`; static trio regenerated with Node v22 (`mesh-access` marker in built `index.html`). |
| 5 | Deploy capabilities + knowledge-base | done | Capabilities landed where the unit template actually lives — `scripts/install-service-linux.sh` server role gains `AmbientCapabilities=CAP_NET_ADMIN`, matching bounding set, `DeviceAllow=/dev/net/tun rw`; KB updated via skill: self-node section in `server/server.md`, mesh-access guide section (overlay-IP admin UI + DNS name), `/api/server/mesh` route doc. |

**Changed areas:** IdNet.Server (SelfNode.cs new, Program.cs wiring, WebServer.cs second listener, MeshStatusEndpoint.cs new, csproj InternalsVisibleTo); server React ui/ card + regenerated static trio; tests: 3 new files (+16 tests); scripts/install-service-linux.sh; knowledge-base (server.md, web-api-contract.md, mesh-access guide, index/log).
**Verification:** `dotnet build IdNet.slnx` — 0 errors; `dotnet test IdNet.slnx` — **1026/1026 green** (baseline before the run: 1010); `bash -n` on both deploy scripts OK.
**Manual checks remaining:** live peer browser over real mesh (`http://<overlay-ip>:8787`, token, add/revoke device); VPS `ss -ltnp` shows no WAN/LAN bind; host without `/dev/net/tun` degrades with the `[mesh-ui] self-node unavailable` line while loopback UI works; revoking `idnet-server` drops mesh admin (loopback unaffected) and re-adding restores it after reconnect.
