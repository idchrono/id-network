// The per-domain exit-node rule editor (plan exit-node-rule-groups): the section head with its actions and the rules table with its
// group header rows. Plan traffic-rules-switches: the readonly unmatched-traffic mirror (#exit-default) moved out of this section to the
// top of the sub-tab (TrafficRulesPanel's UnmatchedTargetLine) — it is the fallback of App rules too; the target still feeds the test
// field's dry-run check here. Plan full-tunnel-app-domain-rules: the controls act in Full tunnel (the Connection
// page's Routing mode) and are disabled with a dim hint in Mesh only (or on a host without per-destination routing); the old master
// switch (ExitRulesEnabled) stays retired — the mode replaced it. Plan traffic-rules-switches brought an on/off back under a NEW key, as a
// DRAFT like everything else here: the head's #domain-rules-enabled ("on", applies live once saved; disabled while inert) switches the
// whole section, and every group header row has its own switch (GroupHeaderRow). Off keeps the groups and rules stored, visible and
// editable — #domain-rules-off says so, an off group's member rows are dimmed (tr.off) — but none of them matches once saved (the
// dry-run check skips off groups and, with the section off, the test result says "domain rules are off — not applied").
// Plan traffic-rules-app-groups: this is the "Domain rules" section of the Traffic rules sub-tab,
// under App rules (the app groups) — save / discard moved to that sub-tab's ONE bar (TrafficRulesPanel), which covers app groups, domain
// groups and rules together (isTrafficDirty); the nav dot + beforeunload guard live in UnsavedDot. The DNS-observation panel and the capture section
// are other sub-tabs (RoutingPage), so a 1 Hz stats frame or a capture poll never re-renders this table.
// Group blocks are FOLDED by default: member rows appear only while their header's chevron says open, and that state is
// local React (nothing persisted) keyed on group NAME because uids are re-minted on every refetch/discard — a save or a
// discard must not silently fold the table. Rules can no longer be ungrouped: "+ add rule" opens AddRuleModal (existing
// group + pattern), and legacy file-borne rows without a resolvable group simply don't render here — they leave on every
// save via wireExitNodes' drop too, so what you see IS the match priority. ↑/↓ reorder within a block (rules) or by whole
// blocks (groups); a debounced dry-run check (useRoutingCheck) outlines rows whose pattern the server rejects and answers
// the "test domain" field.
import { useMemo, useState, type ReactNode } from "react";
import ApplyBadge from "../../components/ApplyBadge";
import { gatewayOptions } from "../../components/GatewayOptions";
import { ChevronDownIcon, ChevronUpIcon, TrashIcon } from "../../components/icons";
import TableWrap from "../../components/TableWrap";
import { useClient } from "../../client";
import { useRoutingCheck } from "../../hooks/useRoutingCheck";
import { shallowEqual, useStore } from "../../store";
import type { ExitGroup } from "../../types";
import { SECTION_OFF_NOTE, checkResultLine, gatewayLabel, groupRefResolves, unmatchedTarget } from "../../utils";
import { routingInertHint } from "../connection/meshOnly";
import AddRuleModal from "./AddRuleModal";
import GroupHeaderRow from "./GroupHeaderRow";
import NewGroupModal from "./NewGroupModal";

