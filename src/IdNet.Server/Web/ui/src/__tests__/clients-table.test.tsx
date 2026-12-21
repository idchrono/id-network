// Plan #81 task 05 — the clients tab's freshness traps, driven through the real ClientsTable mounted by the real
// App + AdminProvider against fakeServer (stubbed fetch + FakeEventSource):
//   1. while the presence stream is down the existing 30 s tick refetches GET /api/clients — exactly one request per
//      tick, none while the tab is hidden, none while the stream is live, stopping again when it opens;
//   2. with the stream down and the kept rows older than the poll interval the status cells carry the warn "stale"
//      marker (task 06's honest-stale idiom) and a successful refetch clears it;
//   3. a never-joined row (lastSeenUtc == null) renders "regenerate join link" — clicking POSTs the task-02
//      re-issue endpoint and feeds the AddClientResponse into the DeviceAddedCard, while a server 409 lands in the
//      sticky error toast instead of a card;
//   4. plan #82 task 01: the never-joined row reads "waiting to join" (seen rows keep online/offline), and the
//      zero-device empty state is a "+ add device" button that opens the add-device card;
//   5. plan #83 items 3 + 5: the toolbar (search by name/IP fragment, online-first sort with its toggle), the kit
//      CopyButton on the overlay IP (plan #229: the address itself is the copy control), the full-timestamp
//      "last seen" title, the row's traffic jump onto the traffic table below it (#84 task 07 moved that table
//      onto this tab), and the collapsed revoked block fed from the same store rows;
//   6. plan #83 item 4: the rename row action — the prefilled card PATCHes /api/clients/{id} (task 06), the 204
//      closes it and the refetched list carries the new name, a 409 surfaces the server's message in the sticky
//      error toast while the row keeps its old name, and a revoked device renders no rename action;
//   7. plan #84 task 01: the re-cut row — column set name/status/overlay ip/last seen/version/(actions), exit traffic
//      + created only in the expandable detail under a row, and the revoke success toast in the past tense.
import { act, cleanup, fireEvent, render, waitFor } from "@testing-library/react";
import { createElement } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import App from "../App";
import { AdminProvider } from "../store";
import { FakeEventSource, settle, stubServer } from "./fakeServer";
import type { AddClientResponse, ClientRow } from "../types";

// One joined row and one that never joined — realistic GET /api/clients rows minus the null fields.
const JOINED: ClientRow = { clientId: "c-joined", name: "laptop", nodeIdHex: "aa01", online: true, overlayIp: "100.64.0.2", lastSeenUtc: "2026-01-15T11:59:00.000Z", everConnected: true };
const WAITING: ClientRow = { clientId: "c-waiting", name: "phone", nodeIdHex: "bb02", everConnected: false }; // never joined: no lastSeenUtc, never online
const ROWS = [JOINED, WAITING];

afterEach(() => {
    cleanup();
    vi.useRealTimers();
    vi.unstubAllGlobals();
    delete (document as { visibilityState?: unknown }).visibilityState; // drop any own-property override → jsdom's "visible"
    delete (document as { execCommand?: unknown }).execCommand; // drop any own-property copy stub → jsdom's unimplemented original
});

// A canned fetch answer — the same shape stubServer hands back (api() reads .status/.ok/.json).
const jsonResponse = (status: number, body: unknown) =>
    Promise.resolve({ status, ok: status < 400, statusText: status < 400 ? "OK" : "Error", json: async () => body });

// Boots the signed-in app with `overrides` on top of the two-row client table, opens the Devices tab (ClientsTable
// mounts there), and returns the effective fetch mock. `intercept` answers individual requests before they reach the
// table — the established add-device-flow pattern, so no new fakeServer knob is needed.
async function bootDevices(overrides: Record<string, unknown> = {}, intercept?: (path: string, init?: RequestInit) => Promise<unknown> | undefined) {
    const base = stubServer({ "/api/clients": { clients: ROWS }, ...overrides });
    const fetchMock = vi.fn(async (path: string | URL, init?: RequestInit) => intercept?.(String(path), init) ?? base(path, init));
    vi.stubGlobal("fetch", fetchMock);
    const view = render(createElement(AdminProvider, null, createElement(App)));
    await settle(); // bootstrap: the loadClients GET lands and the gate flips away
    const tab = [...document.querySelectorAll<HTMLElement>(".tab-bar .tab")].find((b) => b.textContent === "Overview");
    if (!tab) throw new Error("the Overview tab is missing from the tab bar");
    fireEvent.click(tab); // wrapped in act() by testing-library — ClientsTable mounts on this discrete event
    await settle();
    return { fetchMock, view };
}

const clientGets = (fetchMock: { mock: { calls: unknown[][] } }): number =>
    fetchMock.mock.calls.filter(([p, init]) => String(p) === "/api/clients" && !(init as RequestInit | undefined)?.method).length;

const stream = (): FakeEventSource => {
    if (!FakeEventSource.last) throw new Error("the store never opened the presence stream");
    return FakeEventSource.last;
};

const statusCells = (view: { container: HTMLElement }): Element[] => [...view.container.querySelectorAll("#clients td[data-label='status']")];

const setVisibility = (state: "visible" | "hidden"): void => {
    Object.defineProperty(document, "visibilityState", { configurable: true, get: () => state });
};

// Drives the fake 30 s clock and lets the tick's GET land — the dashboard tests' advance.
const advance = async (ms: number): Promise<void> => {
    await act(async () => {
        vi.advanceTimersByTime(ms);
    });
    await settle();
};

