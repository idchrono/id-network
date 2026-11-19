// The Maintenance temporary-files card (spec #237 S4): one row per debris class with the totals from GET /api/temp;
// Clean confirms FIRST (it deletes files), POSTs /api/temp/clean, toasts the freed size and reloads into the empty
// state; a failed read never blanks the card — a retry prompt stands where the answer is not. Data rides fakeServer's
// seeded /api/temp row; its POST /api/temp/clean zeroes the row live, so the reload-after-clean path is real.
import { cleanup, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { TempReport } from "../types";
import { renderAuthed, settle } from "./fakeServer";

afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
});

const DEBRIS: TempReport = {
    totalBytes: 201_351_168,
    totalCount: 4,
    items: [
        { id: "release-staging", label: "abandoned release uploads", root: "/srv/idnet/downloads", bytes: 188_743_680, count: 1 },
        { id: "backup-part", label: "crashed backup writes", root: "/srv/idnet/backups", bytes: 12_582_912, count: 1 },
        { id: "data-tmp", label: "abandoned data writes", root: "/srv/idnet", bytes: 24_576, count: 2 },
    ],
};
const EMPTY: TempReport = { totalBytes: 0, totalCount: 0, items: [] };

async function openMaintenance(): Promise<void> {
    const btn = [...document.querySelectorAll<HTMLButtonElement>(".tab-bar .tab")].find((b) => b.textContent === "Maintenance");
    if (!btn) throw new Error("the Maintenance tab is missing from the tab bar");
    fireEvent.click(btn);
    await settle(); // the card's mount-time GET lands before assertions run
}

const panel = (): HTMLElement | null => document.querySelector<HTMLElement>("#temp-panel");

describe("Maintenance temporary-files card (spec #237 S4)", () => {
    it("renders one row per debris class with the totals", async () => {
        await renderAuthed({ "/api/temp": DEBRIS });
        await openMaintenance();
        const p = panel();
        expect(p).not.toBeNull();
        expect(p!.textContent).toContain("abandoned release uploads");
        expect(p!.textContent).toContain("/srv/idnet/downloads");
        expect(p!.textContent).toContain("180 MB"); // the staging row's own size
        expect(p!.textContent).toContain("192 MB"); // the "To reclaim" total tile
    });

    it("the clean gate confirms first, then toasts the freed size and reloads into the empty state", async () => {
        await renderAuthed({ "/api/temp": DEBRIS });
        await openMaintenance();
        fireEvent.click(document.querySelector<HTMLButtonElement>("#temp-clean")!);
        await waitFor(() => expect(document.querySelector("#confirm-ok")).not.toBeNull());
        expect(document.body.textContent).toContain("abandoned debris"); // the confirm names what it deletes
        fireEvent.click(document.querySelector("#confirm-ok")!);
        await waitFor(() => expect(document.querySelector("#toasts")?.textContent).toContain("freed"));
        await settle(); // the post-clean GET lands — the fake zeroes its row, so the card reloads into the empty state
        expect(panel()).not.toBeNull(); // the card stands…
        expect(document.querySelector("#temp-empty")).not.toBeNull(); // …with the empty state, never a blank tab
        expect(document.querySelector<HTMLButtonElement>("#temp-clean")!.disabled).toBe(true);
    });

    it("an empty inventory renders the empty state with the clean button disabled", async () => {
        await renderAuthed({ "/api/temp": EMPTY });
        await openMaintenance();
        expect(panel()).not.toBeNull();
        expect(document.querySelector("#temp-empty")).not.toBeNull();
        expect(document.querySelector<HTMLButtonElement>("#temp-clean")!.disabled).toBe(true);
    });

    it("a failed read leaves no blank card: a retry prompt stands before any answer", async () => {
        await renderAuthed({ "/api/temp": 503 }); // the fake answers the numeric row with that status — the not-wired shape
        await openMaintenance();
        expect(panel()).toBeNull(); // nothing was ever read — no panel to stale
        const note = document.querySelector("#temp-load-failed");
        expect(note?.textContent).toContain("could not be read");
        expect(note?.querySelector("#temp-retry")).not.toBeNull();
    });
});
