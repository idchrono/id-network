// The dashboard tab (plan sqlite-storage-and-server-dashboard task 10) — the SPA's default landing page. Host vitals
// as stat cards (CPU %, RAM used/total, free disk + path, load avg trio) with recent-history sparklines drawn as
// inline SVG polylines in the client Sparkline.tsx style (no chart library; that component lives in Client.Core's UI
// and subscribes to its store, so it is re-implemented small here). Below: per-device traffic for this month vs last
// from GET /api/dashboard, using formatBytes like every other byte figure; the exit-relayed subset shows as a muted
// sub-line under each month cell (the ExitTrafficCell "↑tx ↓rx" idiom).
// Refresh (plan #6 task 05): a 1 h / 4 h / 12 h selector (LogConsole's pill chips) drives GET /api/dashboard?range=Xh.
// The minute-bucket history lives in the store (dashboardCache.ts), so it survives tab switches: when the cache already
// covers the selected range, mount / range change / every poll sends a delta (&since=<last cached bucket tsUtc>) and a
// narrower range is only a local slice; otherwise one full request loads the range. Deltas keep asking for the range the
// cache was LOADED for (range=<loadedRangeHours>h), not the selected one, so after narrowing the wider cache stays
// trimmed and re-widening up to it costs nothing. Polls every 5 s, only while this tab is mounted and the document is
// visible — no SSE event exists for these numbers, so polling is the sibling pattern.
import { useEffect, useRef, useState } from "react";
import type { DashboardHost, DashboardHostPoint, DashboardResponse, TrafficDeviceRow, TrafficMonthSide } from "../types";
import { formatBytes, relTime } from "../utils";
import { useAdmin } from "../store";
import { applyDeltaResponse, applyFullResponse, DEFAULT_BUCKET_SECONDS, trimHistory, type DashboardCache, type DashboardRange } from "../dashboardCache";

const W = 240; // viewBox units — the svg stretches to its box (preserveAspectRatio="none"), as in the client Sparkline
const H = 40;
const POLL_MS = 5_000; // the server samples the host every 5 s — polling faster would only re-read the same bucket
const RANGES: readonly DashboardRange[] = [1, 4, 12];

const MIN_TICK = 2; // viewBox units — the narrowest an isolated point's tick may get (a 12 h bucket is only 0.33 units)

// One history series on a time axis (plan #6 task 06): x = (t − windowStart) / rangeMs · W over the window
// [nowMs − rangeMs, nowMs], so missing minutes show as real distance, not as squeezed-out samples. Consecutive points more
// than 2 buckets apart start a new <polyline> (the sampler was down — nothing is interpolated across the gap). An isolated
// point (a segment of one) draws as a flat tick one bucket wide (at least MIN_TICK) so it stays visible as a polyline.
// Renders nothing with no points at all. The y scale is the series max, as in the client Sparkline.
function Spark({ points, nowMs, rangeMs, bucketMs, label }: { points: { t: number; v: number }[]; nowMs: number; rangeMs: number; bucketMs: number; label: string }) {
    if (points.length === 0) return null;
    const start = nowMs - rangeMs;
    const max = Math.max(...points.map((p) => p.v));
    // Clamped: trimHistory keeps the bucket at floor(windowStart), which begins up to one bucket before the window.
    const xOf = (t: number): number => Math.min(W, Math.max(0, ((t - start) / rangeMs) * W));
    const yOf = (v: number): number => H - (max > 0 ? (v / max) * H : 0);
    const segments: { t: number; v: number }[][] = [];
    points.forEach((p, i) => {
        if (i === 0 || p.t - points[i - 1].t > 2 * bucketMs) segments.push([p]);
        else segments[segments.length - 1].push(p);
    });
    const fmt = (x: number, y: number): string => `${+x.toFixed(1)},${+y.toFixed(1)}`;
    const tick = Math.max(MIN_TICK, (bucketMs / rangeMs) * W);
    return (
        <svg className="sparkline" viewBox={`0 0 ${W} ${H}`} preserveAspectRatio="none" role="img" aria-label={label}>
            <title>{label}</title>
            {segments.map((seg) => {
                const pts =
                    seg.length === 1
                        ? fmt(Math.min(xOf(seg[0].t), W - tick), yOf(seg[0].v)) + " " + fmt(Math.min(xOf(seg[0].t), W - tick) + tick, yOf(seg[0].v))
                        : seg.map((p) => fmt(xOf(p.t), yOf(p.v))).join(" ");
                return <polyline key={seg[0].t} points={pts} />;
            })}
        </svg>
    );
}

