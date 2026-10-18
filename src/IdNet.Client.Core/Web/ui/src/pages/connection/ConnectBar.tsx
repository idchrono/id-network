// THE primary action of the Connection page, hoisted out of the card into a slim sub-bar under the hero (plan dashboard-redesign item 13):
// at ≥1200px it sticks to the viewport top while scrolling so Connect/Disconnect never scrolls away. It owns #profile-select + #toggle only —
// the machine-wide setting lines stay in ConnectionCard below, and ProfilesTable stays a sibling of that card (the 1 Hz stats frames must not re-render it).
import { useClient } from "../../client";
import { useSelectProfile } from "../../hooks/useSelectProfile";
import { shallowEqual, useStore } from "../../store";

export default function ConnectBar() {
  const { api, toast, doConnect } = useClient();
  const selectProfile = useSelectProfile();
  const s = useStore((x) => ({ st: x.st, profiles: x.profiles, activeId: x.activeId }), shallowEqual);

  const up = s.st.state === "connected";
  const busy = s.st.state === "connecting";

  return (
    <div className="conn-primary connect-bar" id="connect-bar">
      <select
        id="profile-select"
        aria-label="profile"
        title="profile"
        value={s.activeId ?? ""}
        onChange={(e) => selectProfile(e.target.value)}
      >
        {s.profiles.map((prof) => (
          <option key={prof.id} value={prof.id}>
            {prof.name}
          </option>
        ))}
      </select>
      <button
        id="toggle"
        className={"primary big" + (up || busy ? " active" : "")}
        disabled={busy && !up}
        onClick={() => {
          if (s.st.state === "connected") api("/api/disconnect", { method: "POST" }).catch((e) => toast((e as Error).message, true));
          else void doConnect();
        }}
      >
        {up ? "Disconnect" : busy ? "Connecting…" : "Connect"}
      </button>
    </div>
  );
}
