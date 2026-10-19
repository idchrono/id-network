// Incident window modal on the Logs page (plan file-logging-incident-analysis, task 05): warn/error rows open a ±50-line
// window with UTC ISO ts + level columns; prev/next walks adjacent loaded incidents; copy emits `from=`/`to=` stamps that
// new Date() parses and /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$/ matches, plus all window lines; an edge-clipped
// click fetches deeper context via GET /api/logs?from=&to= (task-02 shape) — and a pure legacy seed names no block at all.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { adjacentIncident, effectiveLogLevel, incidentCopyText, incidentWindow, isoUtcMs } from "../utils";
import { renderAuthed, settle, stubServer } from "./fakeServer";

const T0 = Date.UTC(2026, 9, 19, 12, 0, 0); // fixed epoch — deterministic stamps (month is 0-based: October)
const stampAt = (i: number): string => isoUtcMs(T0 + i * 1000);

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

// Emits one SSE "log" frame per index, in a single act() — the level token is explicit like task-02's payload.
function emitLines(es: { emit: (t: string, d: unknown) => void }, count: number, incidentAt: Record<number, "warn" | "error"> = {}, withTs = true): void {
  act(() => {
    for (let i = 0; i < count; i++) es.emit("log", { line: `line ${i}`, level: incidentAt[i] ?? "info", ...(withTs ? { tsUtc: stampAt(i) } : {}) });
  });
}

async function openLogPage(overrides: Record<string, unknown> = {}) {
  const fetchMock = stubServer({ "/api/logs": { lines: "" }, ...overrides }); // empty seed — fixtures are pure SSE frames unless overridden back
  const r = await renderAuthed();
  act(() => (r.view.container.querySelector('[data-page="logs"]') as HTMLButtonElement).click());
  return { fetchMock, ...r };
}

const dialogEl = () => document.querySelector('[role="dialog"]');
const modalRows = () => [...document.querySelectorAll("#incident-lines .log-line")];
const rowMsgs = () => modalRows().map((r) => r.querySelector(".ir-msg")!.textContent);
const currentMsg = () => document.querySelector("#incident-lines .ir-current")!.textContent;

describe("incident helpers", () => {
  it("windows ±50 exactly and flags only real clipping at the edges of loaded history", () => {
    const mid = incidentWindow(65, 120); // fits fully inside: no deeper context needed
    expect(mid).toEqual({ lo: 15, hi: 115, nearStart: false, nearEnd: false });
    expect(mid.hi - mid.lo + 1).toBe(101); // exactly ±50 around the clicked row

    const head = incidentWindow(3, 8); // clipped at both ends of an 8-line buffer
    expect(head).toEqual({ lo: 0, hi: 7, nearStart: true, nearEnd: true });

    const tail = incidentWindow(119, 120); // last line: full head window, nothing after it to show
    expect(tail).toEqual({ lo: 69, hi: 119, nearStart: false, nearEnd: true });
  });

  it("prev/next land on adjacent warn/error indices; null at the rail ends", () => {
    const rail = [3, 7, 45];
    expect(adjacentIncident(rail, 7, -1)).toBe(3);
    expect(adjacentIncident(rail, 7, 1)).toBe(45);
    expect(adjacentIncident(rail, 3, -1)).toBeNull();
    expect(adjacentIncident(rail, 45, 1)).toBeNull();
    expect(adjacentIncident([], 0, 1)).toBeNull();
  });

  it("isoUtcMs is the server's canonical UTC form and round-trips through new Date", () => {
    const s = isoUtcMs(T0 + 5_432); // millisecond remainder preserved: ...T12:00:05.432Z
    expect(s).toBe("2026-10-19T12:00:05.432Z");
    const x = 1_766_000_123_456; // arbitrary epoch with a .456 tail — the exact shape task-02 fixed on the wire
    expect(new Date(isoUtcMs(x)).getTime()).toBe(x);
    expect(isoUtcMs(0)).toBe("1970-01-01T00:00:00.000Z");
  });

  it("copy blocks bound the window's known stamps and ship every line; no timestamps in view means no block", () => {
    const lines = Array.from({ length: 120 }, (_, i) => ({ text: `line ${i}`, tsUtc: stampAt(i) }));

    const mid = incidentCopyText(lines, 65); // window rows 15..115 → bounds are its first/last stamps
    expect(mid).toBe(`from=${stampAt(15)}\nto=${stampAt(115)}\n\n${Array.from({ length: 101 }, (_, k) => `line ${k + 15}`).join("\n")}`);

    const noTs = incidentCopyText(Array.from({ length: 60 }, (_, i) => ({ text: `m${i}`, tsUtc: null })), 30);
    expect(noTs).toBeNull(); // pure legacy seed cannot name a UTC window yet…

    const outsideOnly = Array.from({ length: 250 }, (_, i) => ({ text: `x${i}`, tsUtc: i === 90 || i === 210 ? stampAt(i) : null }));
    expect(incidentCopyText(outsideOnly, 150)).toBeNull(); // …and stamps OUTSIDE the ±50 window do not count (window is [100..200])

    const oneStamp = incidentCopyText([{ text: "a", tsUtc: null }, { text: "b", tsUtc: stampAt(9) }], 0);
    expect(oneStamp).toBe(`from=${stampAt(9)}\nto=${stampAt(9)}\n\n${"a"}\n${"b"}`); // from==to when one row carries the only stamp
  });

  it("explicit SSE level beats the keyword heuristic, and info suppresses a hit", () => {
    expect(effectiveLogLevel("routine heartbeat", { level: "error" })).toBe("err"); // explicit token on a benign-looking message
    expect(effectiveLogLevel("initial connect failed: x", { level: "info" })).toBe(""); // explicit info wins over the keyword guess
    expect(effectiveLogLevel("10:00:02.000 warn: slow", null)).toBe("warn"); // legacy seed line keeps today's heuristic
  });
});

