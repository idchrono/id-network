// The per-domain exit-node rule editor (plan exit-node-rule-groups, static sections since plan static-exit-node-groups): the
// section head with its switch and the rules table with one STATIC header row per exit node. The groups are gone: the section list is
// derived (domainSectionIds — the advertised gateways in advertisement order, then "this device", then any gateway stored rules or the
// off-list still name, dimmed), every rule row lives in the block of the gateway it names, and "+ add rule" on a header writes a row
// with that gateway. Section order and the rows within it ARE the match priority a save writes back. A gateway's own switch (its header
// checkbox, domainSectionIds order) moves the gateway between domainOff / the on set — its rules stay stored, visible and editable, just
// never matched once saved (its rows dim, tr.off). Sections fold by default; the fold state is local React keyed on the GATEWAY ID —
// stable across refetches, so a save or a discard never silently folds the table. Plan traffic-rules-switches: the readonly
// unmatched-traffic mirror (#exit-default) lives at the top of the sub-tab (TrafficRulesPanel) — it is the fallback of App rules too;
// the target still feeds the test field's dry-run check here; #domain-rules-enabled switches the WHOLE section.
// Plan full-tunnel-app-domain-rules: the controls act in Full tunnel (the Connection page's Routing mode) and are disabled in Mesh only
// or on a host without per-destination routing (plan #74: the reason is the page-level #routing-inert banner, no per-section copy).
// This is the "Domain rules" section of the Traffic rules sub-tab, under App rules — save / discard live on that sub-tab's ONE bar
// (TrafficRulesPanel), which covers app assignments, rules and both off-lists together (isTrafficDirty); the nav dot + beforeunload
// guard live in UnsavedDot. A debounced dry-run check (useRoutingCheck) outlines rows whose pattern the server rejects and answers
// the "test domain" field — off-section rules ride along for validation but the server never matches them.
import { useMemo, useState, type ReactNode } from "react";
import { ApplyBadge, ChevronDownIcon, ChevronUpIcon, EmptyState, GridToolbar, IconButton, Input, Panel, SectionHead, SettingLine, Table, TableWrap, Td, Th, TrashIcon, Tr } from "@idnet/ui";
import { useClient } from "../../client";
import { useRoutingCheck } from "../../hooks/useRoutingCheck";
import { shallowEqual, useStore } from "../../store";
import { LOCAL_EXIT, SECTION_OFF_NOTE, checkResultLine, domainSectionIds, gatewayLabel, unmatchedTarget } from "../../utils";
import { routingInertHint } from "../connection/meshOnly";
import SectionHeaderRow from "./SectionHeaderRow";

