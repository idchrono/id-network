// The dashboard tab (plan sqlite-storage-and-server-dashboard task 10) — the SPA's default landing page. Host vitals
// as stat cards (CPU %, RAM used/total, free disk + path, load avg trio) with recent-history sparklines drawn as
// inline SVG polylines in the client Sparkline.tsx style (no chart library; that component lives in Client.Core's UI
// and subscribes to its store, so it is re-implemented small here). Below: per-device traffic for this month vs last
// from GET /api/dashboard, using formatBytes like every other byte figure; the exit-relayed subset shows as a muted
// sub-line under each month cell (the ExitTrafficCell "↑tx ↓rx" idiom). Polls on MeshAccessCard's 30 s cadence — no
// SSE event exists for these numbers, so polling is the sibling pattern.
import { useEffect, useState } from "react";
import type { DashboardHost, DashboardResponse, TrafficDeviceRow, TrafficMonthSide } from "../types";
import { formatBytes, relTime } from "../utils";
import { useAdmin } from "../store";

const W = 240; // viewBox units — the svg stretches to its box (preserveAspectRatio="none"), as in the client Sparkline
const H = 40;

// One history series as an inline-SVG polyline; renders nothing until two points exist (client Sparkline's rule).
function Spark({ values, label }: { values: number[]; label: string }) {
    if (values.length < 2) return null;
    const max = Math.max(...values);
    const step = W / (values.length - 1);
    const pts = values.map((v, i) => `${+(i * step).toFixed(1)},${+(H - (max > 0 ? (v / max) * H : 0)).toFixed(1)}`).join(" ");
    return (
        <svg className="sparkline" viewBox={`0 0 ${W} ${H}`} preserveAspectRatio="none" role="img" aria-label={label}>
            <title>{label}</title>
            <polyline points={pts} />
        </svg>
    );
}

export default function DashboardPage() {
    const { api } = useAdmin();
    // Last good response + a fetch-failure reason (an old server without the endpoint keeps showing its reason, not "…").
    const [data, setData] = useState<DashboardResponse | null>(null);
    const [reason, setReason] = useState<string | null>(null);

    useEffect(() => {
        let live = true; // MeshAccessCard's guard: a late response after unmount is dropped
        const load = () =>
            void api<DashboardResponse>("/api/dashboard").then(
                (d) => {
                    if (!live) return;
                    setData(d);
                    setReason(null);
                },
                // A rejected token shows itself in the gate; anything else becomes the reason line.
                (e: Error) => {
                    if (live && !String(e.message).includes("unauthorized")) setReason(String(e.message));
                },
            );
        load();
        const t = setInterval(load, 30_000); // ClientsTable/MeshAccessCard cadence — no SSE event for dashboard data
        return () => {
            live = false;
            clearInterval(t);
        };
    }, [api]);

    if (!data) return <section className="dim">{reason ?? "…"}</section>; // AddDeviceCard's placeholder until the first GET lands

    const traffic = data.traffic ?? { currentMonth: "", previousMonth: "", rows: [] }; // defensive: partial payloads never blank the page
    return (
        <section className="dashboard">
            <div className="net-head">
                <h2>host</h2>
                <span className="spacer"></span>
                <span className="dim">updated {relTime(data.generatedAtUtc)}</span>
            </div>
            <HostCards host={data.host} />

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
function HostCards({ host }: { host?: DashboardHost | null }) {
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
    const hist = host.history ?? [];
    const pct = (v: number | null | undefined): string => (v == null ? "—" : v.toFixed(1) + "%");
    const peakCpu = Math.max(...hist.map((s) => s.cpuPct ?? 0), 0);
    const peakRam = Math.max(...hist.map((s) => s.ramUsedBytes ?? 0), 0);
    const load = host.loadAvg && host.loadAvg.length ? host.loadAvg.map((l) => l.toFixed(2)).join(" · ") : "—";
    return (
        <div className="dash-grid">
            <div className="dash-card" id="dash-cpu">
                <h2>cpu</h2>
                <div className="dash-val">{pct(host.cpuPct)}</div>
                <Spark values={hist.map((s) => s.cpuPct ?? 0)} label={`cpu % over the last ${hist.length} samples — peak ${peakCpu.toFixed(1)}%`} />
            </div>
            <div className="dash-card" id="dash-ram">
                <h2>memory</h2>
                <div className="dash-val">
                    {formatBytes(host.ramUsedBytes)} / {formatBytes(host.ramTotalBytes)}
                </div>
                <Spark values={hist.map((s) => s.ramUsedBytes ?? 0)} label={`ram used over the last ${hist.length} samples — peak ${formatBytes(peakRam)}`} />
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
