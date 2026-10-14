---
type: feature
status: draft
created: 2026-10-14
---

# Access rules: "All nodes" wildcard rule

## Summary

On the desktop client's Firewall tab, the *Access rules* modal currently forces a concrete peer node id for every
rule. Add an **"all nodes"** option so one rule can cover every mesh peer — enabling default-deny postures ("block all
peers, allow exceptions") and blanket per-port policies without re-adding rules as devices join. A specific-node rule
always outranks the wildcard; this is a sender-side defense-in-depth layer only, exactly like today's rules.

## Context

Chosen in find-a-way (2026-10-14): sentinel `"*"` stored in the existing `NodeId` field of `PeerAccessRule`. Node ids
are public-key hex (`[0-9a-f]`), so `"*"` can never collide with a real id. Enforcement lives in
`src/IdNet.Core/Mesh/AccessControl.cs` → `PeerAccessPolicy.Evaluate`, called from the TUN hot path at
`MeshNode.OnTunPacketAsync` (only for `directPeerHit`; exit routing is never rule-checked). Rule storage/hot-reload:
`src/IdNet.Client.Core/Storage/AccessRuleStore.cs` (`~/.config/idnet/access-rules.json`, shared with the CLI); web API:
`src/IdNet.Client.Core/Web/PeersEndpoints.cs`. UI: `Web/ui/src/pages/FirewallPage.tsx`, helpers in
`Web/ui/src/utils.ts` + `App.tsx togglePeerAccess`. Semantics doc: `knowledge-base/guides/mesh-access.md`.

Decisions settled with the user:
- **Precedence:** a specific-node rule always beats an all-nodes rule, regardless of action; within one node scope the
  current port logic stays (range hit > wildcard; Block wins ties → deny on ambiguity). No applicable rule = allowed.
- **Platforms:** desktop web UI + CLI only. The core matcher change applies to Android automatically (it shares
  `PeerAccessPolicy`), but no Android UI for creating all-nodes rules is added.
- **Toggle honesty:** the per-peer block/unblock toggle shows the *effective* state — a peer with no own rule under an
  active "all nodes = block" appears blocked, and its toggle creates an allow exception.

## Scope

Included: core matcher wildcard scope; web UI modal + table + effective-toggle logic; CLI usage text/docs; tests for
matcher precedence and API round-trip; knowledge-base update.

Excluded: Android creation UI for all-nodes rules; server-enforced ACLs (still future work); groups/subnets as rule
targets; migration tooling (none needed).

## Acceptance Criteria

- [ ] `PeerAccessPolicy.Evaluate`: with only a `"*"` block wildcard, traffic to any peer is blocked; an exact-node allow
      wildcard re-permits that one peer for all ports/protocols.
- [ ] Precedence: "block *" + "allow node X port 22" → allowed to `X:22`, blocked to `X:80` and to ICMP/ping at X; a
      non-matching exact rule (port miss) does not suppress the `"*"` fallback.
- [ ] With no `"*"` rules present, behavior is bit-for-bit what it was before this change (existing tests pass unmodified).
- [ ] Web UI modal has an "all nodes" checkbox that disables the node-id input and creates a rule shown in the table as
      **ALL NODES** instead of hex; delete works by rule id.
- [ ] With "block all nodes", every peer row's toggle reads `unblock`; clicking it POSTs an allow wildcard for that
      peer, after which traffic is permitted (effective state reflected).
- [ ] CLI: `access-rules add "*" block` and `remove <ruleId>` work; usage text documents `"*"`; `list` prints the rule.
- [ ] API accepts `{ "nodeId": "*", ... }`; empty/missing nodeId still rejected (`Access_Rule_Requires_A_Node_Id`).
- [ ] Old client builds reading a file containing `"*"` ignore it silently (matcher compares against literal hex ids) —
      verified by reasoning/unit test, no crash.
- [ ] `knowledge-base/guides/mesh-access.md` documents the wildcard and precedence; UI hint text mentions all-nodes rules.

## Approach

1. **Core matcher** — `src/IdNet.Core/Mesh/AccessControl.cs`, `PeerAccessPolicy.Evaluate`: add a node-scope priority
   level above port specificity. A rule applies when its `NodeId` equals the peer (case-insensitive, as today) *or* is
   `"*"`. Track `(scopeSpecificity, portSpecificity)` lexicographically — exact-node candidates always beat `"*"`
   candidates; within equal tuples Block still wins ties. Define a shared constant for the sentinel (e.g.
   `public const string AllNodes = "*"` on `PeerAccessRule`) so UI/CLI/store reference one symbol where convenient.

   ```mermaid
   flowchart TB
       P[пакет peer:port] --> R{применимые правила<br/>с точным nodeId?}
       R -- да --> S[port-specificity:<br/>range > wildcard,<br/>Block бьёт на равных]
       R -- нет --> W{применимо правило ALL NODES "*"?}:::changed
       W -- да --> WS[port-specificity внутри "*" ]:::changed
       W -- нет --> A[allow]
   ```

2. **Store** — `src/IdNet.Client.Core/Storage/AccessRuleStore.cs`: no logic change needed (`Add` already accepts any
   non-empty trimmed nodeId; duplicate detection and atomic persist work for `"*"` as-is). Add a doc-comment noting the
   sentinel, and that CLI/UI `remove "*"` removes *all* all-nodes rules (UI deletes by rule id anyway).

3. **Web API** — `src/IdNet.Client.Core/Web/PeersEndpoints.cs`: no validation change (`"*"` passes the non-empty check);
   extend the comment on POST to mention the wildcard sentinel.

4. **CLI** — `src/IdNet.Client.Core/Cli/AccessRulesCommand.cs`: update usage strings and examples for
   `add "*" allow|block`; output already prints `rule.NodeId` verbatim, so `"*"` shows up in `list`.

5. **UI types/helpers** — `Web/ui/src/utils.ts peerDefaultAction(rules, nodeId)`: mirror the new matcher with
   `dstPort = null` (portless traffic never matches range rules): consider exact-node wildcards first; if none apply, a
   `"*"` wildcard decides. Export an `ALL_NODES = "*"` constant and a small label helper (`"all nodes"` display).

6. **UI toggle** — `Web/ui/src/App.tsx togglePeerAccess`: when the effective state comes only from a `"*"` rule (peer has
   no own wildcard rules), flipping to allow must POST `{ nodeId, action: "allow" }` for that peer instead of silently
   doing nothing; flipping such a peer *to block* is already blocked → never happens. Keep existing single-wildcard PUT
   flip otherwise.

7. **UI page** — `Web/ui/src/pages/FirewallPage.tsx`: modal gets an "all nodes" checkbox that disables the node-id input
   and sends `"*"`. Table row for a wildcard rule renders an ALL NODES badge instead of name/hex (in both the cell and
   any title text). Update the section hint ("Per-peer allow/block … default: allow all") to mention all-nodes rules.

8. **Tests** — `tests/IdNet.Tests/MeshAccessControlTests.cs`: wildcard precedence cases (block-* + exact-allow wins;
   port-miss on exact rule falls through to *; range vs wildcard inside `"*"` scope; case-insensitivity untouched).
   `tests/IdNet.Tests/DesktopWebApiTests.cs`: round-trip POST `{ nodeId: "*" }` → listed, policy follows, delete by id.

9. **Docs** — update `knowledge-base/guides/mesh-access.md` (matching rules section + CLI examples) via the
   knowledge-base skill conventions; rebuild UI assets with the project's existing build script (`scripts/ui-build.sh`).

## Alternatives Considered

- **Explicit field on the record** (nullable `NodeId` / `bool AllNodes`) — same UX and matcher, but touches the JSON
  contract, API body, store validation and CLI flag for no behavioral gain; rejected in favor of the sentinel until
  rule targets need to grow beyond "one node vs all".
- **UI-only expansion into one rule per known peer** — zero core change, but new/offline/unknown nodes are never
  covered: defeats the goal ("instead of specifying a concrete node"). Rejected outright.

## Risks & Open Questions

- `Evaluate` runs on every outgoing TUN packet; keep the added scope comparison allocation-free (single pass over the
  snapshot — no LINQ in the loop). Low risk, hot path is already O(rules) per packet.
- A user hand-editing JSON could write `"*"` with surrounding whitespace inconsistently (`Add` trims on creation only);
  matcher should compare trimmed or exact `"*"`. Decide during implementation: trim-tolerant match recommended.
- `remove "*"` (CLI/API by-nodeId form) deletes every all-nodes rule at once — accepted, document it; no open question.
