// The Connection card below the hoisted ConnectBar (plan dashboard-redesign item 13): a head row with "import config" — the only way
// to add a profile since plan import-only-profiles (#20) — then three stacked
// labelled setting lines (.conn-settings) — the Routing mode select (plan route-mode-selector, a native select with a #route-mode-desc line since
// plan route-mode-combobox; two options since plan full-tunnel-app-domain-rules: Full tunnel, which applies the selected apps and the domain
// rules and sends the rest to the Exit node line's target, and Mesh only) and Transport, each with its ApplyBadge, then Exit node — Full
// tunnel's unmatched-traffic target picker (ExitNodeSetting, its status/hint lines under it; MESH_ONLY_HINT in its place in Mesh only),
// moved here from its own Exit Node card by plan exit-node-picker-in-connection-card; then the DNS line (the summary/status lines live
// in the StatusHero above). A mid-session mode change is announced by the shell's reconnect banner (reconnectReasons) AND by the selector's
// own status line. ConnectionPage renders it inside the card as a sibling of ProfilesTable, so the 1 Hz DNS-mode line never re-renders the
// profile table; ExitNodeSetting keeps its own store subscription and is mounted memo()'d, so that line never re-renders the picker either
// and a state frame the picker follows never re-renders this card. With zero profiles (first run, plan state-to-action #72) the setting lines
// and the head's import button stay hidden — the card is then just ProfilesTable's single #profiles-empty onboarding block.
import { memo } from "react";
import { ApplyBadge, Button, SectionHead, Select } from "@idnet/ui";
import { useClient } from "../../client";
import { shallowEqual, useStore, type Transport } from "../../store";
import type { RouteMode } from "../../types";
import { ROUTE_MODES, dnsModeLineView, nextConnectRouteMode, routeModeLabel, routeModePending } from "../../utils";
import ExitNodeSetting from "./ExitNodeSetting";

// What each mode does — its option tooltip, the #route-mode-desc line (plan route-mode-combobox), and (with "applies at the next connect") the success toast.
const MODE_WORDS: Record<RouteMode, string> = {
  full: "full tunnel — selected apps and domain rules first, the rest to the target below",
  mesh: "mesh only — peers reachable by overlay IP, nothing else on this machine is touched",
};

// plan exit-node-picker-in-connection-card: a prop-less memo — this card's own re-renders (the DNS line, a routing patch) never reach the
// picker; its own store subscription still re-renders it on a state frame
const ExitNodeLine = memo(ExitNodeSetting);

