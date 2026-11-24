---
type: Component
title: Diagnostics ("doctor")
description: Layered connectivity check runner in Client.Core — engine, /api/diag API, SPA "Diagnostics" page and `doctor` CLI passthrough; automates the troubleshooting workflow order inside the running client, and `system-dns-path` judges macOS by the session's own system-path proof (a fresh name through the OS resolver counted by the session resolver) instead of an honest unknown, skipping an exit-node session instead of calling it inert.
tags: [diagnostics, cli, web-api, ui]
status: stable
generated: { by: agent/deepseek-flash, at: 2026-11-25T02:24:00+05:00 }
sources:
  - id: issue-322
    resource: https://github.com/idchrono/id-network/issues/322
    title: 'macOS: serve the session resolver on loopback:53 and point the system DNS at it so domain rows see real traffic — system-dns-path reads the frame''s system-path proof (warn without a frame, fail on a named layer, pass when proven) and skips an exit-node session instead of calling it inert'
  - id: issue-312
    resource: https://github.com/idchrono/id-network/issues/312
    title: 'macOS: domain traffic rules are silently inert while route trace and the observation panel report ok — system-dns-path now fails an inert loopback redirect naming the failing layer (pf disabled / main-ruleset anchor point / read-back / loopback self-test), warns without a frame, and passes only on the session''s proven self-test'
  - id: issue-300
    resource: https://github.com/idchrono/id-network/issues/300
    title: 'Route trace in Diagnostics: request a URL through the live session and show the path its packets took — the Route trace sub-tab (desktop-only), POST /api/diag/trace + GET /api/diag/trace/report, SSE trace-progress; the doctor''s #diag-download-file now shares the downloadAttachment helper'
  - id: issue-254
    resource: https://github.com/idchrono/id-network/issues/254
    title: 'macOS leak-guard probe reads the live kernel instead of /etc/pf.conf — pf state + main ruleset attachment + the guard anchor rules; a host-conf syntax error is HOST state, never a guard failure'
  - id: issue-213
    resource: https://github.com/idchrono/id-network/issues/213
    title: 'the suite gained the `gateway-approval` check (ControlPlane, never a gate, registered last) — exit-role sessions learn their claim→effective verdict from the `Registered.GatewayApproved` echo; unapproved claim = warn naming the web-UI approval; goldens re-recorded with the new idle-skip row' 
  - id: issue-181
    resource: https://github.com/idchrono/id-network/issues/181
    title: 'Linux exit-node role: the suite gained the `exit-nat` check (TunRouting, never a gate) — `DiagContext.ExitNatProvider` names the process role, `IClientDiagnostics.ExitNatProbe()` DIM reads ip_forward + the IDNET nat chain + the IDFWD filter chain (Linux; pure parser `LinuxProbe.AssessExitNat`), goldens re-recorded with the new idle-skip row'
  - id: issue-177
    resource: https://github.com/idchrono/id-network/issues/177
    title: 'doctor blind-spot hardening — `Unskippable` defeats the failed-gate skip (`tun-routing` took it, goldens re-recorded), `server-tcp` uplink probe splits dead-uplink from FM2 hints, a failed guard arm FAILs naming its error'
  - id: issue-175-doctor-dialect
    resource: https://github.com/idchrono/id-network/issues/175
    title: 'Linux doctor false positives — probes compared `iptables -S` dumps against install-dialect fragments, so every host-IP allow read "missing" and `system-dns-path` failed "OUTPUT jump MISSING" on healthy hosts; `LinuxProbe.NormalizeSavedRule` brings saved rules back to the install dialect (drops the stored `-m <match>` pair, strips the `/32` iptables writes for host addresses) and the redirect probe now asks whether any OUTPUT line ENDS with the chain target'
  - id: issue-171-dns-silent-death
    resource: https://github.com/idchrono/id-network/issues/171
    title: 'The suite gained the end-to-end `system-dns-path` check (resolver liveness + OS redirect/guard probe — the #147 guard-drop and dead-resolver shapes named verbatim) and the product a one-file AI-ready diagnostic report: GET /api/diag/report, the page''s "download report (.md)" button and `idnet doctor report [file]`'
  - id: issue-167-system-dns
    resource: https://github.com/idchrono/id-network/issues/167
    title: 'doh-reachability probes the `system` alias via DetectSystemDns — plain probes over the detected :53s, honest detail when detection answers nothing'
  - id: plan-144
    resource: https://github.com/idchrono/id-network/issues/144
    title: 'Client web UI: rebuild the SPA with Storybook primitives'
  - id: doh-probe-fanout-139
    resource: https://github.com/idchrono/id-network/issues/139
    title: 'Doctor "DoH provider reachable" fails "timed out after 5 s" when one provider hangs — passing providers never get a verdict — doh-reachability fans its probes out concurrently: first success passes immediately, stragglers cancelled, detail lists every provider outcome (answered / refused / timed out)'
  - id: dns-doh-failover-cache
    resource: https://github.com/idchrono/id-network/issues/131
    title: 'Client resolver: DNS response cache + ordered multi-provider DoH failover via DnsForwarder'
  - id: plan-dl-bridge
    resource: https://github.com/idchrono/id-network/issues/99
    title: 'Android: log download and export do nothing — WebView has no download/blob bridge — the Diagnostics page gained a "download report" button (#diag-download), bridge-first, anchor in browsers'
  - id: diag-page
    resource: src/IdNet.Client.Core/Web/ui/src/pages/DiagnosticsPage.tsx
    title: SPA Diagnostics page — run + live progress + the #diag-download button saving the report as shown (pretty JSON, idnet-diagnostics-<stamp>.json) through transport.ts downloadBlob first, object-URL anchor in browsers
  - id: plan-manage-running-client
    resource: https://github.com/idchrono/id-network/issues/73
    title: 'Client UX 3/4: manage the running client from the terminal (doctor -h short-circuit; status vs doctor wording)'
  - id: plan-state-to-action
    resource: https://github.com/idchrono/id-network/issues/72
    title: 'Client UX 2/4: from state to action — doctor entry, actionable errors, empty states, inline validation'
  - id: plan-remove-compat
    resource: https://github.com/idchrono/id-network/issues/5
    title: Remove all backward-compatibility and migration code
  - id: diag-engine
    resource: src/IdNet.Client.Core/Diagnostics/DiagRunner.cs
    title: DiagRunner — layer-ordered execution, gate-skip propagation, per-check timeout + global cap, single-flight, progress callback, last-report cache
  - id: diag-suite
    resource: src/IdNet.Client.Core/Diagnostics/DiagSuite.cs
    title: DiagSuite — the check registry (v1's eight checks in display order)
  - id: plan-relay-only
    resource: https://github.com/idchrono/id-network/issues/15
    title: 'Data plane: relay-only — remove the direct peer-to-peer path and all code it leaves dead'
  - id: peer-path-check
    resource: src/IdNet.Client.Core/Diagnostics/Checks/PeerPathCheck.cs
    title: peer-path check — online/offline + drop-counter growth (no per-peer path since the relay-only data plane)
  - id: diag-api
    resource: src/IdNet.Client.Core/Web/Api/DiagApi.cs
    title: POST /api/diag/run + GET /api/diag/last routes (area appended to ClientApiRegistry.All)
  - id: diag-cli
    resource: src/IdNet.Client.Core/Cli/DiagCommand.cs
    title: one-shot `doctor [--json]` command (PeersCommand-mirrored args, exit codes 0/1/2)
  - id: diag-probe-seam
    resource: src/IdNet.Client.Core/Platform/IClientDiagnostics.cs
    title: read-only platform probe seam (TunProbe/RoutingProbe), implemented by Linux/Mac/Win only
  - id: linux-probe
    resource: src/IdNet.Core/Net/LinuxProbe.cs
    title: LinuxProbe.Assess — two-mode (full/mesh) ip rule verdict, tunnel-app rule at 97 (masked or the previous exact form), the "this device" app rules at 98 / 97 (plan traffic-rules-app-groups), old prio-101 app rule = debris; AssessGuard takes the LIVE rotation chain name so the guard reads correctly on `IDNETGUARD` or `IDNETGUARD2` (#246)
  - id: leak-guard-123
    resource: https://github.com/idchrono/id-network/issues/123
    title: 'Leak guard: OS-firewall internet block while the tunnel is the intended path (desktop) — arm at Connect press, release only on Disconnect, LAN and INPUT untouched; Linux chain+fwmark, macOS pf block+tables, Windows policy flip+exe rules; /api/state leakGuard + hero wording; leak-guard doctor layer first'
---

# Purpose

The plan `diagnostics-doctor-page` automates the manual operator workflow: instead of an operator walking state → gateways → pings → logs by hand, the **running client process** runs a layer-ordered suite of connectivity checks and reports exactly which layer breaks. Everything is additive: no protocol change. Out of scope by design: diagnosing a dead/stopped client (the tool needs the running instance), auto-fixing anything, continuous monitoring/history (a planned later consumer of the same engine), Android surface, server-side health endpoints.

# Interface

## Engine (`src/IdNet.Client.Core/Diagnostics/`)

* `DiagLayer` — `LeakGuard · Server · ControlPlane · Dns · TunRouting · DataPlane · GatewayEgress · Health` (`LeakGuard` LEADS the walk — plan [#123](https://github.com/idchrono/id-network/issues/123) — the one exception to append-at-end, wire-safe because enums serialize by camelCase name; see [leak guard](../exit-routing/leak-guard.md)); `DiagStatus` — `pass | warn | fail | skip`.
* `IDiagCheck` (`Id`, `Layer`, `Title`, `Gate`, `RunAsync(DiagContext, ct)`) + `DiagSuite.Create(ctx)` registry; adding a check = one class + one registration line.
* `DiagRunner`: layers run in order, checks within a layer concurrently; per-check timeout (default 5 s → `fail "timed out"`) inside a ~20 s global cap (stragglers `skip`). The first failed **gate** check marks every remaining check in HIGHER layers `skip` with detail naming the blocker id — but since [#177](https://github.com/idchrono/id-network/issues/177) an `IDiagCheck.Unskippable` (DIM, default false) check defeats that skip and still runs inside both budgets, rows re-merged into registration order: evidence-bearing checks keep their voice behind a failed gate (`tun-routing` took it, so the escape-route / FM2 signature survives a dead `server-tcp` — a down server is exactly when "is the control path mine-swallowed" must still be answered). Single-flight: a second concurrent run is rejected (the API maps it to 409). Progress callback `(checkId, status)` fires once per executed check; the last completed report is cached.
* `DiagContext` carries everything hermetically through injectable providers (state/stats/settings snapshots, platform object, TCP probe delegate, resolver endpoint, DNS-egress projection, peer paths, gateway selection, `HttpMessageHandler` hook, sample spacing) — unit tests never touch the network.

## Check suite v1

| # | id | Layer · gate | Probe / verdicts |
|---|----|--------------|------------------|
| 0 | `leak-guard` | LeakGuard · no gate | the OS block vs the connect intent (plan #123): `DiagContext.LeakGuardProvider` (armed flag + the exact policy last installed, from `DesktopApp.LeakGuardIntent()`) against `IClientDiagnostics.LeakGuardProbe(expected)` (`LeakGuardObserved`, pure parsers `LinuxProbe.AssessGuard`/`MacProbe.ParseGuard`/`WinProbe.ParseGuard`) — Linux compares in the REAL save dialect: `AssessGuard` runs both the captured `iptables -S` rules and the install-dialect fragments through `NormalizeSavedRule` (#175 — raw compares reported every host-IP allow "missing" on every real host, the saved form adds `-m tcp`/`-m udp` and a `/32` after every host destination); verdicts armed+matching pass · armed-but-open **fail** (traffic leaving direct) · stale allow-list warn · debris-while-disconnected fail (`cleanup-routing`) · quiet pass · a remembered Install failure fails naming the arm error (#177 `_guardArmError` — an armed-with-error desire never reads as quiet idle); never a gate, never skippable by a lower gate — and `BuildContext` now fills `Platform = engine.Platform` (the slot existed unfilled; without it platform probes could only skip) || 1 | `server-tcp` | Server · **gate** | TCP connect (+TLS handshake when https) to the profile's server control address; latency in detail. On `NetworkUnreachable`/`HostUnreachable` the hint asks the #177 three-valued uplink fact `IClientDiagnostics.HasDefaultRoute()`: `false` names the dead uplink itself (no FM2 wording — there is no route to loop through), `true`/`null` keep the FM2 hint byte-for-byte |
| 2 | `control-session` | ControlPlane · **gate** | control link up + registration acknowledged; FM2 self-DoS pattern → warn hint |
| 3 | `mesh-dns` | Dns · **gate** | A queries via UDP to the local zone resolver (`127.0.0.1:15353`, see [client DNS modes](../system-dns/client-dns-modes.md)) for own name + one online peer, compared against directory IPs |
| 4 | `doh-reachability` (title "DNS forwarder reachable") | Dns | mode-gated (`skip` in system mode); probes the WHOLE configured chain — dialling every entry **concurrently** (#139, so a hanging provider can never eat the check budget before the others are dialled) with the verdict landing at the FIRST answer — (`DiagDnsEgress.DnsProviders`, an `IReadOnlyList<string>?` of mixed entries — preset/URL and plain `IPv4[:port]`; never-configured = the default preset). DoH entries: an HTTPS GET through `ProbeHandler`. Plain entries (plan [#135](https://github.com/idchrono/id-network/issues/135)): a real A-query (`idnet-doctor-probe.invalid`) through `PlainProbeHandler` — a DNS ANSWER (any packet) means reachable; "no DNS answer" is the failure text. The `system` alias (plan [#167](https://github.com/idchrono/id-network/issues/167)) is its own case: the check asks `DetectSystemDns()` and runs the SAME plain probe over the detected :53s (label `system (a, b)`), first answer passes with the usual `"<ip>:<port> answered in N ms (udp)"`, none answered fails naming each `"<ip>: no DNS answer"`; detection answering nothing dials nothing and names itself (`"<entry>: this machine's system DNS could not be detected — nothing to probe for it"`), the invalid-entry mechanism. Grammar-invalid entries name themselves without dialing (`"<entry>: not a usable forwarder entry — set it again"`). ≥1 answering → **pass** naming EVERY entry's outcome — answered / refused / timed out, stragglers cancelled at the verdict counting as timed out (`"… but N of M configured forwarders failed: …"` — exactly the chain's own failover bar); nothing answered by the budget → **fail** naming all with each `"<entry>: timed out"` rather than the runner's bare timeout; warns on degraded-to-system |
| 5 | `system-dns-path` | Dns | #171's end-to-end "why is DNS silent" check, never a gate. **Skip** postures: DNS-egress projection unknown, or the effective mode is not `dns-forwarding` — zero probes. Verdicts: (a) **liveness** — a real UDP A query (`idnet-path-probe.invalid`, 3 s cap) at the live resolver (`MeshResolverEndpointProvider` fallback `127.0.0.1:15353`): silence / refused / unparseable → **fail** "is not answering" (hint `reconnect`, `receiveErrors=N` named in the detail when the counter moved); SERVFAIL → **fail** "forwarder chain is dead" (hint `doh-reachability`, its last error quoted); (b) **the OS path** through the new `IClientDiagnostics.DnsRedirectProbe(resolverAddress, port)` DIM returning `DnsRedirectObserved(ChainPresent, PointsAtResolver, ToPort, GuardAllowsRedirected, Detail)` — Linux reads the **nat** `IDNETDNS` chain and the OUTPUT jump to it — present when any (save-dialect-normalized, #175) OUTPUT line ENDS with `-j IDNETDNS`, so the installer's per-protocol `-p udp|--tcp --dport 53` jumps count and so does a bare jump an older installer left (the chain filters by dport itself) — and the guard-allow rule (the pre-#147 drop surfaces verbatim as "guard-allow MISSING"; pointer and guard are independent flags), Windows: every UP adapter carrying DNS must list the resolver alone (the `127.0.0.5x` marker shape); chain gone / pointing at a stale port / guard dropping → **fail**; a platform with no in-process capture (macOS — its redirect is the system resolver, and `DnsRedirectProbe`'s DIM default `null` means "no in-process probe", not "healthy") is judged by the **session's own system-path proof** instead (#312, macOS mechanism #322): no live stats frame → **warn** "no live stats frame carries the system-path proof" (a system resolver that reaches us cannot be told from one that answers elsewhere); `observationActive: false` with **no** inert reason → **skip** "DNS observation is off for this session and the engine named no failing layer — the routing rules do not apply in an exit-node session" (an exit-node session never applies the table to its own traffic, so false-without-a-reason is a deliberate shape — in production the engine also forces its effective mode to `system`, so the mode gate above skips it first); `observationActive: false` **with** a reason → **fail** "the system-path proof missed — a fresh name resolved through the system resolver never reached the resolver bound at `<bindAddress>:<port>`", quoting `observationInertReason` (on macOS `the system DNS redirection is not proven: system DNS does not reach the session resolver (…)`; a kernel-translation platform keeps its own layer word); proven → **pass** "system DNS reaches the session resolver — the system resolver's DNS points at `<bindAddress>:<port>` and a fresh name resolved through it was counted by this resolver at install". The branch only runs while the effective mode is `dns-forwarding`: a session that already degraded to `system` is skipped here by the mode gate, and its degradation is `doh-reachability`'s warn while the layer word rides `observationInertReason` in the stats frame and the diagnostic report. The check never passes an honest unknown on such a platform. Every fail/warn also writes a `dns-path: <verdict> · …` warn line (mode, chain, counters, last forwarder error) — evidence surviving into the report's log tail |
| 6 | `tun-routing` | TunRouting · **gate** · **Unskippable** (#177 — runs behind failed gates too) | `IClientDiagnostics` probes of the full-tunnel host routing (every consumer session runs one; `LinuxProbe.Assess`): Linux → the fwmark prio-99 escape is mandatory, a table-200 rule without it is the FM2 self-loop, an app rule at the old prio 101 is crash debris, and the prio-100 catch-all and the app rules — tunnel apps at 97 (`fwmark 0x4945/0xffff`, or the previous build's exact form), the "this device" app groups at 98 (`fwmark 0x4946/0xffff lookup main`) and their advertised-LAN rules at 97 — are reported in the healthy detail but not required (the probe cannot tell the "this device" target from auto/node, nor see the app groups); macOS escape route; Windows adapter/DNS-override incl. the `127.0.0.54-58` markers |
| 7 | `exit-nat` | TunRouting · no gate | #181: the exit ROLE's NAT reality, Linux-only. `DiagContext.ExitNatProvider` supplies `DiagExitNatIntent(ExitRoleActive)` (from `DesktopApp.ExitNode` — the process role, not the session): role never expressed → `skip` ("the exit role is off"), role on but the platform has no probe → `skip` "reality not observable", non-Linux clients simply skip. The probe (`IClientDiagnostics.ExitNatProbe()` DIM, Linux: `/proc/sys/net/ipv4/ip_forward` + `iptables -t nat -S IDNET` + `-S IDFWD`, each capture failure keeping its verbatim error message; pure verdict in `LinuxProbe.AssessExitNat`): all three present → **pass** naming `ip_forward=1; nat chain IDNET present; filter chain IDFWD present`; anything missing → **warn** "exit-NAT is degraded — …" (the failing command quoted) with the hint to reconnect, since the exit role reinstalls ip_forward + IDNET/IDFWD at connect. Never a gate — the role still advertises and forwards while egress NAT is degraded |
| 8 | `peer-path` | DataPlane | title "Peer paths and drop counters": per-peer online state (offline peers with last-seen freshness, from `Engine.Peers`) + growing drop counters between two stats samples (~2 s apart) — no per-peer path, every frame rides the server relay; warn on offline peers or growing drops, hints FM8 (offline flag can lag reality) and stale sessions for growing `no-peer`/`auth-failed` |
| 9 | `gateway-egress` | GatewayEgress | active gateway present? ip-echo HTTPS GET through the tunnel → echo IP + gateway name; no gateway selected = skip; timeout = "data plane blackholed" |
| 10 | `data-plane-health` | Health | FM1 heuristic: connected >60 s with a frozen rx counter while tx grows → warn (idle-but-flat stays pass) |
| 11 | `gateway-approval` | ControlPlane · no gate | [#213](https://github.com/idchrono/id-network/issues/213) (migration (a) visibility): reads the `DiagControlStatus.GatewayClaimed` / `GatewayApproved` projection (`Engine.ExitNode` / `Engine.GatewayApproved` ← the `Registered.GatewayApproved` echo). No live session / not connected → `skip`; the session claims no gateway → `skip`; echo true → **pass** "gateway role effective — the server approved this device"; claim + echo false → **warn** "exit node registered but gateway not approved" (hint: approve the device in the server web UI — until then receivers drop its foreign-source packets); claim + no echo → warn (pre-#213 server or missing verdict). Registered LAST in `DiagSuite.Create` so the existing twelve checks keep their exact positions; never a gate — an unapproved exit still meshes as a plain member |

## Web API (token-gated like every client route)

| Route | Behaviour |
|---|---|
| `POST /api/diag/run` | runs the suite synchronously against the live app (bounded ≤ ~20 s), returns `{runId, startedUtc, durationMs, layers:[{layer, checks:[{id,title,status,detail,hint?,durationMs}]}]}`; concurrent run → **409** `{error}` |
| `GET /api/diag/last` | cached report, or `{never:true}` before the first run |
| `GET /api/diag/report` | #171: the one-file diagnostic report — `text/markdown; charset=utf-8` + `attachment; filename="idnet-diag-<yyyyMMddTHHmmssZ>.md"` — built by `DiagReportBuilder` from a typed `DiagReportInput` projection: header, `## state`, `## dns` (incl. `receiveErrors`, `bindAddress`), `## doctor` (last cached run or "no run yet"), `## platform` (redirect/guard probe details), `## logs` (warn/error ≤ 24 h, newest-first ≤ 256 KiB with a trailing `[… truncated N earlier lines …]`, plus ≤5 `stats:` heartbeats from the busiest hour). Secret-free **by construction**: only whitelisted typed values are ever rendered — there is no place a token or key could ride from |

During a run each completed check pushes an SSE frame on `/api/events`: `event: diag-progress`, data `{checkId,status}` — best-effort, a vanished listener never disturbs the run. Shapes pinned by golden contract tests (`diag-run-idle`, `diag-last-*`).

The same `/api/diag` area also carries the **route trace** ([#300](https://github.com/idchrono/id-network/issues/300)). `POST /api/diag/trace {url}` really requests one http(s) URL through the live desktop session and answers the path its packets took, with progress over SSE `trace-progress {step,status}`. `GET /api/diag/trace/report` downloads the last trace as `idnet-trace-<stamp>.md`. The trace is not a doctor check: it has its own single-flight `RouteTracer`, and it follows the doctor's conventions (409 on a concurrent run, pass/warn/fail/skip, a typed secret-free report input). See [route trace](route-trace.md).

## CLI passthrough

`<binary> doctor [--web-port N] [--web-token T] [--json]` (all desktop binaries; env `IDNET_WEB_TOKEN`; args/error wording mirror `peers`, see [desktop client](../../clients/desktop-client.md)). Prints a LAYER/CHECK/STATUS/DETAIL table with `hint:` lines under failed rows; `--json` prints the raw API body. Exit codes: 0 no fails, 1 any fail (or unreachable/unauthorized instance), 2 usage error. HttpClient timeout 25 s (> the server-side run cap). `-h`/`--help` prints its one-line usage and exits 0 without acting (plan [#73](https://github.com/idchrono/id-network/issues/73)). The usage line draws the split of the one-shot family: **doctor runs the active checklist suite, `status` only echoes state** (the whole one-shot family — doctor, peers, status, connect, disconnect — falls back to the 0600 `<config dir>/web-token` token file after flag/env — see [desktop client — Command-line surface](../../clients/desktop-client.md#command-line-surface)). **`doctor report [file]`** (#171) is the same verb's download sibling: it GETs `/api/diag/report` and writes the Markdown to FILE (stdout when no path is given — pipe it anywhere), exit 1 when the instance is unreachable; the `CliUsage` table carries the row.

## SPA page

"Diagnostics" view (`#/diagnostics`) in the client web UI — one of the four first-level tabs since plan [#124](https://github.com/idchrono/id-network/issues/124), with sub-tabs **Checklist | Route trace | Statistics | Logs | Storage** mirroring `#/diagnostics/<sub>` (a bare `#/diagnostics` opens this checklist, the default sub; the others are its neighbours, not tabs — [desktop client](../../clients/desktop-client.md)). **Route trace** (`#/diagnostics/trace`, [#300](https://github.com/idchrono/id-network/issues/300)) exists only while `/api/state.platform.routeTrace` is true, which means the desktops; on Android the sub-tab is absent and the bookmark lands on the checklist. It is documented in [route trace](route-trace.md). While it is the active sub-tab, the page header hides the checklist's Run and download actions. Below, "the page" means the checklist sub-panel ([desktop client](../../clients/desktop-client.md)): loads `GET /api/diag/last` on mount, Run button disabled+spinner while running (also armed remotely when foreign `diag-progress` frames arrive), live per-check flips over SSE, checklist grouped by layer with pass/warn/fail/skip chips, hints only under failures, duration footer.

Since [#99](https://github.com/idchrono/id-network/issues/99) the section head carries the checklist’s **download checklist (.json)** ghost button (`#diag-download` — its label renamed by #171; rendered whenever a report exists, disabled while a run is in flight): it saves **the checklist exactly as shown** — the current `DiagRunReport` pretty-printed (`JSON.stringify(report, null, 2)`) — as `idnet-diagnostics-<utc-stamp>.json` (the kit LogManagement's download-stamp shape). The save is bridge-first like every other export: `transport.ts` `downloadBlob` first (the Android WebView silently drops `blob:` anchor clicks, so on the phone the bytes ride the `__idnet/dl-*` bridge into the SAF save dialog — [Android client](../../clients/android-client.md#download-bridge-saving-generated-files-on-android-99)), object-URL anchor when it resolves false (browsers); a bridge failure toasts once (`download failed: …`) with no anchor retry. The button was the spec's third export surface — before #99 the report existed only on screen.

Since #171 the head carries one more ghost button, left of "Run diagnostics": **download report (.md)** (`#diag-download-file`), armed even before any run — it is NOT the checklist export but the server-rendered one-file diagnostic report (`GET /api/diag/report`, a raw fetch with the Bearer header like the Logs strip, since `api()` parses JSON only — since #300 through the shared `pages/diagnostics/downloadAttachment.ts` helper the route-trace report uses too): the filename rides the server’s content-disposition (client-stamped `idnet-diag-<stamp>.md` fallback), 401 lands on the gate, and the save is bridge-first like every other export. One Markdown file — state, DNS counters, the last doctor run, platform probes and a warn/error log tail — safe to hand to a human or an AI agent, keys never ride by construction. The demo fixtures answer the route with a small Markdown attachment (`demo/plugin.ts`).

> **#144 UI:** Connection keeps a quiet `Run diagnostics` utility next to the traffic route; the old hero button and the Capture sub-tab are gone. The checklist/Statistics/Logs diagnostics surface is unchanged; Statistics has no Top peers table.

Since plan [#72](https://github.com/idchrono/id-network/issues/72) the suite is reachable **from the point of failure**: while the session is down or its state carries an error, the Connection hero shows a **Run diagnostics** button (`StatusHero`'s `#hero-run-diagnostics`). It navigates to `#/diagnostics` (the App hash effect mirrors the page dispatch) and hands the run over through a one-shot store flag (`diag-run-requested` → `diagRunRequested`) that `DiagnosticsPage` consumes when it becomes visible — cleared FIRST, so re-renders never re-fire it and a second visit only runs when asked; the page then starts its existing `run()` (the `POST /api/diag/run` + SSE progress path is not duplicated).

# Dependencies

* Reads live state through additive read-only surfaces: `Engine.RegisteredName/.NetworkId/.Peers`, `DesktopApp.ActiveProfile/.Diagnostics/DnsEgress projection`, `StatsStore.Snapshot()`, gateway selection — no existing member behavior changed.
* `IClientDiagnostics` is an OPTIONAL second seam beside [`IClientPlatform`](../../../src/IdNet.Client.Core/Platform/IClientPlatform.cs) (implemented by Linux/Mac/Win platforms via pure parsers `LinuxProbe`/`MacProbe`/`WinProbe` in `IdNet.Core/Net/`); absent → the tun-routing and leak-guard checks skip with a reason. Its third probe `LeakGuardProbe(GuardPolicy?)` (plan #123) reads the installed guard (Linux reads `iptables -S OUTPUT`, follows the jump to whichever rotation name it targets — `IDNETGUARD`/`IDNETGUARD2`, #246 — and dumps THAT chain, so a guard mid-rotation never reads as "primary not loaded"; macOS the live kernel — `pfctl -s info` for the pf state, `pfctl -sr` for the main ruleset's `anchor "com.apple/*"` attachment and `pfctl -a com.apple/000.idnet -s rules` for the guard anchor's rules, with a host `/etc/pf.conf` syntax error reported as HOST state only (#254); Windows profile policy + `idnet-guard-*` rules + the restore snapshot) and diffs it against the policy the app last installed. Android untouched; `NoClientPlatform` refuses like its siblings. The #171 sibling `DnsRedirectProbe(resolverAddress, port)` (DIM default `null` = no in-process probe — macOS, whose redirect is the system resolver; the check then reads the session's own system-path proof instead, #312 and #322) answers `DnsRedirectObserved` — Linux via `LinuxProbe.AssessDnsRedirect` (the **nat**-table `-S IDNETDNS` / `-S OUTPUT` dumps + the guard chain), Windows via `WinProbe.AssessDnsRedirect` over the UP adapters’ DnsAddresses; the report and the `system-dns-path` check share this one probe. The #177 sibling `HasDefaultRoute()` (DIM, three-valued `bool?` — `null` = no probe, so Android keeps the old `server-tcp` wording) answers "does this machine have any default route at all": macOS reads `route -n get default` (a failing capture honestly answers `false` — route(8) exits non-zero only when there is no default), Linux `ip route show default`, Windows the real 0.0.0.0/0 forward-table scan (`WinNetConfig.DefaultRouteEgress()` — never `GetBestRoute4`, poisoned by our own /1 split); the pure parsers trim both sides of every field, the FM2 indent lesson (`MacProbe.HasDefaultRoute`/`LinuxProbe.HasDefaultRoute` + real-format fixtures).
* The ip-echo probe reuses the URL chain of the server's own `PublicAddress` helper (`ifconfig.me`, `ipify`).

# Examples

```bash
idnet-client-linux doctor                 # human checklist against the running instance
idnet-client-linux doctor --json | jq '.layers[].checks[] | select(.status=="fail")'
curl -X POST "http://127.0.0.1:8788/api/diag/run?token=$TOK"   # same report as JSON
```
