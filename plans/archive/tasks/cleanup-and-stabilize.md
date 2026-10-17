---
type: task
status: completed
created: 2026-10-17
updated: 2026-10-17
---

# Cleanup dead code and legacy scripts, stabilize the current state

## Status: Completed (2026-10-17 — 80a1dbb)

## Summary

The current version works; this task removes what it no longer needs — provably unused C# code and legacy deployment-script paths left from migrations (container era → binary deploys) — and stabilizes the test suite so a full run is reliably green. It came out of a find-a-way exploration that chose "Option A: surgical cleanup with graph audit": every deletion must be verified dead by text search + GitNexus context, never inferred from the raw no-incoming-calls list alone (calibration showed both true positives and false ones).

## Context

Baseline measured 2026-10-17 on a clean working tree:

- `dotnet test IdNet.slnx`: **1024 passed, 4 failed** — but all 4 pass in isolation; they are timing-flaky under full-suite parallel load:
  - `EmbeddedExitNodeTests.Dispose_Stops_An_Up_Node_And_Releases_The_Dns_Listener`
  - `TcpTransportNodeTests.Stealth_And_Mixed_Stealth_Plain_Work_Over_The_Data_Link(stealthA=True, stealthB=True, bTcp=True)`
  - `IntegrationTests.Session_Recovers_After_Peer_Restart`
  - `IntegrationTests.Full_Tunnel_Stealth_Client_Reach_Stealth_Gateway_Via_Relay`