export default function ExitRulesEditor() {
  const { d, getState } = useClient();
  const s = useStore(
    (x) => ({
      gateways: x.st.gateways,
      target: unmatchedTarget(x.exitDefault), // the unmatched-traffic target picked on the Connection page ("" = auto, "local", a node id) — the dry-run check's default
      routeMode: x.routeMode,
      platform: x.st.platform,
      exitDefault: x.exitDefault,
      exitGroups: x.exitGroups,
      exitRules: x.exitRules,
      domainOn: x.domainRulesEnabled, // plan traffic-rules-switches: the section switch (draft)
    }),
    shallowEqual,
  );
  const [showNewGroup, setShowNewGroup] = useState(false);
  const [showAddRule, setShowAddRule] = useState(false);
  // Which group blocks are unfolded (see the file header for why NAME-keyed): default empty = everything folded. A reload
  // or leaving the page unmounts this component and starts all-collapsed again — deliberately nothing is persisted.
  const [expanded, setExpanded] = useState<Set<string>>(new Set());
  const toggleGroup = (name: string) => {
    setExpanded((prev) => {
      const next = new Set(prev);
      if (next.has(name)) next.delete(name);
      else next.add(name);
      return next;
    });
  };
  const [testDomain, setTestDomain] = useState("");

  // Plan full-tunnel-app-domain-rules (generalizing plan mesh-only-mode): in Mesh only everything exit-routing/DNS-observation is
  // inert — the engine ignores the rules and the observation wish. The controls disable (with the dim hint below) but NO stored
  // value is dropped: picking Full tunnel again restores exactly what was configured.
  const inertHint = routingInertHint(s.routeMode, s.platform);
  const inert = inertHint !== null;

  const gateways = s.gateways;
  const gwOpts = useMemo(() => gatewayOptions(gateways, s.exitRules, s.exitDefault), [gateways, s.exitRules, s.exitDefault]);
  const defaultId = s.target;
  const check = useRoutingCheck(s.exitRules, s.exitGroups, defaultId, testDomain, s.domainOn);
  const errors = check.errors;

  // One walk over the canonical order (group blocks in file order): each header row is immediately followed by its members'
  // rows — so what you see top-to-bottom IS the match priority a save writes back. i indexes s.exitRules; header rows are
  // not rules and never advance it. Rows key on the rule's client uid, so deleting a middle row leaves the other rows' DOM
  // (focus, caret) where it was. Members of a FOLDED group are skipped entirely — their block renders as its header alone.
  const { exitRules, exitGroups } = s;
  const ruleRows = useMemo(() => {
    const rows: ReactNode[] = [];
    let i = 0;
    // first/last: the row's place inside its OWN block — ↑/↓ never cross a block edge (the reducer no-ops there too)
    const ruleRow = (idx: number, g: ExitGroup, first: boolean, last: boolean): ReactNode => {
      const r = exitRules[idx];
      const err = errors[r.uid];
      return (
        // a member of a switched-off group is dimmed with its header (plan traffic-rules-switches) — kept, editable, not applied
        <tr key={r.uid} role="row" className={g.enabled === false ? "off" : undefined}>
          <td role="cell" data-label="pattern (regex, case-insensitive)">
            <input
              className={"er-pattern mono" + (err ? " input-error" : "")}
              aria-label="rule pattern (regex)"
              aria-invalid={err ? true : undefined}
              title={err}
              value={r.pattern}
              placeholder="example\.ru|mail\."
              spellCheck="false"
              disabled={inert}
              onChange={(e) => d({ type: "update-exit-rule", uid: r.uid, patch: { pattern: e.target.value } })}
            />
            {err && <div className="er-error">{err}</div>}
          </td>
          {/* a member's gateway is its group's pick — the row's own field is stale by design (wireExitNodes re-derives it), so this cell only mirrors */}
          <td role="cell" data-label="gateway" className="dim er-gw-mirror">via {gatewayLabel(g.gateway, gateways)}</td>
          <td role="cell" data-label="" className="row-actions">
            {/* row icons (plan dashboard-redesign item 8): ↑/↓/delete became chevrons + trash — the aria-labels are unchanged, they ARE the accessible names */}
            <button className="ghost" aria-label="move rule up" title="move rule up" disabled={inert || first} onClick={() => d({ type: "move-exit-rule", uid: r.uid, dir: -1 })}>
              <ChevronUpIcon />
              <span className="btn-label">move rule up</span>
            </button>
            <button className="ghost" aria-label="move rule down" title="move rule down" disabled={inert || last} onClick={() => d({ type: "move-exit-rule", uid: r.uid, dir: 1 })}>
              <ChevronDownIcon />
              <span className="btn-label">move rule down</span>
            </button>
            <button className="danger" aria-label="delete" title="delete this rule" disabled={inert} onClick={() => d({ type: "delete-exit-rule", uid: r.uid })}>
              <TrashIcon />
              <span className="btn-label">delete</span>
            </button>
          </td>
        </tr>
      );
    };
    exitGroups.forEach((g, gi) => {
      rows.push(
        <GroupHeaderRow key={g.uid} g={g} gwOpts={gwOpts} first={gi === 0} last={gi === exitGroups.length - 1} collapsed={!expanded.has(g.name)} onToggle={() => toggleGroup(g.name)} />,
      );
      const start = i;
      while (i < exitRules.length && String(exitRules[i].group || "").toLowerCase() === g.name.toLowerCase()) i++;
      if (!expanded.has(g.name)) return; // folded: the block is its header alone — members stay in order for when it unfolds
      for (let k = start; k < i; k++) rows.push(ruleRow(k, g, k === start, k === i - 1)); // this block's members, contiguous by construction
    });
    // no ungrouped tail any more: rules whose group ref doesn't resolve to a header are legacy file lines — hidden here and dropped from every save/check body (wireExitNodes)
    return rows;
  }, [d, errors, exitRules, exitGroups, expanded, gateways, gwOpts, inert]);

  const test = check.test;

  return (
    <>
      {/* a section head inside the Traffic rules sub-tab (the .net-head pattern, .sub = mid-card spacing) — its save / discard live on the sub-tab's bar */}
      <div className="net-head sub">
        <h3>Domain rules</h3>
        {/* plan traffic-rules-switches: the section switch — a draft saved by the bar; applies to the live session once saved */}
        <label className="toggle-line section-switch">
          <input
            type="checkbox"
            id="domain-rules-enabled"
            checked={s.domainOn}
            disabled={inert}
            onChange={(e) => d({ type: "set-domain-rules-enabled", on: e.target.checked })}
          />{" "}
          on <ApplyBadge kind="live" />
        </label>
        <span className="dim">
          Per-domain exit-node routing — regex rules (first matching rule wins); unmatched traffic goes to the target picked
          on the Connection page
        </span>
        <span className="spacer"></span>
        <button id="new-group" className="ghost" disabled={inert} onClick={() => setShowNewGroup(true)}>
          + new group
        </button>
        {/* rules can only be born inside an existing group now — with none yet there is nowhere to put one, so the button waits for a group */}
        <button id="add-rule" className="ghost" disabled={inert || exitGroups.length === 0} title={!exitGroups.length ? "create a group first" : undefined} onClick={() => setShowAddRule(true)}>
          + add rule
        </button>
      </div>

      {inert && (
        <p id="exit-rules-inert" className="dim hint">
          {inertHint}
        </p>
      )}
      {!s.domainOn && (
        <p id="domain-rules-off" className="dim hint">
          {SECTION_OFF_NOTE}
        </p>
      )}

      <TableWrap>
        <table id="exit-rules" className="rt" role="table">
          <thead role="rowgroup">
            <tr role="row">
              <th role="columnheader" className="er-pattern-col">pattern (regex, case-insensitive)</th>
              <th role="columnheader">gateway</th>
              <th role="columnheader"></th>
            </tr>
          </thead>
          <tbody role="rowgroup">{ruleRows}</tbody>
        </table>
      </TableWrap>
      {/* "zero VISIBLE rules": legacy ungrouped rows don't render at all, so they can't count as content either — a file of only those lines shows the hint under an otherwise empty table */}
      {!exitRules.some((r) => groupRefResolves(r.group, exitGroups)) && (
        <p id="exit-rules-empty" className="dim">
          no rules — all traffic goes to the unmatched-traffic target.
        </p>
      )}

      <div className="er-test">
        <input
          id="exit-test-domain"
          className="mono"
          aria-label="test domain"
          placeholder="test a domain, e.g. www.youtube.com"
          spellCheck="false"
          value={testDomain}
          onChange={(e) => setTestDomain(e.target.value)}
        />
        {test && testDomain.trim() && (
          <span id="exit-test-result" className="mono">
            {checkResultLine(test.match, test.rules, test.def, gateways)}
            {test.rulesOff && " (domain rules are off — not applied)"}
          </span>
        )}
        {test && testDomain.trim() && test.match.candidates.length > 0 && (
          <span id="exit-test-candidates" className="dim mono">
            candidates: {test.match.candidates.map((c) => gatewayLabel(c, gateways)).join(", ")}
          </span>
        )}
      </div>

      {showNewGroup && <NewGroupModal onClose={() => setShowNewGroup(false)} />}
      {/* onAdded: the modal already dispatched add-rule-in-group — unfold that block (by NAME, see `expanded`) so the fresh row is visible */}
      {showAddRule && (
        <AddRuleModal
          onClose={() => setShowAddRule(false)}
          onAdded={(uid) => {
            const g = getState().exitGroups.find((x) => x.uid === uid);
            if (g) setExpanded((prev) => new Set(prev).add(g.name));
            setShowAddRule(false);
          }}
        />
      )}
    </>
  );
}
