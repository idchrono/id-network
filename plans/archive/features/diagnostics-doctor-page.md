---
type: feature
status: completed
created: 2026-10-27
updated: 2026-10-27
---

# Diagnostics ("doctor"): layered check runner in Client.Core, Web UI page + CLI passthrough

## Status: Completed (2026-10-27 — 1e1569f)

## Summary

A diagnostic tool that runs a layer-ordered suite of connectivity checks inside the running client process and shows exactly where the connection breaks — instead of the operator manually walking the troubleshooting workflow. v1 is a new backend engine in `IdNet.Client.Core` exposing `/api/diag/run`, rendered as a pass/warn/fail/skip checklist on a new "Diagnostics" SPA page, plus a thin one-shot CLI command `doctor [--json]`. The first checks cover server reachability and DNS (mesh zone, DoH, system mode) plus the full layer skeleton: control plane, TUN/routing, peer path, gateway egress, and FM-heuristics from stats counters.

## Context

The failure-mode catalog and standard workflow already exist as prose in `.claude/skills/troubleshooting/SKILL.md` (FM1–FM10); this feature automates its step order. Key existing surfaces the checks read or probe:

- One-shot CLI pattern to copy: `src/IdNet.Client.Core/Cli/PeersCommand.cs` (reads the RUNNING instance's web API; `--web-port` / `--web-token` / `IDNET_WEB_TOKEN`), dispatch in `ClientHost.RunAsync` (`case "peers": …`).
- Client route table: `Web/Api/ClientApiRegistry.cs` (`All` list, areas like `StatsLog { get; } = StatsLogApi.Routes`), desktop adapter `Web/AspNetApiAdapter.cs`, golden contract tests `tests/IdNet.Tests/ApiContractGoldenTests.cs` + goldens.
- SSE event channel for live UI updates: `Web/EventsEndpoint.cs`, `Web/Api/EventStreams.cs`.
- State sources: `DesktopApp.GetState()` (`/api/state`: peers online/lastSeenUtc, overlay IP), `StatsStore.Snapshot()` (`/api/stats`: `StatsDrops` counters, control up/down), `/api/gateways` (`activeGateway`), routing settings `Routing.DnsMode` / `Routing.DohProvider` (`Tunnel/ClientDnsMode.cs`).
- DNS specifics: server serves no DNS — each client answers `<name>.<network>.idnet` from its own `IdNet.Core/Dns/DnsServer` on `127.0.0.1:15353`; foreign names follow the machine mode: `system` (untouched) or `direct-doh` via pinned provider from `IdNet.Core/Dns/DohProviders` (`Resolve(provider)`, `DefaultUrl`); a failed direct-doh install degrades the session to `system` with a log line.
- Egress echo precedent: `src/IdNet.Server/Net/PublicAddress.cs` uses `https://ifconfig.me/ip`, `https://api.ipify.org`.
- Platform seam: `Platform/IClientPlatform.cs` implemented by `LinuxPlatform`, `MacPlatform`, `WinPlatform` (+ `NoClientPlatform` for tests). Feature-absence convention: refuse **by name** (`…Unsupported` reason string), never silent no-op.

Constraints from the decision record (find-a-way): runs through the RUNNING instance only; desktop platforms (Linux/macOS/Windows) in scope; Android and idnet-server-side health out of v1 scope; all changes additive.

## Scope

**Included:**
- Diagnostics engine (`Diagnostics/`) in Client.Core: check registry, layer runner with early-exit/skip propagation, per-check timeouts, progress events.
- Check suite v1 (table in Approach step 1).
- `POST /api/diag/run` returning the full JSON report + SSE progress; last-report cached.
- New SPA page "Diagnostics" in the client web UI.
- CLI one-shot `doctor [--json]` passthrough printing checklist/JSON, exit code = any fail.
- Optional platform probe interface `IClientDiagnostics` implemented on Linux/Mac/Windows.

**Excluded (explicitly deferred):**
- Autonomous mode diagnosing a dead/stopped client.
- Continuous monitoring, history/timeline, incident-modal integration (Option C — inherits this engine later).
- Auto-fix of anything.
- Android app surface; new health endpoints on `idnet-server`.

## Acceptance Criteria

- [x] `curl -X POST 'http://127.0.0.1:<port>/api/diag/run?token=…'` returns a JSON report: `{ runId, startedUtc, durationMs, layers: [{ layer, checks: [{ id, title, status: pass|warn|fail|skip, detail, hint?, durationMs }] }] }`; concurrent second run gets HTTP 409.
- [x] Checks execute layer by layer (Server → ControlPlane → DNS → TunRouting → DataPlane → GatewayEgress → Health); a failed gate check marks dependent upper-layer checks `skip` with the reason naming the failed check.
- [x] Each check has its own timeout (≤5 s default) and can never hang the run past the global cap (~20 s); a timed-out check reports `fail` with "timed out".
- [x] Mesh-DNS check resolves `<self>.<network>.idnet` and one online peer name via UDP query to `127.0.0.1:15353`, using the Core DNS codec; correct A record = pass.
- [x] DoH check runs only in `direct-doh` mode (`skip` otherwise): HTTPS probe of `DohProviders.Resolve(Routing.DohProvider) ?? DohProviders.DefaultUrl` succeeds through the current connection; detects and flags degraded-to-system state.
- [x] Server check TCP-connects the profile's server control port (TLS handshake when https) and reports latency; failure hints reference FM-catalog entries where applicable.
- [x] TUN/routing check uses `IClientDiagnostics` per OS: Linux — tun iface + overlay IP + fwmark rules (`ip rule` prio-99/prio-100 table 200); macOS — utun + escape host-route; Windows — adapter + DNS override state. On `NoClientPlatform` the check reports `skip` with the reason.
- [x] Peer-path check lists each directory peer: online flag, path direct vs relay, growing-drop counters from two `StatsStore.Snapshot()` samples; Health layer flags FM1 signature (session up >60 s while rx counter frozen).
- [x] Egress check reads `activeGateway` and fetches an ip-echo over HTTPS (locally originated traffic rides the full tunnel), reporting echo IP + active gateway name; mesh-only/no-gateway = `skip`.
- [x] SPA page "Diagnostics" (tab next to DNS/Updates): Run button, live per-check progress via SSE, color-coded checklist grouped by layer, hint lines on failures, total duration; follows existing page patterns and passes the UI test suite.
- [x] `<binary> doctor` prints a human checklist (via `CliOutput.PrintTable`) and exits 0 with no fails / 1 with any fail / 2 on usage errors; `doctor --json` prints the raw report body; reuses `--web-port`/`--web-token`/`IDNET_WEB_TOKEN` like `PeersCommand`; usage text updated in all three platform binaries.
- [x] Golden contract test for `/api/diag/run` added (`ApiContractGoldenTests`); unauthorized request rejected like other routes; unit tests cover runner ordering, skip propagation, timeout, 409-busy.
- [x] Zero build warnings; old clients/servers unaffected (purely additive protocol).

## Approach

Ordered steps; each lands compilable+tested before the next.

### 1. Engine — new `src/IdNet.Client.Core/Diagnostics/`

```mermaid
flowchart LR
  subgraph After
    UI2[SPA Diagnostics NEW] -->|POST run + SSE progress| API2[DiagApi NEW]
    CLI[doctor --json NEW] --> API2
    API2 --> R[DiagRunner NEW]
    R --> C1[IDiagCheck suite NEW]
    C1 --> P[IClientDiagnostics NEW per-OS]
    C1 --> A2[/state · stats · gateways internals/]
  end
```

- `DiagModels.cs`: `enum DiagLayer { Server, ControlPlane, Dns, TunRouting, DataPlane, GatewayEgress, Health }`, `enum DiagStatus { Pass, Warn, Fail, Skip }`, records `DiagCheckResult(string Id, DiagLayer Layer, string Title, DiagStatus Status, string Detail, string? Hint, double DurationMs)` and `DiagRunReport`.
- `IDiagCheck`: `Id`, `Layer`, `bool Gate` (layer-gating), `Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct)`. `DiagContext` carries the live `DesktopApp`/engine state, settings (`DnsMode`, `DohProvider`), profile server endpoint, an `IHttpClientFactory`-ish hook, and `IClientDiagnostics?` (null when platform doesn't implement it).
- `DiagRunner`: layers run in enum order; within a layer checks run concurrently with per-check timeout (default 5 s, global cap ~20 s); first `Fail` of a `Gate` check → all remaining higher-layer checks become `Skip` ("blocked by <id>"). Emits `(checkId, status)` progress via callback for SSE. Single-flight: second concurrent run rejected (HTTP 409). Caches last report.

Check suite v1 (one file each under `Diagnostics/Checks/`):

| # | Check id | Layer · gate | Probe | Fail hint |
|---|---|---|---|---|
| 1 | `server-tcp` | Server · **gate** | TCP connect (+TLS handshake if https) to profile's server control address; latency | firewall/DNS of server hostname |
| 2 | `control-session` | ControlPlane · **gate** | engine reports control=up + registration acknowledged (lastSeen fresh) | FM2 self-DoS signature check |
| 3 | `mesh-dns` | Dns · gate(zone only) | build A-query with Core codec (`IdNet.Core/Dns`), UDP to `127.0.0.1:15353`: own name + one online peer name; compare answer vs directory IP | resolver down / wrong port |
| 4 | `doh-reachability` | Dns | mode-gated: `skip` in system mode; HTTPS GET on `DohProviders.Resolve(...) ?? DefaultUrl`; warn when session degraded to system though direct-doh configured | provider blocked via tunnel |
| 5 | `tun-routing` | TunRouting · gate | `IClientDiagnostics.RoutingProbe()` per OS (iface+IP up, fwmark rules / escape route / adapter DNS state) | missing CAP_NET_ADMIN / leftover cleanup-routing hint |
| 6 | `peer-path` | DataPlane | for each directory peer: online flag, endpoint path direct-vs-relay from engine diagnostics dump; two `StatsStore.Snapshot()` samples ~2 s apart → growing `no-peer`/`auth-failed` counters reported | FM5 stale endpoint, FM8 |
| 7 | `gateway-egress` | GatewayEgress | `activeGateway` present? ip-echo HTTPS GET (reuse PublicAddress echo URL list), report echo IP + gateway name; mesh-only = skip | gateway forwarding broken (its NAT/internet) |
| 8 | `data-plane-health` | Health | FM1 heuristic: connected >60 s while rx counter frozen or zero growth vs tx | receive loop died silently |

### 2. Platform probes — new optional seam

- New file `src/IdNet.Client.Core/Platform/IClientDiagnostics.cs`: `interface IClientDiagnostics { DiagProbeResult TunProbe(); DiagProbeResult RoutingProbe(TunnelRouting? active); }` (read-only shell-outs). Kept **separate** from `IClientPlatform` so the main seam doesn't bloat and Android is untouched; runner resolves via `platform is IClientDiagnostics d`.
- Implement in `LinuxPlatform` (`ip rule`/`ip -o addr` parsing already lives nearby in `NetConfig`), `MacPlatform` (`route -n get`, utun state), `WinPlatform` (adapter/DNS-override state incl. the `127.0.0.54-58` bind-fallback markers). All probes read-only, never mutate routing.

### 3. API area — `Web/Api/DiagApi.cs`

- Routes following `StatsLogApi` shape: `POST /api/diag/run` → synchronous full report JSON (~≤20 s bounded) + progress events pushed on the existing SSE channel (`EventStreams`); `GET /api/diag/last` → cached report or `{ "never": true }`.
- Register a new area in `ClientApiRegistry` appended to `All` (keeps historical route-table order per its doc comment); wire through `AspNetApiAdapter` like other areas (token check inherited).
- Golden contract test entries in `tests/IdNet.Tests/ApiContractGoldenTests.cs` (+ golden files) for run/last/unauthorized.

### 4. CLI passthrough — `Cli/DiagCommand.cs`

- Copy `PeersCommand` arg handling (`--web-port`, `--web-token`, env fallbacks); POST `/api/diag/run`; default output = `CliOutput.PrintTable` with columns LAYER / CHECK / STATUS / DETAIL, hint lines printed under failed rows; `--json` prints the raw body verbatim. Exit codes: 0 no fail, 1 any fail, 2 usage/connect error ("cannot reach the running instance" mirrors PeersCommand wording).
- `case "doctor": return await DiagCommand.RunAsync(args, o.Binary);` in `ClientHost.RunAsync` next to `"peers"`; extend Usage strings in Linux/Mac/Windows `Program.cs`.

### 5. SPA page — `Web/ui/src/pages/DiagnosticsPage.tsx` (+ `pages/diagnostics/CheckList.tsx`)

- Nav entry `{ page: "diagnostics", label: "Diagnostics" }` in `App.tsx` after dns/updates; render alongside `<DnsPage …/>` pattern (hidden-prop pages).
- UI: Run button (disabled + spinner while a run is active, incl. one started from CLI), live status flips in via SSE events, checklist grouped by layer with pass/warn/fail/skip color coding, hint text on failures, total duration footer. Reuse existing components/styles from the Logs/Statistics pages; dark+light themes.
- Add a test in `ui/src/__tests__` following existing page patterns (render states pass/fail/skip, run-button disabled during run).

## Alternatives Considered

- **Option B — pure frontend aggregation page over existing `/api/state|stats|gateways`:** rejected — browser JS cannot UDP-query `127.0.0.1:15353`, probe DoH separately from other traffic, attribute egress to the tunnel, or read TUN/ip-rule state → covers ~3 of 8+ checks and duplicates diagnostic logic in TS where it drifts from the code.
- **Option C — continuous monitor with history/timeline + incident integration:** deferred as the natural evolution of this engine (same `IDiagCheck`s and JSON reused); ~2× effort, background-cycle battery/noise cost, touches `DesktopApp` lifecycle. Not v1.
- **Standalone separate binary / autonomous mode diagnosing a dead client:** rejected at find-a-way stage — chosen form is a Web UI page through the running instance; autonomous probing re-implements engine internals for marginal gain.
- **Extending `IClientPlatform` directly instead of a second interface:** rejected — would force Android/`NoClientPlatform` churn and bloat the session-critical seam for read-only probes.

## Risks & Open Questions

- **Probe traffic while the tunnel is half-broken**: ip-echo/DoH probes are locally originated and ride whatever routing exists — results must be interpreted per layer order (that's why TunRouting gates GatewayEgress). Keep every probe timeout hard.
- **ip-echo endpoint choice** (deferred): v1 reuses the external echo URLs from `PublicAddress.cs`; a server-hosted `/api/echo` on the mesh would remove an external dependency — revisit if flaky.
- **FM-heuristic false positives** (FM1 frozen-rx on an idle-but-healthy node): mitigated by reporting `warn`, not `fail`, when tx is also near-zero.
- macOS/Windows probe implementations need real-host verification at deployment time (per repo convention); CI covers only Core logic + API contracts.
- Deferred explicitly: auto-fix, history, Android surface, idnet-server health endpoints.

## Implementation Result

**Status:** completed · **Date:** 2026-10-27 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Diag engine core | done | `Diagnostics/`: DiagModels, IDiagCheck, DiagContext (injectable providers), DiagRunner (layer order, gate-skip, timeouts+cap, single-flight, progress, cache); 11 runner tests |
| 2 | State-based checks | done | ServerTcpCheck, ControlSessionCheck, DataPlaneHealthCheck + DiagSuite factory; state-test matrix green |
| 3 | DNS checks | done | MeshDnsCheck (Core codec `DnsWire`, UDP→:15353, injectable endpoint), DohReachabilityCheck (mode-gated, degrade detect); hermetic loopback-responder tests |
| 4 | IClientDiagnostics seam | done | Optional probe interface + Linux/Mac/Win read-only impls via pure parsers (`LinuxProbe`/`MacProbe`/`WinProbe` in IdNet.Core/Net) + TunRoutingCheck gate; FM2-regression fixtures |
| 5 | DataPlane/Egress checks | done | PeerPathCheck (+additive `MeshNode.GetPeerPaths()`/`Engine.PeerPaths`), GatewayEgressCheck (echo chain, 4 s sub-budget); drop-growth detection tested |
| 6 | /api/diag API area | done | DiagApi (`POST run`/`GET last`) appended to ClientApiRegistry, SSE `diag-progress` frames, live-context projections on DesktopApp/Engine; golden contract captures + 409/unauth/SSE integration tests |
| 7 | CLI doctor passthrough | done | `Cli/DiagCommand.cs` + `case "doctor"` + Usage text ×3 binaries; table/hint rendering pure-tested; real-binary smoke vs HTTP stub (table, --json, exit codes 0/1/2) |
| 8 | SPA Diagnostics page | done | DiagnosticsPage + CheckList, nav tab `#/diagnostics`, live SSE flips incl. foreign-initiated runs; vitest/lint/build clean; embedded bundle regenerated |
| 9 | Update knowledge-base | done | New `features/diagnostics/diagnostics-doctor.md`; desktop-client API rows, index section, log entry, README tree updated |

**Changed areas:** IdNet.Client.Core (new Diagnostics/, Web/Api/DiagApi.cs, Cli/DiagCommand.cs, Platform/IClientDiagnostics.cs, additive Engine/DesktopApp/ClientHost/registry/event-surface edits), IdNet.Core (MeshNode additive path surface, Net probe parsers), three platform projects (probe impls + usage text), client SPA (new page/nav/store/types + bundle), tests (+~150 diag/golden cases), knowledge-base.
**Verification:** final full run by task 08: `dotnet test IdNet.slnx -c Release` → **1599 passed / 0 failed**; UI: vitest 238/238, lint+build clean; builds zero-warning across all TFMs. Earlier full runs showed only the documented pre-existing network-timing integration flakes (pass in isolation).
**Manual checks remaining:** browser walkthrough of the Diagnostics page on a live client (dark+light, live SSE progress, fail hints); macOS and Windows TUN/routing probes against real hosts (parsers fixture-pinned, shells unverified there); egress echo through a real exit node vs mesh-only skip path.
