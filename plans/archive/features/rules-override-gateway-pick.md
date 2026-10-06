---
type: feature
status: completed
created: 2026-10-05
updated: 2026-10-06
completed: 2026-10-06 (8bd0e01, merged via 3e3801f)
---

# Per-Domain Rules Take Precedence Over Gateway Selection

## Summary

Invert the pick semantics so that matched per-domain exit rules apply **regardless of which node is selected** on the Connection page. Today an explicit selection ("secondary node") dominates everything: `PickExitPeer` returns it before consulting any rule, and `LocalExitRouter` suppresses per-destination routes entirely — a `.ru → this device (own internet)` rule added while a real node is selected is silently ignored (user-reported). After this change the selected node becomes the **fallback for traffic no rule matches**, exactly like the persisted default already is: matched domains follow their first matching rule, everything else follows the selection.

## Context

- **Why it happens today — two layers agree on "pick dominates":**
  - Data plane: `MeshNode.PickExitPeer` (`src/IdNet.Core/Mesh/MeshNode.cs:468`) checks `_preferredGatewayNodeId` first (:470-471) and returns before the policy-candidate loop (:474-476). While a real node is selected, every packet — including rule-matched destinations — goes to it.
  - Kernel routing: `LocalExitRouter.ApplyLocked` (`src/IdNet.Client.Core/Tunnel/LocalExitRouter.cs:53-88`) computes `globalPickActive = preferred != null && preferred != local` (:59) and skips per-destination set computation entirely (:76) — no direct bypass route is installed for local-rule IPs, so all traffic enters the tunnel.
  - Documented as intentional in: `knowledge-base/features/exit-routing/local-exit-node.md:43` ("A real pick dominates everything"), `LocalExitRouter.cs:15` class doc, `Engine.SelectGateway` comment (`src/IdNet.Client.Core/Tunnel/Engine.cs:308`), and `knowledge-base/features/exit-routing/exit-node-domain-routing.md:51` (pick order "preferred gateway → policy candidates") + :64 ("the Connection-page pick still outranks everything").
- **Parent plans:** [Per-Domain Exit-Node Routing](../archive/features/exit-node-domain-rules.md) (archived — its step 2 proposed the resolution order this plan inverts), [Local Exit Node](../archive/features/local-exit-node.md) and [Domain Capture Mode](../archive/features/exit-node-domain-capture.md). All implemented; this is a semantics change on top, not a rework of their plumbing.
- **Sibling plan:** [LAN Access Through Exit Node](exit-node-lan-access.md) (open) adds advertised-subnet matching to the same `PickExitPeer`. Combined order agreed 2026-10-06: **matched rule → advertised subnet → selection → default/anchored/auto**.
- **Trigger:** user report — connect → select "secondary node" → add rule `\.ru` → "this device (own internet)" → .ru traffic still exits via secondary node. Verified against code: expected under current design; requirement now says otherwise.

## Scope

**In:**

1. New pick order on desktop when a policy is wired, in `MeshNode.PickExitPeer(destinationIp)`: first **alive** gateway among the destination's matching rules (file order) → session selection (preferred if still advertised) → persisted default / anchored / auto-pick tail (today's candidate loop). Unmapped or no-match destinations behave exactly as today; a `MeshNode` constructed without the new delegate (Android, old binaries) stays byte-identical.
2. Core hook: one more optional delegate on `MeshNode.Options` (record signature at `MeshNode.cs:45`), `Func<IPAddress?, IReadOnlyList<string>>? RuleGatewaysFor` — matching-rule gateways only (file order, deduped), never containing the default; empty when unmapped or no rule matches. Consulted in `PickExitPeer` before preferred, only when a destination IP is known. The existing `GatewayCandidatesFor` stays untouched for the unmatched tail.
3. Policy: new method on `ExitRoutingPolicy` (`src/IdNet.Client.Core/Tunnel/ExitRoutingPolicy.cs`) returning all matching rules' gateways in file order without appending the default — sibling of the existing `Candidates` (:85) / `FirstRuleMatch` (:100).
4. Engine wiring: build the `RuleGatewaysFor` closure from the shared policy + session `IpDomainMap` next to the existing `candidatesFor` (`src/IdNet.Client.Core/Tunnel/Engine.cs:369`, passed at :382). Rewrite the `SelectGateway` comment at :308.
5. Kernel routing: in `LocalExitRouter.ApplyLocked`, drop the `!globalPickActive` gate at :76 around per-IP set computation — local-rule IPs get their direct bypass routes even while a real node is selected. Mode selection (:59-71) stays: a real pick still keeps the TUN-default base, so the per-IP loop then installs direct routes only (wantTunnel stays empty in TUN-default). Update the class-doc invariant (:15): kernel state mirrors the new pick order.
6. UI copy: Connection-page hint (`src/IdNet.Client.Core/Web/static/index.html:65`) and the Routing page's exit-routing header hint (:117) — rules take precedence over the selection; the selection covers traffic no rule matches. No layout/field changes (the read-only default mirror already shows the selection).
7. Tests: invert `LocalExitRouterTests.A_Real_Pick_Suppresses_Per_Destination_Routes_And_Restores_The_Global_Default` (`tests/IdNet.Tests/LocalExitRouterTests.cs:128`) to assert direct routes persist under a real pick; new policy-method tests in `ExitRoutingPolicyTests` (`tests/IdNet.Tests/ExitRoutingTests.cs:11`); PickExitPeer ordering cases on the two-gateway fixture in `IntegrationTests.cs` (rule beats preferred for mapped destination; unmapped follows preferred even with rules present; dead rule gateway falls through to preferred; null delegate = legacy order).
8. Knowledge base after implementation (via the `knowledge-base` skill): update the pick-path bullet (:51) and the Core-hook line (:64) in `knowledge-base/features/exit-routing/exit-node-domain-routing.md`; remove/invert the "A real pick dominates everything" line in `knowledge-base/features/exit-routing/local-exit-node.md:43`.

