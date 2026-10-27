// The new-app-group modal (plan traffic-rules-app-groups) — NewGroupModal's sibling for the app groups: a name (unique among the app
// groups, case-insensitive, like the server's check) and ONE gateway from the app-group options (AppGatewayOptions: this device where
// the host has an app list, the exit nodes where it can pick a node per app, "follow the Connection page target" where it cannot —
// Android 8–9). The gateway starts on defaultAppGateway. The group starts empty; "+ add app" fills it. Nothing is stored until the
// Traffic rules bar's save.
import { useState } from "react";
import Modal from "../../components/Modal";
import { AppGatewayOptions, type GatewayOption } from "../../components/GatewayOptions";
import { useClient } from "../../client";
import { shallowEqual, useStore } from "../../store";
import { defaultAppGateway, nextUid } from "../../utils";

export default function NewAppGroupModal({ gwOpts, onCreated, onClose }: { gwOpts: GatewayOption[]; onCreated: (name: string) => void; onClose: () => void }) {
  const { d } = useClient();
  const s = useStore((x) => ({ platform: x.st.platform, activeGateway: x.st.activeGateway, appGroups: x.appGroups }), shallowEqual);
  const [name, setName] = useState("");
  const [gw, setGw] = useState(() =>
    defaultAppGateway(
      s.platform,
      gwOpts.map((o) => o.id),
      s.activeGateway,
    ),
  );
  const [err, setErr] = useState("");

  const create = () => {
    const n = name.trim();
    if (!n) {
      setErr("give the app group a name");
      return;
    }
    if (s.appGroups.some((g) => g.name.toLowerCase() === n.toLowerCase())) {
      setErr(`an app group named “${n}” already exists`);
      return;
    }
    d({ type: "add-app-group", uid: nextUid(), name: n, gateway: gw }); // empty for now — "+ add app" puts apps into it
    onCreated(n); // the editor makes it the "+ add app" picker's default group
    onClose();
  };

  return (
    <Modal title="New app group" onClose={onClose}>
      <div className="field">
        <label htmlFor="nag-name">
          name <span className="dim">(unique — e.g. "Browsers")</span>
        </label>
        <input id="nag-name" placeholder="app group name" value={name} onChange={(e) => setName(e.target.value)} />
      </div>
      <div className="field">
        <label htmlFor="nag-gateway">where its apps' traffic goes</label>
        <select id="nag-gateway" value={gw} onChange={(e) => setGw(e.target.value)}>
          <AppGatewayOptions platform={s.platform} gwOpts={gwOpts} current={gw} />
        </select>
      </div>
      <p className="dim hint">
        Every app in this group sends ALL its traffic that way — ahead of the domain rules. Add apps with “+ add app”; nothing is stored
        until you press save.
      </p>
      <div className="btns">
        <button id="nag-save" className="primary" onClick={create}>
          create
        </button>
        <button id="nag-cancel" className="ghost" onClick={onClose}>
          cancel
        </button>
        <p id="nag-error" className="error">
          {err}
        </p>
      </div>
    </Modal>
  );
}
