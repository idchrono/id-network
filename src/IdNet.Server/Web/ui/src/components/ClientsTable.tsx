// The clients table — app.js renderClients (:146-189) incl. exit traffic rendering (:134), the empty-state line and
// the +30 s relative-time refresh (app.js:189). All text goes through React's escaping, like vanilla's textContent.
// Plan #81 item 7: presence events are the freshness source, so while the SSE stream is down that same 30 s tick also
// refetches the rows and the status cells say "stale" until a refetch lands — the table never asserts "online" on data
// older than the poll interval. Plan #81 item 4: a device that has never joined gets "regenerate join link" next to revoke.
// Plan #82 items 1-2: the never-joined row reads "waiting to join" instead of the misleading "offline", and the zero-device
// empty state carries the "+ add device" button itself rather than pointing at the head button.
// Plan #83 items 3 + 5: a toolbar above the table — search (case-insensitive name / overlay-IP fragment, linear client-side
// filter) + online-first sort (online → waiting → offline, stable so creation order survives); the kit CopyButton on the
// overlay IP; the full timestamp as the "last seen" title; a per-row "traffic" jump onto the traffic table below (plan
// #84 task 07 moved it from the Dashboard onto this tab); and the revoked rows, kept by the API for audit, surface in a
// collapsed <details> below the table instead of vanishing.
// Plan #83 item 4: a non-revoked row also gets "rename" — a kit Modal with the device's current name prefilled, PATCHing
// /api/clients/{id} (task 06) and refreshing the table from the refetched truth.
// Plan #84 task 01: the row is re-cut — the columns read name/status/overlay ip/last seen/version/(actions) and the two
// that earned no rows (exit traffic, created) moved into a per-row expandable detail under it (collapsed by default,
// toggled by the row's "details" action); the revoke success toast went past tense ("revoked <name>").
// Plan #229: the overlay-IP cell copies by clicking the address itself (the client's plan #206 kit idiom, .copy-plain);
// the separate copy button is gone.
import { useEffect, useRef, useState } from "react";
import { Badge, Button, CopyButton, Dot, EmptyState, Field, fmtBytes, GridToolbar, Input, Modal, ModalFooter, relTime, Table, TableWrap, Td, Tr, useConfirm } from "@idnet/ui"; // plan #66 P1: the formatters are the kit `format` module; P3: the status cells on Badge/Dot; P4: the table on kit Table/Td in a Card page strip (decision 3); P5: the revoke confirm is kit useConfirm (ActionCard folded in); plan #83 item 4: the rename card reuses the AddDeviceFlow kit idiom (Modal/Field/Input/ModalFooter)
import type { AddClientResponse, ClientRow, ExitTrafficStats } from "../types";
import { useAdmin } from "../store";
import { isEmbeddedServerNode } from "../utils";
import { AddDeviceCard, DeviceAddedCard } from "./AddDeviceFlow";

const POLL_MS = 30_000; // the relative-time tick's period — the SSE-down fallback polls at exactly this, never faster
const PAGE_SIZE = 20; // #106: the online list on a phone was one ~8 500 px column of cards — the list pages by 20, "show more" grows it