**Out:** Android (no rules surface — Core change must simply be null-safe), protocol/server changes, advertised-subnet matching itself (belongs to [LAN Access Through Exit Node](exit-node-lan-access.md); only the order is fixed here), SNI-based routing for DoH-bypassing apps (existing limitation unchanged), per-rule statistics.

## Status: Completed (2026-10-06 — 8bd0e01, merged via 3e3801f; live A/B/A on a real network remains deployment-time verification)

## Acceptance Criteria

- [ ] Real gateway N selected + rule `\.ru → local`: observed .ru IPs get direct bypass routes installed live without reconnect while the global tunnel default stays installed; egress IP of a .ru site = this machine's public IP, other sites = N (A/B/A cycle per the troubleshooting verification battery). *(manual — real network with two exit nodes and public egress; mesh-level behavior covered by `IntegrationTests.Matched_Rules_Outrank_The_Selected_Gateway_And_Unmatched_Traffic_Follows_It`, router level by the LocalExitRouter cases below)*
- [x] Real gateway N selected + rule `example\.com → M` with M alive: mapped example.com traffic exits via M; unmatched and unmapped traffic follows N. *(mesh-level: `IntegrationTests.Matched_Rules_Outrank_The_Selected_Gateway_And_Unmatched_Traffic_Follows_It`; also asserts `ActiveGatewayNodeId` still reports the selection)*
- [x] No rules saved: behavior byte-identical to today in every pick state (regression guard, including `/api/gateways.activeGateway` reporting). *(`MatchingRuleGateways` is empty without rules → the new loop is a no-op; the state read passes no destination IP and skips it; null hook = legacy order, `Without_The_Rule_Hook_The_Selected_Gateway_Still_Dominates`)*
- [x] Rule gateway offline/unknown → its domains fall through to the selected node, then default/auto — no blackhole, no error spam. *(dead-rule + stray-local cases in the integration test; the fall-through emits no diag)*
- [ ] Live switch selection auto→N and N→auto with local-rule routes present: direct routes persist correctly in both directions without reconnect; `local-exit-routes.json` consistent after each step. *(manual — real network without reconnect; router-level covered by `LocalExitRouterTests.Switching_A_Real_Pick_On_And_Off_Under_A_Real_Default_Keeps_Bypass_Routes_Untouched` and `A_Real_Pick_Restores_The_Global_Default_But_Keeps_Local_Rule_Bypass_Routes`)*
- [x] Domain-capture "observe-only" with no rules: unchanged — capture never creates a pick opinion by itself. *(zero rules → `MatchingRuleGateways` empty; router computes no per-IP sets without a rule match)*
- [x] UI copy on Connection + Routing pages reflects rules-over-selection precedence.
- [x] Knowledge base entries updated (pick-path order, Core-hook line, "real pick dominates" bullet removed). *(`exit-node-domain-routing.md`, `local-exit-node.md`, `log.md`)*
- [ ] Full test suite green (`dotnet test`) including the inverted LocalExitRouter case and new PickExitPeer ordering tests. *(677/680 on the Windows dev host: all new and inverted tests pass; the 3 failures — `WinPlatformTests.Dns_Redirection_Refuses_Off_Windows_By_Name`, `DnsCaptureIntegrationTests.Observe_Only_Zero_Rules_Captures_End_To_End`, `DesktopWebApiTests.Stats_Idle_Has_The_Documented_Shape` — fail identically on clean `b9b0fbe` there, i.e. pre-existing/environmental; **680/680 green on Linux**, verified 2026-10-06)*

## Approach

