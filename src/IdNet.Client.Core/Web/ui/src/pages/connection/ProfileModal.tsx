// The edit-profile modal (app.js's openProfileModal, cut down by plan import-only-profiles #20): a profile only ever comes from
// importing a server-generated config, so the one thing a user may change is its local display NAME. The server side — host,
// tcp/udp ports, the server's public key — and the device identity (device name, client id) are shown as plain read-only rows, not inputs;
// the device's private key never reaches the UI (plan per-client-keys). Changing any of those means importing a new config. Save sends PUT /api/profiles/{id} with exactly {name}
// (the endpoint 400s on any other key) and selects the renamed profile, as editing always did.
import { useState } from "react";
import { Input } from "@idnet/ui"; // plan #52 task 05 pilot: the one editable control of the modal on the shared primitive — bare input, no class, identical markup
import Modal from "../../components/Modal";
import { useClient } from "../../client";
import type { Profile } from "../../types";

// One read-only "label: value" row — a caption + plain text (no form control, so nothing to focus or label)
function ReadOnlyRow({ id, label, value }: { id: string; label: string; value: string }) {
  return (
    <div className="field">
      <span className="field-label">{label}</span>
      <div id={id} className="mono">
        {value}
      </div>
    </div>
  );
}

export default function ProfileModal({ profile, onClose }: { profile: Profile; onClose: () => void }) {
  const { api, d, toast, refreshProfiles, pushSelection } = useClient();
  const [name, setName] = useState(profile.name);
  const [err, setErr] = useState("");

  const save = async () => {
    try {
      const saved = (await api<{ profile: Profile }>("/api/profiles/" + profile.id, { method: "PUT", body: JSON.stringify({ name: name.trim() }) })).profile;
      onClose();
      d({ type: "active-id", id: saved.id }); // editing a profile selects it
      await refreshProfiles();
      pushSelection(saved.id);
      toast(`profile “${saved.name}” saved`);
    } catch (e) {
      setErr((e as Error).message);
    }
  };

  return (
    <Modal title="Edit profile" onClose={onClose}>
      <div className="field">
        <label htmlFor="f-name">name</label>
        <Input id="f-name" value={name} onChange={(e) => setName(e.target.value)} />
      </div>
      <ReadOnlyRow id="f-host" label="server host" value={profile.host} />
      <div className="field-row">
        <ReadOnlyRow id="f-tcp" label="tcp port" value={String(profile.tcpPort)} />
        <ReadOnlyRow id="f-udp" label="udp port" value={String(profile.udpPort)} />
      </div>
      <ReadOnlyRow id="f-server-key" label="server key" value={profile.serverPubHex || "— (outdated config: import a fresh one)"} />
      <ReadOnlyRow id="f-device" label="device name" value={profile.deviceName || "— (this machine's hostname)"} />
      <ReadOnlyRow id="f-client" label="client id" value={profile.clientId || "—"} />
      <p className="dim hint">
        Only the name is yours to change — the server and the device identity come from the imported config; import a new config to
        change them. DNS egress and local subnets are machine-wide settings on the Routing page, not per profile.
      </p>
      <div className="btns">
        <button id="m-save" className="primary" onClick={() => void save()}>
          save
        </button>
        <button id="m-cancel" className="ghost" onClick={onClose}>
          cancel
        </button>
        <p id="m-error" className="error">
          {err}
        </p>
      </div>
    </Modal>
  );
}
