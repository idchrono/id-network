// The Dashboard tab (plan sqlite-storage-and-server-dashboard task 10): it is the landing tab (its content renders
// right after sign-in, no click), host gauges + inline-SVG sparklines come from the response's host block, a missing
// host block says "no samples yet" instead of faking zeros. Plan #84 task 07 swapped its two guests: the per-device
// traffic table (current vs previous month, exit sub-lines, total row, empty states — every assertion kept) now
// renders on the Devices tab, and the mesh-access card renders here, where the mesh tile only counts states.
// Plan #6 task 05: a 1h/4h/12h selector over the store's history cache, and a 5 s poll that only runs while the tab is
// mounted and the document visible — the first load per range is full, every later request a since= delta.
// Plan #6 task 06: sparklines sit on a time axis over [generatedAtUtc − selected range, generatedAtUtc], break into
// separate polylines across gaps of more than 2 buckets, and the CPU label's peak comes from cpuMaxPct.
// Plan #81 task 06: a poll that fails after a first success no longer pretends the numbers are live — a stale line
// naming the reason (#dash-stale, and #mesh-stale on the mesh card) reads next to the data until a later poll succeeds;
// the no-data path keeps its "…" placeholder / bare reason exactly as before. Plan #83 items 1/2/8: the mesh-summary
// strip (devices online/total from the store's clients, server-node state from /api/server/mesh, human uptime + header
// #ver from the auth-status fixture), sparkline holes at null buckets, and the honest SSE-down indicator copy.
import { act, cleanup, fireEvent, render } from "@testing-library/react";
import { createElement } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import App from "../App";
import { AdminProvider } from "../store";
import type { ClientRow, DashboardResponse } from "../types";
import { DASHBOARD_EMPTY, FakeEventSource, renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
});

const full: DashboardResponse = {
    generatedAtUtc: "2026-01-15T12:00:00.000Z",
    host: {
        cpuPct: 12.5, ramUsedBytes: 2_000_000_000, ramTotalBytes: 8_000_000_000,
        swapUsedBytes: 512 * 1024 ** 2, swapTotalBytes: 2 * 1024 ** 3,
        diskFreeBytes: 40 * 1024 ** 3, diskTotalBytes: 100 * 1024 ** 3, diskPath: "/var/lib/idnet",
        loadAvg: [0.12, 0.08, 0.03], rangeHours: 1, bucketSeconds: 60,
        history: [
            { tsUtc: "2026-01-15T11:59:00.000Z", cpuPct: 8, ramUsedBytes: 1_900_000_000, swapUsedBytes: 768 * 1024 ** 2 },
            { tsUtc: "2026-01-15T12:00:00.000Z", cpuPct: 12.5, ramUsedBytes: 2_000_000_000, swapUsedBytes: 512 * 1024 ** 2 },
        ],
    },
    traffic: {
        currentMonth: "2026-01", previousMonth: "2025-12",
        rows: [
            { nodeIdHex: "aa01bb02cc03dd04", name: "laptop", current: { txBytes: 1024, rxBytes: 2048, exitTxBytes: 400, exitRxBytes: 500 }, previous: { txBytes: 10, rxBytes: 20, exitTxBytes: 0, exitRxBytes: 0 } },
            { nodeIdHex: "bb02cc03dd04ee05", current: { txBytes: 1, rxBytes: 2, exitTxBytes: 0, exitRxBytes: 0 }, previous: { txBytes: 0, rxBytes: 0, exitTxBytes: 0, exitRxBytes: 0 } },
        ],
    },
};

// Plan #120 merged the traffic table's home (Devices) onto the Overview landing page alongside the Dashboard, so these
// tests just boot there — DashboardPage's mount GET fills the store slice the traffic table renders from.
async function renderAuthedDevices(overrides: Record<string, unknown> = {}) {
    const r = await renderAuthed(overrides);
    await settle(); // the cached traffic rows are on screen
    return r;
}

describe("Dashboard tab", () => {
    it("is the landing tab: host cards + sparklines render right after sign-in", async () => {
        const { view } = await renderAuthed({ "/api/dashboard": full });
        const root = view.container;
        expect(root.querySelector(".tab-bar .tab.active")?.textContent).toBe("Overview"); // default active tab
        // plan #66 P3: the cards are kit StatTiles — the tile id anchors the card, its <b> carries the value
        expect((root.querySelector("#dash-cpu b")?.textContent ?? "").trim()).toBe("12.5%");
        expect(root.querySelector("#dash-ram b")?.textContent).toContain("1.9 GB / 7.5 GB"); // kit fmtBytes: one decimal below 100 units
        expect(root.querySelector("#dash-disk b")?.textContent).toContain("40.0 GB");
        expect(root.querySelector("#dash-disk p")?.textContent).toContain("/var/lib/idnet");
        expect(root.querySelector("#dash-load b")?.textContent).toContain("0.12 · 0.08 · 0.03");
        const sparks = root.querySelectorAll(".sparkline polyline"); // cpu + ram + swap history series as inline SVG
        expect(sparks.length).toBe(3);
        expect(sparks[0].getAttribute("points")).toContain(",");
    });

    it("omitted host block says no samples yet — no faked zeros", async () => {
        const { view } = await renderAuthed({ "/api/dashboard": DASHBOARD_EMPTY });
        const root = view.container;
        expect(root.textContent).toContain("no samples yet");
        expect(root.querySelector("#dash-cpu")).toBeNull();
    });

    it("renders the mesh card and, merged onto Overview (plan #120), the traffic table too", async () => {
        const { view } = await renderAuthed({ "/api/dashboard": full });
        await settle(); // the traffic table renders once the shared dashboard slice lands
        expect(view.container.querySelector("#mesh-access")).not.toBeNull(); // the mesh card is on the landing page
        expect(view.container.querySelector("#traffic")).not.toBeNull(); // …and plan #120 re-merged the per-device traffic table onto the same Overview page
    });

    it("renders the selected range's slice of the cached history, with a 1h/4h/12h selector defaulting to 1h", async () => {
        const wide: DashboardResponse = {
            ...full,
            host: {
                ...full.host!, rangeHours: 4,
                history: [
                    { tsUtc: "2026-01-15T09:00:00.000Z", cpuPct: 90, ramUsedBytes: 1 }, // outside the 1 h window
                    ...full.host!.history,
                ],
            },
        };
        const { view } = await renderAuthed({ "/api/dashboard": wide });
        const root = view.container;
        const chips = [...root.querySelectorAll<HTMLButtonElement>(".dash-range button")];
        expect(chips.map((b) => b.textContent)).toEqual(["1h", "4h", "12h"]);
        expect(chips.map((b) => b.getAttribute("aria-pressed"))).toEqual(["true", "false", "false"]);
        // cache holds 3 points (a full 1 h load replaces history wholesale), the 1 h view slices the 09:00 one away by server
        // time — its 90 % is not the peak — and the label names the selected range, not a sample count
        expect(root.querySelector("#dash-cpu .sparkline")?.getAttribute("aria-label")).toBe("cpu % over the last 1 h — peak 12.5%");
    });
});

