// The clients table — app.js renderClients (:146-189) incl. exit traffic rendering (:134), the empty-state line and
// the +30 s relative-time refresh (app.js:189). All text goes through React's escaping, like vanilla's textContent.
// Plan #81 item 7: presence events are the freshness source, so while the SSE stream is down that same 30 s tick also
// refetches the rows and the status cells say "stale" until a refetch lands — the table never asserts "online" on data
// older than the poll interval. Plan #81 item 4: a device that has never joined gets "regenerate join link" next to revoke.
// Plan #82 items 1-2: the never-joined row reads "waiting to join" instead of the misleading "offline", and the zero-device
// empty state carries the "+ add device" button itself rather than pointing at the head button.
import { useEffect, useRef, useState } from "react";
import { Badge, Button, Card, Dot, EmptyState, fmtBytes, relTime, Table, TableWrap, Td, Tr, useConfirm } from "@idnet/ui"; // plan #66 P1: the formatters are the kit `format` module; P3: the status cells on Badge/Dot; P4: the table on kit Table/Td in a Card page strip (decision 3); P5: the revoke confirm is kit useConfirm (ActionCard folded in)
import type { AddClientResponse, ClientRow, ExitTrafficStats } from "../types";
import { useAdmin } from "../store";
import { AddDeviceCard, DeviceAddedCard } from "./AddDeviceFlow";

const POLL_MS = 30_000; // the relative-time tick's period — the SSE-down fallback polls at exactly this, never faster

export default function ClientsTable() {
    const { store, loadClients, openModal } = useAdmin();
    // app.js:189 — re-render every 30 s (only while rows exist) so "last seen" stays honest without refetching —
    // and plan #81 item 7, refetch while the presence stream is down: after a gateway drop nothing invalidates the
    // cache anymore, so this tick is the only freshness left. One request per tick (inFlight), none while the tab is
    // hidden (DashboardPage's visibility handling), and it stops the moment the stream is live again — with SSE up
    // behaviour is exactly today's: events invalidate, the tick only redraws relative times.
    const [, setTick] = useState(0);
    const connLiveRef = useRef(store.connLive); // live mirror for the stable interval callback (DashboardPage's cacheRef idiom)
    connLiveRef.current = store.connLive;
    const pollInFlight = useRef(false);
    useEffect(() => {
        if (!store.clients.length) return;
        const t = setInterval(() => {
            setTick((n) => n + 1);
            if (connLiveRef.current === "live" || document.visibilityState !== "visible" || pollInFlight.current) return;
            pollInFlight.current = true;
            void loadClients().finally(() => {
                pollInFlight.current = false;
            });
        }, POLL_MS);
        return () => clearInterval(t);
    }, [store.clients.length, loadClients]);

    // app.js:150-151 — revoked rows are filtered out of the visible list; the empty hint shows when none remain.
    const visible = store.clients.filter((c) => !c.revoked);
    // The honest-stale marker (plan #81 task 06's idiom, per row): the stream is down AND the kept rows predate the
    // poll interval — i.e. at least one fallback poll was due and has not landed fresh data. A successful refetch
    // re-stamps store.clientsAt and it disappears; while the stream is live this is never true.
    const stale = store.connLive !== "live" && store.clientsAt !== null && Date.now() - store.clientsAt > POLL_MS;

    return (
        // The `card page` strip (plan #66 decision 3): the frameless table no longer sits on bare --bg.
        // The kit Table emits rt, the roles and the compact-card labels itself (AC3); TableWrap scrolls the 8 columns at medium widths.
        <Card page>
            <TableWrap>
                <Table id="clients" columns={["name", "status", "overlay ip", "version", "last seen", "exit traffic", "created", ""]}>
                    {visible.map((c) => <ClientRowView key={c.clientId} c={c} stale={stale} />)}
                </Table>
            </TableWrap>
            {/* plan #82 item 2: the textual pointer at the head button became the button itself — clicking runs the
                exact openModal DevicesPage's head button runs (AddDeviceCard imported from that flow, not duplicated). */}
            <EmptyState id="clients-empty" className={visible.length > 0 ? "hidden" : undefined}>
                no devices in this network yet.{" "}
                <Button variant="primary" onClick={() => openModal("add-device", <AddDeviceCard />)}>
                    + add device
                </Button>
            </EmptyState>
        </Card>
    );
}

function ClientRowView({ c, stale }: { c: ClientRow; stale: boolean }) {
    // app.js confirmRevoke(c) — the promise dialog + DELETE it runs (:447-458), on kit useConfirm since plan #66 P5.
    const { api, toast, loadClients, openModal } = useAdmin();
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
    // plan #81 item 4: a device that never joined lost its one-time link with no way back (re-adding hits 409).
    // POST /api/clients/{id}/join-link (task 02) mints a fresh one and burns the old; its response is the
    // AddClientResponse shape, so the same DeviceAddedCard from the add flow shows the link.
    const regenerate = async () => {
        try {
            const data = await api<AddClientResponse>(`/api/clients/${encodeURIComponent(c.clientId)}/join-link`, { method: "POST" });
            openModal("device-added", <DeviceAddedCard resp={data} />);
        } catch (e) {
            toast((e as Error).message, true); // 404/409 carry the server's own explanation — the same sticky error toast revoke uses
        }
    };
    // plan #82 item 1: the data for the distinction lives in every row (types.ts) — never seen AND not online is a
    // device that was added but never came up, not one that is merely switched off.
    const waiting = c.lastSeenUtc == null && !c.online && !c.revoked;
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
                    // plan #81 item 7: while the stream is down and the rows predate the poll interval the state word carries
                    // the warn "stale" marker (task 06's #dash-stale/#mesh-stale idiom) — the number is kept, but it stops pretending.
                    // plan #82 item 1: a row that was never seen renders a "waiting to join" Badge beside the Dot instead of
                    // "offline" — added but never connected is a different state with a different next step. The wording stays
                    // honest (risk note): it never claims the one-time join link still works.
                    <>
                        <Dot state={c.online ? "on" : "off"} />{" "}
                        {waiting ? (
                            <Badge title="this device was added but has never connected to the network">waiting to join</Badge>
                        ) : c.online ? (
                            "online"
                        ) : (
                            "offline"
                        )}
                        {stale && (
                            <span className="warn" title="the presence stream is down and a poll is overdue — this state is from the last successful fetch">
                                {" "}
                                stale
                            </span>
                        )}
                    </>
                )}
            </Td>
            <Td label="overlay ip" className="mono">{c.overlayIp || "—"}</Td>
            <Td label="version" className="mono dim">{c.clientVersion || "—"}</Td>
            <Td label="last seen" className="dim">{relTime(c.lastSeenUtc)}</Td>
            <ExitTrafficCell c={c} />
            <Td label="created" className="dim">{c.createdAtUtc ? new Date(c.createdAtUtc).toLocaleDateString() : "—"}</Td>
            <Td className="row-actions">
                {!c.revoked && c.lastSeenUtc == null && (
                    // plan #81 item 4: not-yet-joined device — its one-time link had exactly one copy; re-issue instead of
                    // re-adding (which 409s on the taken name). Same ghost idiom as revoke, next to it.
                    <Button
                        variant="ghost"
                        title="regenerate this device's join link — the old link stops working"
                        onClick={() => void regenerate()}
                    >
                        regenerate join link
                    </Button>
                )}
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
