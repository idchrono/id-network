// The Dashboard tab (plan sqlite-storage-and-server-dashboard task 10): it is the landing tab (its content renders
// right after sign-in, no click), host gauges + inline-SVG sparklines come from the response's host block, a missing
// host block says "no samples yet" instead of faking zeros, the per-device table shows current vs previous month with
// the exit-relayed subset as a muted sub-line only when non-zero, and the footnote states what the numbers exclude.
// Plan #6 task 05: a 1h/4h/12h selector over the store's history cache, and a 5 s poll that only runs while the tab is
// mounted and the document visible — the first load per range is full, every later request a since= delta.
// Plan #6 task 06: sparklines sit on a time axis over [generatedAtUtc − selected range, generatedAtUtc], break into
// separate polylines across gaps of more than 2 buckets, and the CPU label's peak comes from cpuMaxPct.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { DashboardResponse } from "../types";
import { DASHBOARD_EMPTY, renderAuthed, settle } from "./fakeServer";

afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
});

const full: DashboardResponse = {
    generatedAtUtc: "2026-01-15T12:00:00.000Z",
    host: {
        cpuPct: 12.5, ramUsedBytes: 2_000_000_000, ramTotalBytes: 8_000_000_000,
        diskFreeBytes: 40 * 1024 ** 3, diskTotalBytes: 100 * 1024 ** 3, diskPath: "/var/lib/idnet",
        loadAvg: [0.12, 0.08, 0.03], rangeHours: 1, bucketSeconds: 60,
        history: [
            { tsUtc: "2026-01-15T11:59:00.000Z", cpuPct: 8, ramUsedBytes: 1_900_000_000 },
            { tsUtc: "2026-01-15T12:00:00.000Z", cpuPct: 12.5, ramUsedBytes: 2_000_000_000 },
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

describe("Dashboard tab", () => {
    it("is the landing tab: host cards + sparklines render right after sign-in", async () => {
        const { view } = await renderAuthed({ "/api/dashboard": full });
        const root = view.container;
        expect(root.querySelector(".tab-bar .tab.active")?.textContent).toBe("Dashboard"); // default active tab
        expect((root.querySelector("#dash-cpu .dash-val")?.textContent ?? "").trim()).toBe("12.5%");
        expect(root.querySelector("#dash-ram .dash-val")?.textContent).toContain("1.86 GB / 7.45 GB"); // formatBytes: GB at two decimals
        expect(root.querySelector("#dash-disk .dash-val")?.textContent).toContain("40.00 GB");
        expect(root.querySelector("#dash-disk p")?.textContent).toContain("/var/lib/idnet");
        expect(root.querySelector("#dash-load .dash-val")?.textContent).toContain("0.12 · 0.08 · 0.03");
        const sparks = root.querySelectorAll(".sparkline polyline"); // cpu + ram history series as inline SVG
        expect(sparks.length).toBe(2);
        expect(sparks[0].getAttribute("points")).toContain(",");
    });

    it("omitted host block says no samples yet — no faked zeros", async () => {
        const { view } = await renderAuthed({ "/api/dashboard": DASHBOARD_EMPTY });
        const root = view.container;
        expect(root.textContent).toContain("no samples yet");
        expect(root.querySelector("#dash-cpu")).toBeNull();
        expect(root.querySelector("#traffic-empty")).not.toBeNull(); // and the empty traffic table gets its hint line
    });

    it("per-device rows show both months with the exit subset only where non-zero, plus the footnote", async () => {
        const { view } = await renderAuthed({ "/api/dashboard": full });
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
        expect(root.textContent).toContain("only traffic relayed through this server is counted — direct peer-to-peer transfers are not visible here.");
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

    it("leaving the Dashboard tab and coming back resumes with a delta, not a full request", async () => {
        const { fetchMock } = await renderAuthed({ "/api/dashboard": full });
        expect(dashUrls(fetchMock).filter(isFull).length).toBe(1);
        await clickText(".tab-bar .tab", "Devices");
        const away = dashUrls(fetchMock).length;
        await advance(10_000);
        expect(dashUrls(fetchMock).length).toBe(away); // unmounted → no polling
        await clickText(".tab-bar .tab", "Dashboard");
        const urls = dashUrls(fetchMock);
        expect(urls.length).toBe(away + 1);
        expect(query(urls[urls.length - 1]).get("since")).toBe(LAST_TS);
        expect(urls.filter(isFull).length).toBe(1); // still only the very first load was full
        expect((document.querySelector("#dash-cpu .dash-val")?.textContent ?? "").trim()).toBe("12.5%"); // cached data rendered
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
