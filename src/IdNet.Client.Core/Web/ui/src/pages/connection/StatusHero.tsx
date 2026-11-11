// The top of the Connection page: the session state at a glance — a coloured dot + the large #status text, a chip row under it
// (#chip-server · transport badge #hero-transport · #chip-mode), the overlay IP with a copy button, the exit-node line (the Exit
// Node panel's gatewayStatusLine words), the live ↓/↑ rates + sparkline and the control-link ping badge. The hero itself never
// reads stats: the rates, the sparkline and the ping badge are their own tiny subscribers — so is every chip, each selecting only
// its st/profiles slice, so a 1 Hz frame re-renders nothing here unless that fact changed. Since plan 72-state-to-action task 01
// the hero ends in an action slot: a "Run diagnostics" button while the session is down, and the decoded action for a known
// refused connect (onImport is the card head's #import-cfg callback, owned by ConnectionPage and passed down here).
import type { ReactNode } from "react";
import { Badge, Button, ConnState, CopyButton, fmtRate, Section, Sparkline } from "@idnet/ui";
import { useClient } from "../../client";
import { shallowEqual, useStore } from "../../store";
import { decodeConnectError } from "../../connectErrors";
import { connStateKind, gatewayStatusLine, rateSparkProps } from "../../utils";
import type { StateFrame } from "../../types";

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
    <Badge
      id="hero-ping"
      mono
      title={age == null ? "control-link round trip to the server" : `control-link round trip to the server — measured ${age} s ago`}
    >
      {ms(ping.lastMs)} ms{ping.avgMs != null ? ` · avg ${ms(ping.avgMs)} ±${ms(ping.jitterMs ?? 0)}` : ""}
    </Badge>
  );
}

// The server the user sees — the first fact of the old glued #summary string, now its own chip. Since plan #101 C-7 it renders ONLY
// when the live session belongs to a different profile than the selection (the same rule ConnectBar uses for its "Connect with …"
// wording): a live session names ITS profile (st.profile, plan #71 task 02), and in every other state — idle, session == selection,
// a frame without the label — the profiles table's active row is the screen's single render of the server address. A tiny
// subscriber on st/profiles only: neither stats nor state frames touch it unless the named fact changes.
function ServerChip() {
  const text = useStore((x) => {
    if (x.st.state !== "connected" || !x.st.profile) return null; // no live session (or no session label) — the table names the server
    const sel = x.profiles.find((y) => y.id === x.activeId) || x.profiles[0];
    if (!sel || sel.name === x.st.profile) return null; // session == selection — the table row already shows this server
    return x.st.profile; // the live session's server, not the current selection
  });
  if (!text) return null; // nothing the table doesn't already show — the chip says nothing
  return (
    <Badge id="chip-server" mono chip title="live session's server — differs from the selected profile">
      {text}
    </Badge>
  );
}

// The data-plane chip: the old #hero-transport badge merged with its summary-string sibling. While connected it shows the LIVE
// plane, not what was asked for — a session may have silently fallen back to UDP when its server advertised no TCP data-link
// (plan tcp-data-transport), and that fallback keeps its warn colouring and title. Without a live transport it falls back to the
// configured `udp <port>` wording of the old summary line. Selects only st/profiles slices — never stats.
function TransportChip() {
  const t = useStore(
    (x) => {
      const p = x.profiles.find((y) => y.id === x.activeId) || x.profiles[0];
      if (!p) return null;
      return {
        udpPort: p.udpPort,
        transport: x.st.state === "connected" ? (x.st.transport ?? null) : null,
        tcpFallback:
          x.st.state === "connected" && !!x.st.transport && x.st.transport !== "tcp" && x.st.requestedTransport === "tcp",
      };
    },
    shallowEqual,
  );
  if (!t) return null; // no profiles — nothing to name
  const live = t.transport != null;
  return (
    <Badge
      id="hero-transport"
      chip
      tone={t.tcpFallback ? "warn" : t.transport === "tcp" ? "accent" : "neutral"}
      className={t.tcpFallback ? "transport-fallback" : t.transport === "tcp" ? "transport-tcp" : undefined}
      title={live ? (t.tcpFallback ? "TCP was requested but the server offers no data-link — this session runs on UDP" : `live data plane: ${t.transport}`) : undefined}
    >
      {live ? (t.tcpFallback ? "UDP ← TCP asked" : t.transport!.toUpperCase()) : `udp ${t.udpPort}`}
    </Badge>
  );
}

// Exit-node role + tunnel mode — the last two facts of the old summary string, one chip. The tunnel wording keys off the LIVE
// session's mode (st.meshOnly), NOT the checkbox: a mid-session flip must not change what a connected session displays until
// reconnect (plan mesh-only-mode). Selects only st slices — never stats.
function ModeChip() {
  const m = useStore((x) => ({ exit: !!x.st.exitNode, up: x.st.state === "connected", meshOnly: !!x.st.meshOnly }), shallowEqual);
  if (!m.up && !m.exit) return null; // idle non-exit — no mode to show (as the old summary string left it out too)
  const text = [(m.exit ? "EXIT NODE" : null), m.up ? (m.meshOnly ? "mesh only" : "full tunnel") : null].filter(Boolean).join(" · ");
  return <Badge id="chip-mode" chip>{text}</Badge>;
}

