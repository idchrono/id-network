// Shared jsdom fakes for admin-SPA tests (mirrors the client ui's __tests__/fakeServer.ts): a fetch that answers /api/* from a canned
// table, plus an EventSource stub — with a stored token App boots straight into loadClients + connectSse. Exact keys win; `/api/logs…` URLs
// fall through to a small mirror of task-03's endpoint contract computed FROM the seeded LOG_SEED_KEY entries (levels set vs legacy floor
// precedence, q/qnot/ci/re/from/to/sort/limit + offset-encoded cursor → {entries[, truncated][, nextCursor]}), and GET /api/logs/download…
// streams those matches as rendered text/plain lines via blob(). The legacy no-param "/api/logs" row keeps answering its frozen shape
// untouched, and filtered requests still echo it when no seed was given, so every pre-existing consumer keeps working unchanged.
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

/** Override key holding the WireLogEntry[] seed that paged GET /api/logs?<filters> answers are computed from ([] default). */
export const LOG_SEED_KEY = "/api/logs:paged";

interface SeedEntry {
    tsUtc?: string | null;
    level?: "info" | "warn" | "error" | null;
    message: string;
}

const stampOf = (e: SeedEntry): number => (e.tsUtc ? Date.parse(e.tsUtc) : NaN);

// Mirror of LogsEndpoints' filter semantics over the in-memory seed (task-03 contract): inclusive UTC ISO from/to, legacy floor `level`
// superseded by an explicit `levels` set when both ship, q substring or regex under ci/re, qnot exclusion under ci. Returns either an
// error marker (the established `bad '<param>' — …` 400 wording) or the chronologically-sorted rows.
function applyFilters(q: URLSearchParams, seed: SeedEntry[]): { status: number; error?: string; rows?: SeedEntry[] } {
    let rows = [...seed];
    const from = q.get("from");
    if (from) rows = rows.filter((e) => !Number.isNaN(stampOf(e)) && stampOf(e) >= Date.parse(from));
    const to = q.get("to");
    if (to) rows = rows.filter((e) => !Number.isNaN(stampOf(e)) && stampOf(e) <= Date.parse(to));

    const LEVELS = ["info", "warn", "error"];
    const levels = q.get("levels");
    if (levels) {
        // explicit set wins over the floor; a bad token is the endpoint's 400 ("expected comma-separated info|warn|error")
        const set = new Set(levels.split(",").map((s) => s.trim().toLowerCase()));
        for (const t of set) if (!LEVELS.includes(t)) return { status: 400, error: "bad 'levels' — expected comma-separated info|warn|error" };
        rows = rows.filter((e) => set.has(String(e.level ?? "info")));
    } else {
        const level = q.get("level"); // legacy FLOOR: warn matches warn AND error
        if (level) {
            const floor = LEVELS.indexOf(level.trim().toLowerCase());
            if (floor < 0) return { status: 400, error: "bad 'level' — expected info|warn|error" };
            rows = rows.filter((e) => LEVELS.indexOf(String(e.level ?? "info")) >= floor);
        }
    }

    const ci = q.get("ci") !== null && q.get("ci") !== "" && q.get("ci") !== "0"; // FlagOn semantics
    const sub = (text: string, needle: string): boolean => (ci ? text.toLowerCase().includes(needle.toLowerCase()) : text.includes(needle));
    const qText = q.get("q");
    if (qText) {
        if (q.get("re") === "1") {
            try {
                const re = new RegExp(qText, ci ? "i" : "");
                rows = rows.filter((e) => re.test(e.message));
            } catch {
                return { status: 400, error: "bad 'q' — invalid regular expression" }; // api() surfaces this text verbatim, like the endpoint does
            }
        } else {
            rows = rows.filter((e) => sub(e.message, qText));
        }
    }
    const qnot = q.get("qnot");
    if (qnot) rows = rows.filter((e) => !sub(e.message, qnot));

    rows.sort((a, b) => (Number.isNaN(stampOf(a)) ? -Infinity : stampOf(a)) - (Number.isNaN(stampOf(b)) ? -Infinity : stampOf(b)));
    return { status: 200, rows };
}

