// The merged-tab composition (plan #120): each task-oriented page shows the pieces it folded in, in the decided order,
// and the Maintenance page keeps the SSE freshness contract that the old per-tab guards used to hold.
//   · Overview = host vitals + mesh card + device table + device traffic on ONE page (the #84 split re-merged)
//   · Access   = two-factor (Security) alone (the before-you-expose step; the proxies left in #291)
//   · Maintenance = server updates ABOVE backups (spec #461), and the `backup` / `server-update` SSE frames refetch while it is open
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

    it("Access renders the two-factor section", async () => {
        const { view } = await renderAuthed();
        await openTab("Access");
        const root = view.container;
        const sec = root.querySelector("#security-status");
        expect(sec).not.toBeNull(); // 2FA — the step to take before exposing the admin
    });

    it("Maintenance renders server updates above backups and refetches on the backup / server-update SSE frames", async () => {
        const { fetchMock, view } = await renderAuthed();
        await openTab("Maintenance");
        const root = view.container;
        const heading = (t: string): Element | null =>
            [...root.querySelectorAll("h2, h3")].find((el) => el.textContent === t) ?? null;
        const su = heading("Server updates"); // ServerUpdatePanel title
        const bk = heading("backups"); // BackupsPage title
        expect(su).not.toBeNull();
        expect(bk).not.toBeNull();
        expect(heading("downloads")).toBeNull(); // spec #461: no Downloads card
        expect(precedes(su!, bk!)).toBe(true); // server updates above backups

        await settle();
        const beforeBackups = gets(fetchMock, "/api/backups");
        FakeEventSource.last!.fire("backup", { status: "completed", fileName: "idnet-backup-2026-01-16.tar.gz" });
        await settle();
        expect(gets(fetchMock, "/api/backups")).toBeGreaterThan(beforeBackups); // the backup frame refetches while Maintenance is open

        const beforeServerUpdate = gets(fetchMock, "/api/server/update");
        FakeEventSource.last!.fire("server-update", { state: "update-available" });
        await settle();
        expect(gets(fetchMock, "/api/server/update")).toBeGreaterThan(beforeServerUpdate); // the server-update frame refetches the card
    });
});
