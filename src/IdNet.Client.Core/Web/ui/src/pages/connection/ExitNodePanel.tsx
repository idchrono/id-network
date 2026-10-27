// The Connection page's Exit Node panel. What the picker means follows the stored route mode (plan route-mode-selector):
// Full tunnel / App split — the exit node all (or the selected apps') traffic leaves through: "auto" or a mesh node, never
// "this device" (the engine rejects it outside Domain routing). Domain routing — the target for traffic NO rule matches:
// "this device (direct)" first (also what an unset ExitNodes.Default means) or a node; a pick is PERSISTED as that default
// (PUT /api/routing { exitNodes: { default } }, null = direct) and live-selected. Mesh only — no panel, the dim hint instead.
// Shown only while connected; the full explanation lives in a collapsed Hint, not inline.
import Hint from "../../components/Hint";
import { useClient } from "../../client";
import { shallowEqual, useStore } from "../../store";
import { LOCAL_EXIT, domainTarget, domainTargetLabel, gatewayLabel, gatewayStatusLine, localExitSupported } from "../../utils";
import { MESH_ONLY_HINT } from "./meshOnly";

export default function ExitNodePanel() {
  const { d, api, toast, selectGateway } = useClient();
  const s = useStore((x) => ({ st: x.st, routeMode: x.routeMode, exitDefault: x.exitDefault }), shallowEqual);

  const st = s.st;
  const up = st.state === "connected";
  const gateways = st.gateways || [];
  const active = st.activeGateway || null;
  const meshOnlySet = s.routeMode === "mesh";
  // Domain routing as the next connect runs it: a host without per-destination routing degrades it to full tunnel, so its
  // picker stays the full-tunnel one (no "this device" entry that the engine would refuse).
  const domains = s.routeMode === "domains" && localExitSupported(st.platform);
  // In Domain routing the panel is also where "this device" is picked — so it shows even with zero mesh gateways there.
  const panelVisible = up && !meshOnlySet && (gateways.length > 0 || domains);

  const target = domainTarget(st, s.exitDefault); // Domain routing: live pick of a domain session > stored default > direct
  const offlineDefault = domains && target !== LOCAL_EXIT && !gateways.some((g) => g.nodeId === target) ? target : null; // keep a stored, currently offline node renderable
  const gwSelectValue = domains ? target : active && gateways.some((g) => g.nodeId === active) ? active : "";
  const gatewayStatus = domains ? `unmatched traffic → ${domainTargetLabel(target, gateways)}` : gatewayStatusLine(st); // the latter is shared with the status hero's exit line
  const label = domains ? "Unmatched traffic goes to" : s.routeMode === "apps" ? "The selected apps go through" : "All traffic goes through";

  // Domain routing: persist the target first (the next connect's default, never written in Full/App split), then live-select it
  // — but only into a session that itself runs Domain routing; a session in another mode keeps its pick until it reconnects.
  const pickDomainTarget = async (id: string) => {
    const def = id === LOCAL_EXIT ? null : id;
    try {
      await api("/api/routing", { method: "PUT", body: JSON.stringify({ exitNodes: { default: def } }) });
      d({ type: "routing-patch", patch: { exitDefault: def ?? "" } });
    } catch (e) {
      toast((e as Error).message, true);
      return;
    }
    if (st.routeMode && st.routeMode !== "domains") {
      toast(`unmatched traffic → ${domainTargetLabel(id, gateways)} — applies at the next connect`);
      return;
    }
    await selectGateway(id);
  };

  return (
    <>
      {/* mesh only: the panel is not rendered (same as while !panelVisible) with the dim hint in its place — the stored picks are untouched */}
      {panelVisible && (
        <section className="card-block" id="gateway-panel">
          {/* card-head unification: the .net-head pattern — title left (was a legacy uppercase h2), actions right via .spacer */}
          <div className="net-head">
            <h2>Exit Node</h2>
            {/* content diet: one-line label; the full explanation moved into the Hint at the bottom of the card */}
            <label htmlFor="gateway-select" className="dim">
              {label}
            </label>
            <span className="spacer"></span>
          </div>
          <div className="conn-row">
            <select
              id="gateway-select"
              aria-label={label}
              title={label}
              value={gwSelectValue}
              onChange={(e) => {
                const v = e.target.value;
                if (domains) void pickDomainTarget(v);
                else void selectGateway(v || null);
              }}
            >
              {domains ? <option value={LOCAL_EXIT}>this device (direct)</option> : <option value="">auto (first available)</option>}
              {gateways.map((g) => (
                <option key={g.nodeId} value={g.nodeId}>
                  {g.name || g.nodeId?.slice(0, 8) || g.nodeId} ({g.overlayIp || ""})
                </option>
              ))}
              {offlineDefault && <option value={offlineDefault}>{gatewayLabel(offlineDefault, gateways)} (offline)</option>}
            </select>
          </div>
          <p id="gateway-status" className="dim mono">
            {gatewayStatus}
          </p>
          {domains && gateways.length === 0 && (
            <p id="gateways-empty" className="dim">
              no exit-nodes in the mesh right now — unmatched traffic goes out via this device's own internet.
            </p>
          )}
          {domains ? (
            <Hint>
              Domain routing: domains matched by a rule (the Routing page) leave through that rule's exit-node; everything else goes to the target picked here — this
              device's own internet (direct, the default) or a mesh exit-node. The pick is stored and also used by the next connect.
            </Hint>
          ) : (
            <Hint>Select which exit-node {s.routeMode === "apps" ? "the selected apps' traffic goes" : "all traffic goes"} through — auto picks the first available one. Applies to the live session right away.</Hint>
          )}
        </section>
      )}
      {meshOnlySet && <p className="dim hint">{MESH_ONLY_HINT}</p>}
    </>
  );
}
