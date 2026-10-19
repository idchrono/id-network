// Logs dialog on the admin SPA (plan file-logging-incident-analysis task 06): seeded GET /api/logs rows render chronologically with
// warn/error colouring; controls build exact query strings (level "all" never ships); pasted incident blocks and lone timestamps fill
// the UTC window fields exactly as searched — a block verbatim, an isolated stamp ±30 min; truncated shows the narrow-the-window banner.
import { cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { LogEntryRow } from "../types";
import { isoToField, logsQuery, parseLogPaste } from "../utils";
import { openLogs, renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
});

const logUrls = (fetchMock: ReturnType<typeof stubServer>): string[] => fetchMock.mock.calls.map(([u]) => String(u)).filter((u) => u.startsWith("/api/logs"));
const paramsOf = (url: string): URLSearchParams => new URLSearchParams(url.includes("?") ? url.slice(url.indexOf("?") + 1) : "");

// jsdom's datetime-local getter pads the value to "…T12:33:05.00"; browsers never do — read fields at second precision, like logsQuery ships them.
const fieldVal = (sel: string): string => ((document.querySelector(sel) as HTMLInputElement).value.replace(/\.0+$/, ""));

const entry = (secOfNoonUtc: number, level: LogEntryRow["level"], message: string): LogEntryRow => ({
    // canonical task-04 ms form with a fixed .123 tail — deterministic on any host timezone (Date.UTC + toISOString are)
    tsUtc: new Date(Date.UTC(2026, 9, 19, 12, 0) + secOfNoonUtc * 1000).toISOString().slice(0, -5) + ".123Z",
    level,
    message,
});

describe("logs query-string helpers", () => {
    it("ships only what was set — empty fields and the UI-only 'all' never reach the endpoint", () => {
        expect(logsQuery("", "", "all", "")).toBe("/api/logs"); // mount default: newest ~500, no params at all
        const qs = logsQuery("2026-10-19T13:35:23", "2026-10-19T14:12:00", "warn", "handshake fail"); // datetime-local values are UTC wall-clock
        const p = paramsOf(qs);
        expect(qs.startsWith("/api/logs?")).toBe(true);
        expect(p.get("from")).toBe("2026-10-19T13:35:23Z"); // Z appended — the naive value stated as explicit UTC for the endpoint
        expect(p.get("to")).toBe("2026-10-19T14:12:00Z");
        expect(p.get("level")).toBe("warn"); // a FLOOR server-side (warn matches warn AND error) — "all" simply omits it
        expect(p.get("q")).toBe("handshake fail");
    });

    it("isoToField is the datetime-local projection of any parseable UTC instant", () => {
        expect(isoToField("2026-10-19T14:05:23.777Z")).toBe("2026-10-19T14:05:23"); // ms dropped — the field's second precision (step=1)
        expect(isoToField("garbage")).toBeNull();
    });

    it("paste contract: from/to block verbatim, lone timestamp ±30 min, anything else rejected", () => {
        const block = parseLogPaste("from=2026-10-19T14:05:23.777Z\nto=2026-10-19T14:08:41.100Z\n\nline a\nline b"); // task-05 copy format
        expect(block).toEqual({ from: "2026-10-19T14:05:23", to: "2026-10-19T14:08:41" });

        const lone = parseLogPaste("  2026-10-19T14:05:23.777Z "); // documented fallback: ±30 min around a single stamp
        expect(lone).toEqual({ from: "2026-10-19T13:35:23", to: "2026-10-19T14:35:23" });

        expect(parseLogPaste("handshake")).toBeNull(); // not a timestamp…
        expect(parseLogPaste("from=not-a-date\nto=nor-this\n\nx")).toBeNull(); // …and labeled garbage is no window either
    });
});