describe("SSE-down poll fallback (plan #81 item 7)", () => {
    // Only the interval clock is faked — renderAuthed/settle keep their real setTimeout, like the Dashboard refresh block.
    beforeEach(() => {
        vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    });

    it("polls once per 30 s tick while the stream is down and not at all while it is live", async () => {
        const { fetchMock } = await bootDevices();
        await act(async () => stream().onopen?.()); // presence stream live — conn flips live and the store refreshes once
        await settle();
        const base = clientGets(fetchMock);
        await advance(30_000);
        expect(clientGets(fetchMock)).toBe(base); // live stream: the tick only redraws relative times — exactly today's behaviour
        await act(async () => stream().onerror?.()); // a gateway drop takes the stream
        await advance(30_000);
        expect(clientGets(fetchMock)).toBe(base + 1); // exactly one GET /api/clients for the tick
        await advance(30_000);
        expect(clientGets(fetchMock)).toBe(base + 2); // …and exactly one more for the next one
        await advance(45_000);
        expect(clientGets(fetchMock)).toBe(base + 3); // still one per 30 s — no storm between ticks
    });

    it("issues no fallback request while the tab is hidden and stops again once the stream opens", async () => {
        const { fetchMock } = await bootDevices();
        await act(async () => stream().onerror?.()); // stream down; the store's conn indicator flips off
        setVisibility("hidden");
        const before = clientGets(fetchMock);
        await advance(90_000); // three ticks while hidden
        expect(clientGets(fetchMock)).toBe(before); // no request while document.hidden
        setVisibility("visible");
        await advance(30_000);
        expect(clientGets(fetchMock)).toBe(before + 1); // polling resumes on the next tick
        await act(async () => stream().onopen?.()); // the stream is live again
        await settle();
        const live = clientGets(fetchMock); // includes the GET onopen itself fires
        await advance(90_000);
        expect(clientGets(fetchMock)).toBe(live); // the fallback stops the moment events invalidate again
    });
});

describe("stale presence marker (plan #81 item 7)", () => {
    // Date is faked too: the marker measures the data's AGE against the wall clock, so the clock under test must move.
    beforeEach(() => {
        vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "Date"] });
    });

    it("marks the status cells stale while the stream is down and the rows predate the interval; a successful refetch clears it", async () => {
        let failPoll = false; // while set, the fallback GET fails too — the kept rows can only get older
        const { view } = await bootDevices({}, (path, init) =>
            failPoll && path === "/api/clients" && !init?.method ? jsonResponse(500, { error: "gateway down" }) : undefined,
        );
        await act(async () => stream().onopen?.()); // live + a fresh GET lands — the cells read plain online/offline
        await settle();
        expect(statusCells(view)[0].textContent).toBe(" online"); // the plain kit cell: disc + state word, no marker yet
        await act(async () => stream().onerror?.()); // stream down
        failPoll = true;
        await advance(30_000); // tick 1: poll fails, the data merely REACHES the interval's age…
        expect(statusCells(view)[0].querySelector(".warn")).toBeNull(); // …not yet older than it
        await advance(30_000); // tick 2: data older than the poll interval with no fresh fetch behind it
        const joined = statusCells(view)[0];
        expect(joined.textContent).toContain("online"); // the number is kept — the table does not blank itself
        expect(joined.querySelector(".warn")?.textContent).toContain("stale"); // …but stops pretending to be live
        expect(statusCells(view)[1].querySelector(".warn")).not.toBeNull(); // every visible row's status cell says it
        failPoll = false; // REST is reachable again while the stream stays down
        await advance(30_000); // the next tick's poll lands fresh rows
        expect(statusCells(view)[0].querySelector(".warn")).toBeNull(); // marker gone — the data is as fresh as the interval
    });
});

