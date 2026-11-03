// The clients table — app.js renderClients (:146-189) incl. exit traffic rendering (:134), the empty-state line and
// the +30 s relative-time refresh (app.js:189). All text goes through React's escaping, like vanilla's textContent.
import { useEffect, useState } from "react";
import { Button } from "@idnet/ui";
import type { ClientRow, ExitTrafficStats } from "../types";
import { formatBytes, relTime } from "../utils";
import { useAdmin } from "../store";
import ActionCard from "./ActionCard";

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
        <>
            {/* .table-wrap: medium widths scroll the 8 columns inside this box; rt + roles + data-labels: the compact card layout (responsive.css) */}
            <div className="table-wrap">
                <table id="clients" className="rt" role="table">
                    <thead role="rowgroup">
                        <tr role="row">
                            <th role="columnheader">name</th>
                            <th role="columnheader">status</th>
                            <th role="columnheader">overlay ip</th>
                            <th role="columnheader">version</th>
                            <th role="columnheader">last seen</th>
                            <th role="columnheader">exit traffic</th>
                            <th role="columnheader">created</th>
                            <th role="columnheader"></th>
                        </tr>
                    </thead>
                    <tbody role="rowgroup">{visible.map((c) => <ClientRowView key={c.clientId} c={c} />)}</tbody>
                </table>
            </div>
            <p id="clients-empty" className={"dim" + (visible.length > 0 ? " hidden" : "")}>
                no devices in this network yet — use "+ add device" to generate a config.
            </p>
        </>
    );
}

function ClientRowView({ c }: { c: ClientRow }) {
    const { openModal } = useAdmin(); // app.js confirmRevoke(c) — the action card + DELETE it runs (:447-458)
    return (
        <tr className={c.revoked ? "revoked" : undefined} role="row">
            <td role="cell" data-label="name" className="name">
                {c.name}
                {c.online && c.gateway ? (
                    // app.js:169-172 — the exit-node badge, online gateways only.
                    <span className="badge gw" title="this device advertises internet exit — it is an exit node for the mesh">
                        exit
                    </span>
                ) : null}
                {c.online && c.transport === "tcp" ? (
                    // plan tcp-data-transport — the live session's data plane runs over its TCP data-link, not UDP.
                    <span className="badge tcp" title="this device's mesh traffic is carried over a TCP data-link to the server instead of UDP">
                        tcp
                    </span>
                ) : null}
            </td>
            <td role="cell" data-label="status">
                {c.revoked ? (
                    <span className="badge rev">revoked</span>
                ) : (
                    <span className={"dot " + (c.online ? "on" : "off")}>{c.online ? "● online" : "○ offline"}</span>
                )}
            </td>
            <td role="cell" data-label="overlay ip" className="mono">{c.overlayIp || "—"}</td>
            <td role="cell" data-label="version" className="mono dim">{c.clientVersion || "—"}</td>
            <td role="cell" data-label="last seen" className="dim">{relTime(c.lastSeenUtc)}</td>
            <ExitTrafficCell c={c} />
            <td role="cell" data-label="created" className="dim">{c.createdAtUtc ? new Date(c.createdAtUtc).toLocaleDateString() : "—"}</td>
            <td role="cell" data-label="" className="row-actions">
                {!c.revoked && (
                    // app.js:163-165 — the revoke button opens confirmRevoke's action card.
                    // plan #52 task 05 pilot: @idnet/ui Button — variant "ghost" + className "danger" render the very same class list.
                    <Button
                        variant="ghost"
                        className="danger"
                        title="revoke this device — its config stops working immediately"
                        onClick={() => openModal("revoke-client", <RevokeClientCard c={c} />)}
                    >
                        revoke
                    </Button>
                )}
            </td>
        </tr>
    );
}

// app.js:134-144 renderExitTraffic — "label: ↑tx ↓rx" per exit, joined with "; ", label = the mesh client's name when known.
function ExitTrafficCell({ c }: { c: ClientRow }) {
    const { store } = useAdmin();
    const traffic = c.exitTraffic;
    if (!traffic || Object.keys(traffic).length === 0) return <td role="cell" data-label="exit traffic" className="dim">—</td>;
    const parts: string[] = [];
    for (const [exitId, stats] of Object.entries<ExitTrafficStats>(traffic)) {
        const shortId = exitId.length > 8 ? exitId.slice(0, 8) : exitId;
        const exitClient = store.clients.find((x) => x.nodeIdHex === exitId);
        const label = exitClient ? exitClient.name : shortId;
        parts.push(`${label}: ↑${formatBytes(stats.txBytes)} ↓${formatBytes(stats.rxBytes)}`);
    }
    return <td role="cell" data-label="exit traffic" className="mono dim">{parts.join("; ")}</td>;
}

// app.js confirmRevoke (:447-458) — the action card whose OK issues DELETE /api/clients/{clientId};
// runAction's undefined result closes it, exactly like vanilla (toast + refetch first).
function RevokeClientCard({ c }: { c: ClientRow }) {
    const { api, toast, loadClients } = useAdmin();
    return (
        <ActionCard
            title={"revoke " + c.name}
            onOk={async () => {
                await api(`/api/clients/${encodeURIComponent(c.clientId)}`, { method: "DELETE" }); // app.js:453 — same request, same path encoding
                toast("revoke " + c.name); // :454-455 verbatim order (toast before the refetch; both unawaited there, chained here)
                void loadClients();
            }}
        >
            <p>{`The device '${c.name}' (${c.overlayIp || "offline"}) stops working immediately — its live session is dropped and its key no longer opens new traffic. This cannot be undone (the name frees up for a new device).`}</p>
        </ActionCard>
    );
}
