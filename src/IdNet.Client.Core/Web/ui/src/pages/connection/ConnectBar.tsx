// THE primary action of the Connection page, hoisted out of the card into a slim sub-bar under the hero (plan dashboard-redesign item 13):
// at ≥1200px it sticks to the viewport top while scrolling so Connect/Disconnect never scrolls away. It owns #profile-select + #toggle,
// since plan #74 also the Exit-node target picker (#gateway-select, the live switch of a connected session belongs next to the primary
// action) — the machine-wide Advanced setting lines stay collapsed in ConnectionCard below, and ProfilesTable stays a sibling of that
// card (the 1 Hz stats frames must not re-render it). The picker keeps its own store subscription and mounts memo()'d, so a frame this
// bar follows re-renders it only through its own selector. With no profile at all (plan import-only-profiles #20: nothing is seeded, a
// profile comes only from an import) the select holds just a placeholder option and the toggle cannot connect — a live session can still
// be disconnected, and the machine-wide lines incl. the picker stay hidden until the first import (plan state-to-action #72).
import { memo } from "react";
import { Button, Select } from "@idnet/ui";
import { useClient } from "../../client";
import { useConnectBarHeight } from "../../hooks/useConnectBarHeight";
import { useSelectProfile } from "../../hooks/useSelectProfile";
import { shallowEqual, useStore } from "../../store";
import ExitNodeSetting from "./ExitNodeSetting";

// plan #74: a prop-less-by-value memo (the "picker" string is stable) — this bar's re-renders never reach the picker; its own store
// subscription still re-renders it on a state frame, exactly like ConnectionCard's memo()'d status half does
const ExitNodePicker = memo(ExitNodeSetting);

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
  // plan #92: the compact fixed bar feeds --connect-bar-h from its measured height (a long "Connect with <name>" wraps the
  // picker under and grows the bar past the 60 px fallback); the ref adds no DOM, the hook is inert where ResizeObserver is absent
  const barRef = useConnectBarHeight<HTMLDivElement>();

  return (
    <div ref={barRef} className="conn-primary connect-bar" id="connect-bar">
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
      {/* plan #74: the Exit-node select line joins the bar (hidden with the other machine-wide lines until the first profile exists);
          its status/hint lines stay in the Connection card. Sticky-bar geometry on touch pointers is a manual check. */}
      {!none && <ExitNodePicker part="picker" />}
    </div>
  );
}
