// The top of the Connection page: the session state at a glance — a coloured dot + the large #status text, the #summary
// line (server · mode · overlay subnet), the overlay IP with a copy button, the exit-node line (the Exit Node panel's
// gatewayStatusLine words), the live ↓/↑ rates + sparkline and the control-link ping badge. The hero itself never reads
// stats: the rates, the sparkline and the ping badge are their own tiny subscribers, so a 1 Hz frame re-renders only them.
import Sparkline from "../../components/Sparkline";
import { useClient } from "../../client";
import { shallowEqual, useStore } from "../../store";
import { connStateKind, fmtRate, gatewayStatusLine } from "../../utils";

function HeroRates() {
  const r = useStore((x) => (x.stats?.session ? { rx: x.stats.rxBps, tx: x.stats.txBps } : null), shallowEqual);
  if (!r) return null; // no live session — nothing moving
  return (
    <span id="hero-rates" className="hero-rates mono">
      <span className="dim">↓</span> {fmtRate(r.rx)} <span className="dim">↑</span> {fmtRate(r.tx)}
    </span>
  );
}

// The control-link RTT badge (plan client-web-ui-server-ping): a tiny subscriber like HeroRates — it selects only the
// live session's ping slice, so a frame with an unchanged ping re-renders nothing and a new pong (the 15 s heartbeat
// cadence) re-renders just this badge. The aggregates ride the same object: avg/jitter stay null until 2+ samples.
function HeroPing() {
  const ping = useStore((x) => (x.stats?.session ? x.stats.ping ?? null : null), shallowEqual);
  if (ping?.lastMs == null) return null; // no live session, or no pong yet — nothing measured
  const ms = (n: number) => String(Math.round(n));
  const age = ping.atUtc ? Math.max(0, Math.round((Date.now() - Date.parse(ping.atUtc)) / 1000)) : null;
  return (
    <span
      id="hero-ping"
      className="badge mono"
      title={age == null ? "control-link round trip to the server" : `control-link round trip to the server — measured ${age} s ago`}
    >
      {ms(ping.lastMs)} ms{ping.avgMs != null ? ` · avg ${ms(ping.avgMs)} ±${ms(ping.jitterMs ?? 0)}` : ""}
    </span>
  );
}

export default function StatusHero() {
  const { copyText } = useClient();
  const s = useStore((x) => ({ st: x.st, profiles: x.profiles, activeId: x.activeId }), shallowEqual);

  const st = s.st;
  const up = st.state === "connected";
  const kind = connStateKind(st);
  const p = s.profiles.find((x) => x.id === s.activeId) || s.profiles[0]; // app.js's selectedProfile()

  // plan tcp-data-transport: the LIVE data plane, not what was asked for — a connected session may have silently fallen
  // back to UDP when its server advertised no TCP data-link (st.requestedTransport === "tcp" && st.transport !== "tcp").
  const transport = up ? st.transport ?? null : null;
  const tcpFallback = !!transport && transport !== "tcp" && st.requestedTransport === "tcp";

  const summary = p
    ? `${p.host}:${p.tcpPort} · ` +
      (up && transport
        ? tcpFallback
          ? "udp — TCP requested, server lacks data-link"
          : transport === "tcp"
            ? "tcp data-link"
            : `udp ${p.udpPort}`
        : `udp ${p.udpPort}`) +
      (st.exitNode ? " · EXIT NODE" : "") +
      // plan mesh-only-mode: keys off the LIVE session's mode (st.meshOnly), NOT the checkbox — a mid-session flip
      // must not change what a connected session displays until reconnect
      (up ? (st.meshOnly ? " · mesh only" : " · full tunnel") : "") +
      (st.overlayIp ? ` · ${st.overlayIp}/${(st.subnet || "").split("/")[1] || 16}` : "")
    : "";
  const statusText = st.status || (up ? "connected" : "idle");
  const statusCls = "status hero-state " + (up ? "ok" : kind === "error" ? "err" : "");
  // the live session's exit: a mesh-only session has none; otherwise the Exit Node panel's own line
  const exitLine = up ? (st.meshOnly ? "none — mesh only" : gatewayStatusLine(st)) : "";

  return (
    <section className="card-block status-hero" id="status-hero">
      <div className="hero-head">
        <span className={"hero-dot " + kind} title={kind} aria-hidden="true"></span>
        <p id="status" className={statusCls}>
          {statusText}
        </p>
        {up && transport && (
          <span
            id="hero-transport"
            className={"badge " + (tcpFallback ? "transport-fallback" : transport === "tcp" ? "transport-tcp" : "")}
            title={
              tcpFallback
                ? "TCP was requested but the server offers no data-link — this session runs on UDP"
                : `live data plane: ${transport}`
            }
          >
            {tcpFallback ? "UDP ← TCP asked" : transport.toUpperCase()}
          </span>
        )}
        <span className="spacer"></span>
        <HeroRates />
        <HeroPing />
      </div>
      <p id="summary" className="dim mono">
        {summary}
      </p>
      {up && st.overlayIp && (
        <p className="hero-line">
          <span className="dim">overlay IP</span> <b id="hero-ip" className="mono">{st.overlayIp}</b>{" "}
          <button id="hero-ip-copy" className="ghost small" title="copy overlay IP" onClick={() => void copyText(st.overlayIp!)}>
            copy
          </button>
        </p>
      )}
      {exitLine && (
        <p id="hero-exit" className="hero-line dim mono">
          exit: {exitLine}
        </p>
      )}
      <Sparkline id="hero-spark" className="hero-spark" />
    </section>
  );
}
