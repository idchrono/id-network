// THE primary action of the Connection page, hoisted out of the card into a slim sub-bar under the hero (plan dashboard-redesign item 13):
// at ≥1200px it sticks to the viewport top while scrolling so Connect/Disconnect never scrolls away. It owns #profile-select + #toggle only —
// the machine-wide setting lines stay in ConnectionCard below, and ProfilesTable stays a sibling of that card (the 1 Hz stats frames must not re-render it).
// With no profile at all (plan import-only-profiles #20: nothing is seeded, a profile comes only from an import) the select holds just a
// placeholder option and the toggle cannot connect — a live session can still be disconnected.
import { Button, Select } from "@idnet/ui";
import { useClient } from "../../client";
import { useSelectProfile } from "../../hooks/useSelectProfile";
import { shallowEqual, useStore } from "../../store";

export default function ConnectBar() {
  const { api, toast, doConnect } = useClient();
  const selectProfile = useSelectProfile();
  const s = useStore((x) => ({ st: x.st, profiles: x.profiles, activeId: x.activeId }), shallowEqual);

  const up = s.st.state === "connected";
  const busy = s.st.state === "connecting";
  const none = s.profiles.length === 0;
  // Plan #71 task 02: with a live session the selection may name a DIFFERENT profile than the session's (st.profile) — a bare
  // "Disconnect" would hide what a click on the other choice does. The toggle then names the switch itself ("Connect with <name>");
  // clicking routes to doConnect, which already connects with the selected profile. Same label otherwise: Disconnect / Connecting… / Connect.
  const sel = s.profiles.find((p) => p.id === s.activeId) || s.profiles[0];
  const switchTo = up && !!s.st.profile && !!sel && sel.name !== s.st.profile;

  return (
    <div className="conn-primary connect-bar" id="connect-bar">
      <Select
        id="profile-select"
        aria-label="profile"
        title="profile"
        value={s.activeId ?? ""}
        onChange={(e) => selectProfile(e.target.value)}
      >
        {none && <option value="">no profile — import a config</option>}
        {s.profiles.map((prof) => (
          <option key={prof.id} value={prof.id}>
            {prof.name}
          </option>
        ))}
      </Select>
      {/* plan #52 task 05 pilot: @idnet/ui Button — variant "primary" + the app-local .big/.active classes via className render the same class list. */}
      <Button
        id="toggle"
        variant="primary"
        className={"big" + (up || busy ? " active" : "")}
        disabled={!up && (busy || none)}
        title={!up && none ? "import a config first" : undefined}
        onClick={() => {
          if (up && !switchTo) api("/api/disconnect", { method: "POST" }).catch((e) => toast((e as Error).message, true));
          else void doConnect();
        }}
      >
        {switchTo ? `Connect with ${sel!.name}` : up ? "Disconnect" : busy ? "Connecting…" : "Connect"}
      </Button>
    </div>
  );
}
