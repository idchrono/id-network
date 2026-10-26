// The Statistics page (old #page-statistics): live 6-second-average speed, the session's traffic, the on-disk lifetime
// totals, and the control-link drop history (reason + how long it was up before / down after). Pure derived rendering
// from the 1 Hz SSE stats frame — app.js's renderStats, minus the DOM poking — plus the last minute's sparkline.
import { useClient } from "../client";
import { useConfirm } from "../components/Confirm";
import Sparkline from "../components/Sparkline";
import TableWrap from "../components/TableWrap";
import { useStore } from "../store";
import { fmtBytes, fmtDur, fmtRate, fmtTime } from "../utils";

export default function StatisticsPage({ hidden }: { hidden: boolean }) {
  const { api, toast } = useClient();
  const ask = useConfirm();
  const st = useStore((x) => x.stats);
  const sess = st?.session || null;
  const c = st?.cumulative || {};
  const drops = st?.drops || [];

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
      <section className="card-block">
        <div className="net-head">
          <h2>Statistics</h2>
          <span className="spacer"></span>
          <button id="stats-clear" className="ghost" onClick={() => void clearStats()}>
            clear
          </button>
        </div>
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
        <Sparkline id="st-spark" />
        <div className="stats-grid">
          <div className="stat">
            <span className="dim">session ↓</span>
            <b id="st-rx-bytes" className="mono">{sess ? fmtBytes(sess.rxBytes) : "—"}</b>
          </div>
          <div className="stat">
            <span className="dim">session ↑</span>
            <b id="st-tx-bytes" className="mono">{sess ? fmtBytes(sess.txBytes) : "—"}</b>
          </div>
          <div className="stat">
            <span className="dim">packets ↓</span>
            <b id="st-rx-pkts" className="mono">{sess ? sess.rxPackets.toLocaleString() : "—"}</b>
          </div>
          <div className="stat">
            <span className="dim">packets ↑</span>
            <b id="st-tx-pkts" className="mono">{sess ? sess.txPackets.toLocaleString() : "—"}</b>
          </div>
        </div>
        <p id="cum-line" className="dim mono">
          {cumLine}
        </p>
        <TableWrap>
          <table id="drops" className={"rt" + (drops.length ? "" : " hidden")} role="table">
            <thead role="rowgroup">
              <tr role="row">
                <th role="columnheader">time</th>
                <th role="columnheader">reason</th>
                <th role="columnheader">was up</th>
                <th role="columnheader">down for</th>
                <th role="columnheader">attempt</th>
              </tr>
            </thead>
            <tbody role="rowgroup">
              {drops
                .slice(-50)
                .reverse()
                .map((x, i) => (
                  <tr key={i} role="row">
                    <td role="cell" data-label="time" className="mono">{fmtTime(x.atUtc)}</td>
                    <td role="cell" data-label="reason">
                      {x.reason}
                      {x.detail ? <span className="dim"> ({x.detail})</span> : null}
                    </td>
                    <td role="cell" data-label="was up" className="mono">{fmtDur(x.linkUptimeSec)}</td>
                    <td role="cell" data-label="down for" className="mono">{x.downtimeSec != null ? fmtDur(x.downtimeSec) : "…"}</td>
                    <td role="cell" data-label="attempt" className="mono dim">#{x.reconnectAttempt}</td>
                  </tr>
                ))}
            </tbody>
          </table>
        </TableWrap>
        {drops.length === 0 && (
          <p id="drops-empty" className="dim">
            no connection drops recorded.
          </p>
        )}
        <p className="dim hint">
          speed = 6-second average · sent/received = IP traffic at the tunnel (wire overhead shown in the log) · drop
          counters are locally observed only (no route / no exit / queue overflow / decrypt errors / blocked by access
          rules) — end-to-end UDP loss is not measured by the protocol.
        </p>
      </section>
    </div>
  );
}
