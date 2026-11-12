// The Connection settings card (plan #146): the mock's machine-wide panel, composed from kit controls.
import { ApplyBadge, Button, SegmentedControl } from "@idnet/ui";
import { useClient } from "../../client";
import { decodeConnectError } from "../../connectErrors";
import { shallowEqual, useStore, type Transport } from "../../store";
import type { RouteMode } from "../../types";
import { ROUTE_MODES, nextConnectRouteMode, routeModeLabel, routeModePending } from "../../utils";
import ExitNodeSetting from "./ExitNodeSetting";
import { MESH_ONLY_HINT } from "./meshOnly";

const MODE_WORDS: Record<RouteMode, string> = {
  full: "full tunnel — selected apps and domain rules first, the rest to the target below",
  mesh: "mesh only — peers reachable by overlay IP, nothing else on this machine is touched",
};

export default function ConnectionSettings({ onImport }: { onImport: () => void }) {
  const { d, api, toast, getState } = useClient();
  const s = useStore(
    (x) => ({
      routeMode: x.routeMode,
      transport: x.transport,
      liveMode: x.st.routeMode,
      pending: routeModePending(x),
      next: nextConnectRouteMode(x),
      importFix: x.connectError != null && decodeConnectError(x.connectError)?.action === "import-config",
    }),
    shallowEqual,
  );

  const setRouteMode = async (next: RouteMode) => {
    const prev = s.routeMode;
    if (next === prev) return;
    d({ type: "routing-patch", patch: { routeMode: next } });
    try {
      await api("/api/routing", { method: "PUT", body: JSON.stringify({ routeMode: next }) });
      const fallback = next === "full" && nextConnectRouteMode(getState()) === "mesh";
      toast(`${MODE_WORDS[next]}; applies at the next connect` + (fallback ? " — unmatched traffic goes direct and no app uses the tunnel: only the mesh is reachable" : ""));
    } catch (e) {
      d({ type: "routing-patch", patch: { routeMode: prev } });
      toast((e as Error).message, true);
    }
  };

  const setTransport = async (next: Transport) => {
    const prev = s.transport;
    if (next === prev) return;
    d({ type: "routing-patch", patch: { transport: next } });
    try {
      await api("/api/routing", { method: "PUT", body: JSON.stringify({ transport: next }) });
      d({ type: "reconnect-pending", reason: "transport" });
      toast(next === "tcp"
        ? "transport TCP — all mesh traffic over one TCP link to the server; applies at the next connect"
        : "transport UDP — mesh traffic as UDP datagrams relayed by the server; applies at the next connect");
    } catch (e) {
      d({ type: "routing-patch", patch: { transport: prev } });
      toast((e as Error).message, true);
    }
  };

  return (
    <section className="card2 settings-card" id="settings-card">
      <div className="card2-head">
        <h3>Connection settings</h3>
        <span className="spacer"></span>
        <span className="dim small">machine-wide</span>
        <Button id="import-cfg" variant="ghost" className={s.importFix ? "cta-dim" : undefined} onClick={onImport}>import config</Button>
      </div>
      <div className="setting">
        <div className="setting-label">Routing mode <span className="help" title="What each mode does">?</span></div>
        <div className="setting-control">
          <SegmentedControl
            id="route-mode"
            ariaLabel="routing mode"
            ariaDescribedBy={["route-mode-desc", s.pending && s.liveMode && "route-mode-pending"].filter(Boolean).join(" ")}
            value={s.routeMode}
            options={ROUTE_MODES.map(({ mode, label }) => ({ value: mode, label, title: MODE_WORDS[mode] }))}
            onChange={(v) => void setRouteMode(v as RouteMode)}
          />
          <ApplyBadge kind="next-connect" />
        </div>
        <p id="route-mode-desc" className="setting-desc">{MODE_WORDS[s.routeMode]}</p>
        {s.pending && s.liveMode && (
          <p id="route-mode-pending" className="setting-desc dim">
            this session runs {routeModeLabel(s.liveMode)} — {routeModeLabel(s.next)}
            {s.next !== s.routeMode && " (unmatched traffic goes direct and no app uses the tunnel)"} applies at the next connect
          </p>
        )}
      </div>
      <div className="setting">
        <div className="setting-label">Transport <span className="help" title="UDP is the default. TCP helps where UDP is blocked or lossy.">?</span></div>
        <div className="setting-control">
          <SegmentedControl
            id="transport-select"
            ariaLabel="transport"
            value={s.transport}
            options={[{ value: "udp", label: "UDP" }, { value: "tcp", label: "TCP" }]}
            onChange={(v) => void setTransport(v as Transport)}
          />
          <ApplyBadge kind="next-connect" />
        </div>
        <p className="setting-desc">UDP is the default data plane. TCP sends mesh traffic over one link to the server.</p>
      </div>
      <div className="setting">
        <div className="setting-label">Exit node</div>
        <div className="setting-control">
          <ExitNodeSetting part="control" />
        </div>
        <div className="setting-desc"><ExitNodeSetting part="status" /></div>
      </div>
      <div className="apply-note">
        <b>Apply semantics:</b> routing mode and transport apply at the next connect. The exit node switches a live
        Full-tunnel session immediately.
      </div>
      <div className="settings-foot"><span className="dim small">Machine-wide · stored in routing.json</span></div>
      {s.routeMode === "mesh" && <p className="setting-desc">{MESH_ONLY_HINT}</p>}
    </section>
  );
}
