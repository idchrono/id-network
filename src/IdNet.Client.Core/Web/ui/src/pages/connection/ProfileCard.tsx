// The Connection page's ONE profile (#351): the device's single imported config, shown statically — name, server,
// key/network state — with the re-import door as its only action. It replaces the old ProfileSelect dropdown and the
// retired Profiles page: import stays the one entry point, and a re-import (revocation, server-key rotation) REPLACES
// this profile (the server's answer), so there is nothing to pick, rename or delete here.
import { Badge, Button, Panel } from "@idnet/ui";
import { shallowEqual, useStore } from "../../store";
import type { Profile } from "../../types";

export interface ProfileCardProps {
  profile: Profile | undefined;
  liveName?: string | null; // the live session's profile label (st.profile) — the hero names the SESSION, this card the stored profile
  connected?: boolean;
  onReimport: () => void;
}

export default function ProfileCard({ profile, liveName, connected, onReimport }: ProfileCardProps) {
  if (!profile) return null; // no profile — the page's empty state carries the import CTA instead
  const live = !!connected && !!liveName && profile.name === liveName;
  // The profile was re-imported while a session ran: the live session still belongs to the former config, and the
  // imported one applies at the next connect (the same "next connect" posture the routing settings use, spec #347).
  const replaced = !!connected && !!liveName && profile.name !== liveName;
  return (
    <Panel
      id="profile-card"
      className="profile-select-card"
      title="Profile"
      actions={<Button id="reimport-cfg" variant="ghost" onClick={onReimport}>Re-import config</Button>}
    >
      <div className="profile-select-meta">
        <b id="profile-name">{profile.name}</b>
        <span className="mono dim">{profile.host}:{profile.tcpPort}</span>
        {live ? <Badge tone="accent">In use</Badge> : replaced ? <Badge>Next connect</Badge> : null}
        {profile.network ? <Badge>{profile.network}</Badge> : null}
        {profile.serverPubHex ? <Badge tone="accent">server key</Badge> : <Badge tone="warn">no server key — re-import</Badge>}
      </div>
      <p className="profiles-note">
        {replaced
          ? <>The live session still runs the former config — press Connect to apply the imported one.</>
          : <>This device&apos;s profile. A re-import from the server&apos;s <b>Add device</b> flow (revocation, server-key rotation) replaces it.</>}
      </p>
    </Panel>
  );
}

// Store-bound wrapper used by ConnectionPage: the page's single profile render.
export function ProfileCardConnected({ onReimport }: { onReimport: () => void }) {
  const s = useStore(
    (x) => ({ profile: x.profiles[0], liveName: x.st.profile, connected: x.st.state === "connected" }),
    shallowEqual,
  );
  return <ProfileCard {...s} onReimport={onReimport} />;
}
