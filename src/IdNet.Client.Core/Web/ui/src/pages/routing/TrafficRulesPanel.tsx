// The Routing page's Traffic rules sub-tab (plan traffic-rules-app-groups — the old Rules and Apps sub-tabs merged): ONE Save / Discard
// bar for the whole sub-tab, then the read-only unmatched-traffic line (UnmatchedTargetLine — plan traffic-rules-switches moved it up
// from the domain rules: the target picked on the Connection page is the fallback of BOTH sections), then the App rules section
// (AppGroupsEditor — named "App rules" since plan traffic-rules-switches) above the domain rules
// (ExitRulesEditor), then one merged "how it works". Everything below the bar edits ONE store working set (app assignments, rules,
// the two off-lists and — plan traffic-rules-switches — the two section switches; static sections since plan static-exit-node-groups) — nothing persists until the bar's save, which issues ONE PUT /api/routing (App's saveTrafficRules; the server
// validates all parts together, so a 400 writes nothing). Save is enabled while anything is dirty and the stored mode is not Mesh only — on a host without per-destination routing
// (Android) that means app-rule edits, since the domain rules are inert there; discard (confirmed) restores everything from the last
// save. A thin composition: the bar, the unmatched line and the hint subscribe to their own tiny slices (a dirty FLIP, the default
// target + gateways, the platform), each editor to its own, so an edit re-renders only the editor it touches plus the bar when the
// dirty state flips. The nav dot + beforeunload guard live in UnsavedDot.
import { ApplyBadge, Button, Hint, Input, SectionHead, useConfirm } from "@idnet/ui";
import { useClient } from "../../client";
import { shallowEqual, useStore } from "../../store";
import { AUTO_TARGET, LOCAL_EXIT, isTrafficDirty, unmatchedTarget, unmatchedTargetLabel } from "../../utils";
import AppGroupsEditor from "./AppGroupsEditor";
import ExitRulesEditor from "./ExitRulesEditor";

function TrafficRulesBar() {
  const { d, saveTrafficRules } = useClient();
  const ask = useConfirm();
  const s = useStore((x) => ({ dirty: isTrafficDirty(x), mesh: x.routeMode === "mesh" }), shallowEqual);

  const discard = async () => {
    const ok = await ask({
      title: "Discard unsaved traffic rules?",
      message: "The app rules and the domain rules — every on/off switch, app and rule — go back to the last saved state; nothing else on this page changes.",
      confirmLabel: "discard",
      danger: true,
    });
    if (ok) d({ type: "discard-exit-edits" });
  };

  const meshSaveReason = "mesh only — traffic rules are kept, not applied; switch to Full tunnel to save them";
  return (
    <>
      {/* card-head unification (kit SectionHead): title left, the sub-tab's only save / discard right */}
      <SectionHead
        id="traffic-rules-bar"
        title={
          <>
            Traffic rules <ApplyBadge kind="on-save" />
          </>
        }
        actions={
          <>
            {s.dirty && (
              <Button id="discard-traffic-rules" variant="ghost" onClick={() => void discard()}>
                discard
              </Button>
            )}
            <Button
              id="save-traffic-rules"
              variant="primary"
              className={s.dirty ? "dirty" : undefined}
              title={s.mesh ? meshSaveReason : s.dirty ? "unsaved changes" : "nothing to save"}
              disabled={!s.dirty || s.mesh}
              onClick={() => void saveTrafficRules()}
            >
              save
            </Button>
          </>
        }
      />
      {/* plan #74: the Mesh-only block is a visible line under the bar, not only the tooltip (the tooltip stays) */}
      {s.mesh && (
        <p id="save-traffic-rules-reason" className="dim hint">
          {meshSaveReason}
        </p>
      )}
    </>
  );
}

