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
//      zero-device empty state is a "+ add device" button that opens the add-device card.
import { act, cleanup, fireEvent, render, waitFor } from "@testing-library/react";
import { createElement } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import App from "../App";
import { AdminProvider } from "../store";
import { FakeEventSource, settle, stubServer } from "./fakeServer";
import type { AddClientResponse, ClientRow } from "../types";

// One joined row and one that never joined — realistic GET /api/clients rows minus the null fields.
const JOINED: ClientRow = { clientId: "c-joined", name: "laptop", nodeIdHex: "aa01", online: true, overlayIp: "100.64.0.2", lastSeenUtc: "2026-01-15T11:59:00.000Z" };
const WAITING: ClientRow = { clientId: "c-waiting", name: "phone", nodeIdHex: "bb02" }; // never joined: no lastSeenUtc, never online
const ROWS = [JOINED, WAITING];

afterEach(() => {
    cleanup();
    vi.useRealTimers();
    vi.unstubAllGlobals();
    delete (document as { visibilityState?: unknown }).visibilityState; // drop any own-property override → jsdom's "visible"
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
    const tab = [...document.querySelectorAll<HTMLElement>(".tab-bar .tab")].find((b) => b.textContent === "Devices");
    if (!tab) throw new Error("the Devices tab is missing from the tab bar");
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

describe("regenerate join link (plan #81 item 4)", () => {
    const NEW_LINK: AddClientResponse = {
        client: { clientId: "c-waiting", name: "phone", online: false },
        joinLink: "http://10.0.0.9:8787/join/Zx9Wy8Vu7Ts6Rq5Po4Nm3Lk2Ji1Hg0Fe",
        joinExpiresAtUtc: new Date(Date.now() + 600_000).toISOString(), // a live 10-minute link, exactly as POST /api/clients answers
    };

    const rowButton = (row: Element, label: string): HTMLButtonElement | undefined =>
        [...row.querySelectorAll<HTMLButtonElement>("button")].find((b) => b.textContent === label);

    it("renders on the not-yet-joined row only; clicking posts the re-issue and shows the fresh link in the device-added card", async () => {
        // The task-02 endpoint answers with the AddClientResponse shape — stubServer rows answer any method on the path.
        const { fetchMock } = await bootDevices({ "/api/clients/c-waiting/join-link": NEW_LINK });
        const rows = [...document.querySelectorAll("#clients tbody tr")];
        expect(rowButton(rows[0], "regenerate join link")).toBeUndefined(); // the joined laptop keeps only revoke
        expect(rowButton(rows[0], "revoke")).toBeDefined(); // revoke flow untouched
        const btn = rowButton(rows[1], "regenerate join link");
        if (!btn) throw new Error("the never-joined row renders no regenerate join link action");
        fireEvent.click(btn);
        await settle();
        const post = fetchMock.mock.calls.find(([p, init]) => String(p) === "/api/clients/c-waiting/join-link" && (init as RequestInit | undefined)?.method === "POST");
        expect(post).toBeDefined(); // the exact endpoint, authorized through the shared api() wrapper
        expect(document.querySelector("#modal-card h2")?.textContent).toBe("device added — phone"); // task 04's card shows the link
        expect(document.querySelector("#modal-card pre")?.textContent).toContain(NEW_LINK.joinLink);
    });

    it("surfaces a failing POST as the sticky error toast carrying the server's own message, without a card", async () => {
        await bootDevices({}, (path, init) =>
            path === "/api/clients/c-waiting/join-link" && init?.method === "POST"
                ? jsonResponse(409, { error: "the device has already connected — its identity is in use and cannot be rotated; add a new device instead" })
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
        const cells = statusCells(view);
        expect(cells[0].textContent).toBe(" online"); // the joined laptop keeps the plain kit cell
        expect(cells[1].textContent).toBe(" offline"); // seen-then-off is still offline — not relabelled
        expect(cells[2].textContent).toContain("waiting to join"); // never joined: the distinct state instead of "offline"…
        expect(cells[2].textContent).not.toContain("offline"); // …so the two states are no longer indistinguishable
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
});