describe("incident modal (Logs page)", () => {
  it("clicking a warn row opens exactly ±50 loaded lines with UTC ts + level columns; plain rows stay inert and no fetch runs mid-buffer", async () => {
    const { view, es, fetchMock } = await openLogPage();
    emitLines(es, 120, { 65: "warn" });

    fireEvent.click(view.container.querySelector("#log .log-line")!); // an info row…
    expect(dialogEl()).toBeNull(); // …never opens the modal (inert like before)

    const lines = () => [...view.container.querySelectorAll<HTMLElement>("#log .log-line")];
    expect(lines()[65].getAttribute("role")).toBe("button"); // warn rows are entry points…
    expect(lines()[0].tabIndex).toBe(-1); // …plain rows carry no tab stop

    fireEvent.click(lines()[65]); // explicit "warn" token on a keyword-free message: only the SSE level can light it up
    const dialog = dialogEl();
    expect(dialog).not.toBeNull();

    expect(modalRows()).toHaveLength(101); // exactly ±50 around the clicked line (65±50 fits in 120)
    expect(rowMsgs()[0]).toBe("line 15");
    expect(currentMsg()).toBe("line 65"); // centred and marked current…
    expect(document.querySelectorAll("#incident-lines .ir-current")).toHaveLength(1); // …exactly once

    const tss = [...dialog!.querySelectorAll(".ir-ts")];
    expect(tss.map((t) => t.textContent)).toEqual(Array.from({ length: 101 }, (_, k) => stampAt(k + 15))); // UTC ISO ts next to every row…
    expect(modalRows()[50].querySelector(".ir-lvl")!.textContent).toBe("[warn]"); // …and a level marker on the incident…
    for (const k of [49, 51]) expect(modalRows()[k].querySelector(".ir-lvl")).toBeNull(); // …only there

    const filteredCalls = fetchMock.mock.calls.filter(([u]) => String(u).includes("/api/logs?")); // mid-buffer click: ±50 is fully loaded
    expect(filteredCalls.length).toBe(0);

    fireEvent.click(document.querySelector("#incident-close")!);
    expect(dialogEl()).toBeNull();
  });

  it("Enter and Space activate a warn row; Space never scrolls the page", async () => {
    const { view, es } = await openLogPage();
    emitLines(es, 5, { 2: "error" });
    fireEvent.keyDown([...view.container.querySelectorAll<HTMLElement>("#log .log-line")][2], { key: "Enter" }); // keyboard activation…
    expect(dialogEl()).not.toBeNull();

    fireEvent.click(document.querySelector("#incident-close")!);
    const spaceEvent = fireEvent.keyDown([...view.container.querySelectorAll<HTMLElement>("#log .log-line")][2], { key: " " });
    expect(spaceEvent).toBe(false); // preventDefault — Space must not scroll the log while activating a row (profiles-table precedent)
    expect(dialogEl()).not.toBeNull();
  });

  it("prev/next land on adjacent warn/error rows within loaded history", async () => {
    const { view, es } = await openLogPage();
    emitLines(es, 120, { 3: "error", 65: "warn", 98: "error" });

    fireEvent.click([...view.container.querySelectorAll<HTMLElement>("#log .log-line")][65]);
    const prev = () => document.querySelector("#incident-prev") as HTMLButtonElement;
    const next = () => document.querySelector("#incident-next") as HTMLButtonElement;

    expect(currentMsg()).toBe("line 65"); // one hop each way, and only those exist…
    fireEvent.click(next());
    expect(currentMsg()).toBe("line 98"); // …the NEXT incident row, not a neighbour line
    fireEvent.click(prev());
    expect(currentMsg()).toBe("line 65"); // …back again — adjacent hops both directions

    fireEvent.click(prev());
    expect(currentMsg()).toBe("line 3"); // first rail stop: prev disabled at the end…
    expect(prev().disabled).toBe(true);
    let guard = 0; // …and walking forward visits ONLY incident rows until next disables
    while (!next().disabled && guard++ < 10) {
      fireEvent.click(next());
      expect(["line 3", "line 65", "line 98"]).toContain(currentMsg());
    }
    expect(guard).toBe(2); // exactly two hops: 3 → 65 → 98 — no stray landings in between…
    expect(currentMsg()).toBe("line 98"); // …the rail end disables next while prev stays enabled back into history
    expect(prev().disabled).toBe(false);

    fireEvent.click(document.querySelector("#incident-close")!); // close returns to the plain log view untouched
    expect(dialogEl()).toBeNull();
    expect(view.container.querySelectorAll("#log .log-line")).toHaveLength(120);
  });

  it("copy produces parseable UTC window strings plus every line of the window", async () => {
    const writeText = vi.fn(async (text: string) => { void text; }); // clipboard stub — copyText awaits navigator.clipboard.writeText first…
    Object.defineProperty(navigator, "clipboard", { configurable: true, value: { writeText } });

    const { view, es } = await openLogPage();
    emitLines(es, 120, { 65: "warn" });
    fireEvent.click([...view.container.querySelectorAll<HTMLElement>("#log .log-line")][65]);

    const copyBtn = document.querySelector("#incident-copy") as HTMLButtonElement; // present because the window carries timestamps…
    expect(copyBtn.disabled).toBe(false);
    fireEvent.click(copyBtn);
    await settle(); // …and toast path is async — let it land before asserting

    expect(writeText).toHaveBeenCalledTimes(1);
    const text: string = writeText.mock.calls[0][0];
    const m = /^from=(\S+)\nto=(\S+)\n\n([\s\S]*)$/.exec(text); // two labeled lines, blank line, then the full block ("optionally all lines": always on)
    expect(m).not.toBeNull();

    const strict = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$/; // the exact task-06 contract shape…
    for (const g of [m![1], m![2]]) {
      expect(g).toMatch(strict); // …on BOTH labeled lines, parseable by new Date below
      expect(Number.isNaN(new Date(g).getTime())).toBe(false);
    }

    const body = m![3].split("\n"); // all window lines ship with the stamps…
    expect(body).toHaveLength(101); // …chronologically — clicked row inside at its centred offset
    expect([body[0], body[50], body[100]]).toEqual(["line 15", "line 65", "line 115"]);

    const fromMs = new Date(m![1]).getTime(); // bounds are the window's first/last stamps (one-second-apart fixture):
    expect(fromMs).toBe(T0 + 15_000); // re-querying these exact strings returns exactly this block — that is task-06's round-trip.
    const toMs = new Date(m![2]).getTime();
    expect(toMs).toBe(T0 + 115_000);
    expect(fromMs <= T0 + 65_000 && T0 + 65_000 <= toMs).toBe(true); // the clicked line's own stamp sits inside [from, to]
  });

  it("a legacy seed-only window names no UTC block and fetches nothing", async () => {
    const fetchMock = stubServer({ "/api/logs": { lines: "10:00:00 starting up\n10:00:01 initial connect failed: x" } }); // the byte-compatible legacy shape — heuristic colouring, zero timestamps
    const r = await renderAuthed();
    act(() => (r.view.container.querySelector('[data-page="logs"]') as HTMLButtonElement).click());

    fireEvent.click(r.view.container.querySelectorAll("#log .log-line")[1]); // err via the utils.logLevel fallback — seed lines open modals too…
    expect(dialogEl()).not.toBeNull();

    expect(document.querySelector("#incident-copy")).toBeNull(); // …but a window with zero timestamps offers no copy block at all,
    expect(dialogEl()!.textContent).toContain("no UTC timestamps"); // and says why in plain words instead of emitting an invalid from/to.

    const filteredCalls = fetchMock.mock.calls.filter(([u]) => String(u).includes("/api/logs?")); // 2 seed lines clip ±50 on BOTH sides, yet with no
    expect(filteredCalls.length).toBe(0); // stamp to anchor a query there is nothing deeper the page could even ask for — so it asks nothing.

    fireEvent.click(document.querySelector("#incident-close")!);
    expect(dialogEl()).toBeNull();
  });

  it("fetches deeper context through GET /api/logs?from=&to= when an edge-clipped click has timestamps to anchor on", async () => {
    const writeText = vi.fn(async (text: string) => { void text; }); // clipboard stub for the merged-window copy check below
    Object.defineProperty(navigator, "clipboard", { configurable: true, value: { writeText } });

    const older = [ // file-backed slice strictly OLDER than T0 (the oldest loaded stamp): task-02's filtered shape…
      { tsUtc: isoUtcMs(T0 - 40_000), level: "info", message: "ctx oldest" },
      { tsUtc: isoUtcMs(T0 - 30_000), level: "warn", message: "ctx warn before the incident" },
    ]; // …chronological, and both rows fall inside the window's [from..to] once merged.

    const qBefore = "/api/logs?" + new URLSearchParams({ to: isoUtcMs(T0 - 1) }).toString(); // clicked at index 5 of a stamped buffer clips ±50 at
    const { view, es, fetchMock } = await openLogPage({ [qBefore]: { entries: older } }); // the head; oldest stamp in view is line 0's T0 → stop one tick earlier.

    emitLines(es, 120, { 5: "error" });
    fireEvent.click([...view.container.querySelectorAll<HTMLElement>("#log .log-line")][5]);
    await settle(); // the deeper-context GET lands… and only that ONE filtered call happens (the tail is not clipped at this index).

    const urls = fetchMock.mock.calls.map(([u]) => String(u)).filter((u) => u.includes("/api/logs?"));
    expect(urls).toEqual([qBefore]); // exact URL, built with the same canonical stamps as everything else… once.

    await settle(); // …and its rows render merged ahead of the loaded block:
    const msgs = rowMsgs();
    expect(msgs[0]).toBe("ctx oldest"); // chronological — fetched context first, then lines 0..56 (window re-centred on sel+2)…
    expect(msgs[1]).toBe("ctx warn before the incident");
    expect(currentMsg()).toBe("line 5"); // …the clicked line stays current despite the prepend offset…
    expect(modalRows()).toHaveLength(58); // fetched(2) + lines[0..55] — ±50 around index 7 in a now-longer view, head still clipped.

    const warnCtx = modalRows()[1].querySelector(".ir-lvl"); // the fetched warn row shows its marker as context…
    expect(warnCtx!.textContent).toBe("[warn]");
    expect(modalRows()[1].querySelector(".ir-msg")!.getAttribute("role")).toBeNull(); // …but stays display-only: prev/next never lands on it.

    fireEvent.click(document.querySelector("#incident-copy")!); // the merged window now CAN name its UTC block — anchored by the fetched stamps…
    await settle();
    const text: string = writeText.mock.calls[0][0];
    expect(text.split("\n")[0]).toBe(`from=${isoUtcMs(T0 - 40_000)}`); // …proving file-backed context feeds task-06's cross-buffer query, not just the live ring.
  });
});
