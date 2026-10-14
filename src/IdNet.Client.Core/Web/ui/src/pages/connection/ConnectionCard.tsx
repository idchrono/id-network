// The top of the Connection card: profile picker + connect toggle + the "Full tunnel" box, then the DNS line (the
// summary/status lines live in the StatusHero above the card). A mid-session "Full tunnel" flip is announced by the shell's reconnect banner (reconnectReasons), not here. ConnectionPage renders it inside the card as a sibling of ProfilesTable, so the 1 Hz DNS-mode line never
// re-renders the profile table.
import ApplyBadge from "../../components/ApplyBadge";
import { useClient } from "../../client";
import { useOptimisticRoutingFlag } from "../../hooks/useOptimisticRoutingFlag";
import { useSelectProfile } from "../../hooks/useSelectProfile";
import { shallowEqual, useStore, type Transport } from "../../store";
import { dnsModeLineView } from "../../utils";

export default function ConnectionCard({ onImport, onNewProfile }: { onImport: () => void; onNewProfile: () => void }) {
  const { d, api, toast, doConnect } = useClient();
  const selectProfile = useSelectProfile();
  const s = useStore((x) => ({ st: x.st, profiles: x.profiles, activeId: x.activeId, fullTunnel: x.fullTunnel, transport: x.transport }), shallowEqual);
  // stats contributes just the DNS-mode line — selected as its rendered {text,warn}, so an unchanged line skips the render
  const dnsLine = useStore((x) => dnsModeLineView(x.stats?.dns), shallowEqual);

  const st = s.st;
  const up = st.state === "connected";
  const busy = st.state === "connecting";

  // The "Full tunnel" checkbox (plan mesh-only-mode): optimistic flip, reverted on failure — the same hook the Routing
  // page's observe-only and master switches use. Persisted machine-wide via PUT /api/routing { fullTunnel }; a live
  // session keeps the mode it connected with (Android parity, MainActivity._fullTunnelCb: applies at the NEXT connect).
  const toggleFullTunnel = useOptimisticRoutingFlag("fullTunnel", "fullTunnel", (on) =>
    on
      ? "full tunnel on — all traffic through the exit node; applies at the next connect"
      : "mesh only — peers reachable by overlay IP, nothing else on this machine is touched; applies at the next connect",
  );

  // The UDP | TCP transport selector (plan tcp-data-transport): same optimistic flip-and-revert as the Full tunnel box,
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
          : "transport UDP — direct peer-to-peer where possible; applies at the next connect",
      );
    } catch (e) {
      d({ type: "routing-patch", patch: { transport: prev } }); // revert so the selector never lies about state
      toast((e as Error).message, true);
    }
  };

  return (
    <>
      <div className="net-head">
        <h2>Connection</h2>
        <span className="spacer"></span>
        <button id="import-cfg" className="ghost" onClick={onImport}>
          import config
        </button>
        <button id="new-profile" className="primary" onClick={onNewProfile}>
          + new profile
        </button>
      </div>
      <div className="conn-row">
        <select
          id="profile-select"
          aria-label="profile"
          title="profile"
          value={s.activeId ?? ""}
          onChange={(e) => selectProfile(e.target.value)}
        >
          {s.profiles.map((prof) => (
            <option key={prof.id} value={prof.id}>
              {prof.name}
            </option>
          ))}
        </select>
        <button
          id="toggle"
          className={"primary big" + (up || busy ? " active" : "")}
          disabled={busy && !up}
          onClick={() => {
            if (st.state === "connected") api("/api/disconnect", { method: "POST" }).catch((e) => toast((e as Error).message, true));
            else void doConnect();
          }}
        >
          {up ? "Disconnect" : busy ? "Connecting…" : "Connect"}
        </button>
        {/* plan mesh-only-mode: label text is the Android checkbox's verbatim (MainActivity.cs:59) */}
        <label htmlFor="full-tunnel-cb" title="machine-wide, stored in routing.json — applies at the next connect">
          <input id="full-tunnel-cb" type="checkbox" checked={s.fullTunnel} onChange={(e) => void toggleFullTunnel(e.target.checked)} />{" "}
          Full tunnel (all traffic through the exit node) <ApplyBadge kind="next-connect" />
        </label>
        <label
          htmlFor="transport-select"
          title="machine-wide, stored in routing.json — applies at the next connect. TCP sends all mesh traffic through the server over one TCP link: for networks where UDP is lossy or blocked (can be slower on generally lossy links)."
        >
          Transport{" "}
          <select id="transport-select" value={s.transport} onChange={(e) => void setTransport(e.target.value as Transport)}>
            <option value="udp">UDP</option>
            <option value="tcp">TCP</option>
          </select>{" "}
          <ApplyBadge kind="next-connect" />
        </label>
      </div>

      <p id="dns-mode-line" className={"dim mono" + (dnsLine ? "" : " hidden") + (dnsLine?.warn ? " warn-text" : "")}>
        {dnsLine?.text || ""}
      </p>
    </>
  );
}
