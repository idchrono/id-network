// The Statistics panel of the Diagnostics page (old #page-statistics tab — plan #124 collapsed the eight tabs into four; the
// panel keeps the #page-statistics id): the session's traffic, the on-disk lifetime totals, and the control-link drop
// history (reason + how long it was up before / down after). Pure derived rendering from the 1 Hz SSE stats frame — app.js's
// renderStats, minus the DOM poking. Plan #74: no live sparkline here any more (it duplicated the hero's — the hero keeps the
// one), and the all-time journal renders as a short labelled line stack. Plan #113 D2 (#104 audit): the live ↓/↑ rate is
// hero-only — the rates pair is gone from this screen; the panel opens with totals ("how much"): the session's tiles while a
// session is live, the lifetime journal stack while the tunnel is down (four "—" tiles would open with nothing).
import { Button, EmptyState, Section, SectionHead, StatTile, Table, TableWrap, Td, Tr, fmtBytes, useConfirm } from "@idnet/ui";
import { useClient } from "../client";
import { useStore } from "../store";
import { fmtDur, fmtTime } from "../utils";

export default function StatisticsPage() {
  const { api, toast } = useClient();
  const ask = useConfirm();
  const st = useStore((x) => x.stats);
  const sess = st?.session || null;
  const c = st?.cumulative || {};
  const drops = st?.drops || [];
  // plan #72: before any session ever ran, four "—" tiles explain nothing — show a placeholder instead. The gate is the
  // cumulative journal (EndSession bumps it, so a live FIRST session is not counted yet — that one keeps its tiles) and
  // needs the first frame (st). From cumulative.sessions ≥ 1 on the journal renders; since plan #113 D2 the session tiles
  // ride only with a live session — a down tunnel opens with the lifetime totals, not four dashes.
  const noSessionsYet = !!st && !sess && !c.sessions;

  const lossOf = (c.drops || {}) as Record<string, number | undefined>;
  // #361: accessBlocked left the drops shape with the per-peer access rules — the sum carries the remaining counters.
  const loss = [lossOf.noPeer, lossOf.noExit, lossOf.unroutable, lossOf.queueOverflow, lossOf.rxAuthFailed, lossOf.staleSessions, lossOf.spoofedSource].reduce<number>(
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

  // plan #113 D2: the opener units, defined once and ordered by state — while a session is live the session totals open the page
  // with the journal below; while the tunnel is down the session tiles would be four "—", so the journal IS the opener (and the
  // only render of these values).
  const tiles = (
    <div className="stats-grid">
      {/* plan #66 P3: the four tiles are kit StatTiles — same DOM (label span + mono <b>), the id-anchored values keep addressing the same node */}
      <StatTile label="session ↓" value={sess ? fmtBytes(sess.rxBytes) : "—"} valueId="st-rx-bytes" />
      <StatTile label="session ↑" value={sess ? fmtBytes(sess.txBytes) : "—"} valueId="st-tx-bytes" />
      <StatTile label="packets ↓" value={sess ? sess.rxPackets.toLocaleString() : "—"} valueId="st-rx-pkts" />
      <StatTile label="packets ↑" value={sess ? sess.txPackets.toLocaleString() : "—"} valueId="st-tx-pkts" />
    </div>
  );
  const journal = (
    <div id="cum-line" className="dim mono">
      {cumLines.map(([label, value]) => (
        <div key={label}>
          <span>{label}</span> <span>{value}</span>
        </div>
      ))}
    </div>
  );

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
    <div id="page-statistics">
      <Section>
        {/* plan #113 D5 single-title rule: this single-card page is named once by the nav — the head keeps only its action */}
        <SectionHead
          actions={
            <Button id="stats-clear" variant="ghost" onClick={() => void clearStats()}>
              clear
            </Button>
          }
        />
        {/* plan #113 D2: no live ↓/↑ rate here — the hero owns it (#hero-rates); this row carries the session uptime alone */}
        <div className="stats-speed">
          <span className="spacer"></span>
          <span id="st-uptime" className="dim mono">
            {st ? (sess ? "up " + fmtDur(sess.uptimeSec) : "tunnel down") : ""}
          </span>
        </div>
        {noSessionsYet ? (
          <>
            <EmptyState id="stats-empty">no sessions yet — the traffic tiles fill in once the first session has run.</EmptyState>
            {journal}
          </>
        ) : sess ? (
          <>
            {tiles}
            {journal}
          </>
        ) : (
          journal
        )}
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