export default function DashboardPage() {
    const { api, store, setRange, applyFull, applyDelta } = useAdmin();
    const dash = store.dashboard;
    const rangeHours = dash.rangeHours;
    // A fetch-failure reason (a failed fetch keeps showing its reason, not "…"); the data itself lives in the store.
    const [reason, setReason] = useState<string | null>(null);

    // Live mirrors for the polling effect, whose deps are only [api, rangeHours]: the store's action identities change
    // with every store update, and the cache is also advanced eagerly below so a tick never reads a pre-render value.
    const cacheRef = useRef<DashboardCache>(dash);
    cacheRef.current = dash;
    const actionsRef = useRef({ applyFull, applyDelta });
    actionsRef.current = { applyFull, applyDelta };
    const inFlight = useRef(false); // one request at a time — a tick that finds one running is skipped

    useEffect(() => {
        let live = true; // MeshAccessCard's guard: a late response after unmount / range change is dropped
        let timer: ReturnType<typeof setInterval> | null = null;
        const tick = () => {
            if (inFlight.current) return;
            const c = cacheRef.current;
            // The cache serves this range when it was loaded for at least as wide a window; deltas then keep that range.
            const cached = c.loadedRangeHours != null && c.loadedRangeHours >= rangeHours && c.last != null;
            const reqRange = (cached ? c.loadedRangeHours : rangeHours) as DashboardRange;
            const since = cached && c.history.length > 0 ? c.history[c.history.length - 1].tsUtc : null; // no bucket cached → full again
            inFlight.current = true;
            void api<DashboardResponse>(`/api/dashboard?range=${reqRange}h${since ? `&since=${encodeURIComponent(since)}` : ""}`)
                .then(
                    (d) => {
                        if (!live) return;
                        if (since) {
                            cacheRef.current = applyDeltaResponse(cacheRef.current, d);
                            actionsRef.current.applyDelta(d);
                        } else {
                            cacheRef.current = applyFullResponse(cacheRef.current, d, reqRange);
                            actionsRef.current.applyFull(d, reqRange);
                        }
                        setReason(null);
                    },
                    // A rejected token shows itself in the gate; anything else becomes the reason line.
                    (e: Error) => {
                        if (live && !String(e.message).includes("unauthorized")) setReason(String(e.message));
                    },
                )
                .finally(() => {
                    if (live) inFlight.current = false;
                });
        };
        const start = () => {
            if (timer == null) timer = setInterval(tick, POLL_MS);
        };
        const stop = () => {
            if (timer != null) clearInterval(timer);
            timer = null;
        };
        // Hidden → no polling at all; visible again → an immediate delta, then the 5 s cadence resumes.
        const onVisibility = () => {
            if (document.visibilityState === "visible") {
                tick();
                start();
            } else {
                stop();
            }
        };
        tick(); // mount / range change: a delta when the cache covers the range, a full request otherwise
        if (document.visibilityState === "visible") start();
        document.addEventListener("visibilitychange", onVisibility);
        return () => {
            live = false;
            inFlight.current = false; // a dropped request must not swallow the next effect run's first tick
            stop();
            document.removeEventListener("visibilitychange", onVisibility);
        };
    }, [api, rangeHours]);

    const data = dash.last;
    if (!data) return <section className="dim">{reason ?? "…"}</section>; // AddDeviceCard's placeholder until the first GET lands

    // The selected window's slice of the (possibly wider) cache, cut by server time exactly like the server's own window.
    const bucketSeconds = data.host?.bucketSeconds ?? DEFAULT_BUCKET_SECONDS;
    const history = trimHistory(dash.history, data.generatedAtUtc, rangeHours, bucketSeconds);

    const traffic = data.traffic ?? { currentMonth: "", previousMonth: "", rows: [] }; // defensive: partial payloads never blank the page
    return (
        <section className="dashboard">
            <div className="net-head">
                <h2>host</h2>
                <span className="dash-range" role="group" aria-label="history range">
                    {RANGES.map((r) => (
                        <button key={r} type="button" className="log-console-chip" data-range={r} aria-pressed={rangeHours === r} onClick={() => setRange(r)}>
                            {r}h
                        </button>
                    ))}
                </span>
                <span className="spacer"></span>
                <span className="dim">updated {relTime(data.generatedAtUtc)}</span>
            </div>
            <HostCards host={data.host} history={history} generatedAtUtc={data.generatedAtUtc} rangeHours={rangeHours} bucketSeconds={bucketSeconds} />

            <div className="net-head dash-traffic-head">
                <h2>device traffic</h2>
            </div>
            {/* .table-wrap + rt + roles/data-labels: the compact card-table conventions (responsive-conventions sweeps this tab) */}
            <div className="table-wrap">
                <table id="traffic" className="rt" role="table">
                    <thead role="rowgroup">
                        <tr role="row">
                            <th role="columnheader">device</th>
                            <th role="columnheader">{traffic.currentMonth || "—"}</th>
                            <th role="columnheader">{traffic.previousMonth || "—"}</th>
                        </tr>
                    </thead>
                    <tbody role="rowgroup">
                        {traffic.rows.map((r) => (
                            <TrafficRowView key={r.nodeIdHex} r={r} currentMonth={traffic.currentMonth || "—"} previousMonth={traffic.previousMonth || "—"} />
                        ))}
                    </tbody>
                    {traffic.rows.length >= 2 && (
                        <tfoot role="rowgroup">
                            <TotalRowView total={totalOf(traffic.rows)} currentMonth={traffic.currentMonth || "—"} previousMonth={traffic.previousMonth || "—"} />
                        </tfoot>
                    )}
                </table>
            </div>
            <p id="traffic-empty" className={"dim" + (traffic.rows.length > 0 ? " hidden" : "")}>
                no traffic has been relayed for these months yet.
            </p>
            <p className="dim">only traffic relayed through this server is counted — direct peer-to-peer transfers are not visible here.</p>
        </section>
    );
}

