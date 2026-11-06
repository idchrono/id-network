// The server SPA's wiring of the unified kit NavBar's compact form (plan mobile-responsive-web-ui task 05, unified in plan #60; the component
// itself is covered by the client's page-menu.test.tsx): the ☰ toggle sits in the header (portaled there via menuInto), its items are the
// NavBar's tabs, an item switches the tab, the footer's "change token" returns to the gate, and the real .tab-bar strip keeps rendering
// unchanged below the header.
import { cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle } from "./fakeServer";

afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
});

describe("NavBar's compact ☰ menu in the server App", () => {
    it("sits in the header, lists the tabs, switches the active tab and offers change token in its footer", async () => {
        const { view } = await renderAuthed({ "/api/backups": { config: { enabled: false, intervalHours: 24, keep: 7, directory: "" }, running: false, backups: [] } }); // Backups is the tab it opens
        const root = view.container;
        const t = root.querySelector("header .page-menu-toggle") as HTMLButtonElement; // found in <header> — the menu form is portaled into the portal target (plan #60)
        expect(t).not.toBeNull();
        expect(t.textContent).toContain("Dashboard"); // the toggle names the current tab — Dashboard is the landing tab now
        expect([...root.querySelectorAll(".tab-bar .tab")].map((b) => b.textContent)).toEqual(["Dashboard", "Devices", "Logs", "Proxy", "Security", "Downloads", "Backups"]); // ordered by frequency of use — plan #84 finding 6

        fireEvent.click(t);
        expect([...root.querySelectorAll("#page-menu [data-menu-page]")].map((b) => b.getAttribute("data-menu-page"))).toEqual([
            "dashboard",
            "devices",
            "logs",
            "proxy",
            "security",
            "downloads",
            "backups",
        ]);
        expect(root.querySelector("#page-menu .tab, #page-menu [data-page]")).toBeNull();

        fireEvent.click(root.querySelector('[data-menu-page="backups"]') as HTMLButtonElement);
        await settle();
        expect(root.querySelector("#page-menu")).toBeNull();
        expect(t.textContent).toContain("Backups");
        expect(root.querySelector(".tab-bar .tab.active")?.textContent).toBe("Backups"); // the real tab bar agrees

        fireEvent.click(t);
        const footer = root.querySelector("#page-menu .page-menu-footer") as HTMLElement;
        expect(footer.querySelector("#logout")).toBeNull(); // a copy, not a duplicate id
        const change = [...footer.querySelectorAll("button")];
        expect(change.map((b) => b.textContent)).toEqual(["change token"]);
        fireEvent.click(change[0]);
        await settle();
        expect(root.querySelector("#app")?.className).toContain("hidden"); // showGate(), like #logout
    });
});