// Plan #155: the toolbar state is the parent's — DevicesPage renders the controls in the Panel head and this table
// stays a pure view. `query` filters by name/overlay-IP fragment; `onlineFirst` sorts online → waiting → offline
// (stable, so creation order survives).
export default function ClientsTable({ query, onlineFirst }: { query: string; onlineFirst: boolean }) {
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
    const revoked = store.clients.filter((c) => c.revoked); // plan #83 item 5: kept by the API for audit — shown in the details block below
    // The honest-stale marker (plan #81 task 06's idiom, per row): the stream is down AND the kept rows predate the
    // poll interval — i.e. at least one fallback poll was due and has not landed fresh data. A successful refetch
    // re-stamps store.clientsAt and it disappears; while the stream is live this is never true.
    const stale = store.connLive !== "live" && store.clientsAt !== null && Date.now() - store.clientsAt > POLL_MS;

    // Plan #83 item 3 — toolbar state: the search box filters rows client-side by a case-insensitive fragment of the
    // name OR the overlay IP (linear filter, the plan's "no search index at mesh sizes"), and the online-first sort
    // (default ON) groups online → waiting to join → offline; sort is stable, so creation order survives in each group.
    const q = query.trim().toLowerCase();
    const matched = q
        ? visible.filter((c) => c.name.toLowerCase().includes(q) || (c.overlayIp || "").toLowerCase().includes(q))
        : visible;
    const stateRank = (c: ClientRow): number => (c.online ? 0 : c.lastSeenUtc == null ? 1 : 2); // online / waiting (never joined) / offline
    const rows = onlineFirst ? [...matched].sort((a, b) => stateRank(a) - stateRank(b)) : matched;
    // #106: the slice happens AFTER filter + sort, so a search narrowing below the page size always shows its match.
    const [shown, setShown] = useState(PAGE_SIZE);
    const page = rows.length > shown ? rows.slice(0, shown) : rows;

    return (
        // plan #155: the Panel (DevicesPage) is the card; the table, the page line, the empty state and the revoked
        // audit block live in its body. The kit Table emits rt, the roles and the compact-card labels itself (AC3).
        <>
            <TableWrap>
                {/* .wide (plan #100): the audit measured LAST SEEN clipped and details/traffic/rename/revoke off-screen at 768 px —
                    responsive.css turns the table into cards below 840 and pins the actions column above it */}
                <Table id="clients" className="wide" columns={["name", "status", "overlay ip", "last seen", "version", ""]}>
                    {page.map((c) => <ClientRowView key={c.clientId} c={c} stale={stale} />)}
                </Table>
            </TableWrap>
            {/* #106: first page + explicit "show more" + honest count — client-side only, the API stays one dashboard call. */}
            {/* plan #125 C3: the count + "show more" row is the kit centered grid-toolbar — the count cell
                stretches with its text, the button sits on its own track and never moves when the count changes */}
            {rows.length > PAGE_SIZE && (
                <GridToolbar center id="clients-page" className="dim">
                    <span>{`showing ${Math.min(shown, rows.length)} of ${rows.length}`}</span>
                    {rows.length > shown && (
                        <Button variant="ghost" onClick={() => setShown((n) => n + PAGE_SIZE)}>show more</Button>
                    )}
                </GridToolbar>
            )}
            {/* plan #82 item 2: the textual pointer at the head button became the button itself — clicking runs the
                exact openModal DevicesPage's head button runs (AddDeviceCard imported from that flow, not duplicated).
                plan #83 item 3: with a search that matches nothing the sentence changes — the devices exist, the
                fragment does not name one. */}
            <EmptyState id="clients-empty" className={rows.length > 0 ? "hidden" : undefined}>
                {visible.length > 0 ? (
                    "no devices match the search."
                ) : (
                    <>
                        no devices in this network yet.{" "}
                        <Button variant="primary" onClick={() => openModal("add-device", <AddDeviceCard />)}>
                            + add device
                        </Button>
                    </>
                )}
            </EmptyState>
            {/* plan #83 item 5: revoked devices used to vanish with no trace although GET /api/clients keeps them
                (web-api-contract §clients) — they now read in a collapsed audit block fed from the same store rows. */}
            {revoked.length > 0 && (
                <details id="clients-revoked">
                    <summary>revoked ({revoked.length})</summary>
                    {revoked.map((c) => (
                        <p key={c.clientId} className="dim">
                            {c.name} <Badge tone="err">revoked</Badge> —{" "}
                            {c.lastSeenUtc
                                ? `last seen ${new Date(c.lastSeenUtc).toLocaleDateString()}`
                                : c.createdAtUtc
                                  ? `added ${new Date(c.createdAtUtc).toLocaleDateString()}`
                                  : "no dates"}
                        </p>
                    ))}
                </details>
            )}
        </>
    );
}