// The read-only mirror of Full tunnel's unmatched-traffic target — picked (and stored) on the Connection page. Plan traffic-rules-switches:
// it moved out of the Domain rules section (ExitRulesEditor) to the top of the sub-tab, right under the bar, because the target is the
// fallback of App rules AND Domain rules. Same ids, label, value and title as before; shown in every state (Mesh only, a host without
// an app list) since it only mirrors. Its own tiny slice (the target + the gateways for the node's name) so a rule edit never
// re-renders it and a stats frame re-renders it only if the gateways change; a Connection page pick reaches it through the store.
function UnmatchedTargetLine() {
  const s = useStore((x) => ({ target: unmatchedTarget(x.exitDefault), gateways: x.st.gateways }), shallowEqual);
  return (
    <div id="unmatched-target" className="rows-grid">
      {/* plan #125 C2: the mirror line is a kit rows-grid — the label cell and the read-only control cell share the kit tracks */}
      <label htmlFor="exit-default" className="dim row-label">
        unmatched traffic → <span>(picked on the Connection page)</span>
      </label>
      <span className="row-cell">
      <Input
        id="exit-default"
        readOnly
        spellCheck="false"
        value={unmatchedTargetLabel(s.target, s.gateways)}
        title={s.target === AUTO_TARGET ? "auto — the first available exit-node" : s.target === LOCAL_EXIT ? "this device's own internet — direct, outside the mesh" : `node ${s.target}`}
      />
      </span>
    </div>
  );
}

// The one "how it works" for both sections (it replaced the Rules tab's hint and the Apps tab's per-OS hints); the app paragraph
// follows the host: Linux (menu apps, live edits while app rules are on), macOS (plan macos-app-groups: per-connection attribution — new
// connections only, background downloads may escape it, CLI tools by path; Safari/WebKit attributed via the kernel's socket delegation,
// verified on macOS 26.6.2 per plan #45), a per-app tunnel (Android: next connect, outside the
// tunnel), or none.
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
      rules come first: every app assigned to an exit-node section sends ALL its traffic that section's way — through its exit node (an
      offline node falls back to the domain rules, then the picked target) or straight out this device's own internet — even to a domain
      whose rule says otherwise. Apps in the “follow the Connection page target” bucket (hosts that cannot pick a node per app) use the
      tunnel without a node of their own. Then the domain rules: regex rules on this machine's DNS answers (the client observes its own
      resolver while at least one rule exists), tried in table order — the first match sends the traffic through its section's exit-node
      or, with “this device”, out your own internet; a gateway that is offline simply never matches. Both editors list one static section
      per exit node — the sections ARE the exit nodes (“this device” included), so there is nothing to create, rename or delete;
      “+ add” inside a section writes straight into its block.
      Each section and each gateway's block has
      its own “on” switch: switched off, it keeps its apps or rules — stored and editable — but none of them apply until it is switched
      back on and saved.{" "}
      {p.linux ? (
        <>
          Apps come from the application menu; apps started from a terminal need <code>idnet-client-linux run &lt;id&gt;</code> to be
          recognised. “This device” apps leave directly but still reach the mesh. Turning app rules on or off (any assigned app vs
          none) applies at the next connect; changing them while on applies within a few seconds to new connections — open connections
          stay where they are.{" "}
        </>
      ) : p.macos ? (
        <>
          <span id="traffic-hint-macos">
            App rules apply to new connections; system background downloads may not be attributed to their app (Safari/WebKit are); CLI
            tools can be added by path.
          </span>{" "}
          Apps come from the Applications folders. Changes apply within a few seconds to new connections — open connections stay where
          they are{p.appLocal ? "; turning app rules on or off (any assigned app vs none) applies at the next connect" : ""}.{" "}
        </>
      ) : p.apps && p.localExit !== true ? (
        <>
          Only apps with a launcher icon are listed. Which apps use the tunnel applies at the next connect; “this device” apps stay outside
          the tunnel and cannot reach the mesh. An app's exit-node change reaches new connections at once (Android 10 or newer). Domain
          rules are kept here but not applied — this device has no per-destination routing.{" "}
        </>
      ) : (
        <>App rules need an app list, which this device does not offer — only the domain rules apply here.{" "}</>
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
      <UnmatchedTargetLine />
      <AppGroupsEditor />
      <ExitRulesEditor />
      <TrafficRulesHint />
    </>
  );
}