describe("regenerate join link (plan #81 item 4; #197 replaces a joined identity)", () => {
    const LINK = "http://10.0.0.9:8787/join/Zx9Wy8Vu7Ts6Rq5Po4Nm3Lk2Ji1Hg0Fe";
    const answer = (clientId: string, name: string): AddClientResponse => ({
        client: { clientId, name, online: false },
        joinLink: LINK,
        joinExpiresAtUtc: new Date(Date.now() + 600_000).toISOString(), // a live 10-minute link, exactly as the endpoint answers
    });

    const rowButton = (row: Element, label: string): HTMLButtonElement | undefined =>
        [...row.querySelectorAll<HTMLButtonElement>("button")].find((b) => b.textContent === label);

    const joinLinkPost = (fetchMock: { mock: { calls: unknown[][] } }, clientId: string): { body?: unknown } | undefined => {
        const call = fetchMock.mock.calls.find(([p, init]) => String(p) === `/api/clients/${clientId}/join-link` && (init as RequestInit | undefined)?.method === "POST");
        return call ? { body: (call[1] as RequestInit).body } : undefined;
    };

    it("a never-connected row regenerates with no confirm and no replacement body; its card carries no warning", async () => {
        const { fetchMock } = await bootDevices({ "/api/clients/c-waiting/join-link": answer("c-waiting", "phone") });
        const rows = [...document.querySelectorAll("#clients tbody tr")];
        expect(rowButton(rows[0], "regenerate join link")).toBeDefined(); // #197: the joined row offers the action too…
        const btn = rowButton(rows[1], "regenerate join link");
        if (!btn) throw new Error("the never-joined row renders no regenerate join link action");
        fireEvent.click(btn);
        await settle();

        expect(document.querySelector("#confirm-ok")).toBeNull(); // nothing is in use — no destructive confirm
        expect(joinLinkPost(fetchMock, "c-waiting")?.body).toBeUndefined(); // bodyless: the same unused config is re-minted
        expect(document.querySelector("#modal-card h2")?.textContent).toBe("device added — phone");
        expect(document.querySelector("#modal-card")?.textContent).not.toContain("previous config");
    });

    it("a joined row asks first, then sends {replace:true} and its card names the dead previous config", async () => {
        const { fetchMock } = await bootDevices({ "/api/clients/c-joined/join-link": answer("c-joined", "laptop") });
        const rows = [...document.querySelectorAll("#clients tbody tr")];
        const btn = rowButton(rows[0], "regenerate join link");
        if (!btn) throw new Error("the joined row renders no regenerate join link action");

        fireEvent.click(btn);
        await settle();
        expect(document.querySelector("#confirm-message")?.textContent).toContain("stops working immediately");
        expect(document.querySelector("#confirm-message")?.textContent).toContain("offline until it imports the new link");

        fireEvent.click(document.querySelector("#confirm-cancel")!); // cancel sends nothing
        await settle();
        expect(joinLinkPost(fetchMock, "c-joined")).toBeUndefined();

        fireEvent.click(btn);
        await settle();
        fireEvent.click(document.querySelector("#confirm-ok")!);
        await settle();

        expect(JSON.parse(String(joinLinkPost(fetchMock, "c-joined")?.body))).toEqual({ replace: true }); // the explicit intent
        expect(document.querySelector("#modal-card h2")?.textContent).toBe("device added — laptop");
        expect(document.querySelector("#modal-card")?.textContent).toContain("The previous config for laptop no longer works");
    });

    it("offers no regenerate action on the embedded server node — it is a client record, not a device", async () => {
        const exit: ClientRow = { clientId: "c-exit", name: "server-1a2b3c4d", nodeIdHex: "ee04", online: true, overlayIp: "100.64.0.1", lastSeenUtc: "2026-01-15T11:59:00.000Z", everConnected: true };
        await bootDevices({ "/api/clients": { clients: [JOINED, exit] } });
        const exitRow = [...document.querySelectorAll("#clients tbody tr")].find((r) => r.textContent?.includes("server-1a2b3c4d"));
        if (!exitRow) throw new Error("the server node row is missing from the table");
        expect(rowButton(exitRow, "regenerate join link")).toBeUndefined();
        expect(rowButton(exitRow, "revoke")).toBeDefined(); // the rest of the row actions stay
    });

    it("a rotated row (everConnected, no presence) reads offline and stays recoverable", async () => {
        const rotated: ClientRow = { clientId: "c-rot", name: "replaced-phone", nodeIdHex: "dd05", everConnected: true };
        const { view } = await bootDevices({ "/api/clients": { clients: [rotated] } });
        const status = statusCells(view)[0];
        expect(status.textContent).toBe(" offline"); // not "waiting to join": the identity was used, the config was replaced
        expect(status.textContent).not.toContain("waiting to join");
        expect(rowButton(document.querySelector("#clients tbody tr")!, "regenerate join link")).toBeDefined();
    });

    it("surfaces a failing POST as the sticky error toast carrying the server's own message, without a card", async () => {
        await bootDevices({}, (path, init) =>
            path === "/api/clients/c-waiting/join-link" && init?.method === "POST"
                ? jsonResponse(409, { error: "the device has already connected — its current config is in use; regenerate its join link from the device row, where the replacement is confirmed" })
                : undefined,
        );
        const rows = [...document.querySelectorAll("#clients tbody tr")];
        const btn = rowButton(rows[1], "regenerate join link");
        if (!btn) throw new Error("the never-joined row renders no regenerate join link action");
        fireEvent.click(btn);
        await waitFor(() => expect(document.querySelector("#toasts")?.textContent).toContain("the device has already connected"));
        expect(document.querySelector("#modal-card")).toBeNull(); // and no link card opens on top of the error
    });
});

describe("waiting-to-join state and empty-state CTA (plan #82 task 01)", () => {
    // A third state the real list holds: joined once, currently off — must stay plain "offline".
    const SEEN_OFFLINE: ClientRow = { clientId: "c-seen", name: "tablet", nodeIdHex: "cc03", lastSeenUtc: "2026-01-15T11:00:00.000Z" };

    it("renders the never-seen row as waiting to join while seen rows keep online/offline", async () => {
        const { view } = await bootDevices({ "/api/clients": { clients: [JOINED, SEEN_OFFLINE, WAITING] } });
        // plan #83 item 3: rows render online-first by default, so the never-joined row precedes the seen-then-off one.
        const cells = statusCells(view);
        expect(cells[0].textContent).toBe(" online"); // the joined laptop keeps the plain kit cell
        expect(cells[1].textContent).toContain("waiting to join"); // never joined: the distinct state instead of "offline"…
        expect(cells[1].textContent).not.toContain("offline"); // …so the two states are no longer indistinguishable
        expect(cells[2].textContent).toBe(" offline"); // seen-then-off is still offline — not relabelled
    });

    it("shows a + add device button on the zero-device table; clicking it opens the add-device card", async () => {
        await bootDevices({ "/api/clients": { clients: [] } });
        const empty = document.getElementById("clients-empty");
        if (!empty) throw new Error("the empty-state placeholder is gone from the table");
        expect(empty.textContent).toContain("no devices in this network yet"); // the sentence stays
        const btn = [...empty.querySelectorAll<HTMLButtonElement>("button")].find((b) => b.textContent === "+ add device");
        if (!btn) throw new Error("the empty state renders no + add device button");
        fireEvent.click(btn);
        await settle();
        expect(document.querySelector("#modal-card h2")?.textContent).toBe("add device"); // the same card the head button opens
    });

    // Plan #103 (issue #103): the head button and the empty-state CTA are one CTA per state — at zero devices the
    // empty state offers it and the head hides its copy; once a device exists the head carries the only one.
    it("offers exactly one + add device CTA at zero devices — the empty state's, no head button (plan #103)", async () => {
        await bootDevices({ "/api/clients": { clients: [] } });
        expect(document.getElementById("add-device")).toBeNull(); // the head stays silent while the empty state offers the CTA
        const ctas = [...document.querySelectorAll("button")].filter((b) => b.textContent === "+ add device");
        expect(ctas).toHaveLength(1);
        expect(document.getElementById("clients-empty")!.contains(ctas[0])).toBe(true); // …and it is the empty state's
    });

    it("keeps the head + add device button once the network has a device (plan #103)", async () => {
        const { view } = await bootDevices(); // the canned two-row table
        expect(view.container.querySelector("#add-device")).not.toBeNull(); // the head CTA is back with rows on screen
    });
});

