// The Statistics page (old #page-statistics): live 6-second-average speed, the session's traffic, the on-disk lifetime
// totals, and the control-link drop history (reason + how long it was up before / down after). Pure derived rendering
// from the 1 Hz SSE stats frame — app.js's renderStats, minus the DOM poking — plus the last minute's sparkline.
import { Button, EmptyState, Section, SectionHead, Sparkline, StatTile, Table, TableWrap, Td, Tr, fmtBytes, fmtRate, useConfirm } from "@idnet/ui";
import { useClient } from "../client";
import { useStore } from "../store";
import { fmtDur, fmtTime, rateSparkProps } from "../utils";

export default function StatisticsPage({ hidden }: { hidden: boolean }) {
  const { api, toast } = useClient();
  const ask = useConfirm();
  const st = useStore((x) => x.stats);
  const spark = rateSparkProps(useStore((x) => x.rateHistory)); // the same ring the hero's spark follows (the page re-flows on stats frames anyway)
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

  const cumLine = st
    ? `all time: ↓ ${fmtBytes(c.rxBytes)} · ↑ ${fmtBytes(c.txBytes)} · ${((c.rxPackets || 0) + (c.txPackets || 0)).toLocaleString()} pkts` +
      ` · ${c.sessions || 0} session(s) · ${c.controlDrops || 0} control drop(s) · ${loss.toLocaleString()} lost (local)` +
      (sess ? ` · wire ↓ ${fmtBytes(sess.udpRxBytes)} / ↑ ${fmtBytes(sess.udpTxBytes)}` : "")
    : "";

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
        {spark && <Sparkline className="st-spark" {...spark} />}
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
        <p id="cum-line" className="dim mono">
          {cumLine}
        </p>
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