export default function ConnectionCard({ onImport }: { onImport: () => void }) {
  const { d, api, toast, getState } = useClient();
  const s = useStore(
    (x) => ({
      routeMode: x.routeMode,
      transport: x.transport,
      liveMode: x.st.routeMode,
      pending: routeModePending(x), // the live session runs another mode than the next connect would
      next: nextConnectRouteMode(x),
      noProfiles: x.profiles.length === 0, // first run (plan state-to-action #72): one onboarding block, settings wait for the first profile
    }),
    shallowEqual,
  );
  // stats contributes just the DNS-mode line — selected as its rendered {text,warn}, so an unchanged line skips the render
  const dnsLine = useStore((x) => dnsModeLineView(x.stats?.dns), shallowEqual);

  // The Routing mode selector (plan route-mode-selector, replacing plan mesh-only-mode's "Full tunnel" checkbox): optimistic
  // pick, reverted + toasted on failure. Persisted machine-wide via PUT /api/routing { routeMode }; a live session keeps the
  // mode it connected with (applies at the NEXT connect) — the reconnect banner's "routing mode" reason is derived from that.
  const setRouteMode = async (next: RouteMode) => {
    const prev = s.routeMode;
    if (next === prev) return;
    d({ type: "routing-patch", patch: { routeMode: next } });
    try {
      await api("/api/routing", { method: "PUT", body: JSON.stringify({ routeMode: next }) });
      // the Android fallback (DesktopApp.ConnectRouteMode): "this device" with no SAVED app group using the tunnel connects mesh only — say so right away
      const fallback = next === "full" && nextConnectRouteMode(getState()) === "mesh";
      toast(`${MODE_WORDS[next]}; applies at the next connect` + (fallback ? " — unmatched traffic goes direct and no app group uses the tunnel: only the mesh is reachable" : ""));
    } catch (e) {
      d({ type: "routing-patch", patch: { routeMode: prev } }); // revert so the selector never lies about state
      toast((e as Error).message, true);
    }
  };
  // plan route-mode-combobox: the select is described by the mode's words, plus the pending line while it renders
  const describedBy = ["route-mode-desc", s.pending && s.liveMode && "route-mode-pending"].filter(Boolean).join(" ");

  // The UDP | TCP transport selector (plan tcp-data-transport): same optimistic flip-and-revert as the route-mode selector,
  // persisted machine-wide via PUT /api/routing { transport }. A live session keeps the transport it connected with, so a
  // mid-session change feeds the shell's reconnect banner (like a DNS save) instead of touching the session.
  const setTransport = async (next: Transport) => {
    const prev = s.transport;
    if (next === prev) return;
    d({ type: "routing-patch", patch: { transport: next } });
    try {
      await api("/api/routing", { method: "PUT", body: JSON.stringify({ transport: next }) });
      d({ type: "reconnect-pending", reason: "transport" }); // counts only while connected — an idle client applies it at the next connect anyway
      toast(
        next === "tcp"
          ? "transport TCP — all mesh traffic over one TCP link to the server; applies at the next connect"
          : "transport UDP — mesh traffic as UDP datagrams relayed by the server; applies at the next connect",
      );
    } catch (e) {
      d({ type: "routing-patch", patch: { transport: prev } }); // revert so the selector never lies about state
      toast((e as Error).message, true);
    }
  };

  return (
    <>
      <SectionHead
        title="Connection"
        actions={
          // plan state-to-action #72: with zero profiles the card shows the single #profiles-empty onboarding block below —
          // the head's import button joins it only once a profile exists, so first run has one CTA the eye lands on
          s.noProfiles ? undefined : (
            <Button id="import-cfg" variant="ghost" onClick={onImport}>
              import config
            </Button>
          )
        }
      />

      {/* the three machine-wide settings as stacked labelled lines (the primary action lives in ConnectBar above the card);
          hidden until the first profile exists — first run is the onboarding block, not a settings wall (plan state-to-action #72) */}
      {!s.noProfiles && (
        <div className="conn-settings">
          {/* plan route-mode-combobox (was plan route-mode-selector's radio group): one native select shaped like the Transport line;
              both modes run on every host (plan full-tunnel-app-domain-rules: what a host cannot do inside Full tunnel is explained where
              it is configured); #route-mode-desc spells out the stored mode — via aria-describedby */}
          <label htmlFor="route-mode" className="conn-setting" title="machine-wide, stored in routing.json — applies at the next connect">
            Routing mode{" "}
            <Select id="route-mode" value={s.routeMode} aria-describedby={describedBy} onChange={(e) => void setRouteMode(e.target.value as RouteMode)}>
              {ROUTE_MODES.map(({ mode, label }) => (
                <option key={mode} value={mode} title={MODE_WORDS[mode]}>
                  {label}
                </option>
              ))}
            </Select>{" "}
            <ApplyBadge kind="next-connect" />
          </label>
          <p id="route-mode-desc" className="dim hint">
            {MODE_WORDS[s.routeMode]}
          </p>
          {s.pending && s.liveMode && (
            <p id="route-mode-pending" className="dim hint">
              this session runs {routeModeLabel(s.liveMode)} — {routeModeLabel(s.next)}
              {s.next !== s.routeMode && " (unmatched traffic goes direct and no app group uses the tunnel)"} applies at the next connect
            </p>
          )}
          <label
            htmlFor="transport-select"
            className="conn-setting"
            title="machine-wide, stored in routing.json — applies at the next connect. TCP sends all mesh traffic through the server over one TCP link: for networks where UDP is lossy or blocked (can be slower on generally lossy links)."
          >
            Transport{" "}
            <Select id="transport-select" value={s.transport} onChange={(e) => void setTransport(e.target.value as Transport)}>
              <option value="udp">UDP</option>
              <option value="tcp">TCP</option>
            </Select>{" "}
            <ApplyBadge kind="next-connect" />
          </label>
          {/* plan exit-node-picker-in-connection-card: Full tunnel's target picker, the last line, under Transport (was its own Exit Node card) */}
          <ExitNodeLine />
        </div>
      )}

      <p id="dns-mode-line" className={"dim mono" + (dnsLine ? "" : " hidden") + (dnsLine?.warn ? " warn-text" : "")}>
        {dnsLine?.text || ""}
      </p>
    </>
  );
}
