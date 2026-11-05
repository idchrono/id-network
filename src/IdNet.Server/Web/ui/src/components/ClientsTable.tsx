// The clients table — app.js renderClients (:146-189) incl. exit traffic rendering (:134), the empty-state line and
// the +30 s relative-time refresh (app.js:189). All text goes through React's escaping, like vanilla's textContent.
import { useEffect, useState } from "react";
import { Badge, Button, Card, Dot, EmptyState, fmtBytes, relTime, Table, TableWrap, Td, Tr, useConfirm } from "@idnet/ui"; // plan #66 P1: the formatters are the kit `format` module; P3: the status cells on Badge/Dot; P4: the table on kit Table/Td in a Card page strip (decision 3); P5: the revoke confirm is kit useConfirm (ActionCard folded in)
import type { ClientRow, ExitTrafficStats } from "../types";
import { useAdmin } from "../store";

export default function ClientsTable() {
    const { store } = useAdmin();
    // app.js:189 — re-render every 30 s (only while rows exist) so "last seen" stays honest without refetching.
    const [, setTick] = useState(0);
    useEffect(() => {
        if (!store.clients.length) return;
        const t = setInterval(() => setTick((n) => n + 1), 30_000);
        return () => clearInterval(t);
    }, [store.clients.length]);

    // app.js:150-151 — revoked rows are filtered out of the visible list; the empty hint shows when none remain.
    const visible = store.clients.filter((c) => !c.revoked);

    return (
        // The `card page` strip (plan #66 decision 3): the frameless table no longer sits on bare --bg.
        // The kit Table emits rt, the roles and the compact-card labels itself (AC3); TableWrap scrolls the 8 columns at medium widths.
        <Card page>
            <TableWrap>
                <Table id="clients" columns={["name", "status", "overlay ip", "version", "last seen", "exit traffic", "created", ""]}>
                    {visible.map((c) => <ClientRowView key={c.clientId} c={c} />)}
                </Table>
            </TableWrap>
            <EmptyState id="clients-empty" className={visible.length > 0 ? "hidden" : undefined}>
                no devices in this network yet — use "+ add device" to generate a config.
            </EmptyState>
        </Card>
    );
}

function ClientRowView({ c }: { c: ClientRow }) {
    // app.js confirmRevoke(c) — the promise dialog + DELETE it runs (:447-458), on kit useConfirm since plan #66 P5.
    const { api, toast, loadClients } = useAdmin();
    const ask = useConfirm();
    const revoke = async () => {
        if (!(await ask({ title: "revoke " + c.name, message: REVOKE_WARNING(c), danger: true }))) return; // cancel / Escape / backdrop — no DELETE
        try {
            await api(`/api/clients/${encodeURIComponent(c.clientId)}`, { method: "DELETE" }); // app.js:453 — same request, same path encoding
            toast("revoke " + c.name); // :454-455 verbatim order (toast before the refetch; both unawaited there, chained here)
            void loadClients();
        } catch (e) {
            toast((e as Error).message, true); // the card's inline error p became a sticky error toast (plan #66 decision 6)
        }
    };
    return (
        <Tr className={c.revoked ? "revoked" : undefined}>
            <Td label="name" className="name">
                {c.name}
                {c.online && c.gateway ? (
                    // app.js:169-172 — the exit-node badge, online gateways only. Plan #66 P3: kit Badge (accent absorbs the .gw colour); the 8 px gap stays app-side.
                    <Badge tone="accent" className="gw" title="this device advertises internet exit — it is an exit node for the mesh">
                        exit
                    </Badge>
                ) : null}
                {c.online && c.transport === "tcp" ? (
                    // plan tcp-data-transport — the live session's data plane runs over its TCP data-link, not UDP. Kit Badge's neutral base is the .tcp look; only the gap stays app-side.
                    <Badge className="tcp" title="this device's mesh traffic is carried over a TCP data-link to the server instead of UDP">
                        tcp
                    </Badge>
                ) : null}
            </Td>
            <Td label="status">
                {c.revoked ? (
                    <Badge tone="err">revoked</Badge>
                ) : (
                    // plan #66 P3: the ●/○ glyph span becomes the kit CSS disc with the state word beside it (accepted look change).
                    <>
                        <Dot state={c.online ? "on" : "off"} /> {c.online ? "online" : "offline"}
                    </>
                )}
            </Td>
            <Td label="overlay ip" className="mono">{c.overlayIp || "—"}</Td>
            <Td label="version" className="mono dim">{c.clientVersion || "—"}</Td>
            <Td label="last seen" className="dim">{relTime(c.lastSeenUtc)}</Td>
            <ExitTrafficCell c={c} />
            <Td label="created" className="dim">{c.createdAtUtc ? new Date(c.createdAtUtc).toLocaleDateString() : "—"}</Td>
            <Td className="row-actions">
                {!c.revoked && (
                    // app.js:163-165 — the revoke button opens confirmRevoke's action card.
                    // plan #52 task 05 pilot: @idnet/ui Button — variant "ghost" + className "danger" render the very same class list.
                    <Button
                        variant="ghost"
                        className="danger"
                        title="revoke this device — its config stops working immediately"
                        onClick={() => void revoke()}
                    >
                        revoke
                    </Button>
                )}
            </Td>
        </Tr>
    );
}

// app.js:134-144 renderExitTraffic — "label: ↑tx ↓rx" per exit, joined with "; ", label = the mesh client's name when known.
function ExitTrafficCell({ c }: { c: ClientRow }) {
    const { store } = useAdmin();
    const traffic = c.exitTraffic;
    if (!traffic || Object.keys(traffic).length === 0) return <Td label="exit traffic" className="dim">—</Td>;
    const parts: string[] = [];
    for (const [exitId, stats] of Object.entries<ExitTrafficStats>(traffic)) {
        const shortId = exitId.length > 8 ? exitId.slice(0, 8) : exitId;
        const exitClient = store.clients.find((x) => x.nodeIdHex === exitId);
        const label = exitClient ? exitClient.name : shortId;
        parts.push(`${label}: ↑${fmtBytes(stats.txBytes)} ↓${fmtBytes(stats.rxBytes)}`);
    }
    return <Td label="exit traffic" className="mono dim">{parts.join("; ")}</Td>;
}

// app.js confirmRevoke's (:447-458) warning copy — the message of the kit Confirm dialog that replaced the
// action card (plan #66 P5): same words, cancel/Escape means no DELETE, DELETE failures surface as sticky toasts.
const REVOKE_WARNING = (c: ClientRow) =>
    `The device '${c.name}' (${c.overlayIp || "offline"}) stops working immediately — its live session is dropped and its key no longer opens new traffic. This cannot be undone (the name frees up for a new device).`;
