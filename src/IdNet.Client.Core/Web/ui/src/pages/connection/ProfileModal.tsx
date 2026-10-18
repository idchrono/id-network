// The new/edit profile modal (app.js's openProfileModal). An imported profile (nodeKeyHex) keeps its stored PSK — the
// field shows "(imported — unchanged)" and the original pskHex is re-sent untouched.
import { useState } from "react";
import Modal from "../../components/Modal";
import { useClient } from "../../client";
import type { Profile } from "../../types";

export default function ProfileModal({ existing, onClose }: { existing?: Profile; onClose: () => void }) {
  const { api, d, toast, refreshProfiles, pushSelection } = useClient();
  const p = existing || { name: "", host: "", tcpPort: 7443, udpPort: 7443, pskHex: "" };
  const [name, setName] = useState(p.name);
  const [host, setHost] = useState(p.host);
  const [tcp, setTcp] = useState(String(p.tcpPort));
  const [udp, setUdp] = useState(String(p.udpPort));
  const [psk, setPsk] = useState(p.pskHex || "");
  const [err, setErr] = useState("");

  const save = async () => {
    const body = {
      name: name.trim(),
      host: host.trim(),
      tcpPort: parseInt(tcp, 10),
      udpPort: parseInt(udp, 10),
      pskHex: existing && existing.nodeKeyHex ? existing.pskHex : psk.trim(),
      stealth: true,
    };
    try {
      const saved = (
        existing
          ? await api<{ profile: Profile }>("/api/profiles/" + existing.id, { method: "PUT", body: JSON.stringify(body) })
          : await api<{ profile: Profile }>("/api/profiles", { method: "POST", body: JSON.stringify(body) })
      ).profile;
      onClose();
      const editedActive = !!(existing && saved.id === existing.id); // editing a profile selects it
      if (editedActive) d({ type: "active-id", id: saved.id });
      const r = await refreshProfiles();
      pushSelection(editedActive ? saved.id : r.activeId);
      toast(`profile “${saved.name}” saved`);
    } catch (e) {
      setErr((e as Error).message);
    }
  };

  return (
    <Modal title={existing ? "Edit profile" : "New profile"} onClose={onClose}>
      <div className="field">
        <label htmlFor="f-name">name</label>
        <input id="f-name" value={name} onChange={(e) => setName(e.target.value)} />
      </div>
      <div className="field">
        {/* content diet: label parentheticals became placeholders — visible text stays a short label */}
        <label htmlFor="f-host">server host</label>
        <input id="f-host" placeholder="IPv4 address or DNS name" value={host} onChange={(e) => setHost(e.target.value)} />
      </div>
      <div className="field field-row">
        <div>
          <label htmlFor="f-tcp">tcp port</label>
          <input id="f-tcp" type="number" value={tcp} onChange={(e) => setTcp(e.target.value)} />
        </div>
        <div>
          <label htmlFor="f-udp">udp port</label>
          <input id="f-udp" type="number" value={udp} onChange={(e) => setUdp(e.target.value)} />
        </div>
      </div>
      <div className="field">
        <label htmlFor="f-psk">network PSK</label>
        <input
          id="f-psk"
          value={psk}
          placeholder={existing && existing.nodeKeyHex ? "(imported — unchanged)" : "hex key copied from the server"}
          onChange={(e) => setPsk(e.target.value)}
        />
      </div>
      <p className="dim hint">
        A profile is a saved SERVER configuration. DNS egress and local subnets are machine-wide settings on the Routing
        page, not per profile.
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
