---
type: feature
status: draft
created: 2026-10-05
---

# Per-Domain Rules Take Precedence Over Gateway Selection

## Summary

Invert the pick semantics so that matched per-domain exit rules apply **regardless of which node is selected** on the Connection page. Today an explicit selection ("secondary node") dominates everything: `PickExitPeer` returns it before consulting any rule, and `LocalExitRouter` suppresses per-destination routes entirely — a `.ru → this device (own internet)` rule added while a real node is selected is silently ignored (user-reported). After this change the selected node becomes the **fallback for traffic no rule matches**, exactly like the persisted default already is: matched domains follow their first matching rule, everything else follows the selection.

## Context

- **Why it happens today — two layers agree on "pick dominates":**
  - Data plane: `MeshNode.PickExitPeer` (`src/IdNet.Core/Mesh/MeshNode.cs:451`) checks `_preferredGatewayNodeId` first (:453-454) and returns before the policy-candidate loop (:457-459). While a real node is selected, every packet — including rule-matched destinations — goes to it.
  - Kernel routing: `LocalExitRouter.ApplyLocked` (`src/IdNet.Client.Core/Tunnel/LocalExitRouter.cs:58-76`) computes `globalPickActive = preferred != null && preferred != local` and skips per-destination set computation entirely (:76) — no direct bypass route is installed for local-rule IPs, so all traffic enters the tunnel.
  - Documented as intentional in: knowledge-base/features/exit-routing/local-exit-node.md:43 ("A real pick dominates everything"), LocalExitRouter.cs:15 class doc, `Engine.SelectGateway` comment (`src/IdNet.Client.Core/Tunnel/Engine.cs:237`), and knowledge-base/features/exit-routing/exit-node-domain-routing.md:48 (pick order "preferred → policy candidates").
- **Parent plans:** [Per-Domain Exit-Node Routing](../archive/features/exit-node-domain-rules.md) (now archived — its step 2 proposed the resolution order this plan inverts) and [Local Exit Node](../archive/features/local-exit-node.md). Both are implemented; this is a semantics change on top, not a rework of their plumbing.
- **Trigger:** user report — connect → select "secondary node" → add rule `\.ru` → "this device (own internet)" → .ru traffic still exits via secondary node. Verified against code: expected under current design; requirement now says otherwise.

## Scope

**In:**

1. New pick order on desktop when a policy is wired, in `MeshNode.PickExitPeer(destinationIp)`: first **alive** gateway among the destination's matching rules (file order) → session selection (preferred if still advertised) → persisted default / anchored / auto-pick tail (today's candidate loop). Unmapped or no-match destinations behave exactly as today; a `MeshNode` constructed without the new delegate (Android, old binaries) stays byte-identical.
2. Core hook: one more optional delegate on `MeshNode.Options`, `Func<IPAddress?, IReadOnlyList<string>>? RuleGatewaysFor` — matching-rule gateways only (file order, deduped), never containing the default; empty when unmapped or no rule matches. Consulted in `PickExitPeer` before preferred, only when a destination IP is known. The existing `GatewayCandidatesFor` stays untouched for the unmatched tail.
3. Policy: new method on `ExitRoutingPolicy` (`src/IdNet.Client.Core/Tunnel/ExitRoutingPolicy.cs`) returning all matching rules' gateways in file order without appending the default — sibling of the existing `FirstRuleMatch` (:79) / `Candidates` (:64).
4. Engine wiring: build the `RuleGatewaysFor` closure from the shared policy + session `IpDomainMap` next to the existing `candidatesFor` (`src/IdNet.Client.Core/Tunnel/Engine.cs:286`).
5. Kernel routing: in `LocalExitRouter.ApplyLocked`, drop the `globalPickActive` gate around per-IP set computation — local-rule IPs get their direct bypass routes even while a real node is selected (TUN-default base stays installed; mode logic at :60 unchanged, since the effective default still decides TUN-vs-LOCAL). Update the class-doc invariant: kernel state mirrors the new pick order.
6. UI copy: Connection-page hint (`Web/static/index.html:65`) and Routing-page hint (:140) — rules take precedence over the selection; the selection covers traffic no rule matches. No layout/field changes (the read-only default mirror already shows the selection).
7. Tests: invert `LocalExitRouterTests.A_Real_Pick_Suppresses_Per_Destination_Routes_And_Restores_The_Global_Default` (`tests/IdNet.Tests/LocalExitRouterTests.cs:128`) to assert routes persist under a real pick; new policy-method tests in `ExitRoutingTests`; PickExitPeer ordering cases on the two-gateway fixture (rule beats preferred for mapped destination; unmapped follows preferred even with rules present; dead rule gateway falls through to preferred; null delegate = legacy order).
8. Knowledge base after implementation: update knowledge-base/features/exit-routing/exit-node-domain-routing.md pick-path bullet and remove/invert the "A real pick dominates everything" line in knowledge-base/features/exit-routing/local-exit-node.md.

