// Single-title on the merged pages (plan #120 AC): the container owns the one page `<h2>`; each folded-in page keeps its
// former title demoted to `<h3>`, so a page never opens with several page-level headings stacked. (Inset sub-panel heads —
// the kit SectionHead's h2 — are pre-existing detail heads inside a page and are out of scope.)
import { cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle } from "./fakeServer";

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

const h2Texts = (root: HTMLElement): (string | null)[] => [...root.querySelectorAll("h2")].map((h) => h.textContent);
const hasH3 = (root: HTMLElement, text: string): boolean => [...root.querySelectorAll("h3")].some((h) => h.textContent === text);

describe("single-title on merged pages (plan #120)", () => {
    it("Access: the page title is the first <h2>; security and proxy are <h3> section titles", async () => {
        const { view } = await renderAuthed();
        await openTab("Access");
        const root = view.container;
        expect(root.querySelector("h2")?.textContent).toBe("access"); // one page title, first
        expect(hasH3(root, "two-factor authentication")).toBe(true);
        expect(hasH3(root, "proxies")).toBe(true);
        expect(h2Texts(root)).not.toContain("two-factor authentication"); // section titles are not page-level
        expect(h2Texts(root)).not.toContain("proxies");
    });

    it("Maintenance: the page title is the first <h2>; downloads and backups are <h3> section titles", async () => {
        const { view } = await renderAuthed();
        await openTab("Maintenance");
        const root = view.container;
        expect(root.querySelector("h2")?.textContent).toBe("maintenance");
        expect(hasH3(root, "downloads")).toBe(true);
        expect(hasH3(root, "backups")).toBe(true);
        expect(h2Texts(root)).not.toContain("downloads");
        expect(h2Texts(root)).not.toContain("backups");
    });

    it("Overview: the page title is the first <h2>", async () => {
        const { view } = await renderAuthed();
        expect(view.container.querySelector("h2")?.textContent).toBe("overview");
    });
});
