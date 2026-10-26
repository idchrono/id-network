// The per-domain exit-node rule editor (plan exit-node-rule-groups): the header actions, the master switch, the readonly
// default mirror and the rules table with its group header rows. Renders the top of the "Exit nodes" card only — the
// DNS-observation panel and the capture section are siblings in the same card (RoutingPage), so a 1 Hz stats frame or a
// capture poll never re-renders this table. While the working set differs from the last save (isExitDirty) the save
// button is highlighted and "discard" restores the saved snapshot — the nav dot + beforeunload guard live in UnsavedDot.
// Group blocks are FOLDED by default: member rows appear only while their header's chevron says open, and that state is
// local React (nothing persisted) keyed on group NAME because uids are re-minted on every refetch/discard — a save or a
// discard must not silently fold the table. Rules can no longer be ungrouped: "+ add rule" opens AddRuleModal (existing
// group + pattern), and legacy file-borne rows without a resolvable group simply don't render here — they leave on every
// save via wireExitNodes' drop too, so what you see IS the match priority. ↑/↓ reorder within a block (rules) or by whole
// blocks (groups); a debounced dry-run check (useRoutingCheck) outlines rows whose pattern the server rejects and answers
// the "test domain" field.
import { useMemo, useState, type ReactNode } from "react";
import ApplyBadge from "../../components/ApplyBadge";
import { useConfirm } from "../../components/Confirm";
import { gatewayOptions } from "../../components/GatewayOptions";
import { ChevronDownIcon, ChevronUpIcon, TrashIcon } from "../../components/icons";
import TableWrap from "../../components/TableWrap";
import { useClient } from "../../client";
import { useOptimisticRoutingFlag } from "../../hooks/useOptimisticRoutingFlag";
import { useRoutingCheck } from "../../hooks/useRoutingCheck";
import { shallowEqual, useStore } from "../../store";
import type { ExitGroup } from "../../types";
import { LOCAL_EXIT, checkResultLine, gatewayLabel, groupRefResolves, isExitDirty } from "../../utils";
import AddRuleModal from "./AddRuleModal";
import GroupHeaderRow from "./GroupHeaderRow";
import NewGroupModal from "./NewGroupModal";