// Plan #83 items 3 + 5 — the devices-table toolbar (search by name/IP fragment + online-first sort with its toggle),
// the kit CopyButton on the overlay IP with the execCommand fallback carrying the real bytes (the add-device-flow
// clipboard probe), the full-timestamp "last seen" title, the per-row traffic jump that scrolls to the device's
// row in the traffic table below (plan #84 task 07 — same tab, no switch), and the collapsed revoked block fed
// from the same store rows. All driven through the real App + store against fakeServer.
describe("devices table tools (plan #83 items 3 + 5)", () => {
    const OFFLINE: ClientRow = { clientId: "c-off", name: "tablet", nodeIdHex: "cc03", online: false, overlayIp: "100.64.0.5", lastSeenUtc: "2026-01-15T11:00:00.000Z" };
    const REVOKED: ClientRow = { clientId: "c-rev", name: "oldphone", nodeIdHex: "ee05", revoked: true, overlayIp: "100.64.0.9", lastSeenUtc: "2026-01-10T09:00:00.000Z" };

    const clientNames = (): string[] =>
        [...document.querySelectorAll("#clients tbody tr td.name")].map((td) => td.textContent?.replace(/(exit|tcp)$/, "").trim() ?? "");
    const rowFor = (name: string): HTMLTableRowElement => {
        const row = [...document.querySelectorAll<HTMLTableRowElement>("#clients tbody tr")].find((r) => r.querySelector("td.name")?.textContent?.includes(name));
        if (!row) throw new Error(`no client row named "${name}"`);
        return row;
    };
    const rowButton = (row: Element, label: string): HTMLButtonElement | undefined =>
        [...row.querySelectorAll<HTMLButtonElement>("button")].find((b) => b.textContent === label);

    it("search filters by name or overlay-ip fragment case-insensitively; clearing restores every row", async () => {
        await bootDevices({ "/api/clients": { clients: [JOINED, OFFLINE, WAITING] } }); // online, offline, waiting
        const search = document.getElementById("clients-search") as HTMLInputElement;
        expect(clientNames()).toEqual(["laptop", "phone", "tablet"]); // no query, online-first: online → waiting → offline

        fireEvent.change(search, { target: { value: "pho" } }); // name fragment
        expect(clientNames()).toEqual(["phone"]);
        fireEvent.change(search, { target: { value: "PHO" } }); // case-insensitive
        expect(clientNames()).toEqual(["phone"]);
        fireEvent.change(search, { target: { value: "64.0.5" } }); // overlay-ip fragment → the offline tablet
        expect(clientNames()).toEqual(["tablet"]);
        fireEvent.change(search, { target: { value: "zzz" } });
        expect(clientNames()).toEqual([]); // nothing matches
        expect(document.getElementById("clients-empty")?.textContent).toContain("no devices match the search");

        fireEvent.change(search, { target: { value: "" } });
        expect(clientNames()).toEqual(["laptop", "phone", "tablet"]); // cleared → all rows back
    });

    it("renders online rows first by default and keeps creation order within each group; the toggle restores it", async () => {
        await bootDevices({ "/api/clients": { clients: [OFFLINE, JOINED, WAITING] } }); // API order: offline, online, waiting
        expect(clientNames()).toEqual(["laptop", "phone", "tablet"]); // online-first: online → waiting → offline
        const toggle = document.getElementById("clients-online-first")!;
        expect(toggle.getAttribute("aria-checked")).toBe("true"); // kit Switch — default ON
        fireEvent.click(toggle);
        expect(clientNames()).toEqual(["tablet", "laptop", "phone"]); // off → the raw API/creation order
    });

    it("copies the overlay IP by clicking the address itself (plan #229) and exposes the full last-seen timestamp as its title", async () => {
        await bootDevices(); // JOINED: overlayIp 100.64.0.2, lastSeen 2026-01-15T11:59Z; WAITING (phone): no overlay ip
        expect((navigator as Navigator & { clipboard?: unknown }).clipboard).toBeUndefined(); // jsdom = plain-http → execCommand fallback
        let copied = "";
        document.execCommand = vi.fn(() => {
            copied = document.querySelector("textarea")?.value ?? ""; // the fallback's off-screen textarea, read at copy time
            return true;
        });
        const cell = rowFor("laptop").querySelector('td[data-label="overlay ip"]')!;
        const copy = cell.querySelector("button");
        if (!copy) throw new Error("the overlay-ip cell renders no copy control");
        expect(copy.textContent).toBe("100.64.0.2"); // plan #229 (the client's #206 idiom): the address IS the control
        expect([...cell.querySelectorAll("button")]).toHaveLength(1); // …and it is the cell's only one — no separate "copy" button
        expect(copy.getAttribute("title")).toContain("copy"); // the tooltip names the copy action
        fireEvent.click(copy);
        await waitFor(() => expect(document.execCommand).toHaveBeenCalledWith("copy"));
        expect(copied).toBe("100.64.0.2"); // the exact IP went to the clipboard
        await waitFor(() => expect(cell.textContent).toBe("copied")); // the kit's 1500 ms flip label

        const waiting = rowFor("phone").querySelector('td[data-label="overlay ip"]'); // never joined → no address assigned
        expect(waiting?.textContent).toBe("—");
        expect(waiting?.querySelector("button")).toBeNull();

        const seen = rowFor("laptop").querySelector("td[data-label='last seen']");
        expect(seen?.getAttribute("title")).toBe(new Date("2026-01-15T11:59:00.000Z").toLocaleString()); // full local timestamp
    });

    it("the traffic action scrolls to and highlights the device's traffic row on the same tab (plan #84 task 07)", async () => {
        // Seed the dashboard so the device's node id has a traffic row to land on: the table below the client rows
        // renders from this payload, keys rows by nodeIdHex, and its name cell carries title=nodeIdHex — the anchor
        // showTraffic scrolls and highlights, in-page (the table moved from the Dashboard onto this tab).
        const dash = {
            generatedAtUtc: "2026-01-15T12:00:00.000Z",
            traffic: {
                currentMonth: "2026-01",
                previousMonth: "2025-12",
                rows: [
                    { nodeIdHex: "aa01", name: "laptop", current: { txBytes: 100, rxBytes: 200, exitTxBytes: 0, exitRxBytes: 0 }, previous: { txBytes: 0, rxBytes: 0, exitTxBytes: 0, exitRxBytes: 0 } },
                    { nodeIdHex: "ffff", name: "other", current: { txBytes: 1, rxBytes: 1, exitTxBytes: 0, exitRxBytes: 0 }, previous: { txBytes: 0, rxBytes: 0, exitTxBytes: 0, exitRxBytes: 0 } },
                ],
            },
        };
        await bootDevices({ "/api/clients": { clients: [JOINED] }, "/api/dashboard": dash }); // JOINED.nodeIdHex === "aa01"
        const traffic = rowButton(rowFor("laptop"), "traffic");
        if (!traffic) throw new Error("the device row renders no traffic action");
        expect(document.querySelector("#page-overview")).not.toBeNull(); // the Overview tab renders the dashboard and the tables together (plan #120 merged them)
        expect(document.querySelector("#traffic")).not.toBeNull(); // …and the traffic table sits right here, below the client rows
        fireEvent.click(traffic);
        await settle(); // the scroll + 2 s outline idiom runs in place — no re-render, no tab switch
        expect(document.querySelector(".tab-bar .tab.active")?.textContent).toBe("Overview"); // the jump never left the tab
        const landed = document.querySelector('#traffic td[title="aa01"]')?.closest("tr") as HTMLTableRowElement | undefined;
        if (!landed) throw new Error("the device's traffic row (td title=aa01) is missing");
        expect(landed.style.outline).not.toBe(""); // that row is highlighted
        expect(document.querySelector("#traffic td[title='ffff']")?.closest("tr")?.style.outline ?? "").toBe(""); // the other row is not
    });

    it("collapses revoked devices into a dated <details> block, absent from the table", async () => {
        await bootDevices({ "/api/clients": { clients: [JOINED, REVOKED] } });
        expect(clientNames()).toEqual(["laptop"]); // the revoked row never enters the visible table
        const box = document.getElementById("clients-revoked");
        if (!box) throw new Error("no revoked <details> block rendered");
        expect(box.tagName).toBe("DETAILS");
        expect((box as HTMLDetailsElement).open).toBe(false); // collapsed by default
        expect(box.querySelector("summary")?.textContent).toBe("revoked (1)");
        expect(box.textContent).toContain("oldphone");
        expect(box.textContent).toContain(new Date("2026-01-10T09:00:00.000Z").toLocaleDateString()); // the date it carries
    });

    it("renders no revoked block when no device is revoked", async () => {
        await bootDevices({ "/api/clients": { clients: [JOINED] } });
        expect(document.getElementById("clients-revoked")).toBeNull(); // zero revoked → section absent
    });
});

