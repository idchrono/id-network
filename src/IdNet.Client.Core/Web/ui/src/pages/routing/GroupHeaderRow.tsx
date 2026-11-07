// The Domain rules group header row — a thin adapter over GroupHeaderRowBase (plan #92 code-twin consolidation):
// the rename/switch/fold/delete semantics and their app.js "change"-semantics rationale live in the base. This
// side's slots: the gateway select is LocalExitOption + the node options (a group's pick is inherited by its
// rules); "+ add rule" opens a manual pattern straight into this group's block (gateway inherited from the header,
// a fresh empty-pattern row must be VISIBLE where it lands — so it unfolds the block in the same click); ↑/↓ move
// the group with its whole member block (first/last: the header's place among the groups — disabled at the edges;
// plan #74: the kit chevron IconButtons, the aria-labels ARE the accessible names). Inert in Mesh only / without
// per-destination routing: the controls disable, nothing stored is dropped.
import { LocalExitOption, type GatewayOption } from "../../components/GatewayOptions";
import { useClient } from "../../client";
import { Button, ChevronDownIcon, ChevronUpIcon, IconButton } from "@idnet/ui";
import { shallowEqual, useStore } from "../../store";
import type { ExitGroup } from "../../types";
import { nextUid } from "../../utils";
import { routingInertHint } from "../connection/meshOnly";
import GroupHeaderRowBase from "./GroupHeaderRowBase";

export default function GroupHeaderRow({ g, gwOpts, first, last, collapsed, onToggle }: { g: ExitGroup; gwOpts: GatewayOption[]; first: boolean; last: boolean; collapsed: boolean; onToggle: () => void }) {
  const { d, getState } = useClient();
  const s = useStore((x) => ({ routeMode: x.routeMode, exitGroups: x.exitGroups, platform: x.st.platform }), shallowEqual);
  const inert = routingInertHint(s.routeMode, s.platform) !== null; // plan full-tunnel-app-domain-rules: the group editor acts in Full tunnel — kept, not applied in Mesh only

  return (
    <GroupHeaderRowBase
      g={g}
      noun="group"
      memberNoun="rules"
      inert={inert}
      collapsed={collapsed}
      onToggle={onToggle}
      colSpan={3}
      switchId={"group-enabled-" + g.uid}
      switchTitleOn="on — its rules apply"
      switchTitleOff="off — its rules are kept, not applied"
      onEnabled={(on) => d({ type: "set-group-enabled", uid: g.uid, on })}
      namePlaceholder="group name (e.g. Youtube Video)"
      getSiblings={() => s.exitGroups}
      duplicateToast={() => "a group already has that name"}
      onRename={(to) => d({ type: "rename-group", uid: g.uid, to })}
      memberCount={() => getState().exitRules.filter((r) => r.group === g.name).length} // every rule belongs to a group — the store deletes the members too
      deleteConfirmTitle="Delete group"
      deleteConfirmMessage={(name, count) => `delete group “${name}”? its ${count} rule(s) will be deleted with it`}
      onGateway={(gateway) => d({ type: "set-group-gateway", uid: g.uid, gateway })}
      gatewayOptions={
        <>
          <LocalExitOption platform={s.platform} />
          {gwOpts.map((o) => (
            <option key={o.id} value={o.id}>
              {o.label}
            </option>
          ))}
        </>
      }
      onDelete={() => d({ type: "delete-group", uid: g.uid })}
    >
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
      <IconButton className="ghost" label={`move group ${g.name} up`} title={`move group ${g.name} up`} disabled={inert || first} onClick={() => d({ type: "move-group", uid: g.uid, dir: -1 })}>
        <ChevronUpIcon />
        <span className="btn-label">{`move group ${g.name} up`}</span>
      </IconButton>
      <IconButton className="ghost" label={`move group ${g.name} down`} title={`move group ${g.name} down`} disabled={inert || last} onClick={() => d({ type: "move-group", uid: g.uid, dir: 1 })}>
        <ChevronDownIcon />
        <span className="btn-label">{`move group ${g.name} down`}</span>
      </IconButton>
    </GroupHeaderRowBase>
  );
}
