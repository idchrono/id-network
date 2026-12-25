// The Connection hero (plan #146): the mock's single surface for state, profile, primary action, live
// metrics, chart, route chain and the diagnostics utility. Each data slice has its own small subscriber,
// so a 1 Hz stats frame never re-renders the whole hero.
import { useState } from "react";
import { Badge, Button, CopyButton, fmtBytes, fmtRate, Sparkline } from "@idnet/ui";
import { useClient } from "../../client";
import { decodeConnectError } from "../../connectErrors";
import { shallowEqual, useStore } from "../../store";
import { connStateKind, primaryToggle, rateSparkProps } from "../../utils";
import { MetricGrid } from "./MetricGrid";
import { RouteChain, type RouteNode } from "./RouteChain";

function uptime(sec: number): string {
  const h = Math.floor(sec / 3600);
  const m = Math.floor((sec % 3600) / 60);
  return h ? `${h} h ${m} m` : `${m} m`;
}

function HeroUptime() {
  const session = useStore((x) => x.stats?.session ?? null);
  if (!session) return null;
  return <p className="uptime">Session <b>{uptime(session.uptimeSec)}</b></p>;
}

function HeroMetrics() {
  const s = useStore((x) => ({
    stats: x.stats,
    ip: x.st.overlayIp,
    up: x.st.state === "connected",
    // The exit tile is only meaningful for a client whose traffic leaves through a real gateway node (plan #190):
    // an exit-role process has no exit to measure, a "local" target echoes nothing, no gateway — nothing to probe.
    exitOk: x.st.exitNode !== true && x.st.activeGateway !== "local" && (x.st.gateways?.length ?? 0) > 0,
    gateways: x.st.gateways ?? [],
  }), shallowEqual);
  if (!s.up) return null;
  const session = s.stats?.session;
  const ping = s.stats?.ping;
  const exitPing = s.exitOk ? s.stats?.exitPing : null;
  const ms = (n: number) => String(Math.round(n));
  const pingText = ping?.lastMs != null ? `${ms(ping.lastMs)} ms` : "—";
  const pingSub = ping?.avgMs != null ? `avg ${ms(ping.avgMs)} ms · ±${ms(ping.jitterMs ?? 0)} ms` : "awaiting first pong";
  // Hidden while there is no sample — a missing RTT is an honest absence, not a dash (settled in #190).
  const exitName = exitPing?.nodeId
    ? s.gateways.find((g) => g.nodeId === exitPing.nodeId)?.name || exitPing.nodeId.slice(0, 8)
    : "exit";
  const exitTile = exitPing?.lastMs != null && (
    <div
      className="metric"
      title={`ICMP round trip to exit node ${exitName}` + (exitPing.atUtc ? ` — measured ${Math.max(0, Math.round((Date.now() - Date.parse(exitPing.atUtc)) / 1000))} s ago` : "")}
    >
      <div className="metric-label">Exit ping</div>
      <div className="metric-value" id="hero-exit-ping">{ms(exitPing.lastMs)} ms</div>
      <div className="metric-sub">{exitPing.avgMs != null ? `avg ${ms(exitPing.avgMs)} ms · ±${ms(exitPing.jitterMs ?? 0)} ms` : "awaiting more samples"}</div>
    </div>
  );
  return (
    <MetricGrid>
      <div className="metric">
        <div className="metric-label"><span className="glyph rx">↓</span> Download</div>
        <div className="metric-value">{session ? fmtRate(s.stats?.rxBps ?? 0) : "—"}</div>
        <div className="metric-sub">{session ? `session ${fmtBytes(session.rxBytes)}` : "awaiting stats"}</div>
      </div>
      <div className="metric">
        <div className="metric-label"><span className="glyph tx">↑</span> Upload</div>
        <div className="metric-value">{session ? fmtRate(s.stats?.txBps ?? 0) : "—"}</div>
        <div className="metric-sub">{session ? `session ${fmtBytes(session.txBytes)}` : "awaiting stats"}</div>
      </div>
      <div className="metric">
        <div className="metric-label">Ping</div>
        <div className="metric-value" id="hero-ping">{pingText}</div>
        <div className="metric-sub">{pingSub}</div>
      </div>
      {exitTile}
      <div className="metric">
        <div className="metric-label">Overlay IP</div>
        <div className="metric-value mono">
          <span id="hero-ip">{s.ip || "—"}</span>
          {s.ip && <CopyButton id="hero-ip-copy" className="copy-inline" text={s.ip} title="copy overlay IP">copy</CopyButton>}
        </div>
        <div className="metric-sub">mesh identity</div>
      </div>
    </MetricGrid>
  );
}

