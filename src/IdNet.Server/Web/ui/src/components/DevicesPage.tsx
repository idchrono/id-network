// The devices area of the Overview tab (plan #155): one Panel with the toolbar in its head (search, online-first,
// + add device), the clients table in the body, and the per-device traffic table in its own Panel below.
// The toolbar state lives here so the controls render in the panel head while the table stays a pure view; the
// add-device CTA moves into the zero-device empty state (plan #103) exactly as before.
// Traffic data is the store dashboard slice that DashboardPage polls every 5 s — this page issues no GET of its own.
import { useState } from "react";
import { Button, EmptyState, Input, Panel, Stack, Switch, Table, TableWrap, Td, Tr, fmtBytes } from "@idnet/ui"; // plan #155: Panel head carries the toolbar (online-first is a Switch), Stack the page flow
import type { TrafficDeviceRow, TrafficMonthSide } from "../types";
import { useAdmin } from "../store";
import ClientsTable from "./ClientsTable";
import { AddDeviceCard } from "./AddDeviceFlow";

export default function DevicesPage() {
    const a = useAdmin();
    const data = a.store.dashboard.last;
    const traffic = data?.traffic ?? { currentMonth: "", previousMonth: "", rows: [] }; // defensive: partial payloads never blank the page
    // Plan #103: at zero devices ClientsTable's zero-device empty state carries the "+ add device" CTA (#82 item 2) —
    // the head offers its button only while that empty state cannot, so the tab shows the CTA exactly once per state.
    const active = a.store.clients.filter((c) => !c.revoked);
    const revoked = a.store.clients.filter((c) => c.revoked);
    const zeroDevices = active.length === 0;
    // Plan #83 item 3 — the toolbar state, lifted so the controls can render in the Panel head (plan #155): search by a
    // case-insensitive name / overlay-IP fragment, online-first sort on by default (stable, creation order survives).
    const [query, setQuery] = useState("");
    const [onlineFirst, setOnlineFirst] = useState(true);

    return (
        <Stack gap="md">
            <Panel
                title="devices"
                subtitle={
                    zeroDevices
                        ? "no device has joined this server yet"
                        : `${active.filter((c) => c.online).length} online · ${active.length} total${revoked.length > 0 ? ` · ${revoked.length} revoked` : ""}`
                }
                actions={
                    <>
                        <Input
                            id="clients-search"
                            type="search"
                            placeholder="search devices"
                            aria-label="search devices"
                            value={query}
                            onChange={(e) => setQuery(e.target.value)}
                        />
                        <Switch id="clients-online-first" size="sm" checked={onlineFirst} onChange={setOnlineFirst} ariaLabel="online first" label="online first" />
                        {zeroDevices ? undefined : (
                            <Button id="add-device" variant="primary" onClick={() => a.openModal("add-device", <AddDeviceCard />)}>
                                + add device
                            </Button>
                        )}
                    </>
                }
            >
                <ClientsTable query={query} onlineFirst={onlineFirst} />
            </Panel>

            {data && (
                <Panel title="device traffic" subtitle={`${traffic.currentMonth || "—"} versus ${traffic.previousMonth || "—"}, per device`}>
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
                            {traffic.rows.map((r) => <TrafficRowView key={r.nodeIdHex} r={r} currentMonth={traffic.currentMonth || "—"} previousMonth={traffic.previousMonth || "—"} />)}
                        </Table>
                    </TableWrap>
                    <EmptyState id="traffic-empty" className={traffic.rows.length > 0 ? "hidden" : undefined}>
                        no traffic has been relayed for these months yet.
                    </EmptyState>
                    <p className="dim">only traffic relayed through this server is counted — direct peer-to-peer transfers are not visible here.</p> {/* plan lan-direct #178: the footnote #15 retired — LAN-direct frames cross neither the relay nor relayed= */}
                </Panel>
            )}
        </Stack>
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