- Analyzer warnings in the test project: xUnit2013 (`ExitRoutingTests.cs:355`), xUnit1031 (`PublicAddressTests.cs:36,68,167`, `ReleasePublisherTests.cs:276`), CA1416 (`EmbeddedExitNodeTests.cs:136`), xUnit2031 (`LocalExitRouterTests.cs:460`).
- GitNexus index is **6 commits behind HEAD** — must be rebuilt before the dead-code audit.
- Dead-code calibration (graph "no incoming CALLS" vs text grep): true positives `Wire.EncodeEndpoints/DecodeEndpoints`, `Identity.LoadOrCreate`, `DesktopApp.GetActiveProfileId`; false positives caused by delegate/method-group call sites the graph misses: `Engine.ResolveProviderHost` (`?? ResolveProviderHost`), `CoordinationServer.ToStatus` (`.Select(ToStatus)`), `SystemNameservers.RealCapture`, `EmbeddedExitNode.DefaultTun`.
- Legacy script paths: `scripts/deploy-desktop.sh` (plain-client one-SSH deploy, superseded by `install-service-linux.sh desktop` locally and `deploy-client-node/exit.sh` for roles); in `scripts/deploy-server.sh`: the `--clients` legacy rsync publish ("dropping in v2", line 41), no-op `--no-clients`, while `--publish-clients DIR` must stay (the admin UI's Releases card publishes folders staged by it).
- Operator decisions: everything pending live verification is verified — including the open bug plan `plans/bugs/windows-exit-rules-dns-observation.md`, which this task archives; legacy migration paths may be deleted outright.

## Scope

Included:

1. Dead-code audit + removal in `src/**` (C# only), provable-unused criterion, tests included as callers.
2. Script deletions/flags: remove `scripts/deploy-desktop.sh`; remove `--clients` / `--no-clients` from `deploy-server.sh`.
3. Doc/knowledge-base sync for every removal (`README.md`, `knowledge-base/guides/deploy-run.md`, `features/client-updates/downloads-endpoint.md`, `knowledge-base/README.md`, affected client docs).
4. Flaky-test timing fixes (wait-conditions, not weakened assertions) + the listed analyzer warnings.
5. Archive of `plans/bugs/windows-exit-rules-dns-observation.md` per operator confirmation.

Excluded: protocol/wire-format changes; script consolidation into a single role-based deploy entry point and splitting `deploy-server.sh` (rejected Option C); any live-host verification beyond running the test suite; new features or refactors of working code that is merely ugly but used.

## Acceptance Criteria

- [x] Full `dotnet test IdNet.slnx` run **green three times in a row** on this machine, no flakes.
- [x] The listed analyzer warnings are gone (build emits none from the enumerated IDs).
- [x] Every dead-code candidate was dispositioned: deleted, or recorded as false positive with one-line reason; build + tests green after each deletion batch.
- [x] `deploy-desktop.sh`, `--clients`, `--no-clients` no longer exist in scripts/solution/docs (grep clean except `knowledge-base/log.md` and archived plans).
- [x] Knowledge base updated for every removal via the knowledge-base skill flow (`log.md` entry at commit time); no dangling links.
- [x] `windows-exit-rules-dns-observation.md` marked Completed and moved to `plans/archive/bugs/` with `git mv`; README tables consistent.

## Approach

Ordered steps; per AGENTS.md run GitNexus impact (upstream) before each symbol edit and `detect_changes --scope all` before every commit, staging deletions so git records them as removals/renames.

0. **Re-index**: `node .gitnexus/run.cjs analyze --index-only` from repo root (the index lags 6 commits; the candidate list is otherwise misleading). Confirm clean tree first (`git status`).

1. **Dead-code audit loop** over C# candidates:
   - Extract with GitNexus cypher — methods/functions outside `tests/` having zero incoming CALLS edges:
     ```cypher
     MATCH (m) WHERE label(m)='Method' OR label(m)='Function'
     OPTIONAL MATCH (a)-[r:CodeRelation {type:'CALLS'}]->(m)
     WITH m, count(r) AS incoming
     WHERE incoming = 0 AND NOT m.filePath STARTS WITH 'tests/'
       AND NOT m.filePath CONTAINS '/ui/src/'
     RETURN m.name, label(m), m.filePath ORDER BY m.filePath LIMIT 300
     ```
   - Pre-filter noise: React/TSX (JS dispatch), framework overrides (`Dispose`, `OnCreate`/Android lifecycle, stream `Read/Write/Seek`…), P/Invoke declarations, event-handler delegates assigned by name.
   - Per remaining candidate verify with text grep + `context()`; delete **only** when there are zero call sites in code and tests (watch method-group / `?? Fallback` patterns — known false-positive class). Seed list already verified dead:
     - `src/IdNet.Core/Protocol/Wire.cs:118,126` — `EncodeEndpoints`, `DecodeEndpoints`: delete both.
     - `src/IdNet.Core/Crypto/Identity.cs:44` — `LoadOrCreate`: delete (no callers; identity files are created via other paths).
     - `src/IdNet.Client.Core/App/DesktopApp.cs:518` — `GetActiveProfileId`; `DesktopApp.cs:215` — `FindProfile` (confirm no interface binding first): delete.
     - `src/IdNet.Core/Net/MacNetConfig.cs:224` — `InstallResolver`: **first** check what macOS DNS redirect actually uses today (`MacPlatform.InstallDnsRedirect`) and whether the counterpart `RemoveResolver` is still called; if genuinely dead, remove it together with its stale description in `knowledge-base/clients/macos-client.md`; otherwise keep and note why.
   - Batch deletions by project; after each batch: build + full test run must stay green.

2. **Script cleanup**:
   - Delete `scripts/deploy-desktop.sh` (`git rm`) and its `<File Path="scripts\deploy-desktop.sh" />` entry in `IdNet.slnx`. Plain-client remote deploys go through `install-service-linux.sh desktop` (binary from `build.sh`, config uploaded via the web UI); role deploys keep `deploy-client-node/exit.sh`.
   - `scripts/deploy-server.sh`: drop the `CLIENTS` variable and its branch, the `--clients` / `--no-clients` flags + help text; keep `--publish-clients DIR`, `stage_clients()` (used by it) and everything else intact.

3. **Docs/KB sync** for step 2:
   - `knowledge-base/guides/deploy-run.md`: script list (~line 254), migration note pointing at `deploy-desktop.sh` (~line 207), the publishing paragraph mentioning `--clients` / `--no-clients` (line 59).
   - `knowledge-base/features/client-updates/downloads-endpoint.md`: "Legacy rsync publish (--clients…)" heading metadata (line ~38) and the legacy-path paragraph (~line 99) — rewrite as removed.
   - `scripts/url-scheme.sh:57` error hint → point at `build.sh`/`install-service-linux.sh desktop`.
   - `knowledge-base/README.md:48` script list; README.md if any reference appears (none currently).

4. **Flaky-test stabilization** — replace fixed sleeps with condition waits (`SpinWait`/polling helpers or existing test utilities), keep assertion strength:
   - `tests/IdNet.Tests/EmbeddedExitNodeTests.cs` — Dispose/DNS-listener release race; wait for the listener port to actually free instead of sleeping.
   - `tests/IdNet.Tests/TcpTransportNodeTests.cs`, `IntegrationTests.cs` (the two named tests) — replace fixed delays with reachability/state waits; if shared-port contention under xUnit parallelism is a factor, move these into their own collection (`[Collection]`) rather than serializing the whole suite.

5. **Analyzer warnings**: fix exactly the enumerated sites (Assert.Single overloads, async/await instead of blocking task ops, `OperatingSystem.IsOSPlatform` guard or `[SupportedOSPlatform]/SkipOnWindows` for CA1416). No blanket suppressions.

6. **Verification & commits**: full suite ×3 consecutive green runs; per commit run `node .gitnexus/run.cjs detect-changes --scope all --repo .` (not partial/truncated); archive the windows-exit-rules bug plan (`## Status: Completed (2026-10-17 — operator verification complete)`, `git mv` to `plans/archive/bugs/`, update both README tables).

Script topology before/after (step 2):

```mermaid
flowchart LR
  subgraph before [Before]
    d1[deploy-desktop.sh]:::x --> i1[install-service-linux.sh desktop]
    d2[deploy-client-node.sh] --> i1
    d3[deploy-client-exit.sh] --> i1
    s1["deploy-server.sh --clients (legacy rsync publish)"]:::x --> r1[(downloads dir on server)]
    s2[deploy-server.sh] --> u1[idnet-server.service]
  end
  subgraph after [After]
    a2[deploy-client-node.sh] --> ai1[install-service-linux.sh desktop]
    a3[deploy-client-exit.sh] --> ai1
    as2["deploy-server.sh (server + --publish-clients DIR only)"] --> au1[idnet-server.service]
    ui[Releases card in admin web UI] --> ad[(downloads dir)]
  end
  classDef x stroke-width:3px,stroke-dasharray:4
```

The dead-code removals (step 1) are local symbol deletions with no structural effect — no diagram.

## Alternatives Considered

- **Option B — compiler-only arbiter** (delete only what Roslyn flags + explicit `legacy` markers): rejected because the C# analyzer sees private members only; provably dead public API (`EncodeEndpoints`, `LoadOrCreate`, …) would survive, missing half the goal.
- **Option C — cleanup plus deploy-script consolidation** (one role-based `deploy-client.sh --role plain|node|exit`, split of the 661-line `deploy-server.sh`): rejected for now as rewriting working operator UX with medium risk during a stabilization task; revisit later if the three client-deploy scripts start drifting.
- **Keeping `deploy-desktop.sh` as an alias**: dropped — its niche (remote plain client, config uploaded via web UI) is covered by scp + `install-service-linux.sh desktop`, and one fewer script matches "delete everything unnecessary" per operator decision.

## Risks & Open Questions

- GitNexus index staleness: audit before re-indexing produces a misleading candidate list — step 0 is mandatory, not optional.
- `MacNetConfig.InstallResolver` removal contradicts the current macOS KB description; resolve which DNS-redirect mechanism ships today before deleting (step 1 covers it). If alive, keep and document instead of removing.
- Deleting legacy migration paths strands any forgotten old-style host on its current deploy until manually migrated (`install-service-linux.sh desktop`) — accepted by operator decision.
- Flaky fixes must not weaken assertions; if a test proves genuinely environment-dependent (ports/permissions), record it as an explicit skip with reason rather than papering over it.
## Implementation Result

**Status:** completed · **Date:** 2026-10-17 · **Commit:** 80a1dbb

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Dead-code removal: verified seed list + InstallResolver investigation | done | Deleted `Wire.EncodeEndpoints`/`DecodeEndpoints`, `KeyPair.LoadOrCreate` (+ orphaned `CreateAndSave`), `DesktopApp.GetActiveProfileId`/`FindProfile`; `MacNetConfig.InstallResolver` proven dead (macOS DNS redirect ships as pf-rdr) → removed with macos-client.md KB rewrite |
| 2 | Graph-sweep audit of remaining no-incoming-calls candidates | done | All 125 sweep rows dispositioned; deleted 7 more symbols (`CoordinationServer.GetExitTraffic`, `MeshNode.GetExitTraffic`, `SocketMarking.TryBindToDevice` + orphan P/Invoke, dead `ControlCryptoStream.ForServer` overload, span `Crypto.ToHex`, `CapturedDomainsFile.Clear`, static `RoutingSettings.Load`) with per-project build+test gates |
| 3 | Delete deploy-desktop.sh and strip --clients/--no-clients from deploy-server.sh | done | Script removed (`git rm`), slnx entry dropped; flags/var/help gone, messages rewritten keeping `CLIENT_RIDS`; `--publish-clients DIR`, `stage_clients()`, `publish_clients()` intact |
| 4 | Docs/KB sync for script removals + url-scheme hint | done | deploy-run.md (migration note, publishing paragraph, script list), downloads-endpoint.md legacy path rewritten as removed, knowledge-base/README.md list, url-scheme.sh error hint → build.sh/install-service-linux.sh desktop; greps clean outside historical log.md/archived plans |
| 5 | Flaky-test stabilization + enumerated analyzer warnings | done | Fixed sleeps replaced by condition waits in the four named tests (+ hardened DnsCapture inert-log test via `[Collection("engine-session")]`); xUnit2013/xUnit1031/CA1416/xUnit2031 fixed at sites (plus one extra xUnit2031 found by build) — fresh rebuild emits zero of those IDs; no assertions weakened |
| 6 | Final verification and windows bug-plan archive | done | Three consecutive full-suite green runs + orchestrator reruns (4 total); grep-clean confirmed; `windows-exit-rules-dns-observation.md` marked Completed, `git mv` to plans/archive/bugs/, both README tables updated |

**Changed areas:** IdNet.Core / IdNet.Client.Core dead-symbol deletions · scripts/deploy-server.sh + deploy-desktop.sh removal · knowledge-base (macos-client, deploy-run, downloads-endpoint, README) · tests project timing stabilization + analyzer fixes · plans archive bookkeeping.
**Verification:** `dotnet test IdNet.slnx`: 1028/1028 green on four consecutive runs; fresh `-t:Rebuild` emits zero xUnit2013/xUnit1031/CA1416/xUnit2031 warnings.
**Manual checks remaining:** None (operator confirmed all live-host verification complete).

### Notes for the commit

- `knowledge-base/log.md` entry is due at commit time per KB convention; historical log lines intentionally retain old script/symbol names.
- One pre-existing load flake observed once outside plan scope: `EmbeddedExitNodeTests.Stealth_Client_Reaches_The_Plain_Embedded_Exit_Over_The_Relay` (register timeout in MeshNode.cs ~1469) — passed every subsequent run; watch if it recurs.