function HeroSpark() {
  const spark = rateSparkProps(useStore((x) => x.rateHistory));
  if (!spark) return null;
  return (
    <div className="spark-row">
      <div className="spark-box"><Sparkline height={46} className="hero-spark" {...spark} /></div>
      <div className="spark-legend"><span className="rx">↓ rx</span><span className="tx">↑ tx</span><span>last 60 s</span></div>
    </div>
  );
}

// The route chain (#456): `blocked` is the leak-guard truth (st.leakGuard while idle), NOT the error state — the host
// rewrites the engine's "error: … press Connect" line while the block stands, so the guard, not `err`, decides the
// LAN-only reading. TunnelState is only Idle/Connecting/Connected (Engine.cs), so the connected chain below is the
// only shape left once those three are answered — no unreachable fallback.
function HeroRoute({ blocked }: { blocked?: boolean }) {
  const s = useStore((x) => ({ st: x.st, gateways: x.st.gateways || [], rules: x.rules }), shallowEqual);
  const st = s.st;
  if (blocked) {
    return <div className="hero-bottom"><RouteChain id="hero-exit" nodes={[{ label: "This device" }, { label: "LAN only", detail: "internet blocked by the leak guard", tone: "warn" }]} /><DiagButton /></div>;
  }
  if (st.state === "idle") {
    return <div className="hero-bottom"><RouteChain id="hero-exit" nodes={[{ label: "This device" }, { label: "Direct internet", detail: "not protected by the mesh" }]} /><DiagButton /></div>;
  }
  if (st.state === "connecting") {
    return <div className="hero-bottom"><RouteChain id="hero-exit" nodes={[{ label: "This device" }, { label: "Negotiating", detail: "control link + TUN", tone: "warn" }]} /><DiagButton /></div>;
  }
  const target = st.activeGateway === "local"
    ? { label: "this device", detail: "direct" }
    : st.activeGateway
      ? (() => { const g = s.gateways.find((x) => x.nodeId === st.activeGateway); return { label: g?.name || "exit", detail: g?.overlayIp || undefined }; })()
      : { label: s.gateways[0]?.name || "auto", detail: `auto · ${s.gateways[0]?.overlayIp || "first available"}` };
  const nodes: RouteNode[] = [
    { label: "This device", detail: st.overlayIp || undefined },
    { label: "Routing table", detail: s.rules.filter((r) => r.enabled).length ? `${s.rules.filter((r) => r.enabled).length} rows apply` : "no rows — Default only" },
    { label: "Exit node", detail: `${target.label}${target.detail ? ` · ${target.detail}` : ""}`, tone: "accent", dot: true },
    { label: "Internet" },
  ];
  return <div className="hero-bottom"><RouteChain id="hero-exit" nodes={nodes} /><DiagButton /></div>;
}

function DiagButton() {
  const { d } = useClient();
  return (
    <button
      id="hero-run-diagnostics"
      className="hero-utility"
      type="button"
      title="Run the doctor checklist — opens Diagnostics and starts a run"
      onClick={() => { d({ type: "diag-run-requested", on: true }); d({ type: "page", page: "diagnostics" }); }}
    >
      Run diagnostics
    </button>
  );
}

