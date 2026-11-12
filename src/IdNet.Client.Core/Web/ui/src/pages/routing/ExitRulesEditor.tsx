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
import { ApplyBadge, Badge, ChevronDownIcon, ChevronUpIcon, EmptyState, GridToolbar, IconButton, Input, Panel, RuleGroup, RuleMember, SectionHead, Switch, TrashIcon } from "@idnet/ui";
import { useClient } from "../../client";
import { useRoutingCheck } from "../../hooks/useRoutingCheck";
import { shallowEqual, useStore } from "../../store";
import { LOCAL_EXIT, SECTION_OFF_NOTE, checkResultLine, domainSectionIds, gatewayLabel, unmatchedTarget } from "../../utils";
import { routingInertHint } from "../connection/meshOnly";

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
      const members = exitRules.filter((r) => r.gateway === id);
      const off = offSet.has(id);
      const label = gatewayLabel(id, gateways);
      const collapsed = !expanded.has(id);
      const offline = id !== LOCAL_EXIT && !advertised.has(id);
      rows.push(
        <RuleGroup
          key={id}
          id={`domain-section-${id}`}
          dataSection={id}
          offline={offline}
          switchId={`domain-section-enabled-${id}`}
          addId={`add-rule-${id}`}
          title={label}
          meta={<>{off && <span className="group-off">off</span>}{offline && <Badge tone="warn">offline</Badge>}<span>{members.length} rule{members.length === 1 ? "" : "s"}</span></>}
          enabled={!off}
          expanded={!collapsed}
          onToggleEnabled={(on) => d({ type: "set-domain-off", gateway: id, on })}
          onToggleExpanded={() => toggleSection(id)}
          onAdd={() => {
            d({ type: "add-rule", gateway: id, pattern: "" });
            setExpanded((prev) => (prev.has(id) ? prev : new Set(prev).add(id)));
          }}
          addLabel="+ add rule"
          disabled={inert}
        >
          {members.length === 0 ? <div className="dim small" style={{ padding: "8px 0" }}>no domains for this section — “+ add rule” to add one.</div> : members.map((r, k) => {
            const err = errors[r.uid];
            return (
              <RuleMember key={r.uid} className={off ? "off" : undefined} actions={
                <>
                  <IconButton className="ghost" label="move rule up" title="move rule up" disabled={inert || k === 0} onClick={() => d({ type: "move-exit-rule", uid: r.uid, dir: -1 })}><ChevronUpIcon /><span className="btn-label">move rule up</span></IconButton>
                  <IconButton className="ghost" label="move rule down" title="move rule down" disabled={inert || k === members.length - 1} onClick={() => d({ type: "move-exit-rule", uid: r.uid, dir: 1 })}><ChevronDownIcon /><span className="btn-label">move rule down</span></IconButton>
                  <IconButton className="danger" label="delete" title="delete this rule" disabled={inert} onClick={() => d({ type: "delete-exit-rule", uid: r.uid })}><TrashIcon /><span className="btn-label">delete</span></IconButton>
                </>
              }>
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
                <div className="dim small er-gw-mirror" data-label="exit node">via {label}</div>
                {err && <div className="er-error">{err}</div>}
              </RuleMember>
            );
          })}
        </RuleGroup>,
      );
    }
    return rows;
  }, [d, errors, exitRules, expanded, gateways, domainOff, offSet, inert]);

  const test = check.test;

  return (
    <Panel id="exit-rules-editor">
      {/* a section head inside the Traffic rules sub-tab — kit SectionHead level=3 (.sub = mid-card spacing); its save / discard live on the sub-tab's bar */}
      <SectionHead className="sub" level={3} title="Domain rules">
        {/* plan traffic-rules-switches: the section switch — a draft saved by the bar; applies to the live session once saved;
            plan #156: a ui/Switch — the row keeps the .toggle-line look, but a <div>, as a <button> gets no implicit label activation */}
        <div className="toggle-line section-switch">
          <Switch
            id="domain-rules-enabled"
            ariaLabel="Domain rules"
            label="on"
            checked={s.domainOn}
            disabled={inert}
            onChange={(on) => d({ type: "set-domain-rules-enabled", on })}
          />
          <ApplyBadge kind="live" />
        </div>
        <span className="dim">Per-domain exit-node routing — regex rules (first matching rule wins), grouped by the static exit-node sections below</span>
      </SectionHead>

      {!s.domainOn && (
        <p id="domain-rules-off" className="dim hint">
          {SECTION_OFF_NOTE}
        </p>
      )}

      <div id="exit-rules" className="ui-rule-list">{ruleRows}</div>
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