// Plan #83 item 4 — the rename row action: the ghost "rename" opens the kit card prefilled with the current name;
// OK PATCHes /api/clients/{id} {name} (task 06) — the 204 closes the card and the loadClients() refetch lands the
// name the (mutated) fake-server list now carries, the endpoint's own 409 message surfaces in the sticky error
// toast while the row keeps its old name, the empty-name guard keeps a blank PATCH off the wire (the server 400s
// it too), and the revoked audit block renders no rename action.
describe("rename device (plan #83 item 4)", () => {
    const REVOKED: ClientRow = { clientId: "c-rev", name: "oldphone", nodeIdHex: "ee05", revoked: true, overlayIp: "100.64.0.9", lastSeenUtc: "2026-01-10T09:00:00.000Z" };

    const rowButton = (row: Element, label: string): HTMLButtonElement | undefined =>
        [...row.querySelectorAll<HTMLButtonElement>("button")].find((b) => b.textContent === label);
    const rowFor = (name: string): HTMLTableRowElement => {
        const row = [...document.querySelectorAll<HTMLTableRowElement>("#clients tbody tr")].find((r) => r.querySelector("td.name")?.textContent?.includes(name));
        if (!row) throw new Error(`no client row named "${name}"`);
        return row;
    };
    const clickRowAction = (row: Element, label: string): void => {
        const btn = rowButton(row, label);
        if (!btn) throw new Error(`the row renders no "${label}" action`);
        fireEvent.click(btn);
    };
    const modalInput = (): HTMLInputElement => {
        const i = document.querySelector<HTMLInputElement>("#modal-card input");
        if (!i) throw new Error("the rename card renders no name input");
        return i;
    };
    const modalButton = (label: string): HTMLButtonElement => {
        const b = [...document.querySelectorAll<HTMLButtonElement>("#modal-card button")].find((x) => x.textContent === label);
        if (!b) throw new Error(`the card renders no "${label}" button`);
        return b;
    };

    it("renames through the row action: exactly PATCH /api/clients/{id} {name}; the refreshed table shows the new name", async () => {
        // A live list behind both verbs: every GET answers a fresh snapshot (the client only ever sees what a
        // refetch carries), and the PATCH persists into it exactly like the task-06 endpoint — mutate, answer 204.
        const rows = [JOINED, WAITING].map((r) => ({ ...r }));
        const { fetchMock } = await bootDevices({ "/api/clients": { clients: rows } }, (path, init) => {
            if (path === "/api/clients/c-joined" && init?.method === "PATCH") {
                const { name } = JSON.parse(String(init.body)) as { name: string };
                rows[0] = { ...rows[0], name }; // persisted — the next GET answers the renamed list
                return jsonResponse(204, undefined); // Results.NoContent(): no body, api() must not parse one
            }
            if (path === "/api/clients" && !init?.method) return jsonResponse(200, { clients: rows.map((r) => ({ ...r })) });
            return undefined;
        });

        clickRowAction(rowFor("laptop"), "rename");
        await settle();
        expect(document.querySelector("#modal-card h2")?.textContent).toBe("rename laptop"); // the card names its device…
        expect(modalInput().value).toBe("laptop"); // …and opens prefilled — the operator edits the name, never retypes it

        fireEvent.change(modalInput(), { target: { value: "   " } });
        fireEvent.click(modalButton("OK")); // the client-side empty guard…
        expect(document.querySelector("#modal-card p.error")?.textContent).toContain("cannot be empty");
        expect(fetchMock.mock.calls.some(([, init]) => (init as RequestInit | undefined)?.method === "PATCH")).toBe(false); // …keeps a blank name off the wire (the endpoint 400s it)

        fireEvent.change(modalInput(), { target: { value: "workstation" } });
        fireEvent.click(modalButton("OK"));
        await waitFor(() => expect(document.querySelector("#modal-card")).toBeNull()); // the 204 closed the card
        const patch = fetchMock.mock.calls.find(([, init]) => (init as RequestInit | undefined)?.method === "PATCH");
        if (!patch) throw new Error("OK sent no PATCH");
        expect(String(patch[0])).toBe("/api/clients/c-joined"); // the exact path, id encoded through the shared api() wrapper
        expect(JSON.parse(String((patch[1] as RequestInit).body))).toEqual({ name: "workstation" }); // the exact { name } body
        await waitFor(() => expect(document.querySelector("#toasts")?.textContent).toContain("rename workstation"));
        await waitFor(() => expect(rowFor("workstation")).toBeDefined()); // the loadClients() refetch landed the new name…
        expect(document.querySelector("#clients tbody")?.textContent).not.toContain("laptop"); // …and the old one is gone — the list, not the DOM, carries it
    });

    it("surfaces a 409 as the sticky error toast with the server's message and keeps the row's old name", async () => {
        await bootDevices({}, (path, init) =>
            path === "/api/clients/c-joined" && init?.method === "PATCH"
                ? jsonResponse(409, { error: "a client named 'phone' already exists (revoke it first)" }) // ClientStore.RenameClient's own copy
                : undefined,
        );
        clickRowAction(rowFor("laptop"), "rename");
        await settle();
        fireEvent.change(modalInput(), { target: { value: "phone" } });
        fireEvent.click(modalButton("OK"));
        await waitFor(() => expect(document.querySelector("#toasts .toast.err")?.textContent).toContain("a client named 'phone' already exists"));
        expect(rowFor("laptop")).toBeDefined(); // the row still carries its old name — a refusal renames nothing…
        expect(document.querySelector("#modal-card")).not.toBeNull(); // …and the card stays open for a corrected name
    });

    it("renders the rename action on non-revoked rows; the revoked audit block offers none", async () => {
        await bootDevices({ "/api/clients": { clients: [JOINED, REVOKED] } });
        expect(rowButton(rowFor("laptop"), "rename")).toBeDefined(); // every live row gets the action…
        const box = document.getElementById("clients-revoked");
        if (!box) throw new Error("the revoked <details> block is gone");
        expect(box.textContent).toContain("oldphone"); // the revoked device lives in the audit block…
        expect([...box.querySelectorAll("button")].some((b) => b.textContent === "rename")).toBe(false); // …which renders no rename action
    });
});

