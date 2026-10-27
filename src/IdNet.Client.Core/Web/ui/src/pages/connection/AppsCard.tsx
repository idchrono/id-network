// The per-app tunnel access card (plan android-web-ui-parity task 09, extended to Linux by plan linux-per-app-split-tunnel): apps
// with checkboxes deciding WHOSE traffic enters the tunnel: the checked apps only, everything else keeps direct egress. Since plan
// route-mode-selector the card IS the "App split" route mode's list — it renders only while that mode is stored, and NOTHING checked
// no longer means "every app" (that is Full tunnel now): an App-split connect with an empty list runs mesh only, so the card warns.
// Persisted machine-wide in routing.json via PUT /api/routing { allowedApps } — switching modes never clears it.
// When it applies differs per OS: Android bakes AddAllowedApplication into VpnService.Builder.Establish, so every change waits
// for the NEXT connect; Linux installs/removes its packet-marking rules at connect (turning the list on/off → next connect) but
// re-reads the list while it is on (editing it → the selected apps' NEW connections within seconds, no reconnect).
// Gated strictly on /api/state.platform.apps === true (the host registered an app inventory) AND the stored route mode being "apps":
// otherwise this renders nothing AND fetches neither /api/apps nor anything else — the route answers 404 on hosts without the capability.
import { useEffect, useState } from "react";
import ApplyBadge from "../../components/ApplyBadge";
import Hint from "../../components/Hint";
import { useClient } from "../../client";
import { useStore } from "../../store";
import type { AppEntry, AppsResponse } from "../../types";

export default function AppsCard() {
  const { d, api, toast } = useClient();
  // THE gate — the capability flag, not the OS name (no flag: false, absent, old backend), plus the App split route mode: otherwise
  // nothing renders and nothing fetches.
  const enabled = useStore((s) => s.st.platform?.apps === true && s.routeMode === "apps");
  // Wording only: Linux applies edits live while the list is on; Android (and anything else) keeps the next-connect story.
  const isLinux = useStore((s) => String(s.st.platform?.name || "").toLowerCase() === "linux");
  const allowed = useStore((s) => s.allowedApps);
  const [apps, setApps] = useState<AppEntry[] | null>(null); // candidates fetched once per mount; null until the answer lands

  useEffect(() => {
    if (!enabled || apps !== null) return; // never reached without the capability: no /api/apps fetch while platform.apps isn't true
    let dead = false;
    api<AppsResponse>("/api/apps")
      .then((r) => !dead && setApps(r.apps || []))
      .catch(() => !dead && setApps([])); // a failed enumeration leaves an empty list — saved picks still render their checks below
    return () => {
      dead = true;
    };
  }, [api, enabled, apps]);

  // Optimistic checkbox save mirroring the API contract (the route-mode selector's pattern): patch the store, PUT the whole list,
  // revert + toast on failure. An empty result is a valid list too — App split then connects mesh only (the warning below).
  const toggle = async (pkg: string) => {
    const prev = allowed;
    const next = prev.includes(pkg) ? prev.filter((p) => p !== pkg) : [...prev, pkg];
    d({ type: "routing-patch", patch: { allowedApps: next } });
    try {
      await api("/api/routing", { method: "PUT", body: JSON.stringify({ allowedApps: next }) });
      const count = `${next.length} app${next.length === 1 ? "" : "s"}`;
      if (isLinux && prev.length > 0 && next.length > 0) {
        toast(`${count} will use the tunnel — their new connections switch within a few seconds`); // edit while on: live
      } else {
        toast(next.length ? `${count} will use the tunnel — applies at the next connect` : "no apps selected — the next connect reaches only the mesh, internet goes direct");
      }
    } catch (e) {
      d({ type: "routing-patch", patch: { allowedApps: prev } }); // the checkboxes never lie about state
      toast((e as Error).message, true);
    }
  };

  if (!enabled) return null;

  const selected = new Set(allowed);
  const summaryLine = allowed.length === 0 ? "no apps routed through the VPN" : `only ${allowed.length} app${allowed.length === 1 ? "" : "s"} routed through the VPN`;

  return (
    <section className="card-block" id="apps-card">
      <div className="net-head">
        <h2>Apps routed through the VPN</h2>
        <span className="spacer"></span>
        {/* Linux: turning the list on/off waits for the next connect, editing it while on applies live — the hint says which is which */}
        <ApplyBadge kind="next-connect" />
        {isLinux && <ApplyBadge kind="live" />}
      </div>
      {/* outside the collapsed body: an empty App split must be impossible to miss (the connect falls back to mesh only) */}
      {allowed.length === 0 && (
        <p id="apps-empty-warning" className="warn-text">
          no apps selected — only the mesh is reachable, internet goes direct
        </p>
      )}
      {/* content diet like the Updates card: a collapsed body keeps a long launcher list off the main view */}
      <details>
        <summary>{summaryLine}</summary>
        {apps === null ? (
          <p className="dim mono">loading apps…</p>
        ) : (
          <div className="apps-list conn-settings">
            {apps.map((a) => (
              <label key={a.package} htmlFor={"app-cb-" + a.package} className="conn-setting" title={a.package}>
                <input id={"app-cb-" + a.package} type="checkbox" checked={selected.has(a.package)} onChange={() => void toggle(a.package)} />{" "}
                {a.label} <span className="dim mono">{a.package}</span>
              </label>
            ))}
          </div>
        )}
        {isLinux ? (
          <Hint>
            Apps from the application menu. Checking specific apps routes ONLY their new connections through the tunnel — everything else keeps direct egress; with
            none checked only the mesh is reachable (pick Full tunnel to route every app). Apps started from a terminal need <code>idnet-client-linux run &lt;id&gt;</code> to be recognised. Turning the list on or off applies at the
            next connect; changing it while on applies live (already-open connections stay where they are).
          </Hint>
        ) : (
          <Hint>Only apps with a launcher icon are listed. Checking specific apps routes ONLY those through the tunnel — everything else keeps direct egress; with none checked only the mesh is reachable (pick Full tunnel to route every app). Applies at the next connect.</Hint>
        )}
      </details>
    </section>
  );
}
