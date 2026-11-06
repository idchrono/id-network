// The dashboard tab (plan sqlite-storage-and-server-dashboard task 10) — the SPA's default landing page. Host vitals
// as stat cards (CPU %, RAM used/total, free disk + path, load avg trio) on the kit StatTile (stacked, plan #66 P3)
// with recent-history sparklines on the kit Sparkline (its time axis, gap break and isolated-point tick are exactly
// what the local Spark hand-rolled; the Spark migration is that plan's P3 too). Below: per-device traffic for this month vs last
// from GET /api/dashboard, using fmtBytes like every other byte figure; the exit-relayed subset shows as a muted
// sub-line under each month cell (the ExitTrafficCell "↑tx ↓rx" idiom).
// Refresh (plan #6 task 05): a 1 h / 4 h / 12 h selector (LogConsole's pill chips) drives GET /api/dashboard?range=Xh.
// The minute-bucket history lives in the store (dashboardCache.ts), so it survives tab switches: when the cache already
// covers the selected range, mount / range change / every poll sends a delta (&since=<last cached bucket tsUtc>) and a
// narrower range is only a local slice; otherwise one full request loads the range. Deltas keep asking for the range the
// cache was LOADED for (range=<loadedRangeHours>h), not the selected one, so after narrowing the wider cache stays
// trimmed and re-widening up to it costs nothing. Polls every 5 s, only while this tab is mounted and the document is
// visible — no SSE event exists for these numbers, so polling is the sibling pattern.
// Plan #83 item 1: a mesh-summary strip above the host section answers the landing-page question without tab switches —
// devices online/total from the store's SSE-fed clients (revoked excluded, ClientsTable's filter), exit-node state on
// the same 30 s /api/server/mesh poll MeshAccessCard runs, server uptime from the auth-status probe advanced against
// its receivedAt. Summary numbers only on kit StatTiles — 4/4 moves the full cards, these complement, never duplicate.
// Plan #83 item 2: history buckets with no value pass null to the Sparkline, which breaks the polyline at holes —
// a missing bucket is a gap, not a cliff to zero (peaks keep zero-coalescing; only the plotted series changed).
import { useEffect, useRef, useState } from "react";
import { Button, Card, ChipGroup, EmptyState, SectionHead, Sparkline, StatTile, Table, fmtBytes, relTime, TableWrap, Td, Tr } from "@idnet/ui"; // plan #66 P1: kit ChipGroup + format module; P3: StatTile + Sparkline; P4: heads on SectionHead, the table cells on kit Tr/Td inside a Card page strip (decision 3); P5: the traffic table shell is kit Table, totals row in its foot slot
import type { DashboardHost, DashboardHostPoint, DashboardResponse, MeshStatus, TrafficDeviceRow, TrafficMonthSide } from "../types";
import { useAdmin } from "../store";
import { applyDeltaResponse, applyFullResponse, DEFAULT_BUCKET_SECONDS, trimHistory, type DashboardCache, type DashboardRange } from "../dashboardCache";

const POLL_MS = 5_000; // the server samples the host every 5 s — polling faster would only re-read the same bucket
const RANGES: readonly DashboardRange[] = [1, 4, 12];
const EXIT_STATE: Record<MeshStatus["state"], string> = { up: "up", starting: "joining", disabled: "disabled" }; // exit-node tile copy (plan #83 item 1)

// Human uptime for the tile (plan #83 item 1): "3 d 4 h", "4 h 12 m" under a day, "7 m" under an hour.
function fmtUptime(totalSeconds: number): string {
    const sec = Math.max(0, Math.floor(totalSeconds));
    const d = Math.floor(sec / 86_400);
    const h = Math.floor((sec % 86_400) / 3_600);
    const m = Math.floor((sec % 3_600) / 60);
    if (d > 0) return `${d} d ${h} h`;
    if (h > 0) return `${h} h ${m} m`;
    return `${m} m`;
}