// One paged GET /api/logs?<filters> answer: sort newest|oldest (default oldest), limit clamped to [1,5000] (default 5000), cursor =
// base64 "<tag>:<offset>" honored only with sort=newest → {entries[, truncated][, nextCursor]} exactly like task-03's route.
function servePagedLogs(q: URLSearchParams, seed: SeedEntry[]): { status: number; error?: string; body?: Record<string, unknown> } {
    const filtered = applyFilters(q, seed);
    if (filtered.status !== 200) return { status: filtered.status, error: filtered.error };
    let rows = filtered.rows ?? [];

    const newest = q.get("sort") === "newest"; // bad sort values are tolerated here — the console never sends one and no test needs the 400
    if (newest) rows = [...rows].reverse();

    let offset = 0;
    const cursor = q.get("cursor");
    if (cursor && newest) {
        let decoded = "";
        try {
            decoded = atob(cursor);
        } catch {
            /* falls through to the bad-cursor marker below */
        }
        const n = Number.parseInt(decoded.split(":")[1] ?? "", 10);
        if (!Number.isFinite(n) || n < 0) return { status: 400, error: "bad 'cursor' — expected an opaque token from a previous response" };
        offset = n;
    }
    const limit = Math.min(Math.max(Number.parseInt(q.get("limit") ?? "5000", 10) || 5000, 1), 5000);
    const page = rows.slice(offset, offset + limit);
    const hasMore = rows.length > offset + page.length;
    return {
        status: 200,
        body: { entries: page, ...(hasMore && { truncated: true }), ...(hasMore && newest && { nextCursor: btoa(`n:${offset + page.length}`) }) },
    };
}

// The download route's answer: every filtered match rendered chronologically ("ts [level] message"), text/plain attachment semantics.
function renderDownload(rows: SeedEntry[]): string {
    return rows.map((e) => `${String(e.tsUtc ?? "")} ${e.level && e.level !== "info" ? `[${e.level}] ` : ""}${e.message}`).join("\n") + "\n";
}

/** Signs the SPA in with a stored token against `overrides` on top of { "/api/clients": [] }; returns the fetch mock (calls = [path, init]). */
export function stubServer(overrides: Record<string, unknown> = {}) {
    localStorage.clear(); // also drops LogConsole's persisted query — every test boots the console from defaults unless it seeds one
    localStorage.setItem(TOKEN_KEY, "t"); // a stored token signs in on load — same path as a returning admin
    history.replaceState(null, "", "/"); // no #/logs?… hash left over from a previous test — LogConsole restores from it at mount
    const table: Record<string, unknown> = { "/api/clients": { clients: [] }, ...overrides };
    const seed = (table[LOG_SEED_KEY] ?? []) as SeedEntry[];
    const fetchMock = vi.fn(async (path: string | URL, _init?: RequestInit) => {
        void _init; // recorded by the mock for header/request assertions
        const p = String(path);
        let body = table[p];
        if (body === undefined) {
            const dl = /^\/api\/logs\/download(?:\?(.*))?$/.exec(p);
            const pg = /^\/api\/logs\?(.*)$/.exec(p);
            if (dl) {
                const filtered = applyFilters(new URLSearchParams(dl[1] ?? ""), seed);
                return filtered.status === 200
                    ? { status: 200, ok: true, statusText: "OK", blob: async () => new Blob([renderDownload(filtered.rows ?? [])], { type: "text/plain" }), json: async () => ({}) }
                    : { status: filtered.status, ok: false, statusText: "Bad Request", json: async () => ({ error: filtered.error }) };
            }
            if (pg) {
                const res = servePagedLogs(new URLSearchParams(pg[1]), seed);
                if (seed.length === 0 && table["/api/logs"] !== undefined) body = table["/api/logs"]; // legacy passthrough: no seed → the canned row answers every /api/logs… URL like before
                else
                    return res.status === 200
                        ? { status: 200, ok: true, statusText: "OK", json: async () => res.body ?? {} }
                        : { status: res.status, ok: false, statusText: "Bad Request", json: async () => ({ error: res.error }) };
            }
        }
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