// Plan #84 task 01 — the re-cut row: honest columns (name / status / overlay ip / last seen / version / actions), the
// exit-traffic breakdown + creation date living in a per-row expandable detail collapsed by default, and the revoke
// success toast in the past tense.
describe("devices columns and expandable row detail (plan #84 task 01)", () => {
    const CREATED_ISO = "2026-01-02T09:00:00.000Z";
    // An exit node for the "phone" device: the exitTraffic key is the phone's nodeIdHex, so the breakdown reads the
    // phone's name — exactly how a live GET /api/clients payload pairs exits with the mesh clients they served.
    const ROUTER: ClientRow = {
        clientId: "c-router", name: "router", nodeIdHex: "cc03", online: true, overlayIp: "100.64.0.3",
        clientVersion: "1.4.2", createdAtUtc: CREATED_ISO, lastSeenUtc: "2026-01-15T11:58:00.000Z",
        exitTraffic: { bb02: { txBytes: 1500, rxBytes: 2048 } }, // fmtBytes: 1500 → "1.5 KB", 2048 → "2.0 KB"
    };
    const CREATED = new Date(CREATED_ISO).toLocaleDateString();

    const rowFor = (name: string): HTMLTableRowElement => {
        const row = [...document.querySelectorAll<HTMLTableRowElement>("#clients tbody tr")].find((r) => r.querySelector("td.name")?.textContent?.includes(name));
        if (!row) throw new Error(`no client row named "${name}"`);
        return row;
    };
    const rowButton = (row: Element, label: string): HTMLButtonElement => {
        const b = [...row.querySelectorAll<HTMLButtonElement>("button")].find((x) => x.textContent === label);
        if (!b) throw new Error(`the row renders no "${label}" action`);
        return b;
    };
    const details = (): Element[] => [...document.querySelectorAll("#clients tr.table-detail")];

    it("renders name/status/overlay ip/last seen/version/(actions) — exit traffic and created are no longer columns", async () => {
        await bootDevices();
        expect([...document.querySelectorAll("#clients thead th")].map((th) => th.textContent ?? "")).toEqual([
            "name", "status", "overlay ip", "last seen", "version", "",
        ]); // the header set, in order; "(actions)" stays the header-less column
        expect([...rowFor("laptop").querySelectorAll("td")].map((td) => td.getAttribute("data-label"))).toEqual([
            "name", "status", "overlay ip", "last seen", "version", "",
        ]); // every row's cells follow the same order — the data-label = header invariant, cell by cell
    });

    it("keeps exit traffic and created out of the rows until the row's detail is expanded — per row", async () => {
        await bootDevices({ "/api/clients": { clients: [ROUTER, WAITING] } });
        expect(details()).toHaveLength(0); // collapsed by default
        const tbody = document.querySelector("#clients tbody")!;
        expect(tbody.textContent).not.toContain("↑1.5 KB"); // the breakdown is off the row…
        expect(tbody.textContent).not.toContain(CREATED); // …and so is the creation date

        fireEvent.click(rowButton(rowFor("router"), "details"));
        expect(details()).toHaveLength(1); // only the clicked row expanded — the state is per row, not global
        expect(details()[0].textContent).toContain("exit traffic");
        expect(details()[0].textContent).toContain("phone: ↑1.5 KB ↓2.0 KB"); // the exit named by mesh name, the bytes as fmtBytes renders them
        expect(details()[0].textContent).toContain("created");
        expect(details()[0].textContent).toContain(CREATED);
        rowButton(rowFor("router"), "hide details"); // the control flips to collapsing

        fireEvent.click(rowButton(rowFor("phone"), "details")); // a row with no traffic and no dates
        expect(details()).toHaveLength(2); // expands independently of the first
        expect(details()[1].textContent).toContain("exit traffic");
        expect(details()[1].textContent).toContain("—"); // the empty value keeps its dash, as the old column did

        fireEvent.click(rowButton(rowFor("router"), "hide details"));
        expect(details()).toHaveLength(1); // collapsing one row leaves the other open
        fireEvent.click(rowButton(rowFor("phone"), "hide details"));
        expect(details()).toHaveLength(0);
    });

    it("reports a finished revoke in the past tense — the toast reads \"revoked <name>\"", async () => {
        const { fetchMock } = await bootDevices();
        fireEvent.click(rowButton(rowFor("laptop"), "revoke"));
        expect(document.querySelector("#confirm-message")?.textContent).toContain("stops working immediately"); // the kit Confirm still gates the DELETE
        fireEvent.click(document.querySelector("#confirm-ok")!);
        await waitFor(() =>
            expect(fetchMock.mock.calls.some(([p, init]) => String(p) === "/api/clients/c-joined" && (init as RequestInit)?.method === "DELETE")).toBe(true),
        );
        await waitFor(() => expect(document.querySelector("#toasts")?.textContent).toContain("revoked laptop"));
        expect(document.querySelector("#toasts")?.textContent).not.toContain("revoke laptop"); // past tense, not the command word
    });
});

