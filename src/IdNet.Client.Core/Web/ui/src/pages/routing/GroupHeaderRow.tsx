// A group header row: rename + gateway pick happen IN PLACE and persist with the one Save click (plan
// exit-node-rule-groups). The name is a local draft committed on blur/Enter — exactly app.js's "change" semantics: empty
// reverts, a duplicate toasts + reverts, a valid rename carries the members along (refs are names). Because any real Save
// click necessarily blurs the input first, the store always holds the committed name at save time. ↑/↓ move the group
// with its whole member block (first/last: the header's place among the groups — disabled at the edges).
import { useEffect, useState } from "react";
import { LocalExitOption, type GatewayOption } from "../../components/GatewayOptions";
import { useClient } from "../../client";
import { useConfirm } from "../../components/Confirm";
import { shallowEqual, useStore } from "../../store";
import type { ExitGroup } from "../../types";
import { nextUid } from "../../utils";

export default function GroupHeaderRow({ g, gwOpts, first, last }: { g: ExitGroup; gwOpts: GatewayOption[]; first: boolean; last: boolean }) {
  const { d, toast, getState } = useClient();
  const ask = useConfirm();
  const s = useStore((x) => ({ fullTunnel: x.fullTunnel, exitGroups: x.exitGroups, platform: x.st.platform }), shallowEqual);
  const [nameDraft, setNameDraft] = useState(g.name);
  const meshOnly = !s.fullTunnel; // plan mesh-only-mode: the group editor is inert while mesh-only — kept, not applied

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
    const members = getState().exitRules.filter((r) => r.group === g.name);
    if (
      members.length &&
      !(await ask({ title: "Delete group", message: `delete group “${g.name}”? its ${members.length} rule(s) will be kept as ungrouped`, confirmLabel: "delete group", danger: true }))
    )
      return;
    d({ type: "delete-group", uid: g.uid });
  };

  return (
    <tr className="er-group">
      <td colSpan={3}>
        <div className="er-group-cell">
          <input
            className="er-gname mono"
            aria-label="group name"
            value={nameDraft}
            placeholder="group name (e.g. Youtube Video)"
            spellCheck="false"
            disabled={meshOnly}
            onChange={(e) => setNameDraft(e.target.value)}
            onBlur={commit}
            onKeyDown={(e) => {
              if (e.key === "Enter") e.currentTarget.blur(); // Enter commits, like the DOM "change" event
            }}
          />
          <span className="dim">→</span>
          <select
            className="er-gateway er-ggw"
            aria-label={`exit-node for group ${g.name}`}
            value={g.gateway}
            disabled={meshOnly}
            onChange={(e) => d({ type: "set-group-gateway", uid: g.uid, gateway: e.target.value })}
          >
            <LocalExitOption platform={s.platform} />
            {gwOpts.map((o) => (
              <option key={o.id} value={o.id}>
                {o.label}
              </option>
            ))}
          </select>
          <button
            className="ghost"
            disabled={meshOnly}
            onClick={() =>
              // a manual pattern straight into this group's block (gateway inherited from the header)
              d({ type: "add-rules", rules: [{ uid: nextUid(), id: "", pattern: "", gateway: g.gateway, group: g.name }] })
            }
          >
            + pattern
          </button>
          <button className="ghost" aria-label={`move group ${g.name} up`} disabled={meshOnly || first} onClick={() => d({ type: "move-group", uid: g.uid, dir: -1 })}>
            ↑
          </button>
          <button className="ghost" aria-label={`move group ${g.name} down`} disabled={meshOnly || last} onClick={() => d({ type: "move-group", uid: g.uid, dir: 1 })}>
            ↓
          </button>
          <button className="danger ghost" disabled={meshOnly} onClick={() => void deleteGroup()}>
            delete group
          </button>
        </div>
      </td>
    </tr>
  );
}
