// The Routing page's Traffic rules sub-tab (plan traffic-rules-app-groups — the old Rules and Apps sub-tabs merged): ONE Save / Discard
// bar for the whole sub-tab, then the app groups (AppGroupsEditor) above the domain rules (ExitRulesEditor), then one merged
// "how it works". Everything below the bar edits ONE store working set (app groups, domain groups, rules) — nothing persists until the
// bar's save, which issues ONE PUT /api/routing (App's saveTrafficRules; the server validates all parts together, so a 400 writes
// nothing). Save is enabled while anything is dirty and the stored mode is not Mesh only — on a host without per-destination routing
// (Android) that means app-group edits, since the domain rules are inert there; discard (confirmed) restores all three from the last
// save. A thin composition: the bar and the hint subscribe to their own tiny slices (a dirty FLIP, the platform), each editor to its
// own, so an edit re-renders only the editor it touches plus the bar when the dirty state flips. The nav dot + beforeunload guard live
// in UnsavedDot.
import ApplyBadge from "../../components/ApplyBadge";
import { useConfirm } from "../../components/Confirm";
import Hint from "../../components/Hint";
import { useClient } from "../../client";
import { shallowEqual, useStore } from "../../store";
import { isTrafficDirty } from "../../utils";
import AppGroupsEditor from "./AppGroupsEditor";
import ExitRulesEditor from "./ExitRulesEditor";

function TrafficRulesBar() {
  const { d, saveTrafficRules } = useClient();
  const ask = useConfirm();
  const s = useStore((x) => ({ dirty: isTrafficDirty(x), mesh: x.routeMode === "mesh" }), shallowEqual);

  const discard = async () => {
    const ok = await ask({
      title: "Discard unsaved traffic rules?",
      message: "The app groups, domain groups and rules go back to the last saved state; nothing else on this page changes.",
      confirmLabel: "discard",
      danger: true,
    });
    if (ok) d({ type: "discard-exit-edits" });
  };

  return (
    // card-head unification: the .net-head pattern — title left, the sub-tab's only save / discard right via .spacer
    <div id="traffic-rules-bar" className="net-head">
      <h2>
        Traffic rules <ApplyBadge kind="on-save" />
      </h2>
      <span className="dim">app groups first, then the domain rules — the rest goes to the target picked on the Connection page</span>
      <span className="spacer"></span>
      {s.dirty && (
        <button id="discard-traffic-rules" className="ghost" onClick={() => void discard()}>
          discard
        </button>
      )}
      <button
        id="save-traffic-rules"
        className={"primary" + (s.dirty ? " dirty" : "")}
        title={s.mesh ? "mesh only — traffic rules are kept, not applied; switch to Full tunnel to save them" : s.dirty ? "unsaved changes" : "nothing to save"}
        disabled={!s.dirty || s.mesh}
        onClick={() => void saveTrafficRules()}
      >
        save
      </button>
    </div>
  );
}

// The one "how it works" for both sections (it replaced the Rules tab's hint and the Apps tab's per-OS hints); the app paragraph
// follows the host: Linux (menu apps, live edits while app groups are on), macOS (plan macos-app-groups: per-connection attribution — new
// connections only, WebKit / background downloads may escape it, CLI tools by path), a per-app VPN (Android: next connect, outside the
// VPN), or none.
function TrafficRulesHint() {
  const p = useStore(
    (x) => ({
      apps: x.st.platform?.apps === true,
      localExit: x.st.platform?.localExit,
      linux: String(x.st.platform?.name || "").toLowerCase() === "linux",
      macos: x.st.platform?.name === "macOS" && x.st.platform?.apps === true,
      appLocal: x.st.platform?.appLocal === true,
    }),
    shallowEqual,
  );
  return (
    <Hint>
      Traffic rules apply in Full tunnel (the Routing mode on the Connection page; not in Mesh only) and decide in a fixed order. App
      groups come first: every app in a group sends ALL its traffic the group's way — through its exit node (an offline node falls back
      to the domain rules, then the picked target) or straight out this device's own internet — even to a domain whose rule says
      otherwise. A group still marked “follow the Connection page target” (moved over from the old app list) uses the tunnel without a
      node of its own. Then the domain rules: regex rules on this machine's DNS answers (the client observes its own resolver while at
      least one rule exists), tried in table order — the first match sends the traffic through its group's exit-node or, with “this
      device”, out your own internet; a gateway that is offline simply never matches. Rules are collected into named groups (one name +
      ONE exit-node per group, e.g. “Youtube Video”); deleting a group deletes its rules (or, for an app group, its apps) with it.
      Unmatched traffic goes to the target picked on the Connection page (auto, a node, or this device).{" "}
      {p.linux ? (
        <>
          Apps come from the application menu; apps started from a terminal need <code>idnet-client-linux run &lt;id&gt;</code> to be
          recognised. “This device” apps leave directly but still reach the mesh. Turning app groups on or off (any app in any group vs
          none) applies at the next connect; changing them while on applies within a few seconds to new connections — open connections
          stay where they are.{" "}
        </>
      ) : p.macos ? (
        <>
          <span id="traffic-hint-macos">
            App groups apply to new connections; Safari/WebKit and system background downloads may not be attributed to their app; CLI
            tools can be added by path.
          </span>{" "}
          Apps come from the Applications folders. Changes apply within a few seconds to new connections — open connections stay where
          they are{p.appLocal ? "; turning app groups on or off (any app in any group vs none) applies at the next connect" : ""}.{" "}
        </>
      ) : p.apps && p.localExit !== true ? (
        <>
          Only apps with a launcher icon are listed. Which apps use the VPN applies at the next connect; “this device” apps stay outside
          the VPN and cannot reach the mesh. A group's exit-node change reaches new connections at once (Android 10 or newer). Domain
          rules are kept here but not applied — this device has no per-destination routing.{" "}
        </>
      ) : (
        <>App groups need an app list, which this device does not offer — only the domain rules apply here.{" "}</>
      )}
      Nothing on this tab applies until you press save; domain rules then apply to the live session without reconnect. Stored locally (
      <code>~/.config/idnet/routing.json</code>); the CLI's <code>exit-rules</code> command edits the same file's domain rules.
    </Hint>
  );
}

export default function TrafficRulesPanel() {
  return (
    <>
      <TrafficRulesBar />
      <AppGroupsEditor />
      <ExitRulesEditor />
      <TrafficRulesHint />
    </>
  );
}