// The per-device traffic table on the Devices tab (plan #84 task 07 moved it there; every assertion is the one the
// Dashboard tests held — rows, exit sub-lines, footnote).
describe("Device traffic table on Devices", () => {
    it("per-device rows show both months with the exit subset only where non-zero, and the direct-path footnote", async () => {
        const { view } = await renderAuthedDevices({ "/api/dashboard": full });
        const root = view.container;
        const headers = [...root.querySelectorAll("#traffic thead th")].map((th) => th.textContent);
        expect(headers).toEqual(["device", "2026-01", "2025-12"]);
        const rows = [...root.querySelectorAll<HTMLTableRowElement>("#traffic tbody tr")];
        expect(rows.length).toBe(2);
        expect(rows[0].textContent).toContain("laptop");
        expect(rows[0].cells[1].textContent).toContain("↑1.0 KB ↓2.0 KB"); // current month totals
        expect(rows[0].cells[1].querySelector(".dash-exit-sub")?.textContent).toContain("exit ↑400 B ↓500 B"); // exit sub-line where non-zero
        expect(rows[0].cells[2].querySelector(".dash-exit-sub")).toBeNull(); // previous month had no exit traffic
        expect(rows[1].cells[0].textContent).toContain("bb02cc03…"); // unknown id falls back to its short nodeIdHex
        // plan lan-direct #178: same-subnet peers move frames directly — the ledger goes partially blind again, and the
        // honest footnote #15 retired is restored (the same spot and wording it had before the relay-only commit 3e5209cc)
        expect(root.textContent).toContain("only traffic relayed through this server is counted — direct peer-to-peer transfers are not visible here.");
    });

    it("renders below the clients table on the same page (AC1: read next to the device list)", async () => {
        const { view } = await renderAuthedDevices({ "/api/dashboard": full });
        const clients = view.container.querySelector("#clients")!;
        const traffic = view.container.querySelector("#traffic")!;
        expect(clients.compareDocumentPosition(traffic) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy(); // #traffic reads below the device list
    });

});

// Plan #7: a <tfoot> "total" row sums every device per month (exact integer bytes, formatted once by fmtBytes), only
// when there are 2+ device rows, through the same MonthCell (exit sub-line + tooltip) and card-table roles/data-labels.
describe("Device traffic total row", () => {
    const zero = { txBytes: 0, rxBytes: 0, exitTxBytes: 0, exitRxBytes: 0 };
    // Three devices: the current month's sums stay exact below 1 KB (705 B) or cross into KB only after summing (1100 B →
    // 1.1 KB); its exit counters are non-zero on different devices; the previous month has no exit traffic at all.
    const multi: DashboardResponse = {
        ...full,
        traffic: {
            currentMonth: "2026-01", previousMonth: "2025-12",
            rows: [
                { nodeIdHex: "aa01bb02cc03dd04", name: "laptop", current: { txBytes: 300, rxBytes: 1000, exitTxBytes: 40, exitRxBytes: 0 }, previous: { txBytes: 1024, rxBytes: 0, exitTxBytes: 0, exitRxBytes: 0 } },
                { nodeIdHex: "bb02cc03dd04ee05", current: { txBytes: 400, rxBytes: 100, exitTxBytes: 0, exitRxBytes: 7 }, previous: { txBytes: 1024, rxBytes: 2048, exitTxBytes: 0, exitRxBytes: 0 } },
                { nodeIdHex: "cc03dd04ee05ff06", name: "phone", current: { txBytes: 5, rxBytes: 0, exitTxBytes: 0, exitRxBytes: 0 }, previous: { txBytes: 0, rxBytes: 1024, exitTxBytes: 0, exitRxBytes: 0 } },
            ],
        },
    };
    const totalRows = (root: HTMLElement) => [...root.querySelectorAll<HTMLTableRowElement>("#traffic tfoot tr")];
    const text = (el: Element | null | undefined): string => (el?.textContent ?? "").replace(/\s+/g, " ").trim();

    it("with 2+ rows a tfoot total row sums both months per counter", async () => {
        const { view } = await renderAuthedDevices({ "/api/dashboard": multi });
        const root = view.container;
        expect(root.querySelectorAll("#traffic tbody tr").length).toBe(3); // device rows unchanged
        const totals = totalRows(root);
        expect(totals.length).toBe(1);
        const [name, cur, prev] = [...totals[0].cells];
        expect(text(name)).toBe("total");
        expect(text(cur)).toMatch(/^↑705 B ↓1\.1 KB/); // 300+400+5 B, 1000+100+0 B summed before formatting
        expect(text(prev)).toBe("↑2.0 KB ↓3.0 KB"); // 2048 B, 3072 B
    });

    it("the exit sub-line appears where any device has non-zero exit counters, with the device rows' tooltip wording", async () => {
        const { view } = await renderAuthedDevices({ "/api/dashboard": multi });
        const [, cur, prev] = [...totalRows(view.container)[0].cells];
        const sub = cur.querySelector(".dash-exit-sub");
        expect(text(sub)).toBe("exit ↑40 B ↓7 B"); // Σexit_tx from laptop, Σexit_rx from the unnamed device
        expect(sub?.getAttribute("title")).toBe("relayed through the internet exit: ↑40 B ↓7 B");
        const deviceSub = view.container.querySelector("#traffic tbody tr .dash-exit-sub");
        expect(deviceSub?.getAttribute("title")?.split(":")[0]).toBe(sub?.getAttribute("title")?.split(":")[0]); // same wording
        expect(prev.querySelector(".dash-exit-sub")).toBeNull(); // every previous-month exit counter is zero
    });

    it("keeps the card-table conventions: rowgroup / row / cell roles and data-label = column header", async () => {
        const { view } = await renderAuthedDevices({ "/api/dashboard": multi });
        const root = view.container;
        expect(root.querySelector("#traffic tfoot")?.getAttribute("role")).toBe("rowgroup");
        const tr = totalRows(root)[0];
        expect(tr.getAttribute("role")).toBe("row");
        expect(tr.classList.contains("dash-total")).toBe(true);
        const cells = [...tr.cells];
        expect(cells.map((td) => td.getAttribute("role"))).toEqual(["cell", "cell", "cell"]);
        expect(cells.map((td) => td.getAttribute("data-label"))).toEqual(["device", "2026-01", "2025-12"]);
        const headers = [...root.querySelectorAll("#traffic thead th")].map((th) => th.textContent);
        expect(cells.map((td) => td.getAttribute("data-label"))).toEqual(headers);
        expect(cells[0].classList.contains("name")).toBe(true); // mirrors the device rows' first cell
    });

    it("an all-zero month renders the zero byte figure fmtBytes gives every device row (no exit sub-line)", async () => {
        const payload: DashboardResponse = {
            ...full,
            traffic: { ...full.traffic!, rows: full.traffic!.rows.map((r) => ({ ...r, previous: { ...zero } })) },
        };
        const { view } = await renderAuthedDevices({ "/api/dashboard": payload });
        const [, cur, prev] = [...totalRows(view.container)[0].cells];
        expect(text(cur)).toMatch(/^↑1\.0 KB ↓2\.0 KB/); // 1024+1 → 1.0 KB, 2048+2 → 2.0 KB
        const zeroDevice = view.container.querySelectorAll<HTMLTableRowElement>("#traffic tbody tr")[0].cells[2];
        expect(text(prev)).toBe(text(zeroDevice)); // identical to a zero device cell — MonthCell/fmtBytes unchanged
        expect(text(prev)).toBe("↑0 B ↓0 B"); // kit fmtBytes(0) is "0 B" (the server "—" twin is gone — plan #66 P1 one look)
        expect(prev.querySelector(".dash-exit-sub")).toBeNull();
    });

    it("exactly one device row → no tfoot / total row", async () => {
        const payload: DashboardResponse = { ...full, traffic: { ...full.traffic!, rows: full.traffic!.rows.slice(0, 1) } };
        const { view } = await renderAuthedDevices({ "/api/dashboard": payload });
        const root = view.container;
        expect(root.querySelectorAll("#traffic tbody tr").length).toBe(1);
        expect(root.querySelector("#traffic tfoot")).toBeNull();
        expect(root.querySelector(".dash-total")).toBeNull();
    });

    it("zero device rows → no total row, and the #traffic-empty hint is still shown", async () => {
        const { view } = await renderAuthedDevices({ "/api/dashboard": DASHBOARD_EMPTY });
        const root = view.container;
        expect(root.querySelector("#traffic tfoot")).toBeNull();
        expect(root.querySelector(".dash-total")).toBeNull();
        const hint = root.querySelector("#traffic-empty");
        expect(hint).not.toBeNull();
        expect(hint?.classList.contains("hidden")).toBe(false);
    });
});

// Plan #6 task 06: time-axis sparklines with gaps, peak CPU from cpuMaxPct.
describe("Dashboard sparklines", () => {
    const at = (hhmm: string, cpuPct: number, cpuMaxPct?: number) => ({ tsUtc: `2026-01-15T${hhmm}:00.000Z`, cpuPct, cpuMaxPct, ramUsedBytes: 1_000_000_000 });
    const withHistory = (history: ReturnType<typeof at>[]): DashboardResponse => ({ ...full, host: { ...full.host!, history } });
    const cpuLines = (root: HTMLElement) => [...root.querySelectorAll("#dash-cpu .sparkline polyline")];
    const xs = (line: Element): number[] => (line.getAttribute("points") ?? "").split(" ").map((p) => Number(p.split(",")[0]));

    it("a gap of more than 2 buckets splits the series into two polylines; contiguous (or exactly 2-bucket) history stays one", async () => {
        let { view } = await renderAuthed({ "/api/dashboard": withHistory([at("11:50", 5), at("11:51", 6), at("11:52", 7), at("11:57", 8), at("11:58", 9)]) });
        let lines = cpuLines(view.container);
        expect(lines.length).toBe(2); // 11:52 → 11:57 is 5 buckets apart
        expect(xs(lines[0]).length).toBe(3);
        expect(xs(lines[1]).length).toBe(2);
        expect(view.container.querySelectorAll("#dash-ram .sparkline polyline").length).toBe(2); // RAM shares the axis and gaps
        cleanup();
        ({ view } = await renderAuthed({ "/api/dashboard": withHistory([at("11:57", 5), at("11:58", 6), at("12:00", 7)]) }));
        lines = cpuLines(view.container);
        expect(lines.length).toBe(1); // 11:58 → 12:00 is exactly 2 buckets — not a gap
        expect(xs(lines[0]).length).toBe(3);
    });

    it("places points by time: the window start sits at x≈0 and generatedAtUtc at x≈W; an isolated point is a short flat tick", async () => {
        const { view } = await renderAuthed({ "/api/dashboard": withHistory([at("11:00", 5), at("11:30", 9), at("12:00", 7)]) });
        const lines = cpuLines(view.container);
        expect(lines.length).toBe(3); // 30-minute gaps → three isolated points, each its own tick
        const [first, mid, last] = lines.map(xs);
        expect(first[0]).toBeCloseTo(0, 1); // 11:00 = generatedAtUtc − 1 h
        expect(mid[0]).toBeCloseTo(120, 1); // half-way through the hour on the 240-unit axis
        expect(last[1]).toBeCloseTo(240, 1); // the 12:00 tick ends at the right edge (W)
        expect(last[0]).toBeLessThan(240); // ...and is pulled left so it stays inside the box
        for (const l of lines) {
            const ys = (l.getAttribute("points") ?? "").split(" ").map((p) => p.split(",")[1]);
            expect(new Set(ys).size).toBe(1); // a flat tick
        }
    });

    it("the CPU label shows the window's peak from cpuMaxPct, falling back to cpuPct where a bucket lacks it", async () => {
        let { view } = await renderAuthed({ "/api/dashboard": withHistory([at("11:58", 20, 97.3), at("11:59", 25, 41), at("12:00", 30, 35)]) });
        expect(view.container.querySelector("#dash-cpu .sparkline")?.getAttribute("aria-label")).toBe("cpu % over the last 1 h — peak 97.3%");
        expect(view.container.querySelector("#dash-cpu .sparkline title")?.textContent).toBe("cpu % over the last 1 h — peak 97.3%");
        expect(view.container.querySelector("#dash-ram .sparkline")?.getAttribute("aria-label")).toContain("over the last 1 h — peak");
        cleanup();
        ({ view } = await renderAuthed({ "/api/dashboard": withHistory([at("11:59", 44), at("12:00", 30, 35)]) }));
        expect(view.container.querySelector("#dash-cpu .sparkline")?.getAttribute("aria-label")).toBe("cpu % over the last 1 h — peak 44.0%");
    });

    // Plan #83 item 2: a bucket whose counter is null is a missing sample — the kit Sparkline breaks the polyline at
    // the hole instead of plotting a zero. Pre-#83 the page coalesced null to 0: one line, three points, a cliff.
    it("a missing bucket is a hole that breaks the line, not a drop to zero", async () => {
        const payload: DashboardResponse = {
            ...full,
            host: {
                ...full.host!,
                history: [
                    { tsUtc: "2026-01-15T11:58:00.000Z", cpuPct: 5, ramUsedBytes: 1_000_000_000 },
                    { tsUtc: "2026-01-15T11:59:00.000Z", cpuPct: null, ramUsedBytes: 1_000_000_000 },
                    { tsUtc: "2026-01-15T12:00:00.000Z", cpuPct: 7, ramUsedBytes: 1_000_000_000 },
                ],
            },
        };
        const { view } = await renderAuthed({ "/api/dashboard": payload });
        const lines = cpuLines(view.container);
        expect(lines.length).toBe(2); // the null splits the CPU series — two segments, nothing drawn through the hole
        for (const l of lines) {
            const pts = (l.getAttribute("points") ?? "").split(" ");
            expect(pts.length).toBe(2); // each side of the hole is an isolated point → a flat tick, not a 3-point line
            for (const p of pts) expect(Number(p.split(",")[1])).not.toBe(40); // y = 40 is the bottom edge: a plotted zero
        }
        const ram = view.container.querySelector("#dash-ram .sparkline polyline")!;
        expect(xs(ram).length).toBe(3); // RAM is whole over the same buckets → one contiguous line; the hole is per-series
    });
});

// Plan #8: a swap card cloned from memory, right after it — used / total + sparkline with a peak label when swap exists,
// a muted "no swap configured" line when the total is 0, and "— / —" like other null gauges when the total is unknown.
describe("Dashboard swap card", () => {
    const withSwap = (swapUsedBytes: number | null | undefined, swapTotalBytes: number | null | undefined): DashboardResponse => ({
        ...full,
        host: { ...full.host!, swapUsedBytes, swapTotalBytes },
    });
    const text = (el: Element | null | undefined): string => (el?.textContent ?? "").replace(/\s+/g, " ").trim();

    it("sits immediately after the memory card", async () => {
        const { view } = await renderAuthed({ "/api/dashboard": full });
        const swap = view.container.querySelector("#dash-swap");
        expect(swap).not.toBeNull();
        expect(view.container.querySelector("#dash-ram")?.nextElementSibling).toBe(swap);
        expect(text(swap?.querySelector("span"))).toBe("swap"); // the StatTile's label
    });

    it("with swap configured: used / total and a sparkline labelled swap used … — peak …", async () => {
        const { view } = await renderAuthed({ "/api/dashboard": full });
        const card = view.container.querySelector("#dash-swap")!;
        expect(text(card.querySelector("b"))).toBe("512 MB / 2.0 GB"); // fmtBytes: no decimals at ≥100 units
        const spark = card.querySelector(".sparkline");
        expect(spark).not.toBeNull();
        expect(card.querySelectorAll(".sparkline polyline").length).toBe(1);
        const label = spark?.getAttribute("aria-label") ?? "";
        expect(label).toContain("swap used");
        expect(label).toContain("peak");
        expect(label).toBe("swap used over the last 1 h — peak 768 MB"); // peak is the window's max bucket, not the latest gauge
    });

    it("total 0: a muted 'no swap configured' line and no sparkline", async () => {
        const { view } = await renderAuthed({ "/api/dashboard": withSwap(0, 0) });
        const card = view.container.querySelector("#dash-swap")!;
        const line = card.querySelector("p.dim");
        expect(text(line)).toBe("no swap configured");
        expect(text(card.querySelector("b"))).toBe(""); // no faked zeros — the StatTile's value stays empty
        expect(card.querySelector(".sparkline")).toBeNull();
    });

    it("total unknown (null or omitted): '— / —' and no sparkline", async () => {
        for (const total of [null, undefined]) {
            const { view } = await renderAuthed({ "/api/dashboard": withSwap(undefined, total) });
            const card = view.container.querySelector("#dash-swap")!;
            expect(text(card.querySelector("b"))).toBe("— / —");
            expect(card.querySelector(".sparkline")).toBeNull();
            expect(card.textContent).not.toContain("no swap configured");
            cleanup();
        }
    });
});

// Plan #6 task 05: visibility-gated 5 s polling with full-then-delta requests against the store's history cache.
describe("Dashboard refresh", () => {
    // Only the interval clock is faked: renderAuthed/settle keep their real setTimeout, the page's 5 s cadence is driven by hand.
    beforeEach(() => {
        vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    });
    afterEach(() => {
        vi.useRealTimers();
        delete (document as { visibilityState?: unknown }).visibilityState; // drop the own-property override → jsdom's "visible"
    });

    const dashUrls = (fetchMock: { mock: { calls: unknown[][] } }): string[] =>
        fetchMock.mock.calls.map((c) => String(c[0])).filter((u) => u.startsWith("/api/dashboard"));
    const query = (url: string): URLSearchParams => new URLSearchParams(url.split("?")[1] ?? "");
    const isFull = (url: string): boolean => !query(url).has("since");
    const advance = async (ms: number): Promise<void> => {
        await act(async () => {
            vi.advanceTimersByTime(ms);
        });
        await settle(); // the tick's GET lands and its dispatch renders
    };
    const setVisibility = async (state: "visible" | "hidden"): Promise<void> => {
        Object.defineProperty(document, "visibilityState", { configurable: true, get: () => state });
        await act(async () => {
            document.dispatchEvent(new Event("visibilitychange"));
        });
        await settle();
    };
    const clickText = async (selector: string, text: string): Promise<void> => {
        const btn = [...document.querySelectorAll<HTMLButtonElement>(selector)].find((b) => b.textContent === text);
        if (!btn) throw new Error(`no ${selector} button "${text}"`);
        fireEvent.click(btn);
        await settle();
    };
    const LAST_TS = full.host!.history[full.host!.history.length - 1].tsUtc;

    it("polls every 5 s while visible: the first request is full, later ones carry since = last cached bucket", async () => {
        const { fetchMock } = await renderAuthed({ "/api/dashboard": full });
        const first = dashUrls(fetchMock);
        expect(first).toEqual(["/api/dashboard?range=1h"]); // mount: full 1 h load, no since
        await advance(4_999);
        expect(dashUrls(fetchMock).length).toBe(1); // nothing before the 5 s mark
        await advance(1);
        await advance(5_000);
        const urls = dashUrls(fetchMock);
        expect(urls.length).toBe(3); // one per 5 s tick
        for (const u of urls.slice(1)) {
            expect(query(u).get("range")).toBe("1h");
            expect(query(u).get("since")).toBe(LAST_TS);
        }
    });

    it("stops polling while the document is hidden and fires a delta immediately when it is visible again", async () => {
        const { fetchMock } = await renderAuthed({ "/api/dashboard": full });
        await setVisibility("hidden");
        const before = dashUrls(fetchMock).length;
        await advance(12_000); // > 10 s hidden
        await advance(5_000);
        expect(dashUrls(fetchMock).length).toBe(before); // no request while hidden
        await setVisibility("visible");
        const urls = dashUrls(fetchMock);
        expect(urls.length).toBe(before + 1); // immediate, no interval tick needed
        expect(query(urls[urls.length - 1]).get("since")).toBe(LAST_TS);
        await advance(5_000);
        expect(dashUrls(fetchMock).length).toBe(before + 2); // cadence resumed
    });

    it("leaving the Overview page and coming back resumes with a delta, not a full request", async () => {
        const { fetchMock } = await renderAuthed({ "/api/dashboard": full });
        expect(dashUrls(fetchMock).filter(isFull).length).toBe(1);
        await clickText(".tab-bar .tab", "Logs"); // navigating to another page unmounts the dashboard poll
        const away = dashUrls(fetchMock).length;
        await advance(10_000);
        expect(dashUrls(fetchMock).length).toBe(away); // unmounted → no polling
        await clickText(".tab-bar .tab", "Overview");
        const urls = dashUrls(fetchMock);
        expect(urls.length).toBe(away + 1);
        expect(query(urls[urls.length - 1]).get("since")).toBe(LAST_TS);
        expect(urls.filter(isFull).length).toBe(1); // still only the very first load was full
        expect((document.querySelector("#dash-cpu b")?.textContent ?? "").trim()).toBe("12.5%"); // cached data rendered
    });

    it("narrowing the range (4→1) issues no full request; widening (1→12) issues one full request with range=12h", async () => {
        const { fetchMock } = await renderAuthed({ "/api/dashboard": full });
        await clickText(".dash-range button", "4h"); // widen 1→4: cache covers only 1 h → one full 4 h load
        let urls = dashUrls(fetchMock);
        expect(urls.filter(isFull).map((u) => query(u).get("range"))).toEqual(["1h", "4h"]);
        await clickText(".dash-range button", "1h"); // narrow 4→1: local slice + a delta that keeps the loaded 4 h range
        urls = dashUrls(fetchMock);
        expect(urls.filter(isFull).length).toBe(2);
        const delta = urls[urls.length - 1];
        expect(query(delta).get("since")).toBe(LAST_TS);
        expect(query(delta).get("range")).toBe("4h");
        await advance(5_000);
        expect(dashUrls(fetchMock).filter(isFull).length).toBe(2); // polls stay deltas
        await clickText(".dash-range button", "12h"); // widen past the cache → exactly one full 12 h request
        urls = dashUrls(fetchMock);
        const fulls = urls.filter(isFull);
        expect(fulls.length).toBe(3);
        expect(query(fulls[2]).get("range")).toBe("12h");
        expect(isFull(urls[urls.length - 1])).toBe(true);
        await advance(5_000);
        const after = dashUrls(fetchMock);
        expect(after.filter(isFull).length).toBe(3); // and the next poll is a 12 h delta
        expect(query(after[after.length - 1]).get("range")).toBe("12h");
        expect(document.querySelector('.dash-range button[aria-pressed="true"]')?.textContent).toBe("12h");
    });

    it("never overlaps requests: a tick while one is in flight is skipped", async () => {
        const gate: { release?: () => void } = {};
        const { fetchMock } = await renderAuthed({ "/api/dashboard": full });
        const real = fetchMock.getMockImplementation()!;
        fetchMock.mockImplementation(async (path: string | URL, init?: RequestInit) => {
            if (String(path).startsWith("/api/dashboard")) await new Promise<void>((r) => (gate.release = r)); // hold the response
            return real(path, init);
        });
        const before = dashUrls(fetchMock).length;
        await advance(5_000);
        await advance(5_000);
        await advance(5_000);
        expect(dashUrls(fetchMock).length).toBe(before + 1); // the held request blocks the next two ticks
        await act(async () => {
            gate.release?.();
        });
        await settle();
        await advance(5_000);
        expect(dashUrls(fetchMock).length).toBe(before + 2);
    });
});

// Plan #81 task 06: the honest stale signal. While the host head's actions slot showed "updated …" and silence on
// failing polls, a poll failure WITH data on screen now renders "stale — <reason>" beside the age: numbers stay
// visible, nothing pretends to be fresh, and a later success drops the line. Only the interval clock is faked here.
describe("Dashboard stale signal", () => {
    beforeEach(() => {
        vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    });
    afterEach(() => {
        vi.useRealTimers();
    });

    const advance = async (ms: number): Promise<void> => {
        await act(async () => {
            vi.advanceTimersByTime(ms);
        });
        await settle();
    };
    // A switchable /api/dashboard failure installed after mount — api() rejects on the next poll exactly like a
    // dropped connection does, and clearing the switch lets the following tick succeed.
    const wirePollFailure = (fetchMock: ReturnType<typeof stubServer>): ((on: boolean) => void) => {
        let fail = false;
        const real = fetchMock.getMockImplementation()!;
        fetchMock.mockImplementation(async (path: string | URL, init?: RequestInit) => {
            if (fail && String(path).startsWith("/api/dashboard")) throw new Error("dashboard poll boom");
            return real(path, init);
        });
        return (on: boolean) => {
            fail = on;
        };
    };

    it("a failing poll after a first success renders a stale line naming the reason; the numbers stay and a later success clears it", async () => {
        const { fetchMock, view } = await renderAuthed({ "/api/dashboard": full });
        const root = view.container;
        const setFailing = wirePollFailure(fetchMock);
        expect(root.querySelector("#dash-stale")).toBeNull(); // healthy polls say nothing
        setFailing(true);
        await advance(5_000);
        const stale = root.querySelector("#dash-stale");
        expect(stale?.textContent).toBe("stale — dashboard poll boom");
        // it sits in the host head, so the age of the last good response and the reason read together …
        expect(stale?.closest(".ui-panel-head")?.querySelector("span.dim")?.textContent).toContain("updated");
        // … while the numbers from the last good response remain in the DOM
        expect((root.querySelector("#dash-cpu b")?.textContent ?? "").trim()).toBe("12.5%");
        setFailing(false);
        await advance(5_000);
        expect(root.querySelector("#dash-stale")).toBeNull(); // a later success clears the signal
        expect((root.querySelector("#dash-cpu b")?.textContent ?? "").trim()).toBe("12.5%");
    });

    it("the no-data path is unchanged: … while the first response is in flight, the bare reason once it fails, numbers once it lands", async () => {
        const base = stubServer({ "/api/dashboard": full });
        // Hold every /api/dashboard GET pending until release() — the state DashboardPage renders before any data exists.
        let release: (() => void) | null = null;
        let fail = true;
        const real = base.getMockImplementation()!;
        base.mockImplementation(async (path: string | URL, init?: RequestInit) => {
            if (String(path).startsWith("/api/dashboard")) {
                await new Promise<void>((r) => (release = r));
                if (fail) throw new Error("dashboard boom");
            }
            return real(path, init);
        });
        const view = render(createElement(AdminProvider, null, createElement(App)));
        await settle();
        expect(view.container.querySelector("section.dim")?.textContent).toBe("…"); // placeholder while the first GET is in flight
        await act(async () => {
            release?.();
        });
        await settle();
        expect(view.container.querySelector("section.dim")?.textContent).toBe("dashboard boom"); // the bare reason, not a stale line
        expect(view.container.querySelector("#dash-stale")).toBeNull();
        expect(view.container.querySelector("#dash-cpu")).toBeNull();
        fail = false;
        await advance(5_000); // the next 5 s tick retries …
        await act(async () => {
            release?.();
        });
        await settle(); // … and the page shows real numbers with no leftover signal
        expect(view.container.querySelector("section.dim")).toBeNull();
        expect((view.container.querySelector("#dash-cpu b")?.textContent ?? "").trim()).toBe("12.5%");
        expect(view.container.querySelector("#dash-stale")).toBeNull();
    });
});

// Plan #81 task 06, mesh half: a failed GET /api/server/mesh after a good one keeps the last-known overlay URL — it
// may well still work — but marks the card stale with the reason, on the same reason prop path MeshStatusView takes.
describe("Mesh access card stale signal", () => {
    const meshUp = { state: "up", overlayIp: "100.64.0.1", port: 8787 };
    beforeEach(() => {
        vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    });
    afterEach(() => {
        vi.useRealTimers();
    });
    const advance = async (ms: number): Promise<void> => {
        await act(async () => {
            vi.advanceTimersByTime(ms);
        });
        await settle();
    };

    it("a failing mesh poll after a good one keeps the URL and says stale with the reason; a later success clears it", async () => {
        let fail = false;
        const { fetchMock, view } = await renderAuthed({ "/api/server/mesh": meshUp });
        const real = fetchMock.getMockImplementation()!;
        fetchMock.mockImplementation(async (path: string | URL, init?: RequestInit) => {
            if (fail && String(path).startsWith("/api/server/mesh")) throw new Error("mesh poll boom");
            return real(path, init);
        });
        // Plan #84 task 07 flipped its home: the card renders on the landing Dashboard tab right after sign-in.
        const mesh = view.container.querySelector("#mesh-access")!;
        expect(mesh).not.toBeNull();
        expect(mesh.querySelector(".mesh-url-row")?.textContent).toContain("http://100.64.0.1:8787");
        // AC3 (trimmed by #189): the card states the address once and keeps the admin reminder line.
        expect(mesh.textContent?.match(/100\.64\.0\.1/g)?.length).toBe(1);
        expect(mesh.textContent).toContain("sign in with the same token as loopback");
        expect(mesh.textContent).not.toContain("internet exit"); // the exit-role sentence is gone with the role
        expect(mesh.querySelector("#mesh-stale")).toBeNull();
        fail = true;
        await advance(30_000); // the card's own 30 s cadence
        expect(mesh.querySelector("#mesh-stale")?.textContent).toBe("stale — mesh poll boom");
        expect(mesh.querySelector(".mesh-url-row")?.textContent).toContain("http://100.64.0.1:8787"); // last-known URL kept
        fail = false;
        await advance(30_000); // … and a later good poll clears the marker
        expect(mesh.querySelector("#mesh-stale")).toBeNull();
        expect(mesh.querySelector(".mesh-url-row")?.textContent).toContain("http://100.64.0.1:8787");
    });

    it("renders the mesh card and the traffic table together on the merged Overview page (plan #120)", async () => {
        const { view } = await renderAuthed({ "/api/server/mesh": meshUp });
        await settle();
        expect(view.container.querySelector("#mesh-access")).not.toBeNull(); // the mesh card is on Overview…
        expect(view.container.querySelector("#traffic")).not.toBeNull(); // …and plan #120 re-merged the traffic table onto the same page
    });
});

// Plan #84 task 07 retired #82 item 2's start CTA: the traffic section moved onto the Devices tab, whose
// ClientsTable empty state already offers "+ add device" at zero devices — so the traffic line degrades to the
// plain sentence for every device count, CTA nowhere. (The add-device button itself is pinned by
// clients-table.test.tsx's zero-device test; the old ≥1-device case needs none: both counts render one branch.)
describe("Traffic empty state on Devices (plan #84 task 07)", () => {
    it("boots at zero devices: the traffic line is the plain sentence, no start CTA — ClientsTable holds the only add-device empty state", async () => {
        const { view } = await renderAuthedDevices({ "/api/clients": { clients: [] }, "/api/dashboard": DASHBOARD_EMPTY });
        const root = view.container;
        const empty = root.querySelector("#traffic-empty");
        expect(empty).not.toBeNull();
        expect(empty?.classList.contains("hidden")).toBe(false); // the fresh server has no traffic rows, so it is visible
        expect(empty?.textContent).toBe("no traffic has been relayed for these months yet.");
        expect(empty?.querySelector("button")).toBeNull(); // the "+ add your first device" start CTA is gone
        expect(root.querySelector("#clients-empty")).not.toBeNull(); // … and this tab's own table carries the add-device empty state
        expect(root.querySelector("#mesh-access")).not.toBeNull(); // …and the mesh card shares this page now too — plan #120 merged the Dashboard's mesh card and the Devices traffic table onto Overview
    });
});

// Plan #83 items 1 + 8: the mesh-summary strip above the host section answers the landing-page questions — devices
// online/total from the store's clients (revoked excluded from the total, ClientsTable's filter), the exit-node state
// driven by the GET /api/server/mesh fixture (up / joining / disabled + reason), and the human uptime from the
// auth-status fixture — whose version rides the kit AppHeader's #ver. The SSE-down indicator says what is true:
// live data paused, retrying (polling keeps working meanwhile).
describe("Dashboard mesh tiles, header version, indicator copy", () => {
    const AUTH_OK = { totpRequired: false, version: "1.2.3-dev", uptimeSeconds: 262_800 }; // 3 d 1 h 0 m
    const authStatusRow = (fetchMock: { mock: { calls: unknown[][] } }): boolean =>
        fetchMock.mock.calls.some((c) => String(c[0]) === "/api/auth/status"); // the App boot probe really asked

    it("devices tile counts online/total from the store's clients, revoked excluded from the total", async () => {
        const clients: ClientRow[] = [
            { clientId: "c1", name: "laptop", online: true },
            { clientId: "c2", name: "phone", online: false },
            { clientId: "c3", name: "old-vpn", online: true, revoked: true }, // revoked — out of both counts
        ];
        const { view } = await renderAuthed({ "/api/clients": { clients }, "/api/dashboard": DASHBOARD_EMPTY });
        expect(view.container.querySelector("#dash-devices .ui-summary-value")?.textContent).toBe("1 online / 2 total");
    });

    it("mesh tile, uptime figure and header #ver come from the mesh + auth-status fixtures", async () => {
        const { fetchMock, view } = await renderAuthed({
            "/api/server/mesh": { state: "up", overlayIp: "100.64.0.1", port: 8787 },
            "/api/auth/status": AUTH_OK,
            "/api/dashboard": DASHBOARD_EMPTY,
        });
        const root = view.container;
        await settle(); // the mesh/auth answers land after the first render — wait for the strip before asserting it
        expect(authStatusRow(fetchMock)).toBe(true); // the version/uptime source is the gate-exempt probe task 01 extended
        const tile = root.querySelector("#dash-mesh")!;
        expect(tile.querySelector(".ui-summary-value")?.textContent).toBe("up");
        // Plan #84 task 07 (AC3): the tile keeps the state word and drops the overlay-IP detail — the mesh card on
        // this same page states the address once, in its admin URL (asserted by the mesh card's own test).
        expect(tile.textContent).not.toContain("100.64.0.1");
        expect(root.querySelector("#mesh-access")?.textContent).toContain("100.64.0.1");
        expect(root.querySelector("#dash-uptime .ui-summary-value")?.textContent).toBe("3 d 1 h"); // 262 800 s rendered human
        expect(root.querySelector("#ver")?.textContent).toBe("1.2.3-dev"); // kit AppHeader #ver ← the fixture's version
    });

    it("starting reads joining; disabled names the reason; a pre-#83 probe shows … and no version line", async () => {
        let { view } = await renderAuthed({ "/api/server/mesh": { state: "starting" }, "/api/dashboard": DASHBOARD_EMPTY });
        expect(view.container.querySelector("#dash-mesh .ui-summary-value")?.textContent).toBe("joining");
        cleanup();
        ({ view } = await renderAuthed({ "/api/server/mesh": { state: "disabled", reason: "mesh identity is off" }, "/api/dashboard": DASHBOARD_EMPTY }));
        const exit = view.container.querySelector("#dash-mesh")!;
        expect(exit.querySelector(".ui-summary-value")?.textContent).toBe("disabled");
        expect(exit.textContent).toContain("mesh identity is off");
        cleanup();
        ({ view } = await renderAuthed({ "/api/dashboard": DASHBOARD_EMPTY })); // the default fixture answers { totpRequired: false } — pre-#83
        expect(view.container.querySelector("#dash-uptime .ui-summary-value")?.textContent).toBe("…");
        expect(view.container.querySelector("#ver")).toBeNull(); // no version on the wire → no #ver line (AppHeader contract)
    });

    it("SSE down: the indicator reads 'live data paused — retrying' on the warn connecting kind", async () => {
        const { view } = await renderAuthed({ "/api/dashboard": DASHBOARD_EMPTY });
        const conn = () => view.container.querySelector<HTMLElement>("#conn");
        const es = FakeEventSource.last!; // the EventSource the store's connectSse opened during the bootstrap
        await act(async () => {
            es.onopen?.();
        });
        await settle();
        expect(conn()?.textContent).toBe("live"); // the stream is up — and only now is there an indicator at all (plan #66 P6)
        expect(conn()?.classList.contains("connected")).toBe(true);
        await act(async () => {
            es.onerror?.(); // the stream dropped; the dashboard's 5 s polling keeps running
        });
        expect(conn()?.textContent).toBe("live data paused — retrying");
        expect(conn()?.classList.contains("connecting")).toBe(true); // kind kept — the warn disc, not an error red
    });
});
