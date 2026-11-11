// The Connection page's ONE profile pick (plan #144): a dropdown with the active profile, its server and
// key/network state. Management lives on the Profiles page; this component never renders profile rows.
import { Badge, Select } from "@idnet/ui";
import { useClient } from "../../client";
import { useSelectProfile } from "../../hooks/useSelectProfile";
import { shallowEqual, useStore } from "../../store";
import type { Profile } from "../../types";

export interface ProfileSelectProps {
  profiles: Profile[];
  activeId: string | null;
  liveName?: string | null;
  connected?: boolean;
  onSelect: (id: string) => void;
  onManage: () => void;
}

export default function ProfileSelect({ profiles, activeId, liveName, connected, onSelect, onManage }: ProfileSelectProps) {
  const active = profiles.find((p) => p.id === activeId) || profiles[0];
  if (!active) return null;
  const live = !!connected && !!liveName && active.name === liveName;
  const next = !!connected && !!liveName && active.name !== liveName;
  return (
    <section className="card2 profile-select-card" id="profile-select-card">
      <div className="card2-head">
        <h3>Profile</h3>
        <span className="count">{profiles.length}</span>
        <span className="spacer"></span>
        <button className="btn-link" type="button" onClick={onManage}>
          Manage profiles →
        </button>
      </div>
      <Select id="profile-select" aria-label="active profile" value={active.id} onChange={(e) => onSelect(e.target.value)}>
        {profiles.map((p) => (
          <option key={p.id} value={p.id}>
            {p.name}
          </option>
        ))}
      </Select>
      <div className="profile-select-meta">
        <span className="mono dim">{active.host}:{active.tcpPort}</span>
        {live ? <Badge tone="accent">In use</Badge> : next ? <Badge>Next connect</Badge> : <Badge>Selected</Badge>}
        {active.network ? <Badge>{active.network}</Badge> : null}
        {active.serverPubHex ? <Badge tone="accent">server key</Badge> : <Badge tone="warn">no server key — re-import</Badge>}
      </div>
      <p className="profiles-note">
        {next ? <>The live session uses <b>{liveName}</b>; this selection applies on the next connect.</> : <>Choose the active profile here. Import, rename and delete live on the Profiles page.</>}
      </p>
    </section>
  );
}


// Store-bound wrapper used by Connection: the only profile pick on the page.
export function ProfileSelectConnected() {
  const { d } = useClient();
  const selectProfile = useSelectProfile();
  const s = useStore((x) => ({ profiles: x.profiles, activeId: x.activeId, liveName: x.st.profile, connected: x.st.state === "connected" }), shallowEqual);
  return <ProfileSelect {...s} onSelect={selectProfile} onManage={() => d({ type: "page", page: "profiles" })} />;
}
