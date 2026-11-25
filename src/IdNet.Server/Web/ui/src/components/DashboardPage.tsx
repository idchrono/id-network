// The dashboard tab (plan sqlite-storage-and-server-dashboard task 10) — the SPA's default landing page. Host vitals
// as stat cards (CPU %, RAM used/total, free disk + path, load avg trio) on the kit StatTile (stacked, plan #66 P3)
// with recent-history sparklines on the kit Sparkline (its time axis, gap break and isolated-point tick are exactly
// what the local Spark hand-rolled; the Spark migration is that plan's P3 too).
// Plan #84 task 07: the per-device traffic table moved to the Devices tab (it reads next to the device list there)
// and the full MeshAccessCard moved here — the landing tab answers "where am I in the mesh" without a tab switch.
// Its 30 s /api/server/mesh poll runs next to the mesh tile's identical poll (both read the same endpoint):
// pre-existing across tabs, kept as-is for a minimal diff.
// Refresh (plan #6 task 05): a 1 h / 4 h / 12 h selector (LogConsole's pill chips) drives GET /api/dashboard?range=Xh.
// The minute-bucket history lives in the store (dashboardCache.ts), so it survives tab switches: when the cache already
// covers the selected range, mount / range change / every poll sends a delta (&since=<last cached bucket tsUtc>) and a
// narrower range is only a local slice; otherwise one full request loads the range. Deltas keep asking for the range the
// cache was LOADED for (range=<loadedRangeHours>h), not the selected one, so after narrowing the wider cache stays
// trimmed and re-widening up to it costs nothing. Polls every 5 s, only while this tab is mounted and the document is
// visible — no SSE event exists for these numbers, so polling is the sibling pattern.
// Plan #83 item 1: a mesh-summary strip above the host section answers the landing-page question at a glance —
// devices online/total from the store's SSE-fed clients (revoked excluded, ClientsTable's filter), server-node state on
// the same 30 s /api/server/mesh poll MeshAccessCard runs, server uptime from the auth-status probe advanced against
// its receivedAt. #84 task 07 moved the full mesh card onto this page, so the mesh tile keeps only its state word —
// the address itself is stated once, on the card (AC3).
// Plan #83 item 2: history buckets with no value pass null to the Sparkline, which breaks the polyline at holes —
// a missing bucket is a gap, not a cliff to zero (peaks keep zero-coalescing; only the plotted series changed).
import { useEffect, useRef, useState } from "react";
import { ChipGroup, Panel, Sparkline, StatTile, SummaryStrip, SummaryTile, fmtBytes, relTime, Stack } from "@idnet/ui"; // plan #66 P1: kit ChipGroup + format module; P3: StatTile + Sparkline; plan #146/#155: Panel, SummaryStrip/SummaryTile and Stack compose the page
import type { DashboardHost, DashboardHostPoint, DashboardResponse, MeshStatus } from "../types";
import { useAdmin } from "../store";
import { applyDeltaResponse, applyFullResponse, DEFAULT_BUCKET_SECONDS, trimHistory, type DashboardCache, type DashboardRange } from "../dashboardCache";
import MeshAccessCard from "./MeshAccessCard";
import ServerAccessCard from "./ServerAccessCard";

