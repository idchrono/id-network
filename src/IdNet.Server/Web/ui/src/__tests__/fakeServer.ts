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
    onerror: (() => void) | null = null; // assigned by the store, never fired here — no SSE frames in these tests
    constructor(public url: string) {
        FakeEventSource.last = this;
    }
    addEventListener(): void {}
    close(): void {}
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

/** Clicks the header "logs" button; resolves once the modal's mount-time default-view GET has landed. */
export async function openLogs(): Promise<void> {
    const btn = document.querySelector<HTMLButtonElement>("#app #logs");
    if (!btn) throw new Error("the logs button is missing from the authed header");
    fireEvent.click(btn); // wrapped in act() by testing-library — modal mounts on this discrete event
    await settle(); // …and its mount-time GET /api/logs (no params = default view) lands before assertions run
}
