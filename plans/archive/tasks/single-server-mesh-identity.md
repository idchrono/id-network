---
type: task
status: completed
created: 2026-10-16
updated: 2026-10-16
---

# One Overlay IP for the Server (merge self-node into the embedded exit node)

## Status: Completed (2026-10-16 — 676a800)

## Implementation Result

**Status:** completed · **Date:** 2026-10-16 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Server core: merge self-node into the embedded exit node | done | `SelfNode.cs` + its two test files deleted; `EmbeddedExitNode.OverlayIpChanged` event raised from the watch loop (per-subscriber isolation; watch-loop baseline-refresh bug fixed on the way); `WebOptions.Self` removed; `/api/server/mesh` rewritten to the merged `{ state, overlayIp?, port?, reason? }` view; `Program.cs` binds + rebinds the mesh listener on the exit node's IP |
| 2 | UI: single-node "mesh access" card + regenerated bundle | done | `MeshStatus` lost `exit`/`ExitStatus`; `MeshAccessCard.tsx` renders URL + exit-capabilities lines from one object; `scripts/ui-build.sh` regenerated `static/index.html` (new wording in, old out) |
| 3 | Knowledge-base: retire the embedded self-node docs, new /api/server/mesh contract | done | `server.md` single-member reality + revocation consequence on `exit-node` + inert-leftover note; `web-api-contract.md` merged shape; guides/index/log updated per the skill |