const POLL_MS = 5_000; // the server samples the host every 5 s — polling faster would only re-read the same bucket
const RANGES: readonly DashboardRange[] = [1, 4, 12];
const MESH_STATE: Record<MeshStatus["state"], string> = { up: "up", starting: "joining", disabled: "disabled" }; // mesh tile copy (plan #83 item 1)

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
    const { api, store, setRange, applyFull, applyDelta } = useAdmin();
    const dash = store.dashboard;
    const rangeHours = dash.rangeHours;
    // A fetch-failure reason (a failed fetch keeps showing its reason, not "…"); the data itself lives in the store.
    // While data exists it also drives the stale line in the host head (plan #81 task 06) — numbers stay, but the
    // page says out loud they are no longer fresh and why.
    const [reason, setReason] = useState<string | null>(null);

    // Mesh tile (plan #83 item 1): GET /api/server/mesh on MeshAccessCard's exact cadence — mount + 30 s, live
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

    // Mesh-summary strip values (plan #83 item 1): devices counted from the store (revoked excluded from total — the
    // same filter ClientsTable shows), uptime = the probe's snapshot advanced by the time since it landed (the store
    // keeps receivedAt; every 5 s poll re-renders and refreshes the figure).
    const active = store.clients.filter((c) => !c.revoked);
    const online = active.filter((c) => c.online).length;
    const auth = store.authStatus;
    const uptimeText = auth != null && auth.uptimeSeconds != null ? fmtUptime(auth.uptimeSeconds + (Date.now() - auth.receivedAt) / 1000) : "…";
    const trafficTotal = data.traffic.rows.reduce((sum, r) => sum + r.current.rxBytes + r.current.txBytes, 0);
    const revoked = store.clients.filter((c) => c.revoked).length;
    return (
        <Stack gap="md">
            {/* plan #155: the four facts the landing page answers — devices, mesh state, uptime, the month's traffic */}
            <SummaryStrip>
                <SummaryTile id="dash-devices" label="devices" value={`${online} online / ${active.length} total`} detail={revoked > 0 ? `${revoked} revoked` : undefined} />
                <SummaryTile
                    id="dash-mesh"
                    label="mesh"
                    value={(mesh && MESH_STATE[mesh.state]) ?? "…"}
                    tone={mesh?.state === "up" ? "accent" : "neutral"}
                    detail={mesh?.state === "disabled" && mesh.reason != null ? mesh.reason : undefined}
                />
                <SummaryTile id="dash-uptime" label="server uptime" value={uptimeText} />
                <SummaryTile id="dash-traffic" label="traffic this month" value={fmtBytes(trafficTotal)} detail={data.traffic.currentMonth} />
            </SummaryStrip>

            {/* plan #155: the host block is a Panel; its head carries the range chips and the freshness line */}
            <Panel
                title="host"
                subtitle={`sampled every ${bucketSeconds} s · the last ${rangeHours} h`}
                actions={
                    <>
                        {reason != null && <span className="warn" id="dash-stale">stale — {reason}</span>}
                        <span className="dim">updated {relTime(data.generatedAtUtc)}</span>
                        <ChipGroup
                            className="dash-range"
                            label="history range"
                            options={RANGES.map((r) => ({ value: String(r), label: r + "h" }))}
                            value={String(rangeHours)}
                            onChange={(v) => setRange(Number(v) as DashboardRange)}
                        />
                    </>
                }
            >
                <HostCards host={data.host} history={history} generatedAtUtc={data.generatedAtUtc} rangeHours={rangeHours} bucketSeconds={bucketSeconds} />
            </Panel>

            {/* plan #84 task 07: the full mesh-access card — the address, copy button and stale line live here once;
                the summary tile above only counts states. */}
            <MeshAccessCard />

            {/* spec #236 task 04: the three /api/settings cards — bind, trusted proxies, public-IP pin — beside the
                address they all shape: where this server listens and what it announces. */}
            <ServerAccessCard />
        </Stack>
    );
}

// The stat-card row on kit StatTiles (plan #66 P3, decision 7: the .dash-card/.dash-val cards converge to the stacked tile —
// the tile's id stays the anchor, #dash-cpu …); when the host block is absent (no samples persisted yet, or metrics disabled)
// one honest card says so. The sparklines span the SELECTED range ending at the server's generatedAtUtc (the cache may hold
// a wider loaded range) on the kit Sparkline's time axis: from/to = the window, gap = 2 buckets (plan #6 task 06 semantics).
function HostCards({ host, history, generatedAtUtc, rangeHours, bucketSeconds }: { host?: DashboardHost | null; history: DashboardHostPoint[]; generatedAtUtc: string; rangeHours: number; bucketSeconds: number }) {
    if (!host) {
        return (
            <div className="stat-grid">
                <StatTile stacked label="host metrics" value={null}>
                    <p className="dim">no samples yet — they appear once the server has sampled this host for a few minutes.</p>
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
        <div className="stat-grid">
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
                    <p className="dim">no swap configured</p>
                </StatTile>
            ) : (
                <StatTile stacked id="dash-swap" label="swap" value={`${fmtBytes(host.swapUsedBytes)} / ${fmtBytes(host.swapTotalBytes)}`}>
                    {host.swapTotalBytes != null && (
                        <Sparkline series={[{ data: hist.map((s) => s.swapUsedBytes ?? null) }]} timestamps={ts} from={from} to={nowMs} gap={gap} ariaLabel={`swap used ${over} — peak ${fmtBytes(peakSwap)}`} />
                    )}
                </StatTile>
            )}
            <StatTile stacked id="dash-disk" label="disk free" value={fmtBytes(host.diskFreeBytes)}>
                <p className="dim">of {fmtBytes(host.diskTotalBytes)}{host.diskPath ? ` on ${host.diskPath}` : ""}</p>
            </StatTile>
            <StatTile stacked id="dash-load" label="load avg (1/5/15 m)" value={load} />
        </div>
    );
}