export default function ConnectionHero() {
  const { api, toast, doConnect } = useClient();
  const s = useStore((x) => ({ st: x.st, profiles: x.profiles, connectError: x.connectError, exitDefault: x.exitDefault }), shallowEqual);
  const [busy, setBusy] = useState(false);
  const up = s.st.state === "connected";
  const connecting = s.st.state === "connecting";
  const err = s.st.state !== "connected" && (!!s.connectError || connStateKind(s.st) === "error");
  // #456: the leak-guard truth keys on st.leakGuard, NOT on the error state — the host rewrites the engine's
  // "error: … press Connect" line to "leak guard active — internet blocked, retrying" while the block stands, so
  // `err` is false exactly in the blocked idle state. `blocked` is the guard's idle truth; `lost` is the hero's
  // lost-connection reading (a refused connect's error skin included) that the title, pulse, error class, toggle
  // flag and idle note follow. The badge, the restore button and the LAN-only route follow the GUARD (guardBlocked).
  const blocked = !!s.st.leakGuard && s.st.state === "idle";
  const lost = err || blocked;
  const none = s.profiles.length === 0;
  const sel = s.profiles[0]; // #351: the device's ONE profile — the hero names it (or the live session's label while connected)
  const liveName = up ? s.st.profile : null;
  const switchName = up && !!liveName && !!sel && sel.name !== liveName ? sel.name : null;
  // plan #196: the ONE toggle contract (utils.primaryToggle) — while Connecting this is a live
  // "Disconnect" aborting the attempt, "Disconnecting…" (disabled) while that abort executes, never a dead "Connecting…".
  const t = primaryToggle(s.st, { busy, none, switchName, error: lost });
  const fix = s.connectError ? decodeConnectError(s.connectError) : null;
  const transport = (s.st.transport || "udp").toUpperCase();
  const title = up ? "Connected" : connecting ? "Connecting…" : lost ? "Connection lost" : "Not connected";
  const pulse = up ? "ok" : lost ? "err" : connecting ? "" : "idle";
  const profileName = up ? liveName || sel?.name : sel?.name;
  const server = sel ? `${sel.host}:${sel.tcpPort}` : "import a config to get started";
  const guardBlocked = !!s.st.leakGuard && !up;
  // Plan one-routing-table #283 (inheriting internet-filter #161's felt-truth pattern): with the SAVED Default set to
  // block, the live session really does refuse every unmatched internet destination — the hero says what the user feels
  // (the leak-guard status-line pattern). Only a saved Default, only while connected; an unsaved draft never shows here.
  const filterAll = up && s.exitDefault === "block";
  const facts = guardBlocked
    ? "connection lost — internet stays blocked by the leak guard (LAN only); retries continue, press Disconnect to restore"
    : filterAll
      ? "internet blocked — LAN only"
      : err ? (s.connectError || s.st.status || "the last connect was refused") : "";

  const act = async () => {
    if (busy) return;
    setBusy(true);
    try {
      if (t.action === "disconnect") await api("/api/disconnect", { method: "POST" });
      else await doConnect();
    } catch (e) {
      toast((e as Error).message, true);
    } finally {
      setBusy(false);
    }
  };

  return (
    <section id="status-hero" className={"hero2" + (lost ? " is-error" : "") + (!up && !lost && !connecting ? " idle" : "")}>
      <div className="hero2-top">
        <div className="hero2-ident">
          <div className="hero2-state">
            <span className={"pulse " + pulse}></span>
            <h2 id="status" className={up ? "ok" : lost ? "err" : ""}>{title}</h2>
            {guardBlocked && <Badge tone="err">Leak guard active</Badge>}
            {/* Plan exit-node-role honesty (#181): the chip keys on the PROCESS role — st.exitNode is true in every state,
                idle included. A plain session shows no mode chip — routing mode was retired (#159), so there is no mode
                left to name; the transport chip beside it carries the only hero fact here. */}
            {s.st.exitNode && <Badge id="chip-mode" tone="accent">EXIT NODE</Badge>}
            <Badge>{transport}</Badge>
          </div>
          <p id={liveName && sel && liveName !== sel.name ? "chip-server" : undefined} className="hero2-profile">{profileName || "no profile yet"}</p>
          <p className="hero2-server">{profileName ? server : "import a config to get started"}</p>
          {facts && <p id="hero-facts" className="hero2-facts">{facts}</p>}
        </div>
        <div className="hero2-actions">
          <HeroUptime />
          <div className="hero2-action-row">
            <Button
              id="toggle"
              className={"btn-power " + (up || connecting ? "disconnect" : lost ? "retry" : "connect")}
              disabled={t.disabled}
              onClick={() => void act()}
            >
              {t.label}
            </Button>
            {/* #456: the ghost button follows the lost reading, labelled by what it does — "Disconnect & restore
                internet" while the guard stands (it lifts the block), a plain "Disconnect" on a guard-less host's
                error (it only stops the retries; nothing is blocked to restore). */}
            {lost && <Button className="btn-ghost" onClick={() => void api("/api/disconnect", { method: "POST" }).catch((e) => toast((e as Error).message, true))}>{guardBlocked ? "Disconnect & restore internet" : "Disconnect"}</Button>}
          </div>
        </div>
      </div>
      {up && <HeroMetrics />}
      {up && <HeroSpark />}
      {up && <HeroRoute />}
      {!up && <HeroRoute blocked={blocked} />}
      {fix && (
        <div className="apply-note" id="hero-connect-error">
          <b>Server did not accept the connection.</b> {fix.decoded}
        </div>
      )}
      {!up && !lost && !connecting && <div className="apply-note">Live throughput, latency and your overlay IP appear here after you connect.</div>}
    </section>
  );
}