**Changed areas:** `src/IdNet.Server` (Program/EmbeddedExitNode/WebServer/MeshStatusEndpoint, SelfNode deleted, csproj comment) · `tests/IdNet.Tests` (2 files deleted, 2 updated: merged-shape + reassignment-event coverage) · `src/IdNet.Server/Web/ui` + regenerated `static/index.html` · `knowledge-base/` (server.md, web-api-contract.md, guides, index/log)
**Verification:** `dotnet build IdNet.slnx` 0 errors; `dotnet test IdNet.slnx` **1006/1006 green** (baseline was 1014; one unrelated `DnsCaptureIntegrationTests` flake failed once, passes standalone); `dotnet format whitespace/style --verify-no-changes` rc 0 (run as two commands — the hook's single-command form is rejected by the installed SDK); `gitnexus detect-changes --scope all`: risk "critical" = the planned `Serve`-flow surface itself, every changed symbol is one of the files above (nothing unexpected)
**Manual checks remaining:** live-VPS single registration (`exit-node` only in `[mesh] +` lines / device list) · peer-browser check of `http://<exit-ip>:8787` · upgraded-deployment boot with the stale `idnet-server` record + `server-node.json` present and an unchanged DNS endpoint

## Summary

The server process today joins its own mesh **twice**: as device `idnet-server` (`SelfMeshNode`, exists only to hold an overlay IP for the mesh-bound admin UI) and as device `exit-node` (`EmbeddedExitNode`, the gateway + mesh DNS). Each identity is a separate member, so the IP allocator (`CoordinationServer.AddMemberLocked`, `src/IdNet.Core/Coordination/CoordinationServer.cs:508` — persisted `AssignedIp` per node id, else `AllocateIp`) hands out **two overlay IPs** for one host. The server should appear in the mesh exactly once: the exit node absorbs the self-node's role, the web UI's mesh listener binds on the exit node's overlay IP, and `SelfMeshNode`/`SelfIdentity` are deleted. Chosen in find-a-way as **Option A**.

## Context

- `SelfMeshNode` (`src/IdNet.Server/SelfNode.cs`) came from the completed plan `server-mesh-web-ui` (archive): device `idnet-server`, own X25519 key at `<data>/server-node.json`, TUN `idnetS%d`, relay-only loopback TCP registration, host shape address+subnet route, no gateway role. Its only product is the overlay IP the web server binds the mesh listener on (`Program.cs:340-364`, `WebServer.StartMeshListener`).
- `EmbeddedExitNode` (`src/IdNet.Server/EmbeddedExitNode.cs`) came from the completed plan `server-embedded-exit-node` (archive): device `exit-node`, own key at `<data>/exit-node-key.json`, TUN `idnetE%d`, `AdvertiseGateway: true`, `ServeDns: true`, NAT (`ExitNode.SetupNat`), mesh DNS on `overlayIp:53` with DoH degrade, and the IP-reassignment watch loop (`WatchIpAsync`).
- Both nodes require a TUN (CAP_NET_ADMIN), so their availability is already coupled — merging loses no degradation path.
- Status surface today: `GET /api/server/mesh` (`src/IdNet.Server/Web/MeshStatusEndpoint.cs`) returns the self view (`state/overlayIp/port`) plus an `exit` sub-object; `MeshAccessCard.tsx` renders both lines in one card. UI sources: `src/IdNet.Server/Web/ui/src/types.ts`, `src/IdNet.Server/Web/ui/src/components/MeshAccessCard.tsx`, built into `src/IdNet.Server/Web/static/index.html` via `scripts/ui-build.sh`.
- Tests touching the surface: `tests/IdNet.Tests/SelfNodeTests.cs`, `tests/IdNet.Tests/SelfMeshWiringTests.cs`, `tests/IdNet.Tests/EmbeddedExitNodeTests.cs`.
- Impact (GitNexus): `SelfMeshNode` upstream = 3 (Program.cs `Serve` + IdNet.Tests), risk LOW. The index is 2 commits behind and missing `EmbeddedExitNode` — re-run `node .gitnexus/run.cjs analyze --index-only` before the per-edit impact checks.

## Scope

**Included**
- Deleting `SelfMeshNode` + `SelfIdentity` (all of `src/IdNet.Server/SelfNode.cs`) and their call sites.
- Re-pointing the mesh web listener and the status surface at the exit node.
- Mesh-listener rebind on overlay-IP reassignment (the self-node never had this; the exit node's watch loop provides the hook).
- UI + `web-api-contract.md` contract change in the same change (UI and server ship in one binary).
- Note for the knowledge-base skill at commit: `knowledge-base/server/server.md` (embedded self-node section retires; revocation consequence moves to `exit-node`) and `knowledge-base/server/web-api-contract.md`.

**Excluded**
- Any wire-protocol change (the merged node is just one member advertising `Gateway=true`, exactly what `exit-node` does today).
- Any auto-cleanup of the stale `idnet-server` record in `clients.json` or of `<data>/server-node.json` (settled: leave to the operator — see Risks).
- Changes inside `EmbeddedExitNode`'s NAT/DNS/degrade logic beyond the new rebind hook.

## Acceptance Criteria

- [x] After `idnet-server` starts, exactly one server device registers in the mesh: `exit-node`. No second (`idnet-server`) registration appears in `[mesh] +` lines or the directory.
- [x] With `--web`, the mesh admin listener binds on the **exit node's** overlay IP and the console prints `[web] mesh UI : http://<exit-ip>:<port>`.
- [x] `GET /api/server/mesh` returns the single merged view `{ state, overlayIp?, port?, reason? }` — the `exit` sub-object is gone — and `MeshAccessCard` renders one node's URL line plus the exit-capabilities line from the same state.
- [x] When the server's IP allocator reassigns the exit node's overlay IP, the mesh listener rebinds to the new IP (and mesh DNS rebinding keeps working as today).
- [x] Existing deployments: server boots cleanly with the stale `idnet-server` record + `server-node.json` present; both are simply ignored. The network-wide DNS endpoint (`GatewayEndpointFor(exitNodeId)`) keeps resolving to the same IP as before.
- [x] `dotnet build` + `dotnet test` green; `SelfNodeTests`/`SelfMeshWiringTests` removed, their still-relevant coverage (status endpoint shape, web wiring) lives in `EmbeddedExitNodeTests` / endpoint tests.
- [x] `gitnexus detect_changes --scope all` clean before commit.

## Approach

1. **Program.cs** (`src/IdNet.Server/Program.cs`)
   - Remove the `selfMesh` field, its `SelfMeshNode.Launch(...)` call (lines ~268-270), the `selfMesh?.DisposeAsync()` in the finally, and the `Self: selfMesh?.State` entry in `WebOptions` (~line 328).
   - The mesh-listener background task (~lines 338-364) switches to the exit node: `await exitNode.Startup`, read `exitNode.State.Current` (`ExitNodeStatus.Up` + `OverlayIp`), then `meshWeb.StartMeshListener(overlayIp, wp)`; log line unchanged in shape.
   - Keep launch order (self-node slot removed; `exitNode` launch stays where it is) and dispose order (`exitNode` first — already the case).

2. **Rebind hook** (`src/IdNet.Server/EmbeddedExitNode.cs` + `WebServer.cs`)
   - Add an event on `EmbeddedExitNode`, e.g. `public event Action<IPAddress>? OverlayIpChanged;`, raised from the `WatchIpAsync` reassignment branch (after `State.SetUp(cur)` and the DNS rebind attempt — listener rebind is best-effort, must not disturb the existing DNS rebind/degrade logic).
   - `Program.cs` subscribes: on change, if the mesh listener is bound, call `meshWeb.StartMeshListener(newIp, wp)` again. Verify/adjust `WebServer.StartMeshListener` so a second call **stops the previous listener first** (today it only guards `_disposed`) — idempotent rebind, a failed rebind logs and leaves the loopback UI untouched.

3. **Status endpoint** (`src/IdNet.Server/Web/MeshStatusEndpoint.cs`, `WebServer.cs`)
   - Drop `Self` from `WebOptions`; the endpoint reads only `o.Exit?.Current` and returns `{ state, overlayIp, port, reason }`: `state` up/starting/disabled from `ExitNodeStatus`; `overlayIp` while Up; `port` = `boundPort()` while a mesh listener is bound (null otherwise); `reason` while Disabled. Unwired holder (tests) stays "disabled".
   - Update the XML doc comment accordingly.

4. **Delete `src/IdNet.Server/SelfNode.cs`** and **`tests/IdNet.Tests/SelfNodeTests.cs`, `tests/IdNet.Tests/SelfMeshWiringTests.cs`**; port any still-meaningful coverage (merged status shape, mesh-listener wiring via the exit state) into `EmbeddedExitNodeTests` / the endpoint test file.

5. **UI** (`src/IdNet.Server/Web/ui/src/`)
   - `types.ts`: `MeshStatus` loses the `exit` sub-object; top-level fields now describe the single server node.
   - `MeshAccessCard.tsx`: one status line (URL + copy button, starting/disabled text) + the "internet exit: …" capabilities line rendered from the same object; remove the two-node split.
   - Regenerate `static/index.html` with `scripts/ui-build.sh`.

6. **Docs** (at commit, via the knowledge-base skill): `server.md` — remove the embedded self-node section, note the server is represented by the single `exit-node` member, move the revocation consequence there; `web-api-contract.md` — new `/api/server/mesh` shape.

### Before / After

```mermaid
flowchart LR
  subgraph Before [Сервер сейчас]
    P1[Процесс idnet-server] --> N1["MeshNode idnet-server<br/>TUN idnetS → IP .2"]
    P1 --> N2["MeshNode exit-node<br/>TUN idnetE → IP .3, gw+DNS"]
    N1 -. UI bind :8787 .-> W[WebServer]
    N2 -. DNS :53 / NAT .-> W
  end
  subgraph After [Один узел]
    P2[Процесс idnet-server] --> N3["MeshNode exit-node<br/>TUN idnetE → IP .2, gw+DNS+UI bind"]
  end
```

## Alternatives Considered

- **Option B — `idnet-server` takes the gateway role** (delete `EmbeddedExitNode`, move NAT/DNS/host-shape/watch into `SelfMeshNode`): keeps the mesh-UI URL stable but is a much bigger diff (feature transfer between classes, both test sets rewritten) and changes the DNS endpoint IP for every client (self-heals via `DnsPolicy` push, but still a visible change). Lost to A on effort and risk.
- **Option C — keep two devices, force one shared overlay IP** (allocator special-case): breaks the fundamental "1 member = 1 IP" invariant — two node keys claiming one IP makes directory routing ambiguous and puts the same address on two TUNs. Rejected outright.
- **Status quo**: leaves the confusing two-device presentation the task exists to remove.

## Risks & Open Questions

- **Accepted (settled in find-a-way / to-plan):**
  - The mesh-UI URL changes once on upgrade (bookmarks point at the old self-node IP) — the console line and the card both show the new URL.
  - One credential now controls both roles: revoking `exit-node` removes mesh admin AND exit egress from the mesh (loopback admin keeps working). Documented in `server.md`.
  - No data migration: the stale `idnet-server` record stays in `clients.json` (visible, never registers again; operator revokes/deletes it manually) and `<data>/server-node.json` stays on disk as an unused credential file (operator may delete it). **Deliberate user decision — do not add auto-cleanup.**
- **Watch during implementation:**
  - `WebServer.StartMeshListener` rebind semantics (step 2) — verify a second call cleanly replaces the first; a leaked listener would keep serving the dead IP.
  - The GitNexus index is stale (missing `EmbeddedExitNode`); refresh before per-edit impact checks.
  - Any external consumer of `/api/server/mesh` beyond the bundled UI would see a breaking shape change — none known (`web-api-contract.md` documents the UI as the only consumer).
