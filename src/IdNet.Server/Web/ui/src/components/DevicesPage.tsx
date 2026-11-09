// The devices tab content, extracted from App.tsx for parity with the other tabs. Holds the SectionHead (h2 + add-device
// button — hidden at zero devices since plan #103, where ClientsTable's empty state carries the one CTA), ClientsTable and
// — plan #84 task 07 — the per-device traffic table below it (moved off the Dashboard, so the
// rows read next to the device list); the MeshAccessCard it used to end with moved to the Dashboard. AddDeviceFlow
// opens as the kit Modal via store.openModal (plan #66 P5).
// Traffic data comes from the same store dashboard slice DashboardPage polls every 5 s; the traffic rows themselves are
// month totals, so this tab only ensures the slice LOADS when it is empty (a "#/logs?…" boot never mounts the
// dashboard) — one full GET, no polling here; switching to the Dashboard hands the 5 s cadence back to it.
import { useEffect, useRef } from "react";
import { Button, Card, EmptyState, fmtBytes, SectionHead, Table, TableWrap, Td, Tr } from "@idnet/ui"; // plan #66 P4: the head on the kit SectionHead; the traffic table on the kit Table shell in a Card page strip (decision 3)
import type { DashboardResponse, TrafficDeviceRow, TrafficMonthSide } from "../types";
import { useAdmin } from "../store";
import ClientsTable from "./ClientsTable";
import { AddDeviceCard } from "./AddDeviceFlow";

export default function DevicesPage() {
    const a = useAdmin();
    const dash = a.store.dashboard;
    // Exactly one load attempt per mount while the cache is empty (ref guard: store updates keep re-running this
    // effect, and a failure must not turn into a GET per update). Dashboard's tab is never mounted at the same time,
    // so nothing races. A failure stays silent here — the dashboard names its poll failures in its own stale line.
    const loadStartedRef = useRef(false);
    useEffect(() => {
        if (dash.last || loadStartedRef.current) return;
        loadStartedRef.current = true;
        const range = dash.rangeHours;
        void a.api<DashboardResponse>(`/api/dashboard?range=${range}h`).then(
            (d) => a.applyFull(d, range),
            () => {
                /* unreachable server: the traffic section simply renders no rows */
            },
        );
    }, [a, dash]);

    const data = dash.last;
    const traffic = data?.traffic ?? { currentMonth: "", previousMonth: "", rows: [] }; // defensive: partial payloads never blank the page
    // Plan #103: at zero devices ClientsTable's zero-device empty state carries the "+ add device" CTA (#82 item 2) —
    // the head offers its button only while that empty state cannot, so the tab shows the CTA exactly once per state.
    const zeroDevices = !a.store.clients.some((c) => !c.revoked);
    return (
        <section>
            {/* the server hosts exactly one network — the per-network sidebar/head (vanilla's networks list,
                rename/delete) is gone; the devices area opens straight with its one action */}
            <SectionHead
                title="devices"
                actions={
                    zeroDevices ? undefined : (
                        <Button
                            id="add-device"
                            variant="primary"
                            onClick={() => a.openModal("add-device", <AddDeviceCard />)}
                        >
                            + add device
                        </Button>
                    )
                }
            />
            <ClientsTable />
            {data && (
                <>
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
                        {/* Plan #84 task 07: on the Dashboard this sentence became a start CTA at zero devices (#82 item 2);
                            on Devices that CTA is redundant — ClientsTable's own zero-device empty state already offers
                            "+ add device" — so it degrades to the plain sentence here, CTA nowhere. */}
                        <EmptyState id="traffic-empty" className={traffic.rows.length > 0 ? "hidden" : undefined}>
                            no traffic has been relayed for these months yet.
                        </EmptyState>
                    </Card>
                </>
            )}
        </section>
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