export default function ExitRulesEditor() {
  const { d } = useClient();
  const s = useStore(
    (x) => ({
      gateways: x.st.gateways,
      target: unmatchedTarget(x.exitDefault), // the unmatched-traffic target picked on the Connection page ("" = auto, "local", a node id) — the dry-run check's default
      routeMode: x.routeMode,
      platform: x.st.platform,
      exitRules: x.exitRules,
      domainOff: x.domainOff, // plan static-exit-node-groups: the draft's off-listed gateways (per-section switches)
      domainOn: x.domainRulesEnabled, // plan traffic-rules-switches: the section switch (draft)
    }),
    shallowEqual,
  );
  // Which section blocks are unfolded — keyed on the GATEWAY ID (see the file header for why it survives refetches): default empty =
  // everything folded. A reload or leaving the page unmounts this component and starts all-collapsed again; nothing is persisted.
  const [expanded, setExpanded] = useState<Set<string>>(new Set());
  const toggleSection = (id: string) => {
    setExpanded((prev) => {
      const next = new Set(prev);
      if (next.has(id)) next.delete(id);
      else next.add(id);
      return next;
    });
  };
  const [testDomain, setTestDomain] = useState("");

  // Plan full-tunnel-app-domain-rules (generalizing plan mesh-only-mode): in Mesh only everything exit-routing/DNS-observation is
  // inert — the engine ignores the rules and the observation wish. The controls disable (plan #74: the why is the page-level
  // #routing-inert banner) but NO stored value is dropped: picking Full tunnel again restores exactly what was configured.
  const inert = routingInertHint(s.routeMode, s.platform) !== null;

  const gateways = s.gateways;
  const defaultId = s.target;
  const check = useRoutingCheck(s.exitRules, s.domainOff, defaultId, testDomain, s.domainOn);
  const errors = check.errors;

  // One walk over the static sections (domainSectionIds order): each header row is immediately followed by its members' rows —
  // so what you see top-to-bottom IS the match priority a save writes back. The rows arrive in that canonical layout already
  // (reducer + load-time canonicalize); filter keeps the editor honest even mid-hand-edit. Rows key on the rule's client uid.
  // Members of a FOLDED section are skipped entirely — its block renders as its header alone.
  const { exitRules, domainOff } = s;
  const offSet = useMemo(() => new Set(domainOff), [domainOff]);
  const ruleRows = useMemo(() => {
    const sections = domainSectionIds(gateways, exitRules, domainOff);
    const advertised = new Set((gateways || []).map((g) => g.nodeId));
    const rows: ReactNode[] = [];
    for (const id of sections) {
      const members = exitRules.filter((r) => r.gateway === id); // contiguous by construction — the canonical layout keeps one block per section
      const off = offSet.has(id);
      const label = gatewayLabel(id, gateways);
      const collapsed = !expanded.has(id);
      rows.push(
        <SectionHeaderRow
          key={id}
          gateway={id}
          label={label}
          colSpan={3}
          memberNoun="rules"
          memberCount={members.length}
          off={off}
          offline={id !== LOCAL_EXIT && !advertised.has(id)} // stored rules of a node offline right now — kept, dimmed, switchable back on
          inert={inert}
          collapsed={collapsed}
          onToggle={() => toggleSection(id)}
          onSwitch={(on) => d({ type: "set-domain-off", gateway: id, on })}
          onAdd={() => {
            d({ type: "add-rule", gateway: id, pattern: "" }); // the row inherits this section's gateway…
            setExpanded((prev) => (prev.has(id) ? prev : new Set(prev).add(id))); // …and lands visible — unfold the block in the same click
          }}
          addId={`add-rule-${id}`}
          addLabel="+ add rule"
        />,
      );
      if (collapsed) continue; // folded: the block is its header alone — members stay in order for when it unfolds
      members.forEach((r, k) => {
        const err = errors[r.uid];
        rows.push(
          // a member of a switched-off section is dimmed with its header (plan traffic-rules-switches) — kept, editable, not applied
          <Tr key={r.uid} className={off ? "off" : undefined}>
            <Td label="pattern (regex, case-insensitive)">
              <Input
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
            </Td>
            {/* the exit node is the section's own — the cell mirrors it, so a narrow (card) layout still names where a row sends */}
            <Td label="exit node" className="dim er-gw-mirror">via {label}</Td>
            <Td className="row-actions">
              {/* row icons (plan dashboard-redesign item 8): ↑/↓/delete became chevrons + trash — the aria-labels are unchanged, they ARE the accessible names */}
              <IconButton className="ghost" label="move rule up" title="move rule up" disabled={inert || k === 0} onClick={() => d({ type: "move-exit-rule", uid: r.uid, dir: -1 })}>
                <ChevronUpIcon />
                <span className="btn-label">move rule up</span>
              </IconButton>
              <IconButton className="ghost" label="move rule down" title="move rule down" disabled={inert || k === members.length - 1} onClick={() => d({ type: "move-exit-rule", uid: r.uid, dir: 1 })}>
                <ChevronDownIcon />
                <span className="btn-label">move rule down</span>
              </IconButton>
              <IconButton className="danger" label="delete" title="delete this rule" disabled={inert} onClick={() => d({ type: "delete-exit-rule", uid: r.uid })}>
                <TrashIcon />
                <span className="btn-label">delete</span>
              </IconButton>
            </Td>
          </Tr>,
        );
      });
    }
    return rows;
  }, [d, errors, exitRules, expanded, gateways, domainOff, offSet, inert]);

  const test = check.test;

  return (
    <Panel id="exit-rules-editor">
      {/* a section head inside the Traffic rules sub-tab — kit SectionHead level=3 (.sub = mid-card spacing); its save / discard live on the sub-tab's bar */}
      <SectionHead className="sub" level={3} title="Domain rules">
        {/* plan traffic-rules-switches: the section switch — a draft saved by the bar; applies to the live session once saved */}
        <SettingLine className="section-switch">
          <Input
            type="checkbox"
            id="domain-rules-enabled"
            checked={s.domainOn}
            disabled={inert}
            onChange={(e) => d({ type: "set-domain-rules-enabled", on: e.target.checked })}
          />{" "}
          on <ApplyBadge kind="live" />
        </SettingLine>
        <span className="dim">Per-domain exit-node routing — regex rules (first matching rule wins), grouped by the static exit-node sections below</span>
      </SectionHead>

      {!s.domainOn && (
        <p id="domain-rules-off" className="dim hint">
          {SECTION_OFF_NOTE}
        </p>
      )}

      <TableWrap>
        <Table id="exit-rules" headless columns={[<Th className="er-pattern-col">pattern (regex, case-insensitive)</Th>, <Th className="er-gw-col">exit node</Th>, ""]}>
          {ruleRows}
        </Table>
      </TableWrap>
      {exitRules.length === 0 && (
        <EmptyState id="exit-rules-empty">
          no rules — all traffic goes to the unmatched-traffic target. “+ add rule” on an exit node above writes its first one.
        </EmptyState>
      )}

      {/* plan #125 C3: kit grid-toolbar — the test input fills its track, the mono result lines sit on auto tracks */}
      <GridToolbar className="er-test">
        <Input
          id="exit-test-domain"
          className="mono gt-fill"
          aria-label="test domain"
          placeholder="test a domain, e.g. www.youtube.com"
          spellCheck="false"
          value={testDomain}
          onChange={(e) => setTestDomain(e.target.value)}
        />
        {test && testDomain.trim() && (
          <span id="exit-test-result" className="mono">
            {checkResultLine(test.match, test.def, gateways)}
            {test.rulesOff && " (domain rules are off — not applied)"}
          </span>
        )}
        {test && testDomain.trim() && test.match.candidates.length > 0 && (
          <span id="exit-test-candidates" className="dim mono">
            candidates: {test.match.candidates.map((c) => gatewayLabel(c, gateways)).join(", ")}
          </span>
        )}
      </GridToolbar>
    </Panel>
  );
}
