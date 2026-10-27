// The Routing page's Apps sub-tab (plan full-tunnel-app-domain-rules; the successor of the Connection page's AppsCard — plan
// android-web-ui-parity task 09, extended to Linux by plan linux-per-app-split-tunnel): the apps whose traffic goes through the
// tunnel in every Full-tunnel session, ahead of the domain rules (a selected app beats even a rule that says "this device").
// The panel lists ONLY the selected apps (label + id + remove); the host's whole inventory renders only inside the "+ add app"
// picker (AddAppModal). Add/remove save at once via PUT /api/routing { allowedApps } — optimistic, reverted + toasted on failure.
// When it applies differs per OS: Android bakes AddAllowedApplication into VpnService.Builder.Establish, so every change waits
// for the NEXT connect; Linux installs/removes its packet-marking rules at connect (turning the list on/off → next connect) but
// re-reads the list while it is on (editing it → the selected apps' NEW connections within seconds, no reconnect).
// Gated strictly on /api/state.platform.apps === true (the host registered an app inventory): otherwise the panel shows the host's
// reason (platform.appsReason, else a generic line) and fetches NOTHING — /api/apps answers 404 on hosts without the capability.
// With the capability, /api/apps is fetched once, the first time the sub-tab is actually shown (labels + the picker); a failed
// enumeration leaves the selected ids without labels. Inert (dim MESH_ONLY_HINT, buttons disabled) in Mesh only.
import { useEffect, useState } from "react";
import ApplyBadge from "../../components/ApplyBadge";
import Hint from "../../components/Hint";
import { TrashIcon } from "../../components/icons";
import { useClient } from "../../client";
import { shallowEqual, useStore } from "../../store";
import type { AppEntry, AppsResponse } from "../../types";
import { LOCAL_EXIT, unmatchedTarget } from "../../utils";
import { MESH_ONLY_HINT } from "../connection/meshOnly";
import AddAppModal from "./AddAppModal";

const NO_APPS_REASON = "app selection is not available on this device";