// The stat-card row; when the host block is absent (no samples persisted yet, or metrics disabled) one honest card says so.
// The sparklines span the SELECTED range ending at the server's generatedAtUtc (the cache may hold a wider loaded range).
function HostCards({ host, history, generatedAtUtc, rangeHours, bucketSeconds }: { host?: DashboardHost | null; history: DashboardHostPoint[]; generatedAtUtc: string; rangeHours: number; bucketSeconds: number }) {
    if (!host) {
        return (
            <div className="dash-grid">
                <div className="dash-card">
                    <h2>host metrics</h2>
                    <p className="dim">no samples yet — they appear once the server has sampled this host for a few minutes.</p>
                </div>
            </div>
        );
    }
    const hist = history; // the store's cached slice for the selected range — a delta's host.history holds only the newest buckets
    const pct = (v: number | null | undefined): string => (v == null ? "—" : v.toFixed(1) + "%");
    // The window's CPU peak comes from each bucket's max (a 1-minute average hides short spikes); older payloads without
    // cpuMaxPct fall back to the bucket average.
    const peakCpu = Math.max(...hist.map((s) => s.cpuMaxPct ?? s.cpuPct ?? 0), 0);
    const peakRam = Math.max(...hist.map((s) => s.ramUsedBytes ?? 0), 0);
    const peakSwap = Math.max(...hist.map((s) => s.swapUsedBytes ?? 0), 0);
    const ts = hist.map((s) => Date.parse(s.tsUtc));
    const parsedNow = Date.parse(generatedAtUtc);
    const axis = {
        nowMs: Number.isNaN(parsedNow) ? (ts[ts.length - 1] ?? 0) : parsedNow, // unparseable server time → end at the newest bucket
        rangeMs: rangeHours * 3_600_000,
        bucketMs: bucketSeconds * 1000,
    };
    const over = `over the last ${rangeHours} h`;
    const load = host.loadAvg && host.loadAvg.length ? host.loadAvg.map((l) => l.toFixed(2)).join(" · ") : "—";
    return (
        <div className="dash-grid">
            <div className="dash-card" id="dash-cpu">
                <h2>cpu</h2>
                <div className="dash-val">{pct(host.cpuPct)}</div>
                <Spark {...axis} points={hist.map((s, i) => ({ t: ts[i], v: s.cpuPct ?? 0 }))} label={`cpu % ${over} — peak ${peakCpu.toFixed(1)}%`} />
            </div>
            <div className="dash-card" id="dash-ram">
                <h2>memory</h2>
                <div className="dash-val">
                    {formatBytes(host.ramUsedBytes)} / {formatBytes(host.ramTotalBytes)}
                </div>
                <Spark {...axis} points={hist.map((s, i) => ({ t: ts[i], v: s.ramUsedBytes ?? 0 }))} label={`ram used ${over} — peak ${formatBytes(peakRam)}`} />
            </div>
            {/* Plan #8: cloned from memory. Total 0 = the host has no swap (said plainly, no sparkline); total unknown
                (null/omitted) renders "— / —" like the other null gauges, also without a sparkline. */}
            <div className="dash-card" id="dash-swap">
                <h2>swap</h2>
                {host.swapTotalBytes === 0 ? (
                    <p className="dim">no swap configured</p>
                ) : (
                    <>
                        <div className="dash-val">
                            {formatBytes(host.swapUsedBytes)} / {formatBytes(host.swapTotalBytes)}
                        </div>
                        {host.swapTotalBytes != null && (
                            <Spark {...axis} points={hist.map((s, i) => ({ t: ts[i], v: s.swapUsedBytes ?? 0 }))} label={`swap used ${over} — peak ${formatBytes(peakSwap)}`} />
                        )}
                    </>
                )}
            </div>
            <div className="dash-card" id="dash-disk">
                <h2>disk free</h2>
                <div className="dash-val">{formatBytes(host.diskFreeBytes)}</div>
                <p className="dim">of {formatBytes(host.diskTotalBytes)}{host.diskPath ? ` on ${host.diskPath}` : ""}</p>
            </div>
            <div className="dash-card" id="dash-load">
                <h2>load avg (1/5/15 m)</h2>
                <div className="dash-val mono">{load}</div>
            </div>
        </div>
    );
}

