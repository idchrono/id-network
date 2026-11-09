// The merged-tab composition (plan #120): each task-oriented page shows the pieces it folded in, in the decided order,
// and the Maintenance page keeps the SSE freshness contract that the old per-tab guards used to hold.
//   · Overview = host vitals + mesh card + device table + device traffic on ONE page (the #84 split re-merged)
//   · Access   = two-factor (Security) ABOVE the proxies (the before-you-expose step leads)
//   · Maintenance = downloads ABOVE backups, and the `backup` / `downloads` SSE frames still refetch while it is open
// Order is asserted by DOM position, using anchors that survive task 02's title demotion (id / stable h3 text, not h2-vs-h3).
import { cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { FakeEventSource, renderAuthed, settle } from "./fakeServer";

afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
});

async function openTab(label: string): Promise<void> {
    const btn = [...document.querySelectorAll<HTMLElement>(".tab-bar .tab")].find((b) => b.textContent === label);
    if (!btn) throw new Error(`the ${label} tab is missing from the tab bar`);
    fireEvent.click(btn);
    await settle();
}

// True when `before` precedes `after` in document order.
const precedes = (before: Element, after: Element): boolean =>
    (before.compareDocumentPosition(after) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0;

const gets = (fetchMock: { mock: { calls: unknown[][] } }, path: string): number =>
    fetchMock.mock.calls.filter(([p, init]) => String(p) === path && !(init as RequestInit | undefined)?.method).length;

describe("merged tabs (plan #120)", () => {
    it("Overview carries host vitals, the mesh card, the device table and the traffic table on one page", async () => {
        const { view } = await renderAuthed({
            "/api/dashboard": {
                generatedAtUtc: "2026-01-15T12:00:00.000Z",
                host: { cpuPct: 12.5, ramUsedBytes: 2_000_000_000, ramTotalBytes: 8_000_000_000, diskFreeBytes: 40_000_000_000, diskPath: "/var/lib/idnet", load1: 0.1, load5: 0.08, load15: 0.03, bucketSeconds: 60, rangeHours: 1, history: [] },
                traffic: { currentMonth: "2026-01", previousMonth: "2025-12", rows: [] },
            },
        });
        const root = view.container;
        await settle();
        expect(root.querySelector("#dash-cpu")).not.toBeNull(); // host vitals (Dashboard)
        expect(root.querySelector("#mesh-access")).not.toBeNull(); // mesh card (Dashboard)
        expect(root.querySelector("#clients")).not.toBeNull(); // device table (Devices)
        expect(root.querySelector("#traffic")).not.toBeNull(); // traffic table (Devices)
    });

    it("Access renders two-factor authentication above the proxies", async () => {
        const { view } = await renderAuthed({ "/api/proxy": { enabled: true, port: 1080, httpEnabled: false, httpPort: 3128, username: "alice", hasPassword: true, allowMode: "all", allowedDevices: [], status: { state: "listening", listeners: [{ protocol: "socks5", endpoint: "100.64.0.1:1080", activeConnections: 2 }] } } });
        await openTab("Access");
        const root = view.container;
        const sec = root.querySelector("#security-status");
        const proxy = root.querySelector("#proxy-status");
        expect(sec).not.toBeNull();
        expect(proxy).not.toBeNull();
        expect(precedes(sec!, proxy!)).toBe(true); // 2FA first — the step to take before exposing the admin
    });

    it("Maintenance renders downloads above backups and refetches on the backup / downloads SSE frames", async () => {
        const { fetchMock, view } = await renderAuthed({ "/api/downloads": { releases: [] } });
        await openTab("Maintenance");
        const root = view.container;
        const heading = (t: string): Element | null =>
            [...root.querySelectorAll("h2, h3")].find((el) => el.textContent === t) ?? null;
        const dl = heading("downloads"); // DownloadsPage title (renders in both its on/off branches)
        const bk = heading("backups"); // BackupsPage title
        expect(dl).not.toBeNull();
        expect(bk).not.toBeNull();
        expect(precedes(dl!, bk!)).toBe(true); // downloads above backups

        await settle();
        const beforeBackups = gets(fetchMock, "/api/backups");
        FakeEventSource.last!.fire("backup", { status: "completed", fileName: "idnet-backup-2026-01-16.tar.gz" });
        await settle();
        expect(gets(fetchMock, "/api/backups")).toBeGreaterThan(beforeBackups); // the backup frame refetches while Maintenance is open

        const beforeDownloads = gets(fetchMock, "/api/downloads");
        FakeEventSource.last!.fire("downloads", {});
        await settle();
        expect(gets(fetchMock, "/api/downloads")).toBeGreaterThan(beforeDownloads); // the downloads frame refetches too
    });
});