export default function AppsPanel() {
  const { d, api, toast, getState } = useClient();
  const s = useStore(
    (x) => ({
      // THE gate — the capability flag, not the OS name (no flag: false, absent, old backend)
      enabled: x.st.platform?.apps === true,
      reason: x.st.platform?.appsReason?.trim() || NO_APPS_REASON,
      // Wording only: Linux applies edits live while the list is on; Android (and anything else) keeps the next-connect story.
      isLinux: String(x.st.platform?.name || "").toLowerCase() === "linux",
      // Android (no per-destination routing) with "this device" as the unmatched target: only the selected apps use the VPN at all,
      // so an empty list connects mesh only — the warning below says so.
      appsOnlyTarget: x.st.platform?.localExit !== true && unmatchedTarget(x.exitDefault) === LOCAL_EXIT,
      mesh: x.routeMode === "mesh",
      shown: x.page === "routing" && x.routingSub === "apps",
      allowed: x.allowedApps,
    }),
    shallowEqual,
  );
  const [inventory, setInventory] = useState<AppEntry[] | null>(null); // null until /api/apps answers (or fails)
  const [failed, setFailed] = useState(false);
  const [picking, setPicking] = useState(false);

  // Fetched once, the first time the sub-tab is visible on a capable host — never without platform.apps === true.
  const wantInventory = s.enabled && s.shown && inventory === null && !failed;
  useEffect(() => {
    if (!wantInventory) return;
    let dead = false;
    api<AppsResponse>("/api/apps")
      .then((r) => !dead && setInventory(r.apps || []))
      .catch(() => !dead && setFailed(true)); // the selected ids still render, just without labels
    return () => {
      dead = true;
    };
  }, [api, wantInventory]);

  // Optimistic save mirroring the API contract: patch the store, PUT the whole list, revert + toast on failure. The previous list is
  // read from the store at click time (not the render's snapshot) so quick successive picks in the modal never drop one another.
  const save = async (next: string[]) => {
    const prev = getState().allowedApps;
    d({ type: "routing-patch", patch: { allowedApps: next } });
    try {
      await api("/api/routing", { method: "PUT", body: JSON.stringify({ allowedApps: next }) });
      const count = `${next.length} app${next.length === 1 ? "" : "s"}`;
      if (s.isLinux && prev.length > 0 && next.length > 0) {
        toast(`${count} will use the tunnel — their new connections switch within a few seconds`); // edit while on: live
      } else if (next.length) {
        toast(`${count} will use the tunnel — applies at the next connect`);
      } else {
        toast(s.appsOnlyTarget ? "no apps selected — the next connect reaches only the mesh, internet goes direct" : "no apps selected — applies at the next connect");
      }
    } catch (e) {
      d({ type: "routing-patch", patch: { allowedApps: prev } }); // the list never lies about state
      toast((e as Error).message, true);
    }
  };
  const add = (id: string) => {
    const cur = getState().allowedApps;
    if (!cur.includes(id)) void save([...cur, id]);
  };
  const remove = (id: string) => void save(getState().allowedApps.filter((p) => p !== id));

  if (!s.enabled) {
    return (
      <div id="apps-panel">
        <p id="apps-unavailable" className="dim hint">
          {s.reason}
        </p>
      </div>
    );
  }

  const labels = new Map((inventory ?? []).map((a) => [a.package, a.label]));

  return (
    <div id="apps-panel">
      <div className="net-head">
        <h2>
          Apps through the tunnel
          {/* Linux: turning the list on/off waits for the next connect, editing it while on applies live — the hint says which is which */}
          <ApplyBadge kind="next-connect" />
          {s.isLinux && <ApplyBadge kind="live" />}
        </h2>
        <span className="spacer"></span>
        <button id="add-app" className="ghost" disabled={s.mesh} onClick={() => setPicking(true)}>
          + add app
        </button>
      </div>
      {s.mesh && (
        <p id="apps-inert" className="dim hint">
          {MESH_ONLY_HINT}
        </p>
      )}
      {/* an empty list with "this device" as the target must be impossible to miss (the connect falls back to mesh only) */}
      {s.appsOnlyTarget && s.allowed.length === 0 && (
        <p id="apps-empty-warning" className="warn-text">
          no apps selected — only the mesh is reachable, internet goes direct
        </p>
      )}
      <ul id="apps-list" className="apps-list conn-settings" aria-label="apps selected for the tunnel">
        {s.allowed.length === 0 && <li className="dim">no apps selected</li>}
        {s.allowed.map((id) => {
          const label = labels.get(id); // gone from the inventory (uninstalled) or no inventory at all → the id alone
          return (
            <li key={id} className="conn-setting" data-app={id}>
              {label !== undefined && <span>{label}</span>}
              <span className="dim mono">{id}</span>
              <button id={"app-remove-" + id} className="danger" aria-label={`remove ${label ?? id}`} title={`remove ${label ?? id} from the tunnel`} disabled={s.mesh} onClick={() => remove(id)}>
                <TrashIcon />
              </button>
            </li>
          );
        })}
      </ul>
      {s.isLinux ? (
        <Hint>
          Selected apps send ALL their traffic through the tunnel in Full tunnel and beat the domain rules — even a domain whose rule says
          "this device". Everything else follows the rules and the unmatched-traffic target. Apps come from the application menu; apps
          started from a terminal need <code>idnet-client-linux run &lt;id&gt;</code> to be recognised. Turning the list on or off applies
          at the next connect; changing it while on applies live (already-open connections stay where they are).
        </Hint>
      ) : (
        <Hint>
          Selected apps send ALL their traffic through the tunnel in Full tunnel and beat the domain rules. Only apps with a launcher icon
          are listed. With an exit node (or auto) as the unmatched-traffic target every app uses the tunnel anyway; with "this device"
          only the selected apps do. Applies at the next connect.
        </Hint>
      )}
      {picking && <AddAppModal inventory={inventory} selected={s.allowed} failed={failed} onAdd={add} onClose={() => setPicking(false)} />}
    </div>
  );
}