// One month's counters in the ExitTrafficCell "↑tx ↓rx" shape; when any exit counter is non-zero a muted sub-line
// breaks out the exit-relayed subset, with the full figures as a tooltip. data-label repeats the column header text.
function MonthCell({ label, side }: { label: string; side: TrafficMonthSide }) {
    const hasExit = side.exitTxBytes > 0 || side.exitRxBytes > 0;
    return (
        <td role="cell" data-label={label} className="mono">
            ↑{formatBytes(side.txBytes)} ↓{formatBytes(side.rxBytes)}
            {hasExit && (
                <>
                    {" "}
                    <span className="dim dash-exit-sub" title={`relayed through the internet exit: ↑${formatBytes(side.exitTxBytes)} ↓${formatBytes(side.exitRxBytes)}`}>
                        exit ↑{formatBytes(side.exitTxBytes)} ↓{formatBytes(side.exitRxBytes)}
                    </span>
                </>
            )}
        </td>
    );
}

function TrafficRowView({ r, currentMonth, previousMonth }: { r: TrafficDeviceRow; currentMonth: string; previousMonth: string }) {
    const name = r.name || `${r.nodeIdHex.slice(0, 8)}…`;
    return (
        <tr role="row">
            <td role="cell" data-label="device" className="name" title={r.nodeIdHex}>
                {name}
            </td>
            <MonthCell label={currentMonth} side={r.current} />
            <MonthCell label={previousMonth} side={r.previous} />
        </tr>
    );
}

// Exact integer byte sums of every device row, per month (plan #7) — no rounding before formatBytes.
function totalOf(rows: TrafficDeviceRow[]): { current: TrafficMonthSide; previous: TrafficMonthSide } {
    const zero = (): TrafficMonthSide => ({ txBytes: 0, rxBytes: 0, exitTxBytes: 0, exitRxBytes: 0 });
    const add = (a: TrafficMonthSide, b: TrafficMonthSide): TrafficMonthSide => ({
        txBytes: a.txBytes + b.txBytes,
        rxBytes: a.rxBytes + b.rxBytes,
        exitTxBytes: a.exitTxBytes + b.exitTxBytes,
        exitRxBytes: a.exitRxBytes + b.exitRxBytes,
    });
    return rows.reduce((t, r) => ({ current: add(t.current, r.current), previous: add(t.previous, r.previous) }), { current: zero(), previous: zero() });
}

// The <tfoot> total row: TrafficRowView's first-cell conventions, then the same MonthCell per month.
function TotalRowView({ total, currentMonth, previousMonth }: { total: { current: TrafficMonthSide; previous: TrafficMonthSide }; currentMonth: string; previousMonth: string }) {
    return (
        <tr role="row" className="dash-total">
            <td role="cell" data-label="device" className="name">
                total
            </td>
            <MonthCell label={currentMonth} side={total.current} />
            <MonthCell label={previousMonth} side={total.previous} />
        </tr>
    );
}
