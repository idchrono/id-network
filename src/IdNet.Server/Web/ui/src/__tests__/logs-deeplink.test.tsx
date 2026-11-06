// Deep-link boot for shared "#/logs?…" links (plan #82 item 8): initStore starts on the Logs tab when the address bar
// carries that route, so the console mounts at boot and restores the shared filters from its mount-time hash snapshot;
// every other URL still lands on the dashboard (the existing default — also pinned by dashboard-page/page-menu tests).
// Real boot through the App entry point with the hash set AFTER stubServer (it resets the hash), exactly like pasting
// a shared link into a fresh tab: the observable outcome is which tab is active and which page the app renders.
import { cleanup, render } from "@testing-library/react";
import { createElement } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import App from "../App";
import { AdminProvider } from "../store";
import { LOG_SEED_KEY, settle, stubServer } from "./fakeServer";

afterEach(() => {
    cleanup();
    localStorage.clear();
    window.history.replaceState(null, "", "/");
    vi.unstubAllGlobals();
});

/** Signs in against the fake server, puts `hash` in the address bar, mounts <AdminProvider><App/></AdminProvider>. */
async function bootAt(hash: string, overrides: Record<string, unknown> = {}) {
    const fetchMock = stubServer(overrides);
    window.history.replaceState(null, "", hash); // after stubServer — it resets the hash on every call
    const view = render(createElement(AdminProvider, null, createElement(App)));
    await settle(); // the bootstrap effect's GET /api/clients + the mounted page's first GETs land
    return { fetchMock, view };
}

const T = (sec: number): string => new Date(Date.UTC(2026, 9, 19, 12, 0, sec)).toISOString();

// A committed "q=whatever" search: one seed row matches, one does not. The fake server answers /api/logs?<filters>
// by filtering THIS seed from the actual request, so a rendered row proves the shared filter rode the request.
const SEED = [
    { tsUtc: T(10), level: "info" as const, message: "boot sequence complete" },
    { tsUtc: T(20), level: "warn" as const, message: "whatever the peer retried" },
];

// Rows whose combined text contains text — the q match renders split across <mark>+text, so match on textContent.
const rowsWith = (container: HTMLElement, text: string): Element[] =>
    Array.from(container.querySelectorAll(".log-console-row")).filter((el) => el.textContent?.includes(text));

describe("logs deep link (plan #82 item 8)", () => {
    it("boots at #/logs?q=… on the Logs tab, not the dashboard", async () => {
        const { view } = await bootAt("#/logs?q=whatever", { [LOG_SEED_KEY]: SEED });
        const root = view.container;

        expect(root.querySelector(".tab-bar .tab.active")?.textContent).toBe("Logs");
        expect(root.querySelector('input[aria-label="contains"]')).not.toBeNull(); // the log console is on screen
        expect(root.querySelector("#dash-cpu")).toBeNull(); // the dashboard never mounted
    });

    it("the console boots with the shared q committed — the request carries it and only matching rows render", async () => {
        const { fetchMock, view } = await bootAt("#/logs?q=whatever", { [LOG_SEED_KEY]: SEED });
        const root = view.container;

        const q = root.querySelector('input[aria-label="contains"]') as HTMLInputElement;
        expect(q.value).toBe("whatever"); // the console's committed state restored from the deep link

        const logsGets = fetchMock.mock.calls.map(([u]) => String(u)).filter((u) => u.startsWith("/api/logs?"));
        expect(logsGets.some((u) => new URLSearchParams(u.slice("/api/logs?".length)).get("q") === "whatever")).toBe(true);
        await settle();
        expect(rowsWith(root, "whatever the peer retried")).toHaveLength(1); // the shared filter is applied…
        expect(rowsWith(root, "boot sequence complete")).toHaveLength(0); // …rows outside it never render
    });

    it("boots at a bare / on the dashboard — the existing default is untouched", async () => {
        const { fetchMock, view } = await bootAt("#/", { [LOG_SEED_KEY]: SEED });
        const root = view.container;

        expect(root.querySelector(".tab-bar .tab.active")?.textContent).toBe("Dashboard");
        expect(root.querySelector('input[aria-label="contains"]')).toBeNull(); // Logs did not mount
        expect(fetchMock.mock.calls.some(([u]) => String(u).startsWith("/api/dashboard"))).toBe(true); // the dashboard page mounted and polled
    });
});