// #106 — phone card density: the online list is one ~8 500 px column at 360 px, so it pages client-side: first page of
// PAGE_SIZE (20) + explicit "show more" + an honest count; a search that narrows below the page while paged must still
// show its match (the slice runs after filter + sort), and a list that fits renders no paging line at all.
describe("devices page size (#106)", () => {
    const many = (n: number): ClientRow[] =>
        Array.from({ length: n }, (_, i) => ({
            clientId: `c-${i}`, name: `dev-${String(i).padStart(2, "0")}`, nodeIdHex: `n${i}`,
            online: true, overlayIp: `100.64.1.${i}`, lastSeenUtc: "2026-01-15T11:00:00.000Z",
        }));
    const rowCount = (): number => document.querySelectorAll("#clients tbody tr").length;
    const pageLine = (): HTMLElement | null => document.getElementById("clients-page");
    const names = (): string[] => [...document.querySelectorAll("#clients tbody tr td.name")].map((td) => td.textContent ?? "");
    const moreButton = (): HTMLButtonElement | undefined =>
        [...(pageLine()?.querySelectorAll<HTMLButtonElement>("button") ?? [])].find((b) => b.textContent === "show more");

    it("pages 25 clients to a first page of 20 with count and show more; the click shows every one", async () => {
        await bootDevices({ "/api/clients": { clients: many(25) } });
        expect(rowCount()).toBe(20); // first page only — the phone scroll stops at ~20 cards
        expect(pageLine()?.textContent).toContain("showing 20 of 25"); // the honest count beside the control
        const more = moreButton();
        if (!more) throw new Error("the page line renders no show more button");
        fireEvent.click(more);
        expect(rowCount()).toBe(25); // the next page joined the list…
        expect(pageLine()?.textContent).toContain("showing 25 of 25"); // …and the line reads the whole truth…
        expect(moreButton()).toBeUndefined(); // …with no control left once nothing is hidden
    });

    it("renders no paging line when the list fits the page", async () => {
        await bootDevices({ "/api/clients": { clients: many(20) } });
        expect(rowCount()).toBe(20);
        expect(pageLine()).toBeNull(); // exactly PAGE_SIZE is not "more" — no control, no count
    });

    it("a search narrowing below the page while paged still shows its match", async () => {
        await bootDevices({ "/api/clients": { clients: many(25) } }); // the 25th sits beyond the page boundary
        fireEvent.change(document.getElementById("clients-search") as HTMLInputElement, { target: { value: "dev-24" } });
        expect(names()).toEqual(["dev-24"]); // slice-after-filter: the tail device is findable on page one
        expect(pageLine()).toBeNull(); // one match — no paging line
    });
});

