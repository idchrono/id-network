// The Connection card's "Exit node" setting line — since plan full-tunnel-app-domain-rules Full tunnel's TARGET picker: where traffic goes
// that neither an app group nor a domain rule (both on the Routing page's Traffic rules, plan traffic-rules-app-groups) claims. Options: "auto (first
// available)", the mesh exit-nodes, and "this device (direct)" where the host can send traffic out its own internet — per-destination
// routing (platform.localExit) or a per-app VPN (platform.apps; on Android "this device" means only the selected apps use the tunnel).
// A pick is PERSISTED first as ExitNodes.Default (PUT /api/routing { exitNodes: { default } }: null = auto, "local", a node id), then
// live-selected (POST /api/gateway/select) when a Full-tunnel session runs; a host that bakes the VPN's shape at connect answers
// "applies at the next connect" instead (the select thunk toasts that). Mesh only — no line, the dim hint instead. The full
// explanation lives in a collapsed Hint, not inline.
// Plan exit-node-picker-in-connection-card: this was the separate Exit Node card (a section.card-block with its own .net-head and "Exit Node"
// h2, pinned to column 2 of the wide grid). It is now a fragment ConnectionCard mounts as the last child of its .conn-settings, right
// under Transport: a label.conn-setting "Exit node" wrapping #gateway-select (the label names the select — no aria-label of its own),
// then #gateway-status / #gateway-local-hint / #gateways-empty as dim hint lines (like #route-mode-desc) and the Hint. No ApplyBadge:
// the pick is live in a connected Full-tunnel session but next-connect on Android boundary crossings, so a fixed glyph would lie — the
// status line and the toasts say which. It stays its own component with its own store subscription (the state frame) and ConnectionCard
// mounts it memo()'d, so the card's 1 Hz DNS-mode line never re-renders it and a state frame never re-renders the card.
import Hint from "../../components/Hint";
import { useClient } from "../../client";
import { shallowEqual, useStore } from "../../store";
import { AUTO_TARGET, LOCAL_EXIT, gatewayLabel, gatewayStatusLine, localTargetOffered, unmatchedTarget, unmatchedTargetLabel } from "../../utils";
import { MESH_ONLY_HINT } from "./meshOnly";

// the old visible label ("Unmatched traffic goes to") survives as the line's tooltip; the line itself reads "Exit node"
const TITLE = "Full tunnel: where unmatched traffic goes — traffic no app group or domain rule claims";

export default function ExitNodeSetting() {
  const { d, api, toast, selectGateway } = useClient();
  const s = useStore((x) => ({ st: x.st, routeMode: x.routeMode, exitDefault: x.exitDefault }), shallowEqual);

  const st = s.st;
  const up = st.state === "connected";
  const gateways = st.gateways || [];
  const meshOnlySet = s.routeMode === "mesh";
  const localOffered = localTargetOffered(st.platform);
  const appsOnlyLocal = localOffered && st.platform?.localExit !== true; // Android: "this device" = only the selected apps use the tunnel

  const target = unmatchedTarget(s.exitDefault);
  // keep a stored target renderable: a currently offline node, or "this device" stored where this host cannot offer it
  const offlineDefault = target !== AUTO_TARGET && target !== LOCAL_EXIT && !gateways.some((g) => g.nodeId === target) ? target : null;
  const showLocal = localOffered || target === LOCAL_EXIT;
  // auto: what the live session actually picked (shared with the status hero's exit line); an explicit target: that target
  const live = target === AUTO_TARGET ? gatewayStatusLine(st) : "";
  const gatewayStatus = live || `unmatched traffic → ${unmatchedTargetLabel(target, gateways)}`;
  // a live session that applies the pick right away: Full tunnel (an old backend without st.routeMode: not mesh only), not an exit node
  const liveFull = up && !st.exitNode && (st.routeMode ? st.routeMode === "full" : !st.meshOnly);

  const pickTarget = async (id: string) => {
    const def = id === AUTO_TARGET ? null : id;
    try {
      await api("/api/routing", { method: "PUT", body: JSON.stringify({ exitNodes: { default: def } }) });
      d({ type: "routing-patch", patch: { exitDefault: def ?? "" } });
    } catch (e) {
      toast((e as Error).message, true);
      return;
    }
    if (!liveFull) {
      toast(`unmatched traffic → ${unmatchedTargetLabel(id, gateways)} — applies at the next connect`);
      return;
    }
    await selectGateway(def);
  };

  // mesh only: no Exit node line, the dim hint takes its place under Transport — the stored target is untouched and reappears with Full tunnel
  if (meshOnlySet) {
    return <p className="dim hint">{MESH_ONLY_HINT}</p>;
  }

  return (
    <>
      <label htmlFor="gateway-select" className="conn-setting" title={TITLE}>
        Exit node{" "}
        <select id="gateway-select" value={target} onChange={(e) => void pickTarget(e.target.value)}>
          <option value={AUTO_TARGET}>auto (first available)</option>
          {gateways.map((g) => (
            <option key={g.nodeId} value={g.nodeId}>
              {g.name || g.nodeId?.slice(0, 8) || g.nodeId} ({g.overlayIp || ""})
            </option>
          ))}
          {offlineDefault && <option value={offlineDefault}>{gatewayLabel(offlineDefault, gateways)} (offline)</option>}
          {showLocal && (
            <option
              value={LOCAL_EXIT}
              disabled={!localOffered}
              title={
                !localOffered
                  ? `not available on ${st.platform?.name || "this device"}${st.platform?.localExitReason ? ` — ${st.platform.localExitReason.trim()}` : ""}`
                  : appsOnlyLocal
                    ? "only the selected apps use the tunnel"
                    : "this device's own internet — direct, outside the mesh"
              }
            >
              this device (direct)
            </option>
          )}
        </select>
      </label>
      {/* the status keeps its mono look (like #dns-mode-line); the other two are plain dim hint lines like #route-mode-desc */}
      <p id="gateway-status" className="dim hint mono">
        {gatewayStatus}
      </p>
      {appsOnlyLocal && (
        <p id="gateway-local-hint" className="dim hint">
          this device (direct): only the selected apps use the tunnel
        </p>
      )}
      {up && gateways.length === 0 && target !== LOCAL_EXIT && (
        <p id="gateways-empty" className="dim hint">
          no exit-nodes in the mesh right now — traffic for the tunnel has nowhere to leave.
        </p>
      )}
      <Hint>
        Full tunnel decides in a fixed order (Routing → Traffic rules): an app in an app group sends all its traffic the group's way — through its
        exit-node or straight out this device; otherwise a matching domain rule sends it through that rule's exit-node or straight out this device;
        everything else goes to the target picked here — auto (the first available exit-node), a mesh exit-node, or this device's own internet (direct).
        The pick is stored and also used by the next connect; a live session switches right away.
      </Hint>
    </>
  );
}
