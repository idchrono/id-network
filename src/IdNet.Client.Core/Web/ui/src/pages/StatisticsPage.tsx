// The Statistics page (old #page-statistics): live 6-second-average speed, the session's traffic, the on-disk lifetime
// totals, and the control-link drop history (reason + how long it was up before / down after). Pure derived rendering
// from the 1 Hz SSE stats frame — app.js's renderStats, minus the DOM poking. Plan #74: no live sparkline here any more
// (it duplicated the hero's — the hero keeps the one), and the all-time journal renders as a short labelled line stack.
import { Button, EmptyState, Section, SectionHead, StatTile, Table, TableWrap, Td, Tr, fmtBytes, fmtRate, useConfirm } from "@idnet/ui";
import { useClient } from "../client";
import { useStore } from "../store";
import { fmtDur, fmtTime } from "../utils";

export default function StatisticsPage({ hidden }: { hidden: boolean }) {
  const { api, toast } = useClient();
  const ask = useConfirm();
  const st = useStore((x) => x.stats);
  const sess = st?.session || null;
  const c = st?.cumulative || {};
  const drops = st?.drops || [];
  // plan #72: before any session ever ran, four "—" tiles explain nothing — show a placeholder instead. The gate is the
  // cumulative journal (EndSession bumps it, so a live FIRST session is not counted yet — that one keeps the tiles) and
  // needs the first frame (st); from cumulative.sessions ≥ 1 on the tiles render as today, "—" while the tunnel is down.
  const noSessionsYet = !!st && !sess && !c.sessions;

  const lossOf = (c.drops || {}) as Record<string, number | undefined>;
  const loss = [lossOf.noPeer, lossOf.noExit, lossOf.unroutable, lossOf.queueOverflow, lossOf.rxAuthFailed, lossOf.staleSessions, lossOf.accessBlocked, lossOf.spoofedSource].reduce<number>(
    (a, b) => a + (b || 0),
    0,
  );

  // The all-time journal as a short labelled stack (plan #74: the audit's "one mono #cum-line wall") — one metric per
  // labelled line, every value of the old single line kept. The #cum-line anchor survives around the rows.
  const cumLines: [string, string][] = st
    ? [
        ["all-time ↓", fmtBytes(c.rxBytes)],
        ["all-time ↑", fmtBytes(c.txBytes)],
        ["all-time packets", ((c.rxPackets || 0) + (c.txPackets || 0)).toLocaleString()],
        ["sessions", String(c.sessions || 0)],
        ["control drops", String(c.controlDrops || 0)],
        ["lost (local)", loss.toLocaleString()],
        ...(sess ? ([["wire ↓ (session)", fmtBytes(sess.udpRxBytes)], ["wire ↑ (session)", fmtBytes(sess.udpTxBytes)]] as [string, string][]) : []),
      ]
    : [];

  const clearStats = async () => {
    if (!(await ask({ title: "Clear statistics", message: "reset all-time statistics?", confirmLabel: "reset", danger: true }))) return;
    try {
      // zeroes cumulative + drop history in memory AND on disk — the SSE frame from Clear() re-renders without waiting for the next tick
      await api("/api/stats/clear", { method: "POST" });
      toast("statistics cleared");
    } catch (e) {
      toast((e as Error).message, true);
    }
  };

  return (
    <div id="page-statistics" className={"single page" + (hidden ? " hidden" : "")}>
      <Section>
        <SectionHead
          title="Statistics"
          actions={
            <Button id="stats-clear" variant="ghost" onClick={() => void clearStats()}>
              clear
            </Button>
          }
        />
        <div className="stats-speed">
          <span>
            <span className="dim">↓ down</span> <b id="st-rx-rate" className="mono">{st ? fmtRate(st.rxBps) : "—"}</b>
          </span>
          <span>
            <span className="dim">↑ up</span> <b id="st-tx-rate" className="mono">{st ? fmtRate(st.txBps) : "—"}</b>
          </span>
          <span className="spacer"></span>
          <span id="st-uptime" className="dim mono">
            {st ? (sess ? "up " + fmtDur(sess.uptimeSec) : "tunnel down") : ""}
          </span>
        </div>
        {noSessionsYet ? (
          <EmptyState id="stats-empty">no sessions yet — the traffic tiles fill in once the first session has run.</EmptyState>
        ) : (
          <div className="stats-grid">
            {/* plan #66 P3: the four tiles are kit StatTiles — same DOM (label span + mono <b>), the id-anchored values keep addressing the same node */}
            <StatTile label="session ↓" value={sess ? fmtBytes(sess.rxBytes) : "—"} valueId="st-rx-bytes" />
            <StatTile label="session ↑" value={sess ? fmtBytes(sess.txBytes) : "—"} valueId="st-tx-bytes" />
            <StatTile label="packets ↓" value={sess ? sess.rxPackets.toLocaleString() : "—"} valueId="st-rx-pkts" />
            <StatTile label="packets ↑" value={sess ? sess.txPackets.toLocaleString() : "—"} valueId="st-tx-pkts" />
          </div>
        )}
        <div id="cum-line" className="dim mono">
          {cumLines.map(([label, value]) => (
            <div key={label}>
              <span>{label}</span> <span>{value}</span>
            </div>
          ))}
        </div>
        <TableWrap>
          <Table id="drops" className={drops.length ? undefined : "hidden"} columns={["time", "reason", "was up", "down for", "attempt"]}>
            {drops
              .slice(-50)
              .reverse()
              .map((x, i) => (
                <Tr key={i}>
                  <Td label="time" className="mono">{fmtTime(x.atUtc)}</Td>
                  <Td label="reason">
                    {x.reason}
                    {x.detail ? <span className="dim"> ({x.detail})</span> : null}
                  </Td>
                  <Td label="was up" className="mono">{fmtDur(x.linkUptimeSec)}</Td>
                  <Td label="down for" className="mono">{x.downtimeSec != null ? fmtDur(x.downtimeSec) : "…"}</Td>
                  <Td label="attempt" className="mono dim">#{x.reconnectAttempt}</Td>
                </Tr>
              ))}
          </Table>
        </TableWrap>
        {drops.length === 0 && (
          <EmptyState id="drops-empty">
            no connection drops recorded.
          </EmptyState>
        )}
        <p className="dim hint">
          speed = 6-second average · sent/received = IP traffic at the tunnel (wire overhead shown in the log) · drop
          counters are locally observed only (no route / no exit / queue overflow / decrypt errors / blocked by access
          rules) — end-to-end UDP loss is not measured by the protocol.
        </p>
      </Section>
    </div>
  );
}