export default function DashboardPage() {
    const { api, store, setRange, setTab, applyFull, applyDelta } = useAdmin();
    const dash = store.dashboard;
    const rangeHours = dash.rangeHours;
    // A fetch-failure reason (a failed fetch keeps showing its reason, not "…"); the data itself lives in the store.
    // While data exists it also drives the stale line in the host head (plan #81 task 06) — numbers stay, but the
    // page says out loud they are no longer fresh and why.
    const [reason, setReason] = useState<string | null>(null);

    // Exit-node tile (plan #83 item 1): GET /api/server/mesh on MeshAccessCard's exact cadence — mount + 30 s, live
    // guard — no SSE event exists for node state, so the tile keeps polling too. It reads only the state word (the
    // card stays the full mesh-access story: URL, copy button, stale line); a failed fetch leaves the tile on "…".
    const [mesh, setMesh] = useState<MeshStatus | null>(null);
    useEffect(() => {
        let live = true;
        const load = (): void => {
            void api<MeshStatus>("/api/server/mesh").then(
                (d) => {
                    if (live) setMesh(d);
                },
                () => {
                    /* no answer yet — the tile keeps its placeholder until one lands */
                },
            );
        };
        load();
        const t = setInterval(load, 30_000);
        return () => {
            live = false;
            clearInterval(t);
        };
    }, [api]);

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

    // Mesh-summary strip values (plan #83 item 1): devices counted from the store (revoked excluded from total — the
    // same filter ClientsTable shows), uptime = the probe's snapshot advanced by the time since it landed (the store
    // keeps receivedAt; every 5 s poll re-renders and refreshes the figure).
    const active = store.clients.filter((c) => !c.revoked);
    const online = active.filter((c) => c.online).length;
    const auth = store.authStatus;
    const uptimeText = auth != null && auth.uptimeSeconds != null ? fmtUptime(auth.uptimeSeconds + (Date.now() - auth.receivedAt) / 1000) : "…";
    return (
        <section className="dashboard">
            <div className="dash-grid mesh-summary">
                <StatTile stacked id="dash-devices" label="devices" value={`${online} online / ${active.length} total`} />
                <StatTile stacked id="dash-exit" label="exit node" value={(mesh && EXIT_STATE[mesh.state]) ?? "…"}>
                    {mesh?.state === "up" && mesh.overlayIp != null && <p className="dim dash-detail">{mesh.overlayIp}</p>}
                    {mesh?.state === "disabled" && mesh.reason != null && <p className="dim dash-detail">{mesh.reason}</p>}
                </StatTile>
                <StatTile stacked id="dash-uptime" label="server uptime" value={uptimeText} />
            </div>
            <SectionHead
                title="host"
                actions={
                    <>
                        <span className="dim">updated {relTime(data.generatedAtUtc)}</span>
                        {/* plan #81 task 06: a poll that failed after a first success keeps the numbers visible but
                            stops pretending they are live — the reason reads together with the age of the last good one. */}
                        {reason != null && <span className="warn" id="dash-stale">stale — {reason}</span>}
                    </>
                }
            >
                <ChipGroup
                    className="dash-range"
                    label="history range"
                    options={RANGES.map((r) => ({ value: String(r), label: r + "h" }))}
                    value={String(rangeHours)}
                    onChange={(v) => setRange(Number(v) as DashboardRange)}
                />
            </SectionHead>
            <HostCards host={data.host} history={history} generatedAtUtc={data.generatedAtUtc} rangeHours={rangeHours} bucketSeconds={bucketSeconds} />

            <SectionHead className="dash-traffic-head" title="device traffic" />
            {/* The `card page` strip (plan #66 decision 3): the frameless table no longer sits on bare --bg.
                The shell is the kit Table since its P5 `foot` slot shipped (task 13's hand-written one collapsed,
                task 16): head strings render as kit Th, the total row keeps the <tfoot role="rowgroup"> it must
                live in — out of the responsive sweep's "table tbody tr" counts and the label-equals-header sweep. */}
            <Card page>
                <TableWrap>
                    <Table
                        id="traffic"
                        columns={["device", traffic.currentMonth || "—", traffic.previousMonth || "—"]}
                        foot={
                            traffic.rows.length >= 2 ? (
                                <TotalRowView total={totalOf(traffic.rows)} currentMonth={traffic.currentMonth || "—"} previousMonth={traffic.previousMonth || "—"} />
                            ) : undefined
                        }
                    >
                        {traffic.rows.map((r) => (
                            <TrafficRowView key={r.nodeIdHex} r={r} currentMonth={traffic.currentMonth || "—"} previousMonth={traffic.previousMonth || "—"} />
                        ))}
                    </Table>
                </TableWrap>
                {/* Plan #82 item 2: a brand-new server opened this sentence with no way forward — at zero devices (the
                    same truth ClientsTable shows) it becomes a start CTA onto the devices tab. With clients present the
                    sentence stays exactly as it was. */}
                <EmptyState id="traffic-empty" className={traffic.rows.length > 0 ? "hidden" : undefined}>
                    {store.clients.length === 0 ? (
                        <>
                            no devices in this network yet.{" "}
                            <Button variant="primary" onClick={() => setTab("devices")}>
                                + add your first device
                            </Button>
                        </>
                    ) : (
                        "no traffic has been relayed for these months yet."
                    )}
                </EmptyState>
            </Card>
        </section>
    );
}

