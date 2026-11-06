// The new-group modal (app.js's openNewGroupModal): the group starts empty — its block renders with no rows until
// patterns land in it from the Capture sub-tab or the group row's "+ add rule".
import { useState } from "react";
import { Button, Field, Input, Modal, Select } from "@idnet/ui";
import { LocalExitOption, gatewayOptions } from "../../components/GatewayOptions";
import { useClient } from "../../client";
import { shallowEqual, useStore } from "../../store";
import { firstEnabledGw, nextUid } from "../../utils";

export default function NewGroupModal({ onClose }: { onClose: () => void }) {
  const { d } = useClient();
  const s = useStore((x) => ({ st: x.st, exitRules: x.exitRules, exitDefault: x.exitDefault, exitGroups: x.exitGroups }), shallowEqual);
  const [name, setName] = useState("");
  const [gw, setGw] = useState(() => s.st.activeGateway || firstEnabledGw(s.st.platform, s.st.gateways));
  const [err, setErr] = useState("");
  const gwOpts = gatewayOptions(s.st.gateways, s.exitRules, s.exitDefault);

  const create = () => {
    const n = name.trim();
    if (!n) {
      setErr("give the group a name");
      return;
    }
    if (s.exitGroups.some((g) => g.name.toLowerCase() === n.toLowerCase())) {
      setErr(`a group named “${n}” already exists`);
      return;
    }
    d({ type: "add-group", uid: nextUid(), name: n, gateway: gw }); // empty for now — its block renders with no rows until patterns land in it
    onClose(); // the capture section's target picker offers this group too (it re-renders from the store)
  };

  return (
    <Modal title="New rule group" onClose={onClose}>
      <Field
        label={
          <>
            name <span className="dim">(unique — e.g. "Youtube Video")</span>
          </>
        }
        htmlFor="ng-name"
      >
        <Input id="ng-name" placeholder="group name" value={name} onChange={(e) => setName(e.target.value)} />
        {/* plan #74: the refusal sits under the field it rejects — the id and class stay, only the place moved (was below the buttons) */}
        <p id="ng-error" className="error">
          {err}
        </p>
      </Field>
      <Field label="exit node for the whole group" htmlFor="ng-gateway">
        <Select id="ng-gateway" value={gw} onChange={(e) => setGw(e.target.value)}>
          <LocalExitOption platform={s.st.platform} />
          {gwOpts.map((o) => (
            <option key={o.id} value={o.id}>
              {o.label}
            </option>
          ))}
        </Select>
      </Field>
      <p className="dim hint">
        Every pattern in this group leaves through that exit node. Fill it from the Capture sub-tab (pick this group as
        the target) or with “+ add rule” on its row — nothing is stored until you press save.
      </p>
      <div className="btns">
        <Button id="ng-save" variant="primary" onClick={create}>
          create
        </Button>
        <Button id="ng-cancel" variant="ghost" onClick={onClose}>
          cancel
        </Button>
      </div>
    </Modal>
  );
}