1. **Policy method** — `ExitRoutingPolicy.MatchingRuleGateways(IReadOnlyCollection<string>? domains)`: same loop as `FirstRuleMatch` but collecting every match's gateway in file order, deduped, no default appended; empty for null/empty domains, zero rules, or the master switch off (empty policy). Pure function over the volatile snapshot — trivially testable alongside existing cases.
2. **Core hook** — `MeshNode.Options` gains `Func<IPAddress?, IReadOnlyList<string>>? RuleGatewaysFor = null` (append last to the record so existing positional/named call sites compile unchanged). In `PickExitPeer(destinationIp)`, before the preferred check: when both delegate and destination IP are present, iterate its result and return the first id that passes `TryGetAdvertisedGateway` (a `"local"` sentinel never advertises → skipped naturally). Everything below stays as today. Null delegate ⇒ legacy order untouched — this is what keeps Android and no-rules machines byte-identical. The DNS-steering branch (`MeshNode.cs:385-392`) calls `PickExitPeer()` without a destination and is unaffected.
3. **Ordering with LAN access** — if [exit-node-lan-access](exit-node-lan-access.md) lands first, its subnet check sits at the top of `PickExitPeer`; this plan inserts the rule loop **above** it. If this plan lands first, the subnet check later goes between the rule loop and the preferred check. Either way: rule → subnet → preferred → candidates tail.
4. **Engine wiring** — next to `candidatesFor` at Engine.cs:369, build `ruleGatewaysFor = ip => ip is null ? [] : exitPolicy.MatchingRuleGateways(domains.DomainsFor(ip))` under the same `ExitRouting is { } exitPolicy` guard; pass via Options at :382. No change to how the policy object or map are owned/hot-reloaded (shared snapshot swap already covers it).
5. **Router** — in `ApplyLocked`, remove the `!globalPickActive &&` condition at :76 so wantDirect/wantTunnel compute whenever a map exists; keep mode selection (:59-71) as-is. The existing delta machinery then handles live pick switches for free (auto→N keeps .ru bypass routes instead of tearing them down). Rewrite the class-doc paragraph that states "A REAL preferred gateway dominates everything".
6. **UI copy** — index.html:65 → e.g. "Select which exit-node to route traffic through — or this device itself; per-domain rules take precedence, unmatched traffic follows this pick"; index.html:117 header hint gains "rules apply even while a node is selected on the Connection page".
7. **Tests** — as scoped above; the two-gateway integration case asserts at the gateways' TUN sides in the style of the existing domain-rules acceptance tests (rule-mapped destination reaches M, not N).

## Implementation Notes

- `ExitRoutingPolicy.MatchingRuleGateways(domains)` — every matching rule's gateway, file order, deduped, no default; empty for null/empty domains, zero rules or an empty (master-off) policy. Keeps the `local` sentinel; the mesh skips it as never-advertised.
- `MeshNode.Options.RuleGatewaysFor` appended last (default null). `PickExitPeer` consults it only when a destination IP is known, before the preferred check; the DNS-steering and `ActiveGatewayNodeId` reads pass no IP and are unaffected. `GatewayCandidatesFor` untouched (rules repeat in the tail — harmless, dead ones are skipped again).
- `Engine` builds `ruleGatewaysFor` from the shared policy + session `IpDomainMap` next to `candidatesFor`.
- `LocalExitRouter.ApplyLocked`: the `!globalPickActive` gate is gone; mode selection unchanged. Under a real pick (TUN base) only `wantDirect` is populated — into-tunnel carve-ins are redundant there and are removed on the LOCAL→TUN switch.
- GitNexus: `PickExitPeer` impact = CRITICAL (hot packet path: `Engine.PumpAsync`, Android service, DNS forwarding) — change is additive behind a null-default hook. Index was stale (still lists `src/IdNet.Droid`); `ApplyLocked` resolved UNKNOWN, text search confirms its only caller is `Apply()`. `.gitnexus/run.cjs` is absent in this worktree, so the pre-commit `detect_changes` must run via MCP or after bootstrapping the CLI.

## Risks & Open Questions

- **Rule vs advertised LAN subnet.** A domain rule pointing to gateway X for a name that resolves into a LAN advertised by gateway Y sends the traffic to X (rules win, agreed 2026-10-06) and may blackhole it there. Accepted as explicit user intent; documented in both plans.
- **Behavioral surprise.** Users who explicitly picked a node may not expect some domains to bypass it. Mitigation: UI copy + knowledge base; consider one log line at connect/apply when a selection is active and local-rule routes get installed ("selection covers unmatched traffic only"). *Not implemented yet — open.*
- **Stray mapped-local packets reaching MeshNode** (route-install race, transient kernel failure): they degrade via the selected node since `MeshNode` cannot egress directly — acceptable documented degradation, same stance as the route-install-race artifact in [Local Exit Node](../archive/features/local-exit-node.md). Alternative: drop with a diag line. **Decided:** degrade via the selected node (no drop, no diag) — covered by the stray-local case in the integration test.
- **Android/Core null-safety.** The new Options member must default to null and be ignored when absent; verify no behavior change for `MeshNode`s built without it (`IdNet.Client.Droid` path, unit fixtures). **Resolved:** null default, the loop is skipped entirely; legacy order asserted by `Without_The_Rule_Hook_The_Selected_Gateway_Still_Dominates`.
