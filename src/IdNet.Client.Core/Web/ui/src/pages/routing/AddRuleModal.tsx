// The "+ add rule" modal (plan exit-rules-mandatory-groups-collapse): a
// rule can only be born inside an EXISTING group, so pick one + type its pattern. On submit it dispatches
// add-rule-in-group (gateway inherited from the picked group) and hands the uid back to ExitRulesEditor via onAdded, which
// expands that block — the new row is visible immediately instead of hiding in a folded header. Nothing persists until save.
import { useState } from "react";
import { Button, Field, Input, Modal, Select } from "@idnet/ui";
import { useClient } from "../../client";
import { shallowEqual, useStore } from "../../store";

export default function AddRuleModal({ onClose, onAdded }: { onClose: () => void; onAdded: (groupUid: string) => void }) {
  const { d } = useClient();
  const s = useStore((x) => ({ exitGroups: x.exitGroups }), shallowEqual);
  // "" until the user picks — submitting without a pick is an error, every rule belongs to a group (the editor's button
  // stays disabled while there are zero groups at all)
  const [groupUid, setGroupUid] = useState("");
  const [pattern, setPattern] = useState("");
  const [err, setErr] = useState("");

  const create = () => {
    if (!s.exitGroups.some((g) => g.uid === groupUid)) {
      setErr("pick the group for this rule");
      return;
    }
    if (!pattern.trim()) {
      setErr("give the rule a pattern (regex)");
      return;
    }
    d({ type: "add-rule-in-group", groupUid, pattern }); // lands at the end of that block with its gateway — no separate picker on purpose
    onAdded(groupUid); // editor expands the picked block so the new row is visible, then closes us
  };

  return (
    <Modal title="New exit rule" onClose={onClose}>
      <Field label="group" htmlFor="arr-group">
        <Select id="arr-group" value={groupUid} onChange={(e) => setGroupUid(e.target.value)}>
          <option value="">choose…</option>
          {s.exitGroups.map((g) => (
            <option key={g.uid} value={g.uid}>
              {g.name}
            </option>
          ))}
        </Select>
      </Field>
      <Field label="pattern" htmlFor="arr-pattern">
        <Input id="arr-pattern" className="mono" placeholder="example\.ru|mail\." spellCheck="false" value={pattern} onChange={(e) => setPattern(e.target.value)} />
      </Field>
      <p className="dim hint">The rule leaves through the picked group's gateway — change that on its row if needed. Nothing is stored until you press save.</p>
      <div className="btns">
        <Button id="arr-create" variant="primary" onClick={create}>
          add
        </Button>
        <Button id="arr-cancel" variant="ghost" onClick={onClose}>
          cancel
        </Button>
        <p id="arr-error" className="error">
          {err}
        </p>
      </div>
    </Modal>
  );
}