**Out:** Android (no rules surface — Core change must simply be null-safe), protocol/server changes, resolving subnet-vs-rule precedence itself (open [LAN Access Through Exit Node](exit-node-lan-access.md) also hooks destination-aware selection; flagged below), SNI-based routing for DoH-bypassing apps (existing limitation unchanged), per-rule statistics.

## Acceptance Criteria

- [ ] Real gateway N selected + rule `\.ru → local`: observed .ru IPs get direct bypass routes installed live without reconnect while the global tunnel default stays installed; egress IP of a .ru site = this machine's public IP, other sites = N (A/B/A cycle per the troubleshooting verification battery).
- [ ] Real gateway N selected + rule `example\.com → M` with M alive: mapped example.com traffic exits via M; unmatched and unmapped traffic follows N.
- [ ] No rules saved: behavior byte-identical to today in every pick state (regression guard, including `/api/gateways.activeGateway` reporting).
- [ ] Rule gateway offline/unknown → its domains fall through to the selected node, then default/auto — no blackhole, no error spam.
- [ ] Live switch selection auto→N and N→auto with local-rule routes present: direct routes persist correctly in both directions without reconnect; `local-exit-routes.json` consistent after each step.
- [ ] UI copy on Connection + Routing pages reflects rules-over-selection precedence.
- [ ] Knowledge base entries updated (pick-path order, "real pick dominates" bullet removed).
- [ ] Full test suite green (`dotnet test`) including the inverted LocalExitRouter case and new PickExitPeer ordering tests.

## Approach

1. **Policy method** — `ExitRoutingPolicy.MatchingRuleGateways(IReadOnlyCollection<string>? domains)`: same loop as `FirstRuleMatch` but collecting every match's gateway in file order, deduped, no default appended; empty for null/empty domains or zero rules. Pure function over the volatile snapshot — trivially testable alongside existing cases.
2. **Core hook** — `MeshNode.Options` gains `Func<IPAddress?, IReadOnlyList<string>>? RuleGatewaysFor = null`. In `PickExitPeer(destinationIp)`, before the preferred check: when both delegate and destination IP are present, iterate its result and return the first id that passes `TryGetAdvertisedGateway` (a `"local"` sentinel never advertises → skipped naturally). Everything below stays as today. Null delegate ⇒ legacy order untouched — this is what keeps Android and no-rules machines byte-identical.
3. **Engine wiring** — next to `candidatesFor` at Engine.cs:286, build `ruleGatewaysFor = ip => ip is null ? [] : exitPolicy.MatchingRuleGateways(domains.DomainsFor(ip))`; pass via Options. No change to how the policy object or map are owned/hot-reloaded (shared snapshot swap already covers it).
4. **Router** — in `ApplyLocked`, remove the `!globalPickActive &&` condition at :76 so wantDirect/wantTunnel compute whenever a map exists; keep mode selection (:59-72) as-is. The existing delta machinery then handles live pick switches for free (auto→N keeps .ru bypass routes instead of tearing them down). Rewrite the class-doc paragraph that states "A REAL preferred gateway dominates everything".
5. **UI copy** — index.html:65 → e.g. "Select which exit-node to route traffic through — or this device itself; per-domain rules take precedence, unmatched traffic follows this pick"; index.html:140 hint gains one sentence stating rules apply even while a node is selected on the Connection page.
6. **Tests** — as scoped above; the two-gateway integration case asserts at the gateways' TUN sides in the style of the existing domain-rules acceptance tests (rule-mapped destination reaches M, not N).

## Risks & Open Questions

- **Precedence collision with [LAN Access Through Exit Node](exit-node-lan-access.md) (open).** Its step 4 inserts longest-prefix advertised-subnet matching before generic `PickExitPeer` in `OnTunPacketAsync`; this plan reorders inside it. A destination can match both an advertised LAN prefix and a domain rule — the order must be agreed when that plan lands (proposal: rules first, as explicit user intent; subnets are directory-derived).
- **Behavioral surprise.** Users who explicitly picked a node may not expect some domains to bypass it. Mitigation: UI copy + knowledge base; consider one log line at connect/apply when a selection is active and local-rule routes get installed ("selection covers unmatched traffic only").
- **Stray mapped-local packets reaching MeshNode** (route-install race, transient kernel failure): they degrade via the selected node since `MeshNode` cannot egress directly — acceptable documented degradation, same stance as the route-install-race artifact in [Local Exit Node](../archive/features/local-exit-node.md). Alternative: drop with a diag line; decide at implementation.
- **Android/Core null-safety.** The new Options member must default to null and be ignored when absent; verify no behavior change for `MeshNode`s built without it (Android path, unit fixtures).