function ClientRowView({ c, stale }: { c: ClientRow; stale: boolean }) {
    // app.js confirmRevoke(c) — the promise dialog + DELETE it runs (:447-458), on kit useConfirm since plan #66 P5.
    const { api, toast, loadClients, openModal } = useAdmin();
    const ask = useConfirm();
    // Plan #83 item 3 — the traffic cross-link; plan #84 task 07 moved the traffic table onto this tab below the
    // client rows, so the jump is in-page: scroll onto the device's row, keyed by nodeIdHex (its name cell carries
    // the title), or onto the #traffic table when that device has no traffic row yet, and highlight the target for
    // 2 s with an inline outline (no CSS hook exists for it, and style.css is not this change's file).
    const showTraffic = (): void => {
        const nodeId = c.nodeIdHex;
        const row = nodeId ? document.querySelector(`#traffic td[title="${nodeId}"]`)?.closest("tr") : null;
        const target = (row ?? document.getElementById("traffic")) as HTMLElement | null;
        if (!target) return; // dashboard data not in yet — there is nothing on the page to land on
        target.scrollIntoView?.({ block: "center" });
        target.style.outline = "2px solid";
        setTimeout(() => {
            target.style.outline = "";
        }, 2000);
    };
    const revoke = async () => {
        if (!(await ask({ title: "revoke " + c.name, message: REVOKE_WARNING(c), danger: true }))) return; // cancel / Escape / backdrop — no DELETE
        try {
            await api(`/api/clients/${encodeURIComponent(c.clientId)}`, { method: "DELETE" }); // app.js:453 — same request, same path encoding
            toast("revoked " + c.name); // :454-455 order (toast before the refetch; both unawaited there, chained here) — plan #84: the success toast is past tense
            void loadClients();
        } catch (e) {
            toast((e as Error).message, true); // the card's inline error p became a sticky error toast (plan #66 decision 6)
        }
    };
    // plan server-admission-hardening #213: the gateway role is a server-APPROVED device property — this row action flips
    // the record's approval half (PATCH {"approvedGateway":…}, task 06). The confirm copy names the security meaning on both
    // sides: only an approved device may relay traffic whose source is outside the mesh, and the effective role (the "exit"
    // badge) stays claim && approval — approving an advertising device promotes it live, un-approving demotes it live.
    const setGateway = async (approve: boolean) => {
        const ok = await ask({
            title: (approve ? "approve " : "revoke the gateway approval of ") + c.name,
            message: approve
                ? "Only an approved device may relay traffic whose source is outside the mesh: every receiver accepts its foreign-source packets. The role is effective while the device also advertises exit — approving an advertising device makes it an exit node immediately."
                : "Without approval the device is a plain member even while it advertises exit: receivers drop its foreign-source packets and it stops carrying exit traffic. Its identity, join link and live session are untouched.",
            confirmLabel: approve ? "approve" : "revoke approval",
        });
        if (!ok) return; // cancel / Escape — the record keeps its current approval
        try {
            await api(`/api/clients/${encodeURIComponent(c.clientId)}`, { method: "PATCH", body: JSON.stringify({ approvedGateway: approve }) }); // 204 like rename — the refetch carries the new truth
            toast(approve ? "approved gateway " + c.name : "gateway approval revoked for " + c.name);
            void loadClients();
        } catch (e) {
            toast((e as Error).message, true); // 404/409 carry the server's own explanation
        }
    };
    // plan #81 item 4: a device that never joined lost its one-time link with no way back (re-adding hits 409).
    // POST /api/clients/{id}/join-link mints a fresh one and burns the old; its response is the AddClientResponse shape,
    // so the same DeviceAddedCard from the add flow shows the link.
    // #197: for a device that HAS connected the same action REPLACES its identity — the old config stops working and the
    // session drops, so it asks first and the request carries the explicit intent {"replace":true} (the server refuses a
    // joined device without it; a never-connected row keeps the quiet bodyless path, where nothing is in use).
    const regenerate = async () => {
        if (joined) {
            const ok = await ask({
                title: "regenerate the join link for " + c.name,
                message: "This replaces the device's current config: it stops working immediately, its session is dropped, and the device stays offline until it imports the new link. Its name and overlay IP stay the same.",
                confirmLabel: "regenerate",
                danger: true,
            });
            if (!ok) return; // cancel / Escape / backdrop — nothing is sent
        }

        try {
            const data = await api<AddClientResponse>(
                `/api/clients/${encodeURIComponent(c.clientId)}/join-link`,
                joined ? { method: "POST", body: JSON.stringify({ replace: true }) } : { method: "POST" },
            );
            openModal("device-added", <DeviceAddedCard resp={data} replaced={joined} />);
        } catch (e) {
            toast((e as Error).message, true); // 404/409 carry the server's own explanation — the same sticky error toast revoke uses
        }
    };
    // #197: a device whose identity was ever used (a registration persisted its overlay IP, or it is live now) is the
    // destructive case. The fallback keeps a not-yet-updated server (no everConnected) working from presence.
    const joined = c.everConnected ?? (c.lastSeenUtc != null || c.online === true || c.overlayIp != null);
    // plan #82 item 1: the data for the distinction lives in every row (types.ts) — never seen AND not online is a
    // device that was added but never came up, not one that is merely switched off. #197: a rotated row keeps
    // everConnected true, so it reads "offline" instead of the never-connected badge.
    const waiting = !joined && !c.revoked;
    // plan #84 task 01: exit traffic + created left the column set — they read in a detail line under the row,
    // collapsed by default. Per-row local state; nothing to persist, nothing to fetch.
    const [detailOpen, setDetailOpen] = useState(false);
    return (
        <>
            <Tr className={c.revoked ? "revoked" : undefined}>
                <Td label="name" className="name">
                    {c.name}
                    {c.online && c.gateway ? (
                        // app.js:169-172 — the exit-node badge, online gateways only. Plan #66 P3: kit Badge (accent absorbs the .gw colour); the 8 px gap stays app-side.
                        <Badge tone="accent" className="gw" title="this device advertises internet exit — it is an exit node for the mesh">
                            exit
                        </Badge>
                    ) : null}
                    {c.gatewayClaimed && !c.approvedGateway ? (
                        // plan server-admission-hardening #213: the device CLAIMS exit but the record is not approved — the role
                        // is not effective (no "exit" badge beside it) and receivers drop its foreign-source packets until approved.
                        <Badge tone="warn" title="this device advertises internet exit but the server has not approved the gateway role — it stays a plain member until approved with this row's gateway action">
                            gateway pending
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
                <Td label="overlay ip" className="mono">
                    {/* plan #229 (the client's plan #206 idiom): the address itself IS the copy control — kit .copy-plain
                        renders the CopyButton as plain text, the dotted underline says clickable, the 1500 ms "copied"
                        flip is the feedback (clipboard API + execCommand fallback live in the kit). The separate
                        "copy" button plan #83 item 3 put here is gone. */}
                    {c.overlayIp ? (
                        <CopyButton className="copy-plain" text={c.overlayIp} title="copy overlay IP">{c.overlayIp}</CopyButton>
                    ) : (
                        "—"
                    )}
                </Td>
                <Td label="last seen" className="dim" title={c.lastSeenUtc ? new Date(c.lastSeenUtc).toLocaleString() : undefined}>
                    {relTime(c.lastSeenUtc)}
                </Td>
                {/* plan #84 task 01: version moved below last seen — the compact card reads cells in DOM order — and
                    exit traffic + created left the column set for the expandable detail row under this one. */}
                <Td label="version" className="mono dim">{c.clientVersion || "—"}</Td>
                <Td className="row-actions">
                    {/* plan #84 task 01: the expand control, same ghost idiom as the other row actions. */}
                    <Button
                        variant="ghost"
                        aria-expanded={detailOpen}
                        title="show or hide this device's exit traffic and creation date"
                        onClick={() => setDetailOpen((o) => !o)}
                    >
                        {detailOpen ? "hide details" : "details"}
                    </Button>
                    {!c.revoked && c.nodeIdHex && (
                        // plan #83 item 3: the per-device traffic table sits below this one (#84 task 07) — this scrolls
                        // onto the device's row there (GET /api/clients always carries nodeIdHex, that row's key).
                        <Button variant="ghost" title="jump to this device's traffic below" onClick={showTraffic}>
                            traffic
                        </Button>
                    )}
                    {!c.revoked && !isEmbeddedServerNode(c.name) && (
                        // plan #81 item 4: a device's one-time link had exactly one copy; re-issue instead of re-adding (which
                        // 409s on the taken name). #197: a joined device's re-issue is a confirmed replacement; never for the
                        // server's own embedded server node (it is a client record, not a device).
                        <Button
                            variant="ghost"
                            title={
                                joined
                                    ? "regenerate this device's join link — the current config stops working and the device goes offline until it imports the new one"
                                    : "regenerate this device's join link — the old link stops working"
                            }
                            onClick={() => void regenerate()}
                        >
                            regenerate join link
                        </Button>
                    )}
                    {!c.revoked && (
                        // plan #83 item 4: rename — a label-only change through PATCH /api/clients/{id} (task 06); the
                        // device's identity and live session are untouched. Same ghost idiom as revoke/regenerate; the
                        // card opens with the current name prefilled.
                        <Button
                            variant="ghost"
                            title="rename this device — its label changes; its identity and live session are untouched"
                            onClick={() => openModal("rename-device", <RenameCard c={c} />)}
                        >
                            rename
                        </Button>
                    )}
                    {!c.revoked && (c.gatewayClaimed || c.approvedGateway) && (
                        // plan server-admission-hardening #213: approve/revoke the gateway role of the record — shown once the
                        // role is in play (a live claim, or already approved so an offline row can still revoke it).
                        <Button
                            variant="ghost"
                            title={
                                c.approvedGateway
                                    ? "revoke this device's approved gateway role — it drops to a plain member and receivers stop accepting its foreign-source packets"
                                    : "approve this device as an exit-node gateway — only an approved device may relay traffic whose source is outside the mesh"
                            }
                            onClick={() => void setGateway(!c.approvedGateway)}
                        >
                            {c.approvedGateway ? "revoke gateway" : "approve gateway"}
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
            {detailOpen && (
                // plan #84 task 01 — exit traffic + created, out of the columns and into this full-width line under
                // the row. A header-less spanning cell carries data-label="" — the actions column's pattern, the one
                // the responsive sweeps exempt. Collapsed by default; the state is local to the row.
                <Tr detail>
                    <Td colSpan={6}>
                        <span className="detail-field">
                            <span className="dim">exit traffic</span> <span className="mono"><ExitTrafficDetail c={c} /></span>
                        </span>
                        <span className="detail-field">
                            <span className="dim">created</span>{" "}
                            {c.createdAtUtc ? new Date(c.createdAtUtc).toLocaleDateString() : "—"}
                        </span>
                    </Td>
                </Tr>
            )}
        </>
    );
}

// plan #83 item 4 — the rename card: the kit Modal + form idiom AddDeviceCard set (the app has no inline-edit
// precedent), one Input prefilled with the device's current name. PATCH /api/clients/{id} {name} (task 06) answers
// 204 with no body: the card closes, a revoke-style toast reports it, and loadClients() re-reads the persisted
// truth — the row shows the server's name, so it survives even a server restart. A 4xx (400 unsafe label, 404
// unknown id, 409 duplicate/revoked) surfaces the server's own explanation in the sticky error toast (the
// revoke/regenerate pattern); the card stays open so a corrected name can go straight back, saving already released.
function RenameCard({ c }: { c: ClientRow }) {
    const { api, toast, closeModal, loadClients } = useAdmin();
    const [name, setName] = useState(c.name); // prefilled — the operator edits the current name, never retypes it
    const [err, setErr] = useState(""); // client-side footer line; server errors take the sticky toast instead
    const [saving, setSaving] = useState(false); // one PATCH in flight (AddDeviceCard's double-click guard)
    const onOk = () => {
        if (saving) return;
        const next = name.trim(); // the endpoint trims before validating too
        if (!next) {
            setErr("device name cannot be empty"); // client-side guard — the endpoint 400s the same empty name
            return;
        }
        setErr("");
        setSaving(true);
        void api(`/api/clients/${encodeURIComponent(c.clientId)}`, { method: "PATCH", body: JSON.stringify({ name: next }) }).then(
            () => {
                closeModal();
                toast("rename " + next); // 204 — nothing to read back; revoke's success-toast idiom
                void loadClients(); // the table refreshes from truth — the backend persists the name
            },
            (e: Error) => {
                toast(e.message, true); // the server's own 400/404/409 wording, verbatim — revoke/regenerate pattern
                setSaving(false); // the card stays open for a corrected name (a 409 duplicate is one keystroke away)
            },
        );
    };
    return (
        <Modal title={"rename " + c.name} onClose={closeModal}>
            {/* AddDeviceCard's form card verbatim in shape: OK is the submit button, the Input's Enter guard drives
                the same onOk, ModalFooter carries the client-side error line. */}
            <form onSubmit={(e) => { e.preventDefault(); onOk(); }}>
                <Field label="device name">
                    <Input value={name} placeholder="new device name — a-z, 0-9, '-'" onChange={(e) => setName(e.target.value)} onKeyDown={(e) => { if (e.key === "Enter") { e.preventDefault(); onOk(); } }} />
                </Field>
                <ModalFooter error={err}>
                    <Button type="button" variant="ghost" onClick={closeModal}>
                        cancel
                    </Button>
                    <Button variant="primary" disabled={saving}>
                        {saving ? "renaming…" : "OK"}
                    </Button>
                </ModalFooter>
            </form>
        </Modal>
    );
}

// app.js:134-144 renderExitTraffic — "label: ↑tx ↓rx" per exit, joined with "; ", label = the mesh client's name when known.
// Plan #84 task 01: it outgrew its column — this is now the value of the row detail's "exit traffic" field.
function ExitTrafficDetail({ c }: { c: ClientRow }) {
    const { store } = useAdmin();
    const traffic = c.exitTraffic;
    if (!traffic || Object.keys(traffic).length === 0) return <>—</>;
    const parts: string[] = [];
    for (const [exitId, stats] of Object.entries<ExitTrafficStats>(traffic)) {
        const shortId = exitId.length > 8 ? exitId.slice(0, 8) : exitId;
        const exitClient = store.clients.find((x) => x.nodeIdHex === exitId);
        const label = exitClient ? exitClient.name : shortId;
        parts.push(`${label}: ↑${fmtBytes(stats.txBytes)} ↓${fmtBytes(stats.rxBytes)}`);
    }
    return <>{parts.join("; ")}</>;
}

// app.js confirmRevoke's (:447-458) warning copy — the message of the kit Confirm dialog that replaced the
// action card (plan #66 P5): same words, cancel/Escape means no DELETE, DELETE failures surface as sticky toasts.
const REVOKE_WARNING = (c: ClientRow) =>
    `The device '${c.name}' (${c.overlayIp || "offline"}) stops working immediately — its live session is dropped and its key no longer opens new traffic. This cannot be undone (the name frees up for a new device).`;
