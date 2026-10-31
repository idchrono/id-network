// The Dashboard tab (plan sqlite-storage-and-server-dashboard task 10): it is the landing tab (its content renders
// right after sign-in, no click), host gauges + inline-SVG sparklines come from the response's host block, a missing
// host block says "no samples yet" instead of faking zeros, the per-device table shows current vs previous month with
// the exit-relayed subset as a muted sub-line only when non-zero, and the footnote states what the numbers exclude.
import { cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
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
        loadAvg: [0.12, 0.08, 0.03],
        history: [
            { tsUtc: "2026-01-15T11:55:00.000Z", cpuPct: 8, ramUsedBytes: 1_900_000_000 },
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

    it("polls /api/dashboard on the shared 30 s cadence while mounted", async () => {
        // Capture the page's interval instead of arming it (renderAuthed runs on real timers): one tick = one poll GET.
        const ticks: Array<() => void> = [];
        vi.stubGlobal("setInterval", ((fn: () => void, ms?: number) => {
            if (ms === 30_000) ticks.push(fn); // MeshAccessCard/ClientsTable cadence — DashboardPage registers exactly one
            return 999999 as unknown as ReturnType<typeof setInterval>; // inert handle; clearInterval ignores it
        }) as typeof setInterval);
        const { fetchMock } = await renderAuthed({ "/api/dashboard": full });
        expect(ticks.length).toBe(1);
        const calls = () => fetchMock.mock.calls.filter((c) => String(c[0]) === "/api/dashboard").length;
        const before = calls();
        ticks[0](); // simulate one 30 s tick → a fresh GET /api/dashboard goes out
        await settle();
        expect(calls()).toBe(before + 1);
    });
});