describe("logs modal", () => {
    it("the header button opens the dialog and its mount GET asks for the default view — URL with zero params", async () => {
        const { fetchMock } = await renderAuthed({ "/api/logs": { entries: [], truncated: false } });
        expect(document.querySelector("#app #logs")).not.toBeNull(); // logs sits in the authed header next to backups/downloads

        await openLogs();
        expect(logUrls(fetchMock)).toEqual(["/api/logs"]); // exactly one mount fetch, no query — endpoint default = newest ~500
    });

    it("seeded fixture renders rows chronologically with warn/error colouring and verbatim UTC stamps", async () => {
        const rows: LogEntryRow[] = [entry(0, "info", "starting up"), entry(1, "warn", "slow handshake"), entry(2, "error", "connect failed")];
        await renderAuthed({ "/api/logs": { entries: rows, truncated: false } });

        await openLogs(); // the mount GET answers with the seeded fixture — ascending order is the endpoint's contract (task 04)
        const rendered = [...document.querySelectorAll("#logs-list .log-row")];
        expect(rendered.map((r) => r.querySelector(".lr-msg")!.textContent)).toEqual(["starting up", "slow handshake", "connect failed"]);

        expect(rendered[0].className).toBe("log-row"); // info rows carry no modifier…
        expect(rendered[1].className).toContain("lr-warn"); // …warn and error colour through .lr-* on the --warn/--err tokens
        expect(rendered[2].className).toContain("lr-error");

        const stamps = rendered.map((r) => r.querySelector(".lr-ts")!.textContent); // canonical UTC shown verbatim — re-pasteable as from=/to=
        expect(stamps).toEqual(["2026-10-19T12:00:00.123Z", "2026-10-19T12:00:01.123Z", "2026-10-19T12:00:02.123Z"]);
        expect(rendered[1].querySelector(".lr-lvl")!.textContent).toBe("[warn]"); // level marker only off info…
        expect(rendered[0].querySelectorAll(".lr-lvl")).toHaveLength(0); // …which shows bare
    });

    it("controls build the exact query string on search — from/to/level/q, and 'all' never ships", async () => {
        const { fetchMock } = await renderAuthed({ "/api/logs": { entries: [], truncated: false } });
        await openLogs(); // mount call is #0 ("/api/logs"); every assertion below targets the click's call

        fireEvent.change(document.querySelector("#logs-from")!, { target: { value: "2026-10-19T13:35:23" } }); // non-zero seconds throughout — jsdom normalizes ":00"-seconds away, browsers keep them; the wire form must be asserted against what actually goes out
        fireEvent.change(document.querySelector("#logs-to")!, { target: { value: "2026-10-19T14:12:37" } });
        fireEvent.change(document.querySelector("#logs-level")!, { target: { value: "warn" } }); // the select's floor semantics are server-side
        fireEvent.change(document.querySelector("#logs-q")!, { target: { value: "handshake fail" } });

        const urls = logUrls(fetchMock);
        expect(urls.length).toBe(1); // typing into controls fires nothing — searches happen on click only (manual, documented)

        fireEvent.click(document.querySelector("#logs-search")!);
        await settle();
        const p = paramsOf(logUrls(fetchMock)[urls.length]);
        expect(p.get("from")).toBe("2026-10-19T13:35:23Z"); // datetime-local UTC wall-clock, stated explicitly with Z…
        expect(p.get("to")).toBe("2026-10-19T14:12:37Z");
        expect(p.get("level")).toBe("warn");
        expect(p.get("q")).toBe("handshake fail");

        fireEvent.change(document.querySelector("#logs-level")!, { target: { value: "all" } }); // back to all…
        fireEvent.click(document.querySelector("#logs-search")!);
        await settle();
        expect(logUrls(fetchMock)).toHaveLength(3); // mount + two clicked searches — clicks are the only fetch triggers, one GET each
        const p2 = paramsOf(logUrls(fetchMock)[urls.length + 1]);
        expect(p2.has("level")).toBe(false); // …and the UI-only value never reaches the endpoint (which would answer it with a 400)
    });

    it("pasting an incident copy block fills both fields and searching ships those exact values", async () => {
        const { fetchMock } = await renderAuthed({ "/api/logs": { entries: [], truncated: false } }); // the client's task-05 clipboard format verbatim…
        const pasted = "from=2026-10-19T14:05:23.777Z\nto=2026-10-19T14:08:41.100Z\n\nline a\nline b"; // …labeled lines then the window body

        await openLogs();
        fireEvent.change(document.querySelector("#logs-paste")!, { target: { value: pasted } });
        expect(fieldVal("#logs-from")).toBe("2026-10-19T14:05:23"); // ms → the field's second precision…
        expect(fieldVal("#logs-to")).toBe("2026-10-19T14:08:41"); // …both fields filled from the block

        fireEvent.click(document.querySelector("#logs-search")!);
        await settle();
        const p = paramsOf(logUrls(fetchMock)[1]);
        expect(p.get("from")).toBe("2026-10-19T14:05:23Z"); // …and searched with exactly those values (± the ms the field cannot hold)
        expect(p.get("to")).toBe("2026-10-19T14:08:41Z");
    });

    it("pasting a single timestamp falls back to ±30 minutes around it", async () => {
        const { fetchMock } = await renderAuthed({ "/api/logs": { entries: [], truncated: false } });
        await openLogs();

        fireEvent.change(document.querySelector("#logs-paste")!, { target: { value: "2026-10-19T14:05:23.777Z" } }); // one lone instant…
        expect(fieldVal("#logs-from")).toBe("2026-10-19T13:35:23"); // …→ half an hour each way, UTC
        expect(fieldVal("#logs-to")).toBe("2026-10-19T14:35:23");

        fireEvent.click(document.querySelector("#logs-search")!);
        await settle();
        const p = paramsOf(logUrls(fetchMock)[1]);
        expect(p.get("from")).toBe("2026-10-19T13:35:23Z"); // …and those are the window params that go on the wire…
        expect(p.get("to")).toBe("2026-10-19T14:35:23Z");
    });

    it("truncated answers show the narrow-the-window banner with the shown count", async () => {
        await renderAuthed({ "/api/logs": { entries: [entry(0, "info", "one")], truncated: true } }); // flag-only contract — M beyond the page is unknowable

        await openLogs();
        const banner = document.querySelector("#logs-truncated");
        expect(banner).not.toBeNull(); // shown because `truncated` came back true…
        expect(banner!.textContent).toContain("showing 1"); // …naming how many rows this page did return
        expect(banner!.textContent).toContain("narrow the window"); // …and telling the admin what to do about it
    });

    it("a settled non-truncated answer shows no banner at all", async () => {
        await renderAuthed({ "/api/logs": { entries: [entry(0, "info", "one")], truncated: false } }); // cleanup() between tests keeps each run a fresh SPA…
        await openLogs();
        expect(document.querySelector("#logs-truncated")).toBeNull(); // …so this null is about the flag alone — no banner without truncation
    });

    it("an empty result is friendly, and an endpoint error passes its text through into the card", async () => {
        const { fetchMock } = await renderAuthed({ "/api/logs": { entries: [], truncated: false } }); // first run — settled empty answer…
        await openLogs();
        expect(document.querySelector("#logs-empty")).not.toBeNull(); // …renders the friendly hint instead of a blank box

        vi.stubGlobal(
            "fetch",
            vi.fn(async () => ({ status: 400, ok: false, statusText: "Bad Request", json: async () => ({ error: "bad 'from' — expected a UTC ISO timestamp like 2026-10-19T12:33:05.123Z" }) })),
        ); // api() throws with the server's {error} text on non-ok; the card renders it verbatim (401 instead bounces to the gate, as everywhere)

        fireEvent.change(document.querySelector("#logs-q")!, { target: { value: "x" } });
        fireEvent.click(document.querySelector("#logs-search")!); // swap landed before this search…
        await settle();
        expect(logUrls(fetchMock).length).toBe(1); // …so the mock above answered it (the old one only ever saw the mount GET)

        const err = document.querySelector(".btns .error");
        expect(err!.textContent).toContain("bad 'from' — expected a UTC ISO timestamp like 2026-10-19T12:33:05.123Z"); // passthrough, not "HTTP 400"
    });

    it("close returns to the app view", async () => {
        await renderAuthed({ "/api/logs": { entries: [], truncated: false } });
        await openLogs();
        fireEvent.click(document.querySelector("#logs-close")!); // close is wired through closeModal like every other card…
        expect(document.querySelector("#modal")?.className ?? "").toContain("hidden"); // …and the backdrop hides with no node mounted
    });
});
