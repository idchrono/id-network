// The Connection hero (plan #146): the mock's single surface for state, profile, primary action, live
// metrics, chart, route chain and the diagnostics utility. Each data slice has its own small subscriber,
// so a 1 Hz stats frame never re-renders the whole hero.
import { useState } from "react";
import { Badge, Button, CopyButton, fmtBytes, fmtRate, Sparkline } from "@idnet/ui";
import { useClient } from "../../client";
import { decodeConnectError } from "../../connectErrors";
import { shallowEqual, useStore } from "../../store";
import { connStateKind, rateSparkProps } from "../../utils";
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
  const s = useStore((x) => ({ stats: x.stats, ip: x.st.overlayIp, up: x.st.state === "connected" }), shallowEqual);
  if (!s.up) return null;
  const session = s.stats?.session;
  const ping = s.stats?.ping;
  const ms = (n: number) => String(Math.round(n));
  const pingText = ping?.lastMs != null ? `${ms(ping.lastMs)} ms` : "—";
  const pingSub = ping?.avgMs != null ? `avg ${ms(ping.avgMs)} ms · ±${ms(ping.jitterMs ?? 0)} ms` : "awaiting first pong";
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

function HeroRoute({ error }: { error?: boolean }) {
  const s = useStore((x) => ({ st: x.st, routeMode: x.routeMode, gateways: x.st.gateways || [], rules: x.exitRules, apps: x.apps }), shallowEqual);
  const st = s.st;
  if (error) {
    return <div className="hero-bottom"><RouteChain id="hero-exit" nodes={[{ label: "This device" }, { label: "LAN only", detail: "internet blocked by the leak guard", tone: "warn" }]} /><DiagButton /></div>;
  }
  if (st.state === "idle") {
    return <div className="hero-bottom"><RouteChain id="hero-exit" nodes={[{ label: "This device" }, { label: "Direct internet", detail: "not protected by the mesh" }]} /><DiagButton /></div>;
  }
  if (st.state === "connecting") {
    return <div className="hero-bottom"><RouteChain id="hero-exit" nodes={[{ label: "This device" }, { label: "Negotiating", detail: "control link + TUN", tone: "warn" }]} /><DiagButton /></div>;
  }
  if (st.state !== "connected") {
    return <div className="hero-bottom"><RouteChain id="hero-exit" nodes={[{ label: "This device" }, { label: "LAN only", detail: "internet blocked by the leak guard", tone: "warn" }]} /><DiagButton /></div>;
  }
  if (st.meshOnly) {
    return <div className="hero-bottom"><RouteChain id="hero-exit" nodes={[{ label: "This device", detail: st.overlayIp || undefined }, { label: "Mesh only", detail: "no internet exit", tone: "accent", dot: true }]} /><DiagButton /></div>;
  }
  const target = st.activeGateway === "local"
    ? { label: "this device", detail: "direct" }
    : st.activeGateway
      ? (() => { const g = s.gateways.find((x) => x.nodeId === st.activeGateway); return { label: g?.name || "exit", detail: g?.overlayIp || undefined }; })()
      : { label: s.gateways[0]?.name || "auto", detail: `auto · ${s.gateways[0]?.overlayIp || "first available"}` };
  const nodes: RouteNode[] = [
    { label: "This device", detail: st.overlayIp || undefined },
    { label: "Apps & domains", detail: `${s.apps.length} apps · ${s.rules.length} rules` },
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

export default function ConnectionHero({ onImport }: { onImport: () => void }) {
  const { api, toast, doConnect } = useClient();
  const s = useStore((x) => ({ st: x.st, profiles: x.profiles, activeId: x.activeId, routeMode: x.routeMode, connectError: x.connectError }), shallowEqual);
  const [busy, setBusy] = useState(false);
  const up = s.st.state === "connected";
  const connecting = s.st.state === "connecting";
  const err = s.st.state !== "connected" && (!!s.connectError || connStateKind(s.st) === "error");
  const none = s.profiles.length === 0;
  const sel = s.profiles.find((p) => p.id === s.activeId) || s.profiles[0];
  const liveName = up ? s.st.profile : null;
  const switchTo = up && !!liveName && !!sel && sel.name !== liveName;
  const fix = s.connectError ? decodeConnectError(s.connectError) : null;
  const mode = s.st.meshOnly ? "Mesh only" : s.st.routeMode === "mesh" ? "Mesh only" : "Full tunnel";
  const transport = (s.st.transport || "udp").toUpperCase();
  const title = up ? "Connected" : connecting ? "Connecting…" : err ? "Connection lost" : "Not connected";
  const pulse = up ? "ok" : err ? "err" : connecting ? "" : "idle";
  const profileName = up ? liveName || sel?.name : sel?.name;
  const server = sel ? `${sel.host}:${sel.tcpPort}` : "import a config to get started";
  const guardBlocked = !!s.st.leakGuard && !up;
  const facts = guardBlocked
    ? "connection lost — internet stays blocked by the leak guard (LAN only); retries continue, press Disconnect to restore"
    : err ? (s.connectError || s.st.status || "the last connect was refused") : "";

  const act = async () => {
    if (busy || connecting) return;
    setBusy(true);
    try {
      if (up && !switchTo) await api("/api/disconnect", { method: "POST" });
      else await doConnect();
    } catch (e) {
      toast((e as Error).message, true);
    } finally {
      setBusy(false);
    }
  };

  return (
    <section id="status-hero" className={"hero2" + (err ? " is-error" : "") + (!up && !err && !connecting ? " idle" : "")}>
      <div className="hero2-top">
        <div className="hero2-ident">
          <div className="hero2-state">
            <span className={"pulse " + pulse}></span>
            <h2 id="status" className={up ? "ok" : err ? "err" : ""}>{title}</h2>
            {err && <Badge tone="err">Leak guard active</Badge>}
            <Badge>{mode}</Badge>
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
              className={"btn-power " + (up ? "disconnect" : err ? "retry" : "connect")}
              disabled={!up && (busy || connecting || none)}
              onClick={() => void act()}
            >
              {switchTo ? `Connect with ${sel!.name}` : up ? "Disconnect" : connecting ? "Connecting…" : err ? "Retry now" : "Connect"}
            </Button>
            {err && <Button className="btn-ghost" onClick={() => void api("/api/disconnect", { method: "POST" }).catch((e) => toast((e as Error).message, true))}>Disconnect &amp; restore internet</Button>}
          </div>
        </div>
      </div>
      {up && <HeroMetrics />}
      {up && <HeroSpark />}
      {up && <HeroRoute />}
      {!up && <HeroRoute error={err} />}
      {fix && (
        <div className="apply-note" id="hero-connect-error">
          <b>Server did not accept the connection.</b> {fix.decoded}
          <div style={{ display: "flex", gap: 8, marginTop: 8, flexWrap: "wrap" }}>
            <Button id="hero-import-cfg" className="btn-ghost" onClick={onImport}>Import config</Button>
          </div>
        </div>
      )}
      {!up && !err && !connecting && <div className="apply-note">Live throughput, latency and your overlay IP appear here after you connect.</div>}
    </section>
  );
}
