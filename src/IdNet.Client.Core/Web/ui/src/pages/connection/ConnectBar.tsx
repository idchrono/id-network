// THE primary action of the Connection page, hoisted out of the card into a slim sub-bar under the hero (plan dashboard-redesign item 13):
// at ≥1200px it sticks to the viewport top while scrolling so Connect/Disconnect never scrolls away. It owns the profile label
// (#profile-label) + #toggle, since plan #74 also the Exit-node target picker (#gateway-select — the target saves and applies at the
// next connect, spec #347, and belongs next to the primary action) — the machine-wide Advanced setting lines stay collapsed in ConnectionCard below, and the
// device's ONE profile (#351) is named statically on the ProfileCard beside it. The picker keeps its own store subscription and mounts
// memo()'d, so a frame this bar follows re-renders it only through its own selector. With no profile at all (plan import-only-profiles #20: nothing
// is seeded, a profile comes only from an import) the label shows a
// "no profile yet" placeholder and the toggle cannot connect — a live session can still
// be disconnected, and the machine-wide lines incl. the picker stay hidden until the first import (plan state-to-action #72).
import { memo } from "react";
import { Button } from "@idnet/ui";
import { useClient } from "../../client";
import { useConnectBarHeight } from "../../hooks/useConnectBarHeight";
import { shallowEqual, useStore } from "../../store";
import ExitNodeSetting from "./ExitNodeSetting";

// plan #74: a prop-less-by-value memo (the "picker" string is stable) — this bar's re-renders never reach the picker; its own store
// subscription still re-renders it on a state frame, exactly like ConnectionCard's memo()'d status half does
const ExitNodePicker = memo(ExitNodeSetting);

export default function ConnectBar() {
  const { api, toast, doConnect } = useClient();
  const s = useStore((x) => ({ st: x.st, profiles: x.profiles }), shallowEqual);

  const up = s.st.state === "connected";
  const busy = s.st.state === "connecting";
  const none = s.profiles.length === 0;
  // #351: the store holds the device's ONE profile — the label names it; with a live session whose label differs
  // (the profile was re-imported mid-session) the toggle names the switch itself ("Connect with <name>").
  const sel = s.profiles[0];
  const switchTo = up && !!s.st.profile && !!sel && sel.name !== s.st.profile;
  // plan #92: the compact fixed bar feeds --connect-bar-h from its measured height (a long "Connect with <name>" wraps the
  // picker under and grows the bar past the 60 px fallback); the ref adds no DOM, the hook is inert where ResizeObserver is absent
  const barRef = useConnectBarHeight<HTMLDivElement>();

  return (
    <div ref={barRef} className="conn-primary connect-bar" id="connect-bar">
      {/* #351: the bar names the device's ONE profile as static text (the ProfileCard beside it carries the re-import door);
          with no profile at all it names the absence the same way the old placeholder option did */}
      <span id="profile-label" className="profile-label" title={none ? undefined : "the device's profile — re-import on the Profile card"}>
        {none ? "no profile yet" : sel!.name}
      </span>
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
      {!none && <><ExitNodePicker part="picker" /><ExitNodePicker part="status" /></>}
    </div>
  );
}
