// Logs tab on the admin SPA, rebuilt on shared LogConsole (plan log-search-console task 08 migrating the task-06 modal tests):
// the tab-bar entry mounts the page with exactly one default-view GET (only sort=newest, no filters); rows render newest-first with
// warn/error colouring and verbatim UTC stamps, the shared management strip above it and no paste box (plan #42); submitting builds
// exact requests (all-checked levels never ships, subsets do) while typing alone fires nothing — searches stay manual. Truncated answers
// show the narrow-the-window banner, settled empties leave the console blank (plan #49 dropped the hint), endpoint errors pass their text through verbatim. New: the follow
// toggle polls newest-since every ~2 s and prepends deduped (fake timers), and download triggers an authorized blob fetch of
// /api/logs/download carrying the current filters.
import { act, cleanup, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { LogEntryRow } from "../types";
import { openLogs, renderAuthed, settle, stubServer, LOG_SEED_KEY } from "./fakeServer";

afterEach(() => {
    vi.useRealTimers(); // the follow test switches to fake timers mid-run
    vi.restoreAllMocks(); // anchor-click spy from the download test
    delete (URL as unknown as Record<string, unknown>).createObjectURL; // object-URL fakes are assigned, not spied — drop any leak
    delete (URL as unknown as Record<string, unknown>).revokeObjectURL;
    cleanup();
    vi.unstubAllGlobals();
});

// Query/default-view calls only — the task-11 management routes (/api/logs/level, /clean) ride the same prefix but are separate mounts'
// business; attachment routes keep being found explicitly where a test targets them.
const logUrls = (fetchMock: ReturnType<typeof stubServer>): string[] =>
    fetchMock.mock.calls.map(([u]) => String(u)).filter((u) => u === "/api/logs" || u.startsWith("/api/logs?"));
const paramsOf = (url: string): URLSearchParams => new URLSearchParams(url.includes("?") ? url.slice(url.indexOf("?") + 1) : "");

// Time-window preset chips are the kit ChipGroup now (plan #66 P6) — addressed by their text, the old `[data-preset]` is gone.
const chip = (root: ParentNode, name: string): HTMLElement =>
  [...root.querySelectorAll<HTMLElement>(".chips .chip")].find((b) => b.textContent === name)!;

// The console's own controls (aria-labels/classes come from LogConsole.tsx; ids belong to the shared management strip).
const qInput = () => document.querySelector('input[aria-label="contains"]')!;
const searchBtn = () => document.querySelector(".log-console-search")!;
// jsdom's Blob has neither .text() nor async iteration — read blobs the old synchronous-API way.
const blobText = (b: Blob): Promise<string> =>
    new Promise((resolve, reject) => {
        const fr = new FileReader();
        fr.onload = () => resolve(String(fr.result));
        fr.onerror = () => reject(fr.error);
        fr.readAsText(b);
    });
const rowMsgs = (): (string | null)[] => [...document.querySelectorAll(".log-console-row")].map((r) => r.querySelector(".lr-msg")?.textContent ?? null);

const entry = (secOfNoonUtc: number, level: LogEntryRow["level"], message: string): LogEntryRow => ({
    // canonical task-04 ms form with a fixed .123 tail — deterministic on any host timezone (Date.UTC + toISOString are)
    tsUtc: new Date(Date.UTC(2026, 9, 19, 12, 0) + secOfNoonUtc * 1000).toISOString().slice(0, -5) + ".123Z",
    level,
    message,
});

describe("logs page (shared LogConsole host)", () => {
    it("the Logs tab is rendered in the tab bar and clicking it mounts the console with a default-view GET — URL carrying only sort=newest", async () => {
        const { fetchMock } = await renderAuthed({ "/api/logs": { entries: [], truncated: false } });
        const tabs = [...document.querySelectorAll(".tab-bar .tab")];
        expect(tabs.some((b) => b.textContent === "Logs")).toBe(true); // logs lives in the tab bar, not the header

        await openLogs();
        expect(logUrls(fetchMock)).toEqual(["/api/logs?sort=newest"]); // exactly one mount fetch, no filter keys — just the constant page order
    });

    it("the page renders the shared management strip above the console and no paste box", async () => {
        const { fetchMock } = await renderAuthed({ "/api/logs": { entries: [], truncated: false }, "/api/logs/level": { level: "warn", source: "flag" } });
        await openLogs();

        await waitFor(() => expect(document.querySelector("#logs-level-bar")).not.toBeNull()); // GET /api/logs/level answered → the bar renders
        expect(document.querySelector("#logs-level-source")!.textContent).toBe("source: flag"); // …with its source badge
        for (const id of ["#logs-download", "#logs-archive", "#logs-clean"]) expect(document.querySelector(id)).not.toBeNull();
        // plan #155: download / .gz / clean ride the console's one toolbar row (after the search button), and the
        // level management sits outside it in its own panel below.
        const mgmt = document.querySelector("#logs-management")!;
        const toolbar = mgmt.closest("form")!;
        expect(toolbar.querySelector(".log-console-search")).not.toBeNull();
        expect(toolbar.contains(mgmt)).toBe(true);
        expect(document.querySelector(".log-console")!.contains(document.querySelector("#logs-level-management"))).toBe(false);
        expect(document.querySelector("textarea")).toBeNull(); // the incident paste box is gone
        expect(logUrls(fetchMock)).toEqual(["/api/logs?sort=newest"]); // the strip adds no page query — still exactly one mount GET
    });

    it("seeded fixture renders rows newest-first with warn/error colouring and verbatim UTC stamps", async () => {
        const rows: LogEntryRow[] = [entry(0, "info", "starting up"), entry(1, "warn", "slow handshake"), entry(2, "error", "connect failed")];
        await renderAuthed({ [LOG_SEED_KEY]: rows }); // seeded chronologically; the fake endpoint pages them like the real one

        await openLogs(); // the mount GET asks sort=newest, so the page arrives newest-first and the console shows it in wire order
        const rendered = [...document.querySelectorAll(".log-console-row")];
        expect(rendered.map((r) => r.querySelector(".lr-msg")!.textContent)).toEqual(["connect failed", "slow handshake", "starting up"]);

        expect(rendered[2].className).not.toContain("lr-"); // info rows carry no modifier…
        expect(rendered[1].className).toContain("lr-warn"); // …warn and error colour through .lr-* on the --warn/--err tokens
        expect(rendered[0].className).toContain("lr-error");

        const stamps = rendered.map((r) => r.querySelector(".lr-ts .lr-ts-full")!.textContent); // canonical UTC shown verbatim on the desktop span — re-pasteable as from=/to= (compact span is the CSS swap at phone widths, #106)
        expect(stamps).toEqual(["2026-10-19T12:00:02.123Z", "2026-10-19T12:00:01.123Z", "2026-10-19T12:00:00.123Z"]);
        expect(rendered[1].querySelector(".lr-lvl")!.textContent).toBe("[warn]"); // level marker only off info…
        expect(rendered[2].querySelectorAll(".lr-lvl")).toHaveLength(0); // …which shows bare
    });

    it("submitting builds the exact request — custom window + q ship, defaults never do; typing alone fires nothing", async () => {
        const { fetchMock } = await renderAuthed({ "/api/logs": { entries: [], truncated: false } });
        await openLogs(); // mount call is #0 ("/api/logs"); every assertion below targets submitted calls

        fireEvent.click(chip(document, "custom")!); // time chip reveals the datetime-local pair
        fireEvent.change(document.querySelector('input[aria-label="from (UTC)"]')!, { target: { value: "2026-10-19T13:35:23" } }); // non-zero seconds throughout — jsdom quirks aside, the wire form is what matters
        fireEvent.change(document.querySelector('input[aria-label="to (UTC)"]')!, { target: { value: "2026-10-19T14:12:37" } });
        fireEvent.change(qInput(), { target: { value: "handshake fail" } });

        expect(logUrls(fetchMock)).toHaveLength(1); // typing into controls fires nothing — searches happen on submit only (manual, documented)

        fireEvent.click(searchBtn());
        await settle();
        const p = paramsOf(logUrls(fetchMock)[1]);
        expect(p.get("from")).toBe("2026-10-19T13:35:23.000Z"); // naive field values stated as explicit UTC instants…
        expect(p.get("to")).toBe("2026-10-19T14:12:37.000Z");
        expect(p.get("q")).toBe("handshake fail");
        expect((document.querySelector('input[aria-label="level debug"]') as HTMLInputElement).checked).toBe(true); // debug is a facet too, checked by default
        expect(p.has("levels")).toBe(false); // all four checked is the default → never ships (like the UI-only "all" before it)
        expect(p.get("sort")).toBe("newest"); // every page request carries the constant newest-first order

        fireEvent.click(document.querySelector('input[aria-label="level info"]')!); // drop info from the facet set…
        fireEvent.click(searchBtn());
        await settle();
        expect(logUrls(fetchMock)).toHaveLength(3); // mount + two submitted searches — submits are the only fetch triggers, one GET each
        const p2 = paramsOf(logUrls(fetchMock)[2]);
        expect(p2.get("levels")).toBe("debug,warn,error"); // …and the explicit subset travels in canonical order (debug lowest)
    });

    it("truncated answers show the narrow-the-window banner with the shown count; settled non-truncated shows none", async () => {
        await renderAuthed({ "/api/logs": { entries: [entry(0, "info", "one")], truncated: true } }); // flag-only contract — M beyond the page is unknowable

        await openLogs();
        const banner = document.querySelector(".log-console-truncated");
        expect(banner).not.toBeNull(); // shown because `truncated` came back true…
        expect(banner!.textContent).toContain("showing 1"); // …naming how many rows this page did return
        expect(banner!.textContent).toContain("narrow the window"); // …and telling the admin what to do about it
    });

    it("a settled non-truncated answer shows no banner at all", async () => {
        await renderAuthed({ "/api/logs": { entries: [entry(0, "info", "one")], truncated: false } }); // cleanup() between tests keeps each run a fresh SPA…
        await openLogs();
        expect(document.querySelector(".log-console-truncated")).toBeNull(); // …so this null is about the flag alone — no banner without truncation
    });

    it("a settled empty answer renders no hint, and an endpoint error passes its text through into the console verbatim", async () => {
        const { fetchMock } = await renderAuthed({ "/api/logs": { entries: [], truncated: false } }); // first run — settled empty answer…
        await openLogs();
        // …renders no paragraph text at all — only the always-present empty error slot (the hint is gone, plan #49)
        expect([...document.querySelectorAll(".log-console p")].map((p) => p.textContent!.trim()).filter(Boolean)).toEqual([]);

        vi.stubGlobal(
            "fetch",
            vi.fn(async () => ({ status: 400, ok: false, statusText: "Bad Request", json: async () => ({ error: "bad 'from' — expected a UTC ISO timestamp like 2026-10-19T12:33:05.123Z" }) })),
        ); // api() throws with the server's {error} text on non-ok; the console renders it verbatim (401 instead bounces to the gate, as everywhere)

        fireEvent.change(qInput(), { target: { value: "x" } });
        fireEvent.click(searchBtn()); // swap landed before this search…
        await settle();
        expect(logUrls(fetchMock).length).toBe(1); // …so the mock above answered it (the old one only ever saw the mount GET)

        const err = document.querySelector(".log-console-error");
        expect(err!.textContent).toContain("bad 'from' — expected a UTC ISO timestamp like 2026-10-19T12:33:05.123Z"); // passthrough, not "HTTP 400"
    });

    it("follow toggle polls newest-since every ~2 s and prepends without dupes; toggling off stops polling", async () => {
        const e1 = entry(0, "info", "boot done");
        const e2 = entry(5, "warn", "peer slow");
        // the mount page (exact key wins) predates e2; the follow polls are answered from the seed, which already holds it
        const { fetchMock } = await renderAuthed({ "/api/logs?sort=newest": { entries: [e1], truncated: false }, [LOG_SEED_KEY]: [e1, e2] });
        await openLogs();
        expect(rowMsgs()).toEqual(["boot done"]);

        vi.useFakeTimers(); // deterministic poll cadence — LogConsole owns the interval, this test just advances it
        fireEvent.click(document.querySelector('[aria-label="follow"]')!);

        for (let tick = 0; tick < 3; tick++) await act(async () => void (await vi.advanceTimersByTimeAsync(2000)));

        const pollUrls = logUrls(fetchMock).filter((u) => u.includes("limit=")); // follow polls are the only limited page requests
        expect(pollUrls.length).toBe(3); // one request per ~2 s tick while toggled on…
        const p = paramsOf(pollUrls[0]);
        expect(p.get("from")).toBe(e1.tsUtc!); // …newest-since the newest loaded stamp (inclusive → server re-answers the anchor)…
        expect(p.has("limit")).toBe(true); // …as a small page

        expect(rowMsgs()).toEqual(["peer slow", "boot done"]); // …and the fresh row prepended exactly once across all three ticks — the echoed anchor deduped client-side

        fireEvent.click(document.querySelector('[aria-label="follow"]')!); // toggle off
        await act(async () => void (await vi.advanceTimersByTimeAsync(6000)));
        expect(logUrls(fetchMock).filter((u) => u.includes("limit="))).toHaveLength(3); // no requests after the switch flipped
    });

    it("download fetches /api/logs/download with an Authorization header and the current filters, handing the blob to an object URL", async () => {
        const rows: LogEntryRow[] = [entry(0, "info", "one"), entry(1, "warn", "two")];
        const { fetchMock } = await renderAuthed({ "/api/logs": { entries: [], truncated: false }, [LOG_SEED_KEY]: rows });
        await openLogs();

        // commit a filtered search so "current filters" are non-trivial on the download request
        fireEvent.change(qInput(), { target: { value: "two" } });
        fireEvent.click(searchBtn());
        await settle();

        let downloadName = "";
        const clickSpy = vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(function (this: HTMLAnchorElement) {
            downloadName = this.download; // capture the suggested filename instead of letting jsdom attempt navigation
        });
        // jsdom ships no URL.createObjectURL/revokeObjectURL — define them before the click so the happy path runs (afterEach deletes).
        const createObjectURL = vi.fn((_b: Blob) => "blob:server-logs");
        const revokeObjectURL = vi.fn();
        (URL as unknown as Record<string, unknown>).createObjectURL = createObjectURL;
        (URL as unknown as Record<string, unknown>).revokeObjectURL = revokeObjectURL;

        fireEvent.click(document.querySelector("#logs-download")!);
        await settle();

        const dl = fetchMock.mock.calls.find(([u]) => String(u).startsWith("/api/logs/download"));
        expect(dl).toBeDefined(); // plain <a href> can't carry auth — the route was fetched with headers…
        expect(((dl![1] as RequestInit).headers as Record<string, string>).Authorization).toBe("Bearer t");
        const p = paramsOf(String(dl![0]));
        expect(p.get("q")).toBe("two"); // …and carries exactly the committed search's filters
        expect(p.has("cursor")).toBe(false); // paging never rides on a download

        expect(createObjectURL).toHaveBeenCalledTimes(1); // blob → object URL → programmatic click → revoke
        const blob = createObjectURL.mock.calls[0][0] as Blob;
        const text = await blobText(blob); // jsdom's Blob ships no .text() — plain FileReader instead
        expect(text).toContain("two"); // the fake server rendered the filtered matches chronologically…
        expect(text).not.toContain("one"); // …and q=two excluded everything else
        expect(downloadName.startsWith("server-logs-")).toBe(true);
        expect(revokeObjectURL).toHaveBeenCalledWith("blob:server-logs");
        clickSpy.mockRestore();
    });
});
