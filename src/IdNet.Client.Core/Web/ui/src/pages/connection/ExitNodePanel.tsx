// The Connection page's Exit Node panel: pick the exit-node that unmatched traffic follows — or this device itself
// (plan local-exit-node). Shown only while connected. The full explanation lives in a collapsed Hint, not inline.
import { LocalExitOption } from "../../components/GatewayOptions";
import Hint from "../../components/Hint";
import { useClient } from "../../client";
import { shallowEqual, useStore } from "../../store";
import { LOCAL_EXIT, gatewayStatusLine, localExitSupported } from "../../utils";
import { MESH_ONLY_HINT } from "./meshOnly";

export default function ExitNodePanel() {
  const { selectGateway } = useClient();
  const s = useStore((x) => ({ st: x.st, fullTunnel: x.fullTunnel }), shallowEqual);

  const st = s.st;
  const up = st.state === "connected";
  const gateways = st.gateways || [];
  const active = st.activeGateway || null;
  // Plan local-exit-node: the panel is also where you pick "this device" — so it shows even with zero mesh gateways when this OS can do per-destination routing.
  const panelVisible = up && (gateways.length > 0 || localExitSupported(st.platform));
  const meshOnlySet = !s.fullTunnel;

  const gwSelectValue = active && (active === LOCAL_EXIT || gateways.some((g) => g.nodeId === active)) ? active : "";
  const gatewayStatus = gatewayStatusLine(st); // shared with the status hero's exit line

  return (
    <>
      {/* plan mesh-only-mode: while the setting is off the panel is not rendered (same as while !panelVisible) with the
          dim hint in its place — the stored exit-node pick is untouched */}
      {panelVisible && !meshOnlySet && (
        <section className="card-block" id="gateway-panel">
          {/* card-head unification: the .net-head pattern — title left (was a legacy uppercase h2), actions right via .spacer */}
          <div className="net-head">
            <h2>Exit Node</h2>
            {/* content diet: one-line label; the full explanation moved into the Hint at the bottom of the card */}
            <span className="dim">the exit unmatched traffic follows</span>
            <span className="spacer"></span>
          </div>
          <div className="conn-row">
            <select
              id="gateway-select"
              aria-label="exit node"
              title="exit node"
              value={gwSelectValue}
              onChange={(e) => {
                const nodeIdHex = e.target.value || null;
                void selectGateway(nodeIdHex); // the server accepts the "local" sentinel without a gateway check (plan local-exit-node)
              }}
            >
              <option value="">auto (first available)</option>
              <LocalExitOption platform={st.platform} />
              {gateways.map((g) => (
                <option key={g.nodeId} value={g.nodeId}>
                  {g.name || g.nodeId?.slice(0, 8) || g.nodeId} ({g.overlayIp || ""})
                </option>
              ))}
            </select>
          </div>
          <p id="gateway-status" className="dim mono">
            {gatewayStatus}
          </p>
          {gateways.length === 0 && (
            <p id="gateways-empty" className="dim">
              no exit-nodes in the mesh right now — traffic can still go out via this device's own internet.
            </p>
          )}
          <Hint>Select which exit-node to route traffic through — or this device itself (own internet). Per-domain rules take precedence; unmatched traffic follows this pick.</Hint>
        </section>
      )}
      {meshOnlySet && <p className="dim hint">{MESH_ONLY_HINT}</p>}
    </>
  );
}
