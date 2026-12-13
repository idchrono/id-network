---
type: Component
title: Route trace (Diagnostics → Route trace)
description: 'Request one http(s) URL through the live desktop session and show the path its packets took — the resolver that answered, the kernel layer and table row that decided, the exit node the engine really used (one-shot flow tap) against the prediction from the packet path''s own walk, whether the site answered, whether DNS observation is proven, and whether the mapping predates the trace''s own lookup (mappedBefore); POST /api/diag/trace, SSE trace-progress, a secret-free Markdown report, the SPA sub-tab.'
tags: [diagnostics, routing, dns, web-api, ui, client]
status: stable
generated: { by: agent/qwen4-35b-a3b, at: 2026-12-12T20:54:36+05:00 }
sources:
  - id: issue-312
    resource: https://github.com/idchrono/id-network/issues/312
    title: 'macOS: domain traffic rules are silently inert while route trace and the observation panel report ok — the trace checks observation before the prediction, TraceDns.MappedBefore keeps its own lookup from earning an ok, and the rule/exit hops name why a matched domain row is not proof of ordinary traffic'
  - id: issue-300
    resource: https://github.com/idchrono/id-network/issues/300
    title: 'Route trace in Diagnostics: request a URL through the live session and show the path its packets took'
  - id: tracer
    resource: src/IdNet.Client.Core/Diagnostics/Trace/RouteTracer.cs
    title: RouteTracer — refusals, single flight, DNS → prediction → tap + probe → verdict, hops, progress steps, the last trace + its snapshot; #312 observation check before the prediction and the MappedBefore rule/exit warnings
  - id: trace-records
    resource: src/IdNet.Client.Core/Diagnostics/Trace/RouteTrace.cs
    title: RouteTraceTarget (URL parse + query elision) and the API records RouteTrace / TraceSession / TraceDns (incl. MappedBefore) / TracePrediction / TraceStep / TraceObservation / TraceProbe / TraceHop / TraceVerdict
  - id: trace-host
    resource: src/IdNet.Client.Core/Diagnostics/Trace/RouteTraceHost.cs
    title: IRouteTraceHost seam + AppRouteTraceHost (engine pass-throughs, the desktop-only gate, the table fingerprint, the live DnsObservationStatus facts and the observation ring read before the trace's own lookup)
  - id: trace-probe
    resource: src/IdNet.Client.Core/Diagnostics/Trace/RouteTraceProbe.cs
    title: IRouteTraceProbe + HttpRouteTraceProbe — one GET over an unmarked IPv4 socket bound before connect, headers only, no redirects
  - id: trace-report
    resource: src/IdNet.Client.Core/Diagnostics/Trace/RouteTraceReportBuilder.cs
    title: RouteTraceReportInput + RouteTraceReportBuilder — the one-file Markdown report, 64 KiB log budget
  - id: diag-api
    resource: src/IdNet.Client.Core/Web/Api/DiagApi.cs
    title: POST /api/diag/trace + GET /api/diag/trace/report
  - id: api-response
    resource: src/IdNet.Client.Core/Web/Api/ApiResponse.cs
    title: ApiResponse.Attachment — an in-memory UTF-8 document as a Content-Disposition attachment
  - id: event-streams
    resource: src/IdNet.Client.Core/Web/Api/EventStreams.cs
    title: the "trace-progress" SSE frame ({step, status})
  - id: desktop-app
    resource: src/IdNet.Client.Core/App/DesktopApp.cs
    title: DesktopApp.RouteTracer, TraceProgressChanged, /api/state platform.routeTrace / routeTraceReason
  - id: engine
    resource: src/IdNet.Client.Core/Tunnel/Engine.cs
    title: Engine pass-throughs — ExplainRoute, ArmFlowTap, ResolveAsync, ObservedDomainsFor, ConnectTarget, KernelLocalReason
  - id: local-exit-router
    resource: src/IdNet.Client.Core/Tunnel/LocalExitRouter.cs
    title: LocalExitRouter.HasDirectRoute / HasTunnelRoute (read-only)
  - id: walk-recorder
    resource: src/IdNet.Core/Mesh/RouteTrace.cs
    title: IRouteWalkRecorder, RouteWalkOutcome, RouteExplanation, RouteTraceRecorder
  - id: egress-router
    resource: src/IdNet.Core/Mesh/EgressRouter.cs
    title: PickExitPeer / TailPeer / RowEgress take an optional recorder; Explain
  - id: flow-tap
    resource: src/IdNet.Core/Mesh/FlowTap.cs
    title: IFlowTap, FlowTapResult, FlowTap
  - id: mesh-node
    resource: src/IdNet.Core/Mesh/MeshNode.cs
    title: MeshNode.ExplainRoute, ArmFlowTap and the tap checks on the outbound and inbound packet paths
  - id: dns-server
    resource: src/IdNet.Core/Dns/DnsServer.cs
    title: DnsServer.ResolveAsync — the in-process twin of a UDP query over the shared AnswerAsync path
  - id: dns-resolution
    resource: src/IdNet.Core/Dns/DnsResolution.cs
    title: DnsResolution — the lookup outcome with its provenance
  - id: dns-forwarder
    resource: src/IdNet.Core/Dns/DnsForwarder.cs
    title: DnsForwarder.ForwardTracedAsync — the forward pipeline with the answering entry and the cache flag
  - id: trace-panel
    resource: src/IdNet.Client.Core/Web/ui/src/pages/diagnostics/TracePanel.tsx
    title: the SPA Route trace panel (#/diagnostics/trace)
  - id: route-path
    resource: packages/ui/src/components/RoutePath.tsx
    title: kit RoutePath — the hop path primitive (+ RoutePath.stories.tsx)
  - id: demo
    resource: src/IdNet.Client.Core/Web/ui/demo/plugin.ts
    title: demo routes for the trace + IDNET_UI_DEMO_TRACE=ok|mismatch|unreachable (fixtures.ts demoTrace / demoTraceReport)
---

# Purpose

The Rules page's dry run (`POST /api/routing/check`) answers "which row would match", but it sends nothing and knows no DNS, no node liveness and no kernel carve. **Route trace** answers "where did my traffic actually go": the user enters a URL on **Diagnostics → Route trace**, presses **Test**, and the running desktop client really requests that URL through the live session. It then shows which resolver answered and with which address, which kernel layer and table row decided, which exit node the engine really used, and whether the destination answered.

The client predicts the path first, using the same walk code the packet path runs. It then observes the engine's real verdict for the probe's own flow through a one-shot **flow tap**, and compares the two. When they differ, or the site does not answer, the trace is a **problem**, and a self-contained Markdown report can be downloaded for a human or an AI agent to debug from.

Out of scope: Android (the route refuses, the sub-tab is hidden), app rows (the probe has no app identity), a CLI verb, history beyond the last trace, following redirects, request bodies or custom headers, non-HTTP schemes, IPv6 destinations. There is no wire, server or `routing.json` change.

# The pipeline

`RouteTracer` (`src/IdNet.Client.Core/Diagnostics/Trace/`), owned by `DesktopApp.RouteTracer`, runs one trace in five steps. It reads the running client only through `IRouteTraceHost`. The production `AppRouteTraceHost` passes through to `Engine` and the routing settings, and tests swap in a fake host and probe, so they run with no network.

## 0. Refusals and single flight

These come first and in this order. Each refusal is the API's **409** text, and a refused trace is never queued:

| condition | text |
|---|---|
| the platform has no `IClientDiagnostics` (Android) | `route trace is desktop-only` |
| another trace is running | `a trace is already running` |
| the engine is not `Connected` | `connect first` |
| an exit-node session | `this device is an exit node` |

Only the last completed trace is kept (`RouteTracer.Last`), together with a `RouteTraceSnapshot`: the session facts, the routing table, the gateways, the detected system DNS servers and the log lines of the trace window, all captured when the trace ended. A later report download therefore describes the trace, not the present. When it starts, a trace records the table's **policy fingerprint**: SHA-256 over the `Default` and every row's id, enabled flag, kind, match, action and node, cut to 16 hex characters. It records the fingerprint again when it ends. The two values differ when the table changed mid-trace.

## 1. DNS: the real resolver path

| host | resolver | how |
|---|---|---|
| an IPv4/IPv6 literal | `literal` | no lookup |
| `*.idnet` | `mesh-directory` | `Engine.ResolveAsync` → `DnsServer.ResolveAsync` (the zone resolver is always up) |
| any other name, effective DNS mode `dns-forwarding` | `forwarder` | `DnsServer.ResolveAsync` — `answeredBy` names the forwarder entry, `fromCache` marks a cache hit |
| any other name, `system` mode (or a zone-only / absent session resolver) | `os` | `Dns.GetHostAddressesAsync`; `answeredBy` lists the detected system servers (`DetectSystemDns`, "system DNS (servers not detected)" when detection fails) |

`DnsServer.ResolveAsync(name, ct)` is the in-process twin of a UDP query. It builds an A query and runs it through `AnswerAsync`, the path the UDP handler itself now uses: count the query, answer `*.idnet` from the directory, forward everything else through the `DnsForwarder`, and on success feed the observation sink (`NoteForwardedAnswer` → `onForwardedAnswer` → the session's IP→domain map). A trace's lookup therefore records the name→IP mapping **exactly as a browser's lookup would**, and domain rows can match the probe's flow — which is also why the trace can earn a false `ok`: it feeds the map it then predicts from (#312). See [client DNS egress](../system-dns/client-dns-modes.md) for the resolver itself. The forwarder's provenance comes from `DnsForwarder.ForwardTracedAsync`, described there.

The resolution has an 8 s cap (`DnsBudget`). Every address is listed in answer order (`dns.addresses`). The **first IPv4** address is the one probed (`dns.probedAddress`). `dns.observedDomains` are the names the session's observation maps that address to, which is what domain rows match on. `dns.mappedBefore` (#312) says whether that mapping **predates the trace's own lookup**: it is decided against the observation ring captured when the trace started (`TraceSessionFacts.ObservationBefore`, read before `ResolveAsync` can feed the same map), requires an entry naming the very address whose name is still live for it and no older than the map's TTL cap (`IpDomainMap.DefaultMaxTtlSeconds`) — a mapping only the latest `IpDomainMap.RecentLimit` observations ride reads `false`, because the trace must under-claim rather than earn an `ok` from its own lookup. Two cases are problems, and no connection is attempted in either: a failure (`DNS failure: <error>`, for example NXDOMAIN, an exhausted chain or a timeout), and an answer without an A record (`no IPv4 address — the data plane is IPv4`).

## 2. Prediction: one walk

`Engine.ExplainRoute(ip)` → `MeshNode.ExplainRoute(dest)` runs the packet path's own dispatch and walk with a recorder (see [node agent](../../core/node-agent.md) and [full tunnel — the pick](../exit-routing/full-tunnel.md)). It runs for a packet that names no app, using the session's observed domains for `dest`, and has no side effects: no stats, no fragment affinity, no refusal sent.

- `EgressRouter.PickExitPeer` / `TailPeer` / `RowEgress` take an optional `IRouteWalkRecorder`. The packet path passes null, so no step is described and nothing is allocated. The walk records every matching row with what became of it, then the tail source that answered, and it records the deciding step **last**. The outcomes are fixed strings (`RouteWalkOutcome`): `gateway <id> chosen`, `skipped — node offline (not advertising)`, `block → refused`, `block — not applied (DNS, overlay space or exempt DNS egress)`, `local — decided below the tunnel`, `local — reflected out this device`, `local — replaced by the runtime preference`, `auto — falls through`, `no gateway available — dropped`.
- `EgressRouter.Explain` picks the dispatch a real packet would take. While a local-egress sink is wired, a non-DNS packet outside the overlay space takes the local-egress walk (`RowEgress`). Every other packet takes the plain walk (`PickExitPeer`).
- `RouteTraceRecorder` turns the walk into a `RouteExplanation(Action, Source, RowIndex, NodeId, Steps)`. Actions: `gateway | local | block | none | mesh`. Sources: `row | preferred | default | anchor | first-available | none | overlay` (`kernel` exists but is never produced here, because the walk has no flow). The first "decided below the tunnel" step wins over whatever the walk fell through to, because the OS routes such a destination out this device before the tunnel ever sees it.
- `ExplainRoute` handles four cases itself, before or around the walk. A mesh member's address is `mesh` / `overlay`, naming the member. An overlay address that no member owns stays `mesh`, naming whatever node the walk hands it to. A configured DNS resolver takes the DNS walk, where rows never refuse it. A foreign destination on a session that does not tunnel the internet is `local` / `none`, and a non-IPv4 destination is `none`.

The tracer adds the **kernel layer** (`predicted.layer`):

- `mesh` for an overlay destination.
- `kernel-local` when `Engine.KernelLocalReason(ip)` names why the OS sends the address out this device before the tunnel sees it. There are three reasons: the address is inside a leading `local` ip row's CIDR (`Params.LocalSubnets`, as carved at connect), `LocalExitRouter.HasDirectRoute` holds a per-destination bypass route for it, or the session runs on the local default and `LocalExitRouter.HasTunnelRoute` shows no into-tunnel route for it. An app-mode session (whose direct verdicts are reflected per flow) answers null, and so does an exit-node session.
- `tunnel` otherwise, and `none` when there was no IPv4 address to route.

The tracer also adds two session steps to `predicted.steps`. On the `os` resolver it adds `dns mode <mode>` → "domain rows inert in this mode — the OS resolver answers, idnet observes no names". When the table has enabled app rows it adds `app rows` → "not evaluated — the probe carries no app identity".

Before the walk, the tracer checks **observation** (#312): when the table has at least one enabled `domain` row and the live `DnsObservationStatus.ObservationActive` is false, the prediction adds the problem `DNS observation is not running — a domain row cannot match ordinary traffic`, with the live `ObservationInertReason` in parentheses when the session recorded one (for example `(loopback redirect inert (self-test not seen) — …)`), and the `route` progress step reports `fail`. The walk still runs so the rest of the path is described. This is **not** the DNS-mode wording: `domain rows inert in this mode` describes an `os` resolver by design; this problem says the resolver looks right but the session cannot prove that ordinary lookups reach it — the reporting host's exact shape. An `ip` row or a table without domain rows never triggers it (`observationInert` is false), because it needs no DNS observation.

## 3. Observation: the one-shot flow tap

`Engine.ArmFlowTap(ip, port, ttl)` → `MeshNode.ArmFlowTap(dest, destPort, ttl)` returns an `IFlowTap`. Only **one tap** exists at a time: arming while another is live throws `InvalidOperationException`, and the tracer records that as a problem. The tap disarms on `Dispose` or after its TTL, which is the 10 s probe budget plus 5 s, so late answers still count. The flow key is the destination, the destination port and the source port that the probe binds with `BindSourcePort`. Until a port is bound, nothing matches.

- **Outbound.** `OnTunPacketAsync` asks `TapOutbound(span)` for each TUN packet. When the tap is disarmed this costs one volatile read of a null field: no parse and no allocation, which an allocation test pins. On a match the tap counts the packet and records the engine's **first** verdict for the flow: `peer` (with the node it was sent to — an exit node or a mesh member), `reflected` (handed to the local-egress sink), `refused` (a block row or default, or a member's access rules) or `no-route`.
- **Inbound.** The inbound delivery path (`OnData`) calls `TapInbound(packet)` right before the TUN write, which counts the flow's answers.
- `FlowTapResult(Verdict, NodeId, PacketsOut, PacketsIn)` stays readable after the tap disarms. It is null when the engine never saw an outbound packet of the flow.

## 4. Probe: one real request

`HttpRouteTraceProbe` sends one `GET` with `User-Agent: idnet-route-trace/1` through a `SocketsHttpHandler`, using no proxy, no cookies and no decompression. It reads only the response headers and does not follow redirects; the `Location` header is reported in `probe.location`. The whole exchange is bounded by `ProbeBudget` (10 s).

Its `ConnectCallback` opens an ordinary IPv4 TCP socket, binds it to `0.0.0.0:0`, hands the local port to the tap and then connects to **the address the trace itself resolved**. The DNS step, the prediction and the tap therefore describe one flow. The probe records three timings: `connectMs`, `tlsMs` (taken at `PlaintextStreamFilter`, so it is null on plain http) and `totalMs`.

Any HTTP status, including 4xx and 5xx, counts as an answer. Otherwise the error names its phase:

- `connect timed out after N ms` / `TLS handshake timed out after N ms` / `no HTTP response within N ms`
- `connect failed: connection refused (RST)` (and the other socket errors in words)
- `TLS failed: …`
- `HTTP failed: …`

### The probe socket per OS

The probe socket carries **no** socket mark and no special binding, so the OS routes it like an app's socket, into the TUN. This is the precedent of the doctor's `gateway-egress` check ([diagnostics](diagnostics-doctor.md)).

- **Linux.** Only idnet's own control and data sockets carry `SO_MARK 0x4944`, the prio-99 escape to `main`. The unmarked probe socket follows the catch-all into table 200 and the TUN. The app-mode mangle chain re-marks only sockets whose mark is 0 and whose process is an app the table names. The idnet process is not one, so the probe is never given an app's slot.
- **Windows.** The `/1` split sends the probe into Wintun. The leak guard's `idnet-guard-*` exe allow rules only let the client binary through the firewall block; they do not reroute it.
- **macOS.** The `/1` split sends the probe into the utun. App mode attributes flows by socket owner, and the idnet daemon matches no user app assignment, so the probe meets the table's non-app rows and the `Default` like any unassigned flow.

Whatever the OS did, the tap shows it: when the flow never enters the tunnel, `observed.seenByEngine` is false and the verdict reports it. This per-OS reasoning comes from the code and the existing platform docs. This run recorded no live per-OS device verification.

## 5. Verdict

`verdict.status` is one of three values:

- **`ok`**: the observation agrees with the prediction and the destination answered. A `domain` row that decided the walk while DNS observation is not proven makes the trace a `problem` instead (#312); one decided by the trace's own lookup (`mappedBefore: false`) keeps the verdict but warns the rule and exit hops.
- **`blocked`**: a block was predicted and the engine `refused` the flow. This is an expected refusal and is shown, but it is not a problem, and a missing answer is not added as one.
- **`problem`**: one or more of the problems below, each in words in `verdict.problems`.

The prediction and the observation agree in these cases:

| predicted | agrees when the tap saw |
|---|---|
| `kernel-local` layer | nothing — a seen flow is `local carve missing — the flow entered the tunnel (engine: …)` |
| `gateway` / `mesh` with a node | `peer` and the same node |
| `mesh` without a node | `no-route` |
| `block` | `refused` |
| `local` | `reflected` |
| `none` | `no-route` |

A tunnel-layer prediction the engine never saw is "…but the engine never saw the flow — it did not enter the tunnel". Any other disagreement reads `predicted <node> (<source>), engine <what it did> (<source>)`, for example `predicted frankfurt (row #2), engine sent via amsterdam (tail: first available)`. The engine side's source is **inferred** from the session facts, because the tap records the node and not the walk. The inference checks, in order: the runtime preference, the `Default`, an enabled row naming that node, then "tail: anchor or first available" for a gateway, else "a mesh member". The other problems are:

- `no answer: <probe error>`
- `DNS failure: …`
- `DNS observation is not running — a domain row cannot match ordinary traffic (<ObservationInertReason>)` (#312; an enabled domain row while observation is not proven)
- `no IPv4 address — the data plane is IPv4`
- `the routing table changed during the trace — re-run it` (the fingerprints differ)
- `the session ended during the trace`
- `the flow tap could not be armed: …`

## Hops

`hops` is the path view, in order. Each hop is `{kind, label, status: pass|warn|fail|skip, detail}`.

1. `device`: "this device", with the transport and the DNS mode.
2. `dns`: "mesh directory", "forwarder <entry>", "OS resolver" or "IP literal". The detail is `host → address`, plus "first of N" or "from cache" where they apply.
3. `layer`: "tunnel", "mesh" or "kernel: out this device". It fails when the engine's view contradicts the layer.
4. `rule`: `<source> → <target>`. It warns when a row's gateway was skipped as offline, naming that row. There is no rule hop for mesh destinations.
5. `exit`: for `gateway`, the node, with a warn naming the fallback when a row's gateway is offline and a fail on a mismatch. For `local` it is "this device", and for `none` it is "no exit node" (fail).

Since #312 both hops also say when a **`domain` row** decided the walk on evidence that does not prove ordinary traffic (#312's `mappedBefore`). When the deciding row is a `domain` row and `dns.mappedBefore` is false, the detail reads `the trace's own lookup created this mapping — not proof that ordinary traffic takes the row`; when observation is not proven at all it reads `DNS observation is not proven — this row cannot match ordinary traffic`. Both hops are then `warn`, never a clean `pass` — the verdict can still be `ok` when observation is proven and the destination answered, because the hops describe **how** the row matched, not whether the probe's flow worked. A row decided by an app or ip row, or a domain row with `mappedBefore: true`, keeps the ordinary pass/warn logic.
6. `destination`: `host:port`, with `HTTP <status> [→ Location (not followed)] in N ms`. A missing answer is a fail, except after an expected refusal, where the hop is `skip`.

When DNS gave no address, the path stops after the `dns` hop with a skipped destination.

# Interface

## Web API (token-gated like every client route; `src/IdNet.Client.Core/Web/Api/DiagApi.cs`)

| Route | Behaviour |
|---|---|
| `POST /api/diag/trace` | body `{url}`. **200** the `RouteTrace` JSON. **400** an unusable URL: `enter an http(s) URL` (missing, unparsable, not http/https, no host, a garbage body), `user:pass@ is not accepted`, `an IPv6 address cannot be traced — the data plane is IPv4`. **409** a refusal (see [Refusals](#0-refusals-and-single-flight)). The URL is parsed before the tracer runs, so a bad URL answers 400 even where a trace would be refused. The request blocks until the trace ends (≈ DNS ≤ 8 s + probe ≤ 10 s). |
| `GET /api/diag/trace/report` | the last trace as one Markdown attachment: `text/markdown; charset=utf-8`, `attachment; filename="idnet-trace-<yyyyMMddTHHmmssZ>.md"` (the trace's start time), via the new `ApiResponse.Attachment(fileName, contentType, body)`. **404** `no trace yet` before any trace. |

`RouteTraceTarget.TryParse` lower-cases the host in its IDN (punycode) form, fills in the default port and drops the fragment. The query is kept for the probe only (`[JsonIgnore] Query`). Everything that leaves the process — the API's `target.display` and the report — uses `Display`, `scheme://host:port/path?a=…&b=…`, which elides every query value.

### JSON shape (camelCase, nulls omitted; pinned by the goldens `diag-trace-ok` / `diag-trace-problem`)

```text
{ traceId, startedUtc, durationMs,
  target:    { scheme, host, port, path, display },
  session:   { dnsMode, transport, preferredGateway?, default?, policyFingerprintBefore, policyFingerprintAfter },
  dns:       { resolver: mesh-directory|forwarder|os|literal, answeredBy?, fromCache, durationMs, addresses[], probedAddress?, observedDomains[], mappedBefore, error? },
  predicted: { layer: kernel-local|tunnel|mesh|none, action: gateway|local|block|none|mesh,
               source: row|preferred|default|anchor|first-available|none|overlay, rowIndex?, nodeId?, nodeName?,
               steps: [{ rowIndex?, what, outcome }] },
  observed:  { seenByEngine, verdict?: peer|reflected|refused|no-route, nodeId?, nodeName?, packetsOut, packetsIn },
  probe:     { connectMs?, tlsMs?, httpStatus?, location?, totalMs, error? },
  hops:      [{ kind: device|dns|layer|rule|exit|destination, label, status: pass|warn|fail|skip, detail? }],
  verdict:   { status: ok|blocked|problem, problems[] } }
```

`rowIndex` is the 0-based file index. The SPA and the report print it 1-based (`row #N`). The SPA mirror is `RouteTrace` and its siblings in `Web/ui/src/types.ts`.

## SSE `trace-progress`

While `POST /api/diag/trace` runs, `DesktopApp.TraceProgressChanged(step, status)` fires once per step change. `EventStreams` bridges it onto `/api/events` as `event: trace-progress`, data `{step, status}`. The steps are `dns`, `route`, `probe` and `verdict`, in that order, and each goes `running`, then one of `pass | warn | fail | skip`:

- `dns` fails without a probed address.
- `route` warns when a row's gateway was skipped as offline, and **fails** when an enabled domain row meets unproven DNS observation (#312). It and `probe` are `skip` when DNS gave no address.
- `probe` passes on any HTTP status.
- `verdict` reports `ok` as pass, `blocked` as warn and `problem` as fail.

A throwing listener never disturbs the trace. The frames only drive the live step list; the full trace comes from the POST's own response.

## Platform gate

`/api/state.platform.routeTrace` is `engine.Platform is IClientDiagnostics`, so Linux, macOS and Windows answer true. Where it is false, `platform.routeTraceReason` is `route trace is desktop-only`. Android answers false with that reason, and its `POST` answers the 409. No configuration is involved. The `state-idle` / `state-connecting` goldens carry both keys.

## Report (`RouteTraceReportBuilder`)

The report is one UTF-8 Markdown file with LF line endings, rendered from the typed `RouteTraceReportInput`. Like the doctor's `DiagReportBuilder`, it is secret-free **by construction**: no key, token or profile secret has a field, and the URL exists only in its elided form. A `Location` header is elided the same way (`ElideUrl`). The sections, in order:

- **header**: trace id, start, duration and verdict.
- **Session**: version, OS, profile, server host, state, transport, DNS mode + chain, the session's FROZEN exit target (#347 — reported as `Default`; the `PreferredGateway` slot is always null now, the runtime pick being gone) and the table fingerprint (the live rows + the frozen target), marked `CHANGED during the trace` when it moved. It also carries the "app rows are not evaluated" note.
- **Target**: url, host, port.
- **DNS**: resolver, answeredBy, cache, addresses, probed address, observed domains, `mappedBefore` (yes/no — whether the mapping predates the trace), system DNS servers, error.
- **Routing table**: every row as `#N [on|off] kind `match` → action node-name`, plus the `Default` (the session's frozen target, #347).
- **Gateways**: name · node id · online/offline · last seen · approved/not advertised.
- **Prediction**: layer, action, source, node and the steps.
- **Observation**.
- **Probe**: connect/TLS timings, status, `Location (not followed)`, total, error.
- **Verdict**: the status, the problems and the hop path.
- **Logs**: every log line of the trace window plus warn/error lines from the last 15 min, oldest first. The block is capped at 64 KiB (`LogsBudgetBytes`); the newest lines are kept, with `[… truncated N earlier lines …]` marking the cut.

The tracer writes `route trace: <display> — started` and `— <verdict> (<problems>)` as info lines, so the trace itself is in its own log window. The routing table, gateways and logs come from the snapshot the trace took when it ended. Without that snapshot, those sections print `(not captured)`.

## SPA: Diagnostics → Route trace (`#/diagnostics/trace`)

`DiagSub` gained `"trace"`, placed right after `checks`. The labels read Checklist · Route trace · Statistics · Logs · Storage. The sub-tab and its always-mounted panel `#diag-panel-trace` exist **only while `/api/state.platform.routeTrace === true`**. Elsewhere a `#/diagnostics/trace` bookmark shows the checklist, and once a state frame has named the platform, the page rewrites the view and the hash to `checks`. While the trace sub-tab is active the page header drops the checklist's actions (Run / downloads).

`pages/diagnostics/TracePanel.tsx` contains:

- **The input row.** The URL field `#trace-url` (Enter runs) and **Test** (`#trace-run`), which is disabled with a spinner, reading "testing…", while the POST is in flight. Meanwhile a kit `RoutePath` (`#trace-progress`) lists the four steps and flips them live from the store's `traceLive`. App dispatches each `trace-progress` frame (unknown steps or statuses are dropped), and the panel sends `trace-reset` when it starts a new trace.
- **Verdict and summary.** A refusal (400/409) shows inline as `#trace-error`. A result renders the verdict notice `#trace-verdict` (info, warn or err, with the problems listed in `#trace-problems`) and four summary tiles: Predicted, Engine, DNS and Answer. The Engine tile turns err when the layer or exit hop failed.
- **Path and steps.** The path panel is `RoutePath` `#trace-path` over `trace.hops`. A **Prediction steps** disclosure (`#trace-steps`) follows, and the footer reads `trace <time> · total <duration>`. The panel footer says "app rules are not evaluated — the probe has no app identity" (`#trace-no-app`).
- **download report (.md)** (`#trace-download`). It is primary on a `problem` and ghost otherwise. It pulls `GET /api/diag/trace/report` through the shared `pages/diagnostics/downloadAttachment.ts` helper: a Bearer fetch, 401 sends the user to the gate, the filename comes from Content-Disposition, and the save goes bridge-first through `downloadBlob` with an object-URL anchor in browsers. The doctor's `#diag-download-file` now uses the same helper.

**Kit primitive.** `RoutePath` (`packages/ui/src/components/RoutePath.tsx`, exported from `@idnet/ui`, styles in `ui.css`) draws one vertical ordered line of hops at every width. Each hop has a status disc on a rail, a kind caption, a label, an optional mono detail and a status `Badge`. A `running` hop shows the kit `Spinner`, and a `pending` hop reads "waiting". Its stories are Ok, WarnFallback, Problem, KernelLocal, Mesh and Running. The client composites gained "Diagnostics — Route trace (no trace yet | ok | problem)".

**Demo.** `IDNET_UI_DEMO_TRACE=ok|mismatch|unreachable` (default `ok`) picks what the demo's `POST /api/diag/trace` answers for **any** URL:

- **ok**: the row's exit node carried the flow.
- **mismatch**: the prediction named Frankfurt, but the engine used Amsterdam.
- **unreachable**: the path matched, but the destination never answered.

The demo scripts the `trace-progress` frames, keeps the last trace for `GET /api/diag/trace/report` and refuses like the host: desktop-only on the Android platforms, not connected, exit node, already running, bad URL. The sub-tab is absent under `IDNET_UI_DEMO_PLATFORM=android|android9`.

# Dependencies

- Core gains no Client dependency. The seams live in `IdNet.Core` and the tracer in `IdNet.Client.Core`: `MeshNode.ExplainRoute` / `ArmFlowTap` (`Mesh/RouteTrace.cs`, `Mesh/FlowTap.cs`), `DnsServer.ResolveAsync` + `DnsResolution` and `DnsForwarder.ForwardTracedAsync` (internal).
- `Engine` exposes the live, not-torn-down session read-only. `ExplainRoute`, `ArmFlowTap` and `ResolveAsync` return null while idle, `ObservedDomainsFor` returns empty, and the other two members are `ConnectTarget` (the session's frozen exit target, #347 — `PreferredGatewayNodeId` left with the runtime pick) and `KernelLocalReason`. `AppRouteTraceHost.SessionFacts()` also reads the live `DnsStatus` — `ObservationActive`, `ObservationInertReason` and the `Recent` observation ring — the last **before** any trace lookup can feed the same map (#312).
- The trace uses no existing doctor check; it shares the doctor's conventions: single flight with 409, per-step SSE progress, the pass/warn/fail/skip vocabulary, a typed secret-free report input ([diagnostics](diagnostics-doctor.md)).

# Tests

- `RouteTracerTests` (over the fake host, probe and clock) covers every verdict. That includes the online and offline row gateway, a mismatch, a kernel-local carve held or missing, no answer, any HTTP status, a redirect not followed, several A records, no A record, a DNS failure, forwarder provenance and cache, a zone-only fallback, `system` mode, a mesh name, an expected block and a table edited mid-trace. It also covers progress order, every refusal, single flight, the real HTTP probe binding its port before connect, and URL parsing and elision. For #312 it pins a domain row as a `problem` naming DNS observation (not the DNS mode) with the `route` step `fail` and warn rule/exit hops, a matched domain row with `mappedBefore: false` warning both hops while the verdict stays `ok`, an observation older than the map's TTL not counting as `mappedBefore`, and an `ip` row with unproven observation staying `ok`.
- `RouteExplainTests`: walk parity, where `ExplainRoute` names the same node and source as the packet path for every tail source and for an offline row gateway falling through. It also checks a walk without a recorder allocates nothing, and on a live session matches real packets.
- `FlowTapTests`: the tap reports only its own flow's verdict and counters; one tap at a time; the TTL disarm; no allocation on the packet path while disarmed.
- `DnsResolveProvenanceTests`: the entry named and a cache hit on repeat; the observation recorded; a mesh name without the forwarder; a zone-only resolver handing back to the OS; an exhausted chain.
- `RouteTraceApiTests` checks the API answers: 400 for an unusable URL, 409 when disconnected, on an exit node, during a concurrent trace or without the desktop seam, and 200 with progress frames and a downloadable report, including a blocked trace.
- `RouteTraceReportTests`: section order, query values never reaching the report or the JSON, the log window and budget, a blocked trace, no snapshot, `Location` elision, and #312's `mappedBefore: yes|no` line plus the observation problem landing in the verdict block with its reason.
- `ApiContractGoldenTests`: the goldens `diag-trace-ok` and `diag-trace-problem`.
- `__tests__/trace-panel.test.tsx`: the boot onto `#/diagnostics/trace`, the live SSE steps (an unknown step dropped), an ok and a problem result with the ghost or primary download, a 409 shown inline, and the absent sub-tab on Android.