// The last minute of ↓/↑ rates as one kit Sparkline with two series (plan #66 P3 — the store wrapper it
// replaces subscribed to the same ring): tiny subscriber like HeroRates — filled by the stats reducer only
// while a session is live — so it renders nothing until two samples exist and a frame re-renders just it.
function HeroSpark() {
  const spark = rateSparkProps(useStore((x) => x.rateHistory));
  if (!spark) return null;
  return <Sparkline height={28} className="hero-spark" {...spark} />;
}

// The hero's exit-line visibility rule, shared with the Exit-node status mirror (plan #101 C-5): the words the hero prints below
// the chips — the live session's gatewayStatusLine — or "" when it prints no exit line at all (idle, or a mesh-only session, whose
// "none — mesh only" words are a different fact, not a render of the target). ExitNodeSetting part="status" stays silent exactly
// while this returns non-empty, so the same node never shows in the hero AND the card's #gateway-status mirror.
export function heroExitLine(st: StateFrame): string {
  return st.state === "connected" && !st.meshOnly ? gatewayStatusLine(st) : "";
}

export default function StatusHero({ onImport, children }: { onImport: () => void; children?: ReactNode }) {
  const { d } = useClient();
  const st = useStore((x) => x.st); // the hero body renders only state-derived text; every fact line is its own subscriber below
  const connectError = useStore((x) => x.connectError); // the last refused connect (App.doConnect records it) — tiny slice, never stats

  const up = st.state === "connected";
  const kind = connStateKind(st);
  // plan leak-guard-desktop: while the OS block stands and no session holds, the raw engine line ("idle", a reconnect
  // text, even C#'s own overlay) understates what the user can FEEL — plain internet is not coming back on its own.
  // The hero says the truth instead; while the guard works (Connected) it stays silent, and the flag never touches
  // guard-less hosts (Android never sets it).
  const guardBlocked = !!st.leakGuard && !up;
  const statusText = guardBlocked
    ? "connection lost — internet stays blocked by the leak guard (LAN only); retries continue, press Disconnect to restore"
    : st.status || (up ? "connected" : "idle");
  const statusCls = "status hero-state " + (up ? "ok" : kind === "error" ? "err" : "");
  // the live session's exit: a mesh-only session has none (its own words, kept here — see heroExitLine); otherwise the Exit node
  // line's own #gateway-status words (ExitNodeSetting), rendered through the shared rule so the mirror knows when to step back
  const exitLine = up && st.meshOnly ? "none — mesh only" : heroExitLine(st);
  // Known refusal → decoded one-liner + its action; unknown texts stay null, leaving today's raw rendering untouched (plan §Risks).
  const fix = connectError ? decodeConnectError(connectError) : null;

  // The doctor suite, reachable from the point of failure: navigate to "#/diagnostics" (the App hash effect mirrors the
  // dispatch) and hand the run over through the one-shot flag the page consumes when it becomes visible.
  const runDiagnostics = () => {
    d({ type: "diag-run-requested", on: true });
    d({ type: "page", page: "diagnostics" });
  };

  return (
    <Section className="status-hero" id="status-hero">
      <div className="hero-head">
        <ConnState kind={kind} />
        <p id="status" className={statusCls}>
          {statusText}
        </p>
        <span className="spacer"></span>
        <HeroRates />
        <HeroPing />
      </div>
      <div className="chips-row">
        <ServerChip />
        <TransportChip />
        <ModeChip />
      </div>
      {(!up || kind === "error") && !exitLine && (
        <p className="hero-line hero-utility">
          <button id="hero-run-diagnostics" className="btn-link" type="button" onClick={runDiagnostics}>Run diagnostics</button>
        </p>
      )}
      {/* plan #125 C2: text + action are separate grid cells (.hero-action-line) — the button keeps its right-edge slot whatever the decoded error is */}
      {fix && (
        <p className="hero-line hero-action-line" id="hero-connect-error">
          <span>{fix.decoded}</span>
          <Button id="hero-import-cfg" variant="ghost" onClick={onImport}>
            Import config
          </Button>
        </p>
      )}
      {up && st.overlayIp && (
        <p className="hero-line hero-action-line">
          <span><span className="dim">overlay IP</span> <b id="hero-ip" className="mono">{st.overlayIp}</b></span>
          <CopyButton id="hero-ip-copy" className="small" text={st.overlayIp!} title="copy overlay IP">
            copy
          </CopyButton>
        </p>
      )}
      {exitLine && (
        <p id="hero-exit" className="hero-line dim mono">
          exit: {exitLine}
          {(!up || kind === "error") && (
            <button id="hero-run-diagnostics" className="btn-link hero-utility-link" type="button" onClick={runDiagnostics}>Run diagnostics</button>
          )}
        </p>
      )}
      <HeroSpark />
      {children}
    </Section>
  );
}
