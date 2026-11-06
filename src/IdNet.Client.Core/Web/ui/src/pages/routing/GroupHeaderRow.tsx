// A group header row: rename + gateway pick happen IN PLACE and persist with the one Save click (plan
// exit-node-rule-groups). The name is a local draft committed on blur/Enter — exactly app.js's "change" semantics: empty
// reverts, a duplicate toasts + reverts, a valid rename carries the members along (refs are names). Because any real Save
// click necessarily blurs the input first, the store always holds the committed name at save time. ↑/↓ move the group
// with its whole member block (first/last: the header's place among the groups — disabled at the edges). The chevron on
// the left toggles this block's member rows (plan exit-rules-mandatory-groups-collapse): visibility is LOCAL state owned
// by ExitRulesEditor, default all folded; deleting a group takes its members with it (every rule belongs to a group).
// Plan traffic-rules-switches: a checkbox before the name ("enable group <name>", id minted on the uid) is the group's own switch — a
// draft like the rename; off dims the row (tr.off) and tags it "off", the group and its rules stay editable. Disabled while inert.
import { useEffect, useState } from "react";
import { LocalExitOption, type GatewayOption } from "../../components/GatewayOptions";
import { useClient } from "../../client";
import { Badge, Button, ChevronDownIcon, ChevronRightIcon, ChevronUpIcon, IconButton, Input, Select, Td, TrSection, useConfirm } from "@idnet/ui";
import { shallowEqual, useStore } from "../../store";
import type { ExitGroup } from "../../types";
import { nextUid } from "../../utils";
import { routingInertHint } from "../connection/meshOnly";

export default function GroupHeaderRow({ g, gwOpts, first, last, collapsed, onToggle }: { g: ExitGroup; gwOpts: GatewayOption[]; first: boolean; last: boolean; collapsed: boolean; onToggle: () => void }) {
  const { d, toast, getState } = useClient();
  const ask = useConfirm();
  const s = useStore((x) => ({ routeMode: x.routeMode, exitGroups: x.exitGroups, platform: x.st.platform }), shallowEqual);
  const [nameDraft, setNameDraft] = useState(g.name);
  const inert = routingInertHint(s.routeMode, s.platform) !== null; // plan full-tunnel-app-domain-rules: the group editor acts in Full tunnel — kept, not applied in Mesh only

  useEffect(() => {
    setNameDraft(g.name);
  }, [g.name]);

  const commit = () => {
    const name = nameDraft.trim();
    if (!name) {
      setNameDraft(g.name); // empty: revert for now — the store rejects it at save time with a message either way
      return;
    }
    if (s.exitGroups.some((x) => x.uid !== g.uid && x.name.toLowerCase() === name.toLowerCase())) {
      toast("a group already has that name", true);
      setNameDraft(g.name);
      return;
    }
    if (name !== g.name) d({ type: "rename-group", uid: g.uid, to: name });
  };

  const deleteGroup = async () => {
    // the members go with the group — every rule belongs to a group (the store deletes them too), so say exactly that;
    // an empty group needs no confirm, as before
    const memberCount = getState().exitRules.filter((r) => r.group === g.name).length;
    if (memberCount && !(await ask({ title: "Delete group", message: `delete group “${g.name}”? its ${memberCount} rule(s) will be deleted with it`, confirmLabel: "delete group", danger: true }))) return;
    d({ type: "delete-group", uid: g.uid });
  };

  return (
    // a section header in the compact card layout (.rt-section) — the member rows below it are the cards
    <TrSection className={"er-group" + (g.enabled === false ? " off" : "")}>
      <Td colSpan={3}>
        <div className="er-group-cell">
          {/* mousedown preventDefault keeps the name input's focus, so a toggle click never commits an in-progress rename via blur */}
          <Button
            variant="ghost"
            aria-label={(collapsed ? "expand group " : "collapse group ") + g.name}
            title={collapsed ? `show ${g.name}'s rules` : `hide ${g.name}'s rules`}
            aria-expanded={!collapsed}
            onMouseDown={(e) => e.preventDefault()}
            onClick={onToggle}
          >
            {collapsed ? <ChevronRightIcon /> : <ChevronDownIcon />}
            <span className="btn-label">{(collapsed ? "expand group " : "collapse group ") + g.name}</span>
          </Button>
          <Input
            type="checkbox"
            id={"group-enabled-" + g.uid}
            className="group-switch"
            aria-label={"enable group " + g.name}
            title={g.enabled === false ? "off — its rules are kept, not applied" : "on — its rules apply"}
            checked={g.enabled !== false}
            disabled={inert}
            onChange={(e) => d({ type: "set-group-enabled", uid: g.uid, on: e.target.checked })}
          />
          <Input
            className="er-gname mono"
            aria-label="group name"
            value={nameDraft}
            placeholder="group name (e.g. Youtube Video)"
            spellCheck="false"
            disabled={inert}
            onChange={(e) => setNameDraft(e.target.value)}
            onBlur={commit}
            onKeyDown={(e) => {
              if (e.key === "Enter") e.currentTarget.blur(); // Enter commits, like the DOM "change" event
            }}
          />
          {g.enabled === false && <Badge className="group-off">off</Badge>}
          <span className="dim">→</span>
          <Select
            className="er-gateway er-ggw"
            aria-label={`exit node for group ${g.name}`}
            value={g.gateway}
            disabled={inert}
            onChange={(e) => d({ type: "set-group-gateway", uid: g.uid, gateway: e.target.value })}
          >
            <LocalExitOption platform={s.platform} />
            {gwOpts.map((o) => (
              <option key={o.id} value={o.id}>
                {o.label}
              </option>
            ))}
          </Select>
          <Button
            variant="ghost"
            disabled={inert}
            onClick={() => {
              if (collapsed) onToggle(); // a fresh empty-pattern row must be VISIBLE where it lands — unfold this block in the same click
              d({ type: "add-rules", rules: [{ uid: nextUid(), id: "", pattern: "", gateway: g.gateway, group: g.name }] }); // manual pattern straight into this group's block (gateway inherited from the header)
            }}
          >
            + add rule
          </Button>
          {/* plan #74: the group ↑/↓ became the kit chevron IconButtons the member rows already use — the aria-labels are unchanged, they ARE the accessible names */}
          <IconButton className="ghost" label={`move group ${g.name} up`} title={`move group ${g.name} up`} disabled={inert || first} onClick={() => d({ type: "move-group", uid: g.uid, dir: -1 })}>
            <ChevronUpIcon />
            <span className="btn-label">{`move group ${g.name} up`}</span>
          </IconButton>
          <IconButton className="ghost" label={`move group ${g.name} down`} title={`move group ${g.name} down`} disabled={inert || last} onClick={() => d({ type: "move-group", uid: g.uid, dir: 1 })}>
            <ChevronDownIcon />
            <span className="btn-label">{`move group ${g.name} down`}</span>
          </IconButton>
          <Button variant="danger" className="ghost" disabled={inert} onClick={() => void deleteGroup()}>
            delete group
          </Button>
        </div>
      </Td>
    </TrSection>
  );
}