// The stat-card row on kit StatTiles (plan #66 P3, decision 7: the .dash-card/.dash-val cards converge to the stacked tile —
// the tile's id stays the anchor, #dash-cpu …); when the host block is absent (no samples persisted yet, or metrics disabled)
// one honest card says so. The sparklines span the SELECTED range ending at the server's generatedAtUtc (the cache may hold
// a wider loaded range) on the kit Sparkline's time axis: from/to = the window, gap = 2 buckets (plan #6 task 06 semantics).
function HostCards({ host, history, generatedAtUtc, rangeHours, bucketSeconds }: { host?: DashboardHost | null; history: DashboardHostPoint[]; generatedAtUtc: string; rangeHours: number; bucketSeconds: number }) {
    if (!host) {
        return (
            <div className="dash-grid">
                <StatTile stacked label="host metrics" value={null}>
                    <p className="dim dash-detail">no samples yet — they appear once the server has sampled this host for a few minutes.</p>
                </StatTile>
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
    const nowMs = Number.isNaN(parsedNow) ? (ts[ts.length - 1] ?? 0) : parsedNow; // unparseable server time → end at the newest bucket
    const from = nowMs - rangeHours * 3_600_000; // the window's start; the axis clamps x to [0, W] (trimHistory's floor bucket sits up to one bucket before it)
    const gap = 2 * bucketSeconds * 1000; // more than 2 buckets apart breaks the polyline — the sampler was down, nothing interpolates across
    const over = `over the last ${rangeHours} h`;
    const load = host.loadAvg && host.loadAvg.length ? host.loadAvg.map((l) => l.toFixed(2)).join(" · ") : "—";
    return (
        <div className="dash-grid">
            <StatTile stacked id="dash-cpu" label="cpu" value={pct(host.cpuPct)}>
                <Sparkline series={[{ data: hist.map((s) => s.cpuPct ?? null) }]} timestamps={ts} from={from} to={nowMs} gap={gap} ariaLabel={`cpu % ${over} — peak ${peakCpu.toFixed(1)}%`} />
            </StatTile>
            <StatTile stacked id="dash-ram" label="memory" value={`${fmtBytes(host.ramUsedBytes)} / ${fmtBytes(host.ramTotalBytes)}`}>
                <Sparkline series={[{ data: hist.map((s) => s.ramUsedBytes ?? null) }]} timestamps={ts} from={from} to={nowMs} gap={gap} ariaLabel={`ram used ${over} — peak ${fmtBytes(peakRam)}`} />
            </StatTile>
            {/* Plan #8: cloned from memory. Total 0 = the host has no swap (said plainly, no value and no sparkline); total
                unknown (null/omitted) renders "— / —" like the other null gauges, also without a sparkline. */}
            {host.swapTotalBytes === 0 ? (
                <StatTile stacked id="dash-swap" label="swap" value={null}>
                    <p className="dim dash-detail">no swap configured</p>
                </StatTile>
            ) : (
                <StatTile stacked id="dash-swap" label="swap" value={`${fmtBytes(host.swapUsedBytes)} / ${fmtBytes(host.swapTotalBytes)}`}>
                    {host.swapTotalBytes != null && (
                        <Sparkline series={[{ data: hist.map((s) => s.swapUsedBytes ?? null) }]} timestamps={ts} from={from} to={nowMs} gap={gap} ariaLabel={`swap used ${over} — peak ${fmtBytes(peakSwap)}`} />
                    )}
                </StatTile>
            )}
            <StatTile stacked id="dash-disk" label="disk free" value={fmtBytes(host.diskFreeBytes)}>
                <p className="dim dash-detail">of {fmtBytes(host.diskTotalBytes)}{host.diskPath ? ` on ${host.diskPath}` : ""}</p>
            </StatTile>
            <StatTile stacked id="dash-load" label="load avg (1/5/15 m)" value={load} />
        </div>
    );
}

// One month's counters in the ExitTrafficCell "↑tx ↓rx" shape; when any exit counter is non-zero a muted sub-line
// breaks out the exit-relayed subset, with the full figures as a tooltip. The compact-card label repeats the column header text.
function MonthCell({ label, side }: { label: string; side: TrafficMonthSide }) {
    const hasExit = side.exitTxBytes > 0 || side.exitRxBytes > 0;
    return (
        <Td label={label} className="mono">
            ↑{fmtBytes(side.txBytes)} ↓{fmtBytes(side.rxBytes)}
            {hasExit && (
                <>
                    {" "}
                    <span className="dim dash-exit-sub" title={`relayed through the internet exit: ↑${fmtBytes(side.exitTxBytes)} ↓${fmtBytes(side.exitRxBytes)}`}>
                        exit ↑{fmtBytes(side.exitTxBytes)} ↓{fmtBytes(side.exitRxBytes)}
                    </span>
                </>
            )}
        </Td>
    );
}

function TrafficRowView({ r, currentMonth, previousMonth }: { r: TrafficDeviceRow; currentMonth: string; previousMonth: string }) {
    const name = r.name || `${r.nodeIdHex.slice(0, 8)}…`;
    return (
        <Tr>
            <Td label="device" className="name" title={r.nodeIdHex}>
                {name}
            </Td>
            <MonthCell label={currentMonth} side={r.current} />
            <MonthCell label={previousMonth} side={r.previous} />
        </Tr>
    );
}

// Exact integer byte sums of every device row, per month (plan #7) — no rounding before fmtBytes.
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
        <Tr className="dash-total">
            <Td label="device" className="name">
                total
            </Td>
            <MonthCell label={currentMonth} side={total.current} />
            <MonthCell label={previousMonth} side={total.previous} />
        </Tr>
    );
}
