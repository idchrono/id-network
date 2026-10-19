// Shared jsdom fakes for admin-SPA tests (mirrors the client ui's __tests__/fakeServer.ts): a fetch that answers /api/* from a
// canned table, plus an EventSource stub — with a stored token App boots straight into loadClients + connectSse. Exact keys win;
// any `/api/logs…` URL without one falls back to the `"/api/logs"` entry so query-string tests can seed rows once and assert URLs separately.
import { fireEvent, render } from "@testing-library/react";
import { createElement } from "react";
import { vi, expect } from "vitest";
import App from "../App";
import { AdminProvider, TOKEN_KEY } from "../store";

// index.tsx mounts <AdminProvider><App/></AdminProvider>; tests render the same tree.
const Root = () => createElement(AdminProvider, null, createElement(App));

export class FakeEventSource {
    static last: FakeEventSource | null = null;
    onopen: (() => void) | null = null;
    onerror: (() => void) | null = null; // assigned by the store, never fired here unless a test does it
    // Captured so a test can fire SSE frames; addEventListener-only registration means nothing fires unless asked.
    private readonly listeners = new Map<string, ((ev: MessageEvent) => void)[]>();
    constructor(public url: string) {
        FakeEventSource.last = this;
    }
    addEventListener(type: string, fn: (ev: MessageEvent) => void): void {
        const list = this.listeners.get(type);
        if (list) list.push(fn);
        else this.listeners.set(type, [fn]);
    }
    close(): void {}
    /** Delivers one frame for `type` with `payload` JSON-encoded, exactly like the server's SSE writes. */
    fire(type: string, payload: unknown): void {
        const data = JSON.stringify(payload);
        for (const fn of this.listeners.get(type) ?? []) fn({ data } as MessageEvent);
    }
}

/** Signs the SPA in with a stored token against `overrides` on top of { "/api/clients": [] }; returns the fetch mock (calls = [path, init]). */
export function stubServer(overrides: Record<string, unknown> = {}) {
    localStorage.clear();
    localStorage.setItem(TOKEN_KEY, "t"); // a stored token signs in on load — same path as a returning admin
    const table: Record<string, unknown> = { "/api/clients": { clients: [] }, ...overrides };
    const fetchMock = vi.fn(async (path: string | URL, _init?: RequestInit) => {
        void _init; // recorded by the mock for header/request assertions
        const p = String(path);
        let body = table[p];
        if (body === undefined && p.startsWith("/api/logs")) body = table["/api/logs"] ?? { entries: [], truncated: false };
        return { status: 200, ok: true, statusText: "OK", json: async () => body ?? {} };
    });
    vi.stubGlobal("EventSource", FakeEventSource);
    vi.stubGlobal("fetch", fetchMock);
    return fetchMock;
}

export const settle = (): Promise<void> => new Promise((r) => setTimeout(r, 20));

/** Renders App signed-in and waits for the gate to flip away (no jest-dom here — plain className check like the vanilla classList). */
export async function renderAuthed(overrides: Record<string, unknown> = {}) {
    const fetchMock = stubServer(overrides);
    const view = render(createElement(Root));
    await settle(); // bootstrap effect → loadClients GET lands and #app loses .hidden synchronously after it
    expect(view.container.querySelector("#app")?.className ?? "hidden").not.toContain("hidden");
    return { fetchMock, view };
}

/** Clicks the Logs tab in the tab bar; resolves once the page's mount-time default-view GET has landed. */
export async function openLogs(): Promise<void> {
    const tabs = [...document.querySelectorAll<HTMLButtonElement>(".tab-bar .tab")];
    const btn = tabs.find((b) => b.textContent === "Logs");
    if (!btn) throw new Error("the Logs tab is missing from the tab bar");
    fireEvent.click(btn); // wrapped in act() by testing-library — LogsPage mounts on this discrete event
    await settle(); // …and its mount-time GET /api/logs (no params = default view) lands before assertions run
}