export default function ExitRulesEditor() {
  const { d, getState, saveExitNodes } = useClient();
  const ask = useConfirm();
  const s = useStore(
    (x) => ({
      gateways: x.st.gateways,
      activeGateway: x.st.activeGateway,
      fullTunnel: x.fullTunnel,
      exitEnabled: x.exitEnabled,
      exitDefault: x.exitDefault,
      exitGroups: x.exitGroups,
      exitRules: x.exitRules,
      dirty: isExitDirty(x),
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

  // Plan mesh-only-mode: while the Connection page's "Full tunnel" box is off, everything exit-routing/DNS-observation
  // is inert — the engine ignores the default, the rules and the observation wish. The controls disable (with the dim
  // hint below) but NO stored value is dropped: flipping the box back on restores exactly what was configured.
  const meshOnly = !s.fullTunnel;

  // The master switch applies immediately on its own (one click flips the feature live — rules are kept but ignored when off).
  const toggleExitEnabled = useOptimisticRoutingFlag("exitEnabled", "exitRulesEnabled", (on) =>
    on ? "per-domain exit routing enabled" : "per-domain exit routing disabled — rules are kept but ignored",
  );

  const gateways = s.gateways;
  const gwOpts = useMemo(() => gatewayOptions(gateways, s.exitRules, s.exitDefault), [gateways, s.exitRules, s.exitDefault]);
  const defaultId = s.activeGateway || s.exitDefault;
  const check = useRoutingCheck(s.exitRules, s.exitGroups, defaultId, testDomain);
  const errors = check.errors;

  // One walk over the canonical order (group blocks in file order): each header row is immediately followed by its members'
  // rows — so what you see top-to-bottom IS the match priority a save writes back. i indexes s.exitRules; header rows are
  // not rules and never advance it. Rows key on the rule's client uid, so deleting a middle row leaves the other rows' DOM
  // (focus, caret) where it was. Members of a FOLDED group are skipped entirely — their block renders as its header alone.
  const discard = async () => {
    const ok = await ask({
      title: "Discard unsaved changes?",
      message: "The exit rules and groups go back to the last saved state; nothing else on this page changes.",
      confirmLabel: "discard",
      danger: true,
    });
    if (ok) d({ type: "discard-exit-edits" });
  };

  const { exitRules, exitGroups } = s;
  const ruleRows = useMemo(() => {
    const rows: ReactNode[] = [];
    let i = 0;
    // first/last: the row's place inside its OWN block — ↑/↓ never cross a block edge (the reducer no-ops there too)
    const ruleRow = (idx: number, g: ExitGroup, first: boolean, last: boolean): ReactNode => {
      const r = exitRules[idx];
      const err = errors[r.uid];
      return (
        <tr key={r.uid} role="row">
          <td role="cell" data-label="pattern (regex, case-insensitive)">
            <input
              className={"er-pattern mono" + (err ? " input-error" : "")}
              aria-label="rule pattern (regex)"
              aria-invalid={err ? true : undefined}
              title={err}
              value={r.pattern}
              placeholder="example\.ru|mail\."
              spellCheck="false"
              disabled={meshOnly}
              onChange={(e) => d({ type: "update-exit-rule", uid: r.uid, patch: { pattern: e.target.value } })}
            />
            {err && <div className="er-error">{err}</div>}
          </td>
          {/* a member's gateway is its group's pick — the row's own field is stale by design (wireExitNodes re-derives it), so this cell only mirrors */}
          <td role="cell" data-label="gateway" className="dim er-gw-mirror">via {gatewayLabel(g.gateway, gateways)}</td>
          <td role="cell" data-label="" className="row-actions">
            {/* row icons (plan dashboard-redesign item 8): ↑/↓/delete became chevrons + trash — the aria-labels are unchanged, they ARE the accessible names */}
            <button className="ghost" aria-label="move rule up" title="move rule up" disabled={meshOnly || first} onClick={() => d({ type: "move-exit-rule", uid: r.uid, dir: -1 })}>
              <ChevronUpIcon />
              <span className="btn-label">move rule up</span>
            </button>
            <button className="ghost" aria-label="move rule down" title="move rule down" disabled={meshOnly || last} onClick={() => d({ type: "move-exit-rule", uid: r.uid, dir: 1 })}>
              <ChevronDownIcon />
              <span className="btn-label">move rule down</span>
            </button>
            <button className="danger" aria-label="delete" title="delete this rule" disabled={meshOnly} onClick={() => d({ type: "delete-exit-rule", uid: r.uid })}>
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
  }, [d, errors, exitRules, exitGroups, expanded, gateways, gwOpts, meshOnly]);

  const test = check.test;

  return (
    <>
      {/* card-head unification: the .net-head pattern — title left, actions right via .spacer */}
      <div className="net-head">
        <h2>
          Exit nodes <ApplyBadge kind="on-save" />
        </h2>
        <span className="dim">
          Per-domain exit-node routing — regex rules + default (first matching rule wins; rules apply even while a node
          is selected on the Connection page)
        </span>
        <span className="spacer"></span>
        <button id="new-group" className="ghost" disabled={meshOnly} onClick={() => setShowNewGroup(true)}>
          + new group
        </button>
        {/* rules can only be born inside an existing group now — with none yet there is nowhere to put one, so the button waits for a group */}
        <button id="add-rule" className="ghost" disabled={meshOnly || exitGroups.length === 0} title={!exitGroups.length ? "create a group first" : undefined} onClick={() => setShowAddRule(true)}>
          + add rule
        </button>
        {s.dirty && (
          <button id="discard-exit-edits" className="ghost" onClick={() => void discard()}>
            discard
          </button>
        )}
        <button
          id="save-exit-nodes"
          className={"primary" + (s.dirty ? " dirty" : "")}
          title={s.dirty ? "unsaved changes" : undefined}
          disabled={meshOnly}
          onClick={() => void saveExitNodes()}
        >
          save
        </button>
      </div>

      {meshOnly && (
        <p className="dim hint">
          mesh only — per-domain exit routing, groups and DNS observation are ignored while “Full tunnel” is off (the
          Connection page); rules are kept, not applied
        </p>
      )}

      <label className="toggle-line">
        <input
          type="checkbox"
          id="exit-enabled"
          checked={s.exitEnabled}
          disabled={meshOnly}
          onChange={(e) => void toggleExitEnabled(e.target.checked)}
        />{" "}
        per-domain exit routing{" "}
        <span className="dim">(off = rules are kept but ignored, no DNS observation — applies immediately)</span>{" "}
        <ApplyBadge kind="live" />
      </label>

      <label htmlFor="exit-default" className="dim">
        default exit-node <span>(follows your pick on the Connection page — stored here when you save)</span>
      </label>
      <input
        id="exit-default"
        readOnly
        placeholder="(auto-pick)"
        spellCheck="false"
        value={defaultId ? gatewayLabel(defaultId, gateways) : ""}
        title={
          !defaultId
            ? "no exit-node selected on the Connection page — unmatched traffic auto-picks"
            : defaultId === LOCAL_EXIT
              ? "this device's own internet (local exit node)"
              : `node ${defaultId}`
        }
      />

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
          no rules — all traffic uses the default.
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
