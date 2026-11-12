// The Profiles page (plan #144): one place to import, rename and delete the imported device configs.
// Selecting the active profile stays on Connection's dropdown; cards here are management only.
import { useState } from "react";
import { Badge, Button, EmptyState, IconButton, PencilIcon, PageHeader, TrashIcon, useConfirm } from "@idnet/ui";
import { useClient } from "../client";
import { shallowEqual, useStore } from "../store";
import type { Profile } from "../types";
import ImportModal from "./connection/ImportModal";
import ProfileModal from "./connection/ProfileModal";

export default function ProfilesPage({ hidden }: { hidden: boolean }) {
  const { api, toast, refreshProfiles } = useClient();
  const ask = useConfirm();
  const s = useStore((x) => ({ profiles: x.profiles, activeId: x.activeId, liveName: x.st.profile, connected: x.st.state === "connected" }), shallowEqual);
  const [modal, setModal] = useState<null | { kind: "edit"; profile: Profile } | { kind: "import" }>(null);

  const remove = async (p: Profile) => {
    if (!(await ask({ title: "Delete profile", message: `delete profile “${p.name}”?`, confirmLabel: "delete", danger: true }))) return;
    try {
      await api("/api/profiles/" + p.id, { method: "DELETE" });
      toast("profile deleted");
      await refreshProfiles();
    } catch (e) {
      toast((e as Error).message, true);
    }
  };

  const live = s.connected && s.liveName;

  return (
    <div id="page-profiles" className={"single page" + (hidden ? " hidden" : "")}>
      <PageHeader
        title="Profiles"
        subtitle={`${s.profiles.length} imported device${s.profiles.length === 1 ? "" : "s"}${live ? ` · ${s.liveName} in use` : ""}. Select the active profile on Connection; manage configs here.`}
        actions={<Button id="import-cfg" variant="primary" onClick={() => setModal({ kind: "import" })}>+ import config</Button>}
      />
      {s.profiles.length === 0 ? (
        <section className="card2">
          <EmptyState>No profiles yet. Import the one-time JSON the server's web UI generates for this device (Add device).</EmptyState>
          <div className="profile-empty-action">
            <Button variant="primary" onClick={() => setModal({ kind: "import" })}>Import config</Button>
          </div>
        </section>
      ) : (
        <>
          <div className="profile-grid">
            {s.profiles.map((p) => {
              const isLive = s.connected && s.liveName === p.name;
              const selected = p.id === s.activeId;
              return (
                <article key={p.id} id={"profile-" + p.id} className={"card2 profile-manage-card" + (selected ? " selected" : "") + (isLive ? " live" : "")}>
                  <div className="pm-head">
                    <div className="pm-name">{p.name}</div>
                    <div className="pm-actions">
                      <IconButton label="edit this profile" onClick={() => setModal({ kind: "edit", profile: p })}><PencilIcon /></IconButton>
                      <IconButton className="danger" label="delete this profile" onClick={() => void remove(p)}><TrashIcon /></IconButton>
                    </div>
                  </div>
                  <div className="pm-server">{p.host}:{p.tcpPort}</div>
                  <div className="pm-meta">
                    {isLive ? <Badge tone="accent">In use</Badge> : selected ? <Badge>Selected</Badge> : null}
                    {p.network ? <Badge>{p.network}</Badge> : null}
                    {p.serverPubHex ? <Badge tone="accent">server key</Badge> : <Badge tone="warn">no server key — re-import</Badge>}
                  </div>
                  <p className="profiles-note">{selected ? "Active on Connection. " : ""}{isLive ? "This profile owns the live session." : selected ? "Chosen for the next connect." : "Not selected."}</p>
                </article>
              );
            })}
          </div>
          <p className="profiles-page-note">A profile is one server address plus this device's key. Import a fresh config from the server's <b>Add device</b> flow only when the device was revoked or its server key changed.</p>
        </>
      )}
      {modal?.kind === "edit" && <ProfileModal profile={modal.profile} onClose={() => setModal(null)} />}
      {modal?.kind === "import" && <ImportModal onClose={() => setModal(null)} />}
    </div>
  );
}
