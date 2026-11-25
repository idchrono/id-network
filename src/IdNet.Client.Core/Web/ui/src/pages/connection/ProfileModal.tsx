// The edit-profile modal (app.js's openProfileModal, cut down by plan import-only-profiles #20): a profile only ever comes from
// importing a server-generated config, so the one thing a user may change is its local display NAME. What remains read-only is what
// the table row the user tapped cannot show — the udp port (the SERVER column carries host:tcpPort), the device identity (device name,
// client id); the table already renders host, tcp port and the server-key state, so plan #101 C-8 left those out of the modal.
// The device's private key never reaches the UI (plan per-client-keys). Changing any of the read-only facts means importing a new
// config. Save sends PUT /api/profiles/{id} with exactly {name}
// (the endpoint 400s on any other key) and selects the renamed profile, as editing always did.
import { useState } from "react";
import { Button, Field, Input, Modal, ModalFooter, ReadOnlyLine } from "@idnet/ui"; // plan #52 task 05 pilot: the one editable control of the modal on the shared primitive — bare input, no class, identical markup; plan #66 P2: the rows ride kit Field/ReadOnlyLine (ReadOnlyLine renders the old ReadOnlyRow markup verbatim)
import { useClient } from "../../client";
import type { Profile } from "../../types";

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
      <Field label="name" htmlFor="f-name">
        <Input id="f-name" value={name} onChange={(e) => setName(e.target.value)} />
      </Field>
      <ReadOnlyLine id="f-udp" label="udp port">{String(profile.udpPort)}</ReadOnlyLine>
      <ReadOnlyLine id="f-device" label="device name">{profile.deviceName || "— (this machine's hostname)"}</ReadOnlyLine>
      <ReadOnlyLine id="f-client" label="client id">{profile.clientId || "—"}</ReadOnlyLine>
      <p className="dim hint">
        Only the name is yours to change — the server and the device identity come from the imported config; import a new config to
        change them. DNS egress and local subnets are machine-wide settings on the Routing page, not per profile.
      </p>
      {/* plan #125 C5: shared footer contract — cancel first, primary last, the error line on its reserved left slot */}
      <ModalFooter error={err} errorId="m-error">
        <Button id="m-cancel" variant="ghost" onClick={onClose}>
          cancel
        </Button>
        <Button id="m-save" variant="primary" onClick={() => void save()}>
          save
        </Button>
      </ModalFooter>
    </Modal>
  );
}