// Plan server-admission-hardening #213 — the gateway approval row control: a claimed-but-unapproved device explains the
// pending claim ("gateway pending" instead of the effective "exit" badge), the row action PATCHes /api/clients/{id} with
// {"approvedGateway":true} behind a confirm that names the security meaning, and the refreshed row carries the effective
// role the refetch lands (exit badge, action flips to revoke). An approved gateway keeps the badge and stays revocable
// offline; a device without claim or approval renders no gateway action at all.
describe("gateway approval (plan #213)", () => {
    const CLAIMER: ClientRow = { clientId: "c-claim", name: "box", nodeIdHex: "cc03", online: true, overlayIp: "100.64.0.7", lastSeenUtc: "2026-01-15T11:58:00.000Z", everConnected: true, gatewayClaimed: true, approvedGateway: false };
    const APPROVED: ClientRow = { clientId: "c-appr", name: "exitbox", nodeIdHex: "dd04", online: true, overlayIp: "100.64.0.8", lastSeenUtc: "2026-01-15T11:57:00.000Z", everConnected: true, gateway: true, gatewayClaimed: true, approvedGateway: true };

    const rowFor = (name: string): HTMLTableRowElement => {
        const row = [...document.querySelectorAll<HTMLTableRowElement>("#clients tbody tr")].find((r) => r.querySelector("td.name")?.textContent?.includes(name));
        if (!row) throw new Error(`no client row named "${name}"`);
        return row;
    };
    const clickRowAction = (row: Element, label: string): void => {
        const btn = [...row.querySelectorAll<HTMLButtonElement>("button")].find((b) => b.textContent === label);
        if (!btn) throw new Error(`the row renders no "${label}" action`);
        fireEvent.click(btn);
    };
    // The gateway GET answers the mutable list; the PATCH halves persist into it exactly like the task-06 endpoint —
    // the approval flips the row, and with it the presence-derived effective gateway flag.
    const boot = async (rows: ClientRow[], intercept?: (path: string, init?: RequestInit) => Promise<unknown> | undefined) => {
        const live = rows.map((r) => ({ ...r }));
        const patch = (path: string, init?: RequestInit): Promise<unknown> | undefined => {
            if (init?.method === "PATCH") {
                const body = JSON.parse(String(init.body)) as { approvedGateway?: boolean };
                if (typeof body.approvedGateway !== "boolean") return jsonResponse(400, { error: "approvedGateway must be a boolean" });
                const id = decodeURIComponent(path.slice("/api/clients/".length));
                const row = live.find((r) => r.clientId === id);
                if (!row) return jsonResponse(404, { error: "unknown client" });
                row.approvedGateway = body.approvedGateway;
                row.gateway = !!body.approvedGateway && !!row.gatewayClaimed; // the directory's conjunction, like the server
                return jsonResponse(204, undefined);
            }
            if (path === "/api/clients" && !init?.method) return jsonResponse(200, { clients: live.map((r) => ({ ...r })) });
            return undefined;
        };
        const { fetchMock } = await bootDevices({ "/api/clients": { clients: live } }, intercept ? (p, i) => intercept(p, i) ?? patch(p, i) : patch);
        return { fetchMock, rows: live };
    };

    it("a claimed-but-unapproved row explains the pending claim and approves through PATCH {approvedGateway:true}", async () => {
        const { fetchMock } = await boot([CLAIMER]);
        const row = rowFor("box");
        expect(row.textContent).toContain("gateway pending"); // the claim without approval is named, never shown as "exit"
        expect(row.textContent).not.toContain("exit");
        clickRowAction(row, "approve gateway");
        await settle();
        expect(document.querySelector("#confirm-message")?.textContent).toContain("outside the mesh"); // the confirm copy names the security meaning
        fireEvent.click(document.querySelector("#confirm-ok")!);
        await waitFor(() => expect(document.querySelector("#confirm-ok")).toBeNull());
        const call = fetchMock.mock.calls.find(([, init]) => (init as RequestInit | undefined)?.method === "PATCH");
        if (!call) throw new Error("approving sent no PATCH");
        expect(String(call[0])).toBe("/api/clients/c-claim");
        expect(JSON.parse(String((call[1] as RequestInit).body))).toEqual({ approvedGateway: true });
        await waitFor(() => expect(document.querySelector("#toasts")?.textContent).toContain("approved gateway box"));
        await waitFor(() => expect(rowFor("box").textContent).toContain("exit")); // the refetch landed the effective role…
        expect(rowFor("box").textContent).not.toContain("gateway pending"); // …and the pending marker is gone
        expect([...rowFor("box").querySelectorAll<HTMLButtonElement>("button")].some((b) => b.textContent === "revoke gateway")).toBe(true); // the action flipped
    });

    it("an approved gateway keeps the exit badge and is revocable while offline; a plain device has no gateway action", async () => {
        const { fetchMock } = await boot([APPROVED, { ...CLAIMER, clientId: "c-off", name: "offexit", online: false, gateway: true, approvedGateway: true }, JOINED]);
        expect(rowFor("exitbox").textContent).toContain("exit"); // claim && approval — the effective badge stays
        expect(rowFor("exitbox").textContent).not.toContain("gateway pending");
        clickRowAction(rowFor("offexit"), "revoke gateway"); // offline but approved — revoke is still offered
        await settle();
        fireEvent.click(document.querySelector("#confirm-ok")!);
        await waitFor(() => expect(document.querySelector("#confirm-ok")).toBeNull());
        const call = fetchMock.mock.calls.find(([, init]) => (init as RequestInit | undefined)?.method === "PATCH");
        if (!call) throw new Error("revoking sent no PATCH");
        expect(String(call[0])).toBe("/api/clients/c-off");
        expect(JSON.parse(String((call[1] as RequestInit).body))).toEqual({ approvedGateway: false });
        await waitFor(() => expect(rowFor("offexit").textContent).not.toContain("revoke gateway"));
        expect([...rowFor("laptop").querySelectorAll("button")].some((b) => b.textContent === "approve gateway")).toBe(false); // no claim, no approval — no control
    });
});
