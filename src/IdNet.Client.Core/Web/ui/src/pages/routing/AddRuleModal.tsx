// The "+ add rule" modal (plan exit-rules-mandatory-groups-collapse): a
// rule can only be born inside an EXISTING group, so pick one + type its pattern. On submit the candidate is first
// dry-run through POST /api/routing/check — exactly the .NET regex options the save path uses (plan 72-state-to-action:
// no bad regex lands as a draft row only to explode at PUT time) — and a pattern equal to an existing draft rule's is
// refused client-side as a duplicate. A refusal shows its message on the #arr-error line and keeps the modal open;
// a clean candidate dispatches add-rule-in-group (gateway inherited from the picked group) and hands the uid back to
// ExitRulesEditor via onAdded, which expands that block — the new row is visible immediately instead of hiding in a
// folded header. Nothing persists until save: the modal itself never PUTs /api/routing.
import { useState } from "react";
import { Button, Field, Input, Modal, Select } from "@idnet/ui";
import { useClient } from "../../client";
import { shallowEqual, useStore } from "../../store";
import type { RoutingCheckBody, RoutingCheckResponse } from "../../utils";

export default function AddRuleModal({ onClose, onAdded }: { onClose: () => void; onAdded: (groupUid: string) => void }) {
  const { api, d } = useClient();
  const s = useStore((x) => ({ exitGroups: x.exitGroups, exitRules: x.exitRules }), shallowEqual);
  // "" until the user picks — submitting without a pick is an error, every rule belongs to a group (the editor's button
  // stays disabled while there are zero groups at all)
  const [groupUid, setGroupUid] = useState("");
  const [pattern, setPattern] = useState("");
  const [err, setErr] = useState("");
  const [busy, setBusy] = useState(false); // a dry run is in flight — a second click must not mint two rows

  const create = () => {
    if (busy) return;
    const g = s.exitGroups.find((x) => x.uid === groupUid);
    if (!g) {
      setErr("pick the group for this rule");
      return;
    }
    const trimmed = pattern.trim();
    if (!trimmed) {
      setErr("give the rule a pattern (regex)");
      return;
    }
    if (s.exitRules.some((r) => r.pattern === trimmed)) {
      setErr("a rule with this pattern already exists"); // duplicate among the draft rows — no round-trip to learn it
      return;
    }
    // Dry-run the candidate before it becomes a row: a one-rule body (the picked group rides along, so index 0 IS the
    // candidate). An unreachable check endpoint — offline, an old server — adds as before; the pattern fails at save anyway.
    setBusy(true);
    const body: RoutingCheckBody = { rules: [{ pattern: trimmed, gateway: g.gateway, group: g.name }] };
    void api<RoutingCheckResponse>("/api/routing/check", { method: "POST", body: JSON.stringify(body) })
      .then((res) => {
        const first = res?.errors?.[0];
        if (first) {
          setBusy(false);
          setErr(first.message); // the server's own wording, under the field; the modal stays open for the fix
          return;
        }
        d({ type: "add-rule-in-group", groupUid, pattern: trimmed }); // lands at the end of that block with its gateway — no separate picker on purpose
        onAdded(groupUid); // editor expands the picked block so the new row is visible, then closes us
      })
      .catch(() => {
        d({ type: "add-rule-in-group", groupUid, pattern: trimmed });
        onAdded(groupUid);
      });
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
        <Input id="arr-pattern" className="mono" placeholder="(?:^|\.)example\.com$" spellCheck="false" value={pattern} onChange={(e) => setPattern(e.target.value)} />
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
