// Component tests for the kit LogConsole (logconsole/LogConsole — log-search-console task 06, in @idnet/ui since plan #66 P6) driven by scripted fake
// fetchPage/follow sources — mount loads exactly once with minimal params, commits sync the hash, windowing renders a fixed
// slice of a 5000-row dataset that programmatic scroll moves through deterministically, match cycling spans loaded pages, cursor paging and
// follow polling dedupe on ts|level|message, and server errors pass through verbatim. The server UI mirrors a smoke subset.
// Spec #321 item 17: a follow poll or load-older answer that lands after a newer search never touches that search's results.
import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { existsSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { afterEach, describe, expect, it, vi } from "vitest";
import { defaultQueryState, LogConsole, LOG_ROW_HEIGHT } from "@idnet/ui"; // the kit LogConsole family (plan #66 P6)
import type { PageParams, PageResult, WireLogEntry } from "@idnet/ui";

afterEach(() => {
  vi.useRealTimers(); // restore before teardown so nothing else depends on mocked clocks
  cleanup();
  localStorage.clear();
  window.history.replaceState(null, "", "/"); // hashes written by syncHash must not leak across tests
});

const T = (sec: number): string => new Date(Date.UTC(2026, 9, 19, 12, 0, sec)).toISOString(); // stable stamps for keys/dedupe
const row = (i: number, level: "info" | "warn" | "error" = "info", message?: string): WireLogEntry => ({
  tsUtc: T(i), level, message: message ?? `line-${i}`,
});
const ok = (entries: WireLogEntry[], extra: Partial<PageResult> = {}): PageResult => ({ entries, ...extra });
const rowsWith = (container: HTMLElement, text: string): Element[] => // row count whose combined text contains `text` (mark-split-safe)
  Array.from(container.querySelectorAll(".log-console-row")).filter((el) => el.textContent?.includes(text));

// Time-window preset chips are the kit ChipGroup now (plan #66 P6) — addressed by their text, the old `[data-preset]` is gone.
const chip = (root: ParentNode, name: string): HTMLElement =>
  [...root.querySelectorAll<HTMLElement>(".chips .chip")].find((b) => b.textContent === name)!;

// exclude + ci/re sit behind a collapsed "advanced" disclosure (plan #74 task 03) — a real user opens it before touching them.
const advanced = (root: ParentNode): HTMLDetailsElement => root.querySelector("details.log-console-advanced") as HTMLDetailsElement;
const openAdvanced = (root: ParentNode): void => { fireEvent.click(advanced(root).querySelector("summary") as HTMLElement); };

// jsdom has no layout: pin the strip's clientHeight and drive scrollTop explicitly, then fire a real scroll event — fully deterministic.
function scrollTo(container: HTMLElement, top: number): void {
  const el = container.querySelector(".log-console-list") as HTMLElement;
  Object.defineProperty(el, "clientHeight", { configurable: true, value: 600 });
  el.scrollTop = top;
  fireEvent.scroll(el);
}

describe("LogConsole mount + commit semantics", () => {
  it("mounts with exactly one minimal-params load and renders the page in wire order", async () => {
    const fetchPage = vi.fn(async (_p: PageParams): Promise<PageResult> => ok([row(3), row(2), row(1)])); // sort=newest answer: newest-first
    const { container } = render(<LogConsole fetchPage={fetchPage} storageKeyPrefix="lc-mount" />);
    await screen.findByText("line-3");
    expect(fetchPage).toHaveBeenCalledTimes(1);
    expect(fetchPage).toHaveBeenCalledWith({ sort: "newest" }); // default state → only the constant page order, no filter keys
    const shown = Array.from(container.querySelectorAll(".log-console-row")).map((el) => el.textContent ?? "");
    expect(shown.map((t) => /line-\d+/.exec(t)?.[0])).toEqual(["line-3", "line-2", "line-1"]); // display order == wire order, no reversal
  });

  it("row stamps: full ISO verbatim in .lr-ts-full + title, compact MM-DD HH:MM:SS in .lr-ts-compact (#106)", async () => {
    const fetchPage = vi.fn(async (_p: PageParams): Promise<PageResult> => ok([row(3)]));
    const { container } = render(<LogConsole fetchPage={fetchPage} storageKeyPrefix="lc-ts" />);
    await screen.findByText("line-3");
    const ts = container.querySelector(".log-console-row .lr-ts") as HTMLElement;
    expect(ts.getAttribute("title")).toBe(T(3)); // the tooltip carries the full ISO at every width
    expect((ts.querySelector(".lr-ts-full") as HTMLElement).textContent).toBe(T(3)); // canonical UTC verbatim — still re-pasteable as from=/to=
    expect((ts.querySelector(".lr-ts-compact") as HTMLElement).textContent).toBe("10-19 12:00:03"); // phone widths swap to this span via CSS
  });

  it("restores draft from initialHashState and still loads once on mount", async () => {
    const fetchPage = vi.fn(async (_p: PageParams): Promise<PageResult> => ok([]));
    const { container } = render(<LogConsole fetchPage={fetchPage} initialHashState="#/logs?q=boot&preset=15m&exclude=noise" storageKeyPrefix="lc-hash" />);
    expect((container.querySelector(".log-console-q") as HTMLInputElement).value).toBe("boot"); // controls reflect the hash
    const adv = advanced(container);
    expect(adv.open).toBe(false); // the restored exclude lives in the still-closed advanced disclosure (plan #74 task 03)…
    expect((adv.querySelector(".log-console-exclude") as HTMLInputElement).value).toBe("noise"); // …yet its value is restored
    await waitFor(() => expect(fetchPage).toHaveBeenCalledTimes(1));
    const p = fetchPage.mock.calls[0][0] as PageParams;
    expect(p.q).toBe("boot"); // …and the single boot load already carries it
    expect(p.qnot).toBe("noise"); // restore → committed → wire, unchanged by the disclosure
    expect(Boolean(p.from && p.to)).toBe(true); // preset resolved to a window
  });

  it("search commits draft→hash (replaceState) and refetches with built params; custom chip reveals datetime pair", async () => {
    const fetchPage = vi.fn(async (_p: PageParams): Promise<PageResult> => ok([]));
    // A stale `sort=oldest` from an old bookmarked hash is ignored — and never written back.
    const { container } = render(
      <LogConsole fetchPage={fetchPage} initialHashState="#/logs?sort=oldest" hashBase="#/logs" storageKeyPrefix="lc-commit" />);
    await waitFor(() => expect(fetchPage).toHaveBeenCalledTimes(1));
    expect(fetchPage.mock.calls[0][0]).toEqual({ sort: "newest" });

    fireEvent.click(chip(container, "custom") as HTMLElement);
    expect(container.querySelectorAll('input[type="datetime-local"]').length).toBe(2); // custom shows from/to
    fireEvent.click(chip(container, "custom") as HTMLElement); // click again → back to all-time

    // exclude + ci/re hide behind the collapsed "advanced" disclosure (plan #74 task 03) — one open, the commit rides them unchanged.
    const adv = advanced(container);
    expect(adv.open).toBe(false);
    expect(adv.querySelector(".log-console-exclude")).not.toBeNull();
    expect(adv.querySelectorAll('input[type="checkbox"]').length).toBe(2); // ci + re live inside…
    openAdvanced(container);

    fireEvent.change(screen.getByLabelText("contains"), { target: { value: "err" } });
    fireEvent.change(screen.getByLabelText("exclude"), { target: { value: "noise" } });
    fireEvent.click(screen.getByLabelText("case insensitive")); // checkboxes flip via click — React derives change from it
    fireEvent.click(screen.getByLabelText("regex"));
    fireEvent.click(screen.getByText("search"));
    await waitFor(() => expect(fetchPage).toHaveBeenCalledTimes(2));
    expect(fetchPage.mock.calls[1][0]).toEqual({ q: "err", qnot: "noise", ci: true, re: true, sort: "newest" }); // wire names, defaults omitted
    expect(window.location.hash).toBe("#/logs?q=err&exclude=noise&ci=1&re=1"); // serializeQuery's names under the host-provided base — no sort
    expect(localStorage.getItem("lc-commit:logconsole")).toBe("q=err&exclude=noise&ci=1&re=1"); // persisted search carries no sort either
  });
});

describe("LogConsole windowing", () => {
  it("renders < 200 rows of a 5000-row dataset and programmatic scroll reveals later rows", async () => {
    const rows = Array.from({ length: 5000 }, (_, i) => row(4999 - i)); // sort=newest page; displayed as-is → line-4999 at top
    const fetchPage = vi.fn(async (_p: PageParams): Promise<PageResult> => ok(rows));
    const { container } = render(<LogConsole fetchPage={fetchPage} storageKeyPrefix="lc-window" />);
    await screen.findByText("line-4999");
    const initial = container.querySelectorAll(".log-console-row");
    expect(initial.length).toBeGreaterThan(0);
    expect(initial.length).toBeLessThan(200); // AC: far fewer DOM rows than data rows
    expect(screen.queryByText("line-0")).toBeNull();

    scrollTo(container, 100 * LOG_ROW_HEIGHT); // jump deep into the list (display idx ~80..145 → lines 4919..4855)
    await waitFor(() => expect(screen.queryByText("line-4999")).toBeNull()); // old head scrolled out of the slice
    expect(screen.getByText("line-4919")).toBeTruthy(); // new window shows rows that were not in the DOM before
    expect(container.querySelectorAll(".log-console-row").length).toBeLessThan(200);

    scrollTo(container, 0);
    await waitFor(() => expect(screen.getByText("line-4999")).toBeTruthy()); // and back up again — every row reachable
  });
});

describe("LogConsole paging + matches", () => {
  it("n/m counter cycles across loaded pages via buttons and Enter/Shift+Enter; load older appends deduped cursor page", async () => {
    const fetchPage = vi.fn(async (p: PageParams): Promise<PageResult> =>
      p.cursor === "c1"
        ? ok([row(6, "info", "needle alpha"), row(2, "info", "needle older")]) // first overlaps page 1 on ts|level|message
        : ok([row(5, "info", "needle beta"), row(4, "info", "plain four"), row(6, "info", "needle alpha")], { nextCursor: "c1" }),
    );
    const { container } = render(<LogConsole fetchPage={fetchPage} storageKeyPrefix="lc-pages" />);
    await screen.findByText("plain four");

    fireEvent.change(screen.getByLabelText("contains"), { target: { value: "needle" } });
    fireEvent.click(screen.getByText("search"));
    expect(await screen.findByText("0/2")).toBeTruthy(); // committed q → counter with the total over loaded entries

    const nextBtn = container.querySelector(".log-console-next") as HTMLElement;
    fireEvent.click(nextBtn);
    expect(screen.getByText("1/2")).toBeTruthy();
    expect(container.querySelectorAll("mark.lc-hit-current").length).toBe(1); // exactly one flashed current hit
    fireEvent.click(nextBtn);
    expect(screen.getByText("2/2")).toBeTruthy();
    fireEvent.click(nextBtn); // wraps forward across pages
    expect(screen.getByText("1/2")).toBeTruthy();

    const list = container.querySelector(".log-console-list") as HTMLElement;
    fireEvent.keyDown(list, { key: "Enter", shiftKey: true }); // Shift+Enter cycles backwards too
    expect(screen.getByText("2/2")).toBeTruthy();
    fireEvent.keyDown(list, { key: "Enter" });
    expect(screen.getByText("1/2")).toBeTruthy();

    fireEvent.click(screen.getByText("load older")); // consumes nextCursor…
    await waitFor(() => expect(fetchPage).toHaveBeenCalledTimes(3));
    const cursorCall = fetchPage.mock.calls[2][0] as PageParams;
    expect(cursorCall.cursor).toBe("c1");
    expect(cursorCall.sort).toBe("newest"); // cursors are only valid with sort=newest — every page request carries it
    await waitFor(() => expect(screen.getByText("1/3")).toBeTruthy()); // the appended match joins the cycle total
    expect(rowsWith(container, "needle alpha").length).toBe(1); // overlapping row deduped on ts|level|message
    fireEvent.click(container.querySelector(".log-console-prev") as HTMLElement); // prev button walks back across pages too
    expect(screen.getByText("3/3")).toBeTruthy();
  });
});

describe("LogConsole follow polling", () => {
  it("polls every ~2 s prepending deduped entries and stops on toggle-off (fake timers)", async () => {
    const A: WireLogEntry = { tsUtc: T(10), level: "info", message: "old A" };
    const B: WireLogEntry = { tsUtc: T(20), level: "warn", message: "late B" };
    const C: WireLogEntry = { tsUtc: T(30), level: "error", message: "new C" };
    const fetchPage = vi.fn(async (_p: PageParams): Promise<PageResult> => ok([B, A])); // sort=newest page → display [B, A], lastTs = T(20)
    const pollNewer = vi.fn(async (_since: string): Promise<WireLogEntry[]> => [B, C]); // chronological; B is a known dupe
    const { container } = render(<LogConsole fetchPage={fetchPage} follow={{ pollNewer }} storageKeyPrefix="lc-follow" />);
    await screen.findByText("late B");
    expect(pollNewer).not.toHaveBeenCalled(); // follow stays off until toggled

    vi.useFakeTimers(); // fake BEFORE toggling — an interval created under real timers would be invisible to advanceTimers*
    fireEvent.click(screen.getByLabelText("follow"));
    await act(async () => { await vi.advanceTimersByTimeAsync(2000); });
    expect(pollNewer).toHaveBeenCalledTimes(1);
    expect(pollNewer).toHaveBeenCalledWith(T(20), defaultQueryState()); // sinceTs = newest loaded stamp; committed state rides along (plan #81)
    expect(screen.getByText("new C")).toBeTruthy(); // act() above flushed the poll's state update (no waitFor — timers are fake)
    expect(rowsWith(container, "late B").length).toBe(1); // deduped — no second copy above the viewport
    expect((container.querySelectorAll(".log-console-row")[0] as HTMLElement).textContent).toContain("new C"); // prepended on top

    fireEvent.click(screen.getByLabelText("follow")); // toggle OFF clears the interval…
    await act(async () => { await vi.advanceTimersByTimeAsync(10_000); });
    expect(pollNewer).toHaveBeenCalledTimes(1);
  });

  it("clears the poll interval on unmount", async () => {
    const fetchPage = vi.fn(async (_p: PageParams): Promise<PageResult> => ok([{ tsUtc: T(5), level: "info", message: "solo" }]));
    const pollNewer = vi.fn(async (_since: string): Promise<WireLogEntry[]> => []);
    const { unmount } = render(<LogConsole fetchPage={fetchPage} follow={{ pollNewer }} storageKeyPrefix="lc-unmount" />);
    await screen.findByText("solo");
    vi.useFakeTimers(); // before the toggle, so the interval lands in the fake clock
    fireEvent.click(screen.getByLabelText("follow"));
    await act(async () => { await vi.advanceTimersByTimeAsync(2000); });
    expect(pollNewer).toHaveBeenCalledTimes(1);
    unmount();
    await act(async () => { await vi.advanceTimersByTimeAsync(10_000); });
    expect(pollNewer).toHaveBeenCalledTimes(1); // no calls after teardown
  });

  it("streams unchanged for a host whose pollNewer declares only the timestamp (plan #81 backward compatibility)", async () => {
    const A: WireLogEntry = { tsUtc: T(10), level: "info", message: "base A" };
    const B: WireLogEntry = { tsUtc: T(20), level: "warn", message: "late B" };
    const fetchPage = vi.fn(async (_p: PageParams): Promise<PageResult> => ok([A]));
    const pollNewer = vi.fn(async (_since: string): Promise<WireLogEntry[]> => [B]); // one-arg host — the client SPA's pre-#81 shape
    const { container } = render(<LogConsole fetchPage={fetchPage} follow={{ pollNewer }} storageKeyPrefix="lc-follow-arity" />);
    await screen.findByText("base A");

    vi.useFakeTimers();
    fireEvent.click(screen.getByLabelText("follow"));
    await act(async () => { await vi.advanceTimersByTimeAsync(2000); });
    expect(pollNewer).toHaveBeenCalledTimes(1); // the extra committed arg is simply ignored by the host…
    expect(rowsWith(container, "late B").length).toBe(1); // …and the tail still streams its rows in
    expect(container.querySelector(".log-console-tailpaused")).toBeNull(); // healthy polls never claim a pause
  });
});

describe("LogConsole late answers from a superseded query (spec #321 item 17)", () => {
  function deferred<T>() {
    let resolve!: (v: T) => void;
    const promise = new Promise<T>((r) => { resolve = r; });
    return { promise, resolve };
  }
  const shownMessages = (container: HTMLElement): string[] => // which of the scripted messages are on screen, in display order
    Array.from(container.querySelectorAll(".log-console-row"))
      .map((el) => /a-late|b-one|b-two|base|older/.exec(el.textContent ?? "")?.[0])
      .filter((m): m is string => m !== undefined);
  const total = (container: HTMLElement): string => container.querySelector(".log-console-total")?.textContent ?? "";
  const search = (q: string): void => {
    fireEvent.change(screen.getByLabelText("contains"), { target: { value: q } });
    fireEvent.click(screen.getByText("search"));
  };
  const B = [row(50, "info", "b-one"), row(49, "info", "b-two")]; // the new search's page

  it("a follow poll sent before a new search cannot replace that search's rows", async () => {
    const page = deferred<PageResult>();
    const poll = deferred<WireLogEntry[]>();
    const fetchPage = vi.fn((_p: PageParams): Promise<PageResult> => (fetchPage.mock.calls.length === 1 ? Promise.resolve(ok([row(10, "info", "base")])) : page.promise));
    const pollNewer = vi.fn((_since: string): Promise<WireLogEntry[]> => poll.promise);
    const { container } = render(<LogConsole fetchPage={fetchPage} follow={{ pollNewer }} showCount storageKeyPrefix="lc-race-poll" />);
    await screen.findByText("base");

    vi.useFakeTimers();
    fireEvent.click(screen.getByLabelText("follow"));
    await act(async () => { await vi.advanceTimersByTimeAsync(2000); });
    expect(pollNewer).toHaveBeenCalledTimes(1); // the old query's tail request is in flight…

    search("b"); // …when the operator runs a new search
    await act(async () => { page.resolve(ok(B)); }); // the search answers first
    await act(async () => { poll.resolve([row(40, "info", "a-late")]); }); // then the stale poll lands

    expect(shownMessages(container)).toEqual(["b-one", "b-two"]);
    expect(total(container)).toBe("2 lines");
  });

  it("a load-older page requested before a new search cannot extend that search's rows or cursor", async () => {
    const older = deferred<PageResult>();
    const page = deferred<PageResult>();
    const answers = [Promise.resolve(ok([row(10, "info", "base")], { nextCursor: "c1" })), older.promise, page.promise];
    const fetchPage = vi.fn((_p: PageParams): Promise<PageResult> => answers.shift()!);
    const { container } = render(<LogConsole fetchPage={fetchPage} showCount storageKeyPrefix="lc-race-older" />);
    await screen.findByText("base");

    fireEvent.click(screen.getByText("load older")); // the old query's next page is in flight…
    search("b"); // …when a new search starts
    await act(async () => { page.resolve(ok(B)); });
    await act(async () => { older.resolve(ok([row(5, "info", "older")], { nextCursor: "c2" })); });

    expect(shownMessages(container)).toEqual(["b-one", "b-two"]);
    expect(total(container)).toBe("2 lines");
    expect(container.querySelector(".log-console-older")).toBeNull(); // the new search had no next page — the stale cursor is dropped too
  });
});

describe("LogConsole errors", () => {
  it("surfaces the server's invalid-regex error text verbatim in the error slot", async () => {
    const fetchPage = vi.fn(async (_p: PageParams): Promise<PageResult> => { throw new Error("bad 're' — invalid pattern"); });
    render(<LogConsole fetchPage={fetchPage} storageKeyPrefix="lc-err" />);
    const p = await screen.findByText(/invalid pattern/);
    expect(p.className).toContain("log-console-error");
  });

  it("row click opens nothing — the row-detail pane was removed by request", async () => {
    const fetchPage = vi.fn(async (_p: PageParams): Promise<PageResult> => ok([row(20, "warn", "boom here")]));
    const { container } = render(<LogConsole fetchPage={fetchPage} storageKeyPrefix="lc-nodetail" />);
    await screen.findByText("boom here");

    fireEvent.click(container.querySelector(".log-console-row") as HTMLElement);
    expect(fetchPage).toHaveBeenCalledTimes(1); // one mount load only — no context request on click
    expect(container.querySelector(".log-console-detail")).toBeNull();
    expect(container.querySelectorAll(".log-console-row").length).toBe(1); // the row list is untouched
  });
});

describe("LogConsole no-match empty state", () => {
  // Plan #72: a committed search matching nothing must explain itself instead of leaving the strip blank —
  // and stay mutually exclusive with the error line and the truncated banner.
  it("a committed search whose page comes back empty shows a relax-the-filters note, not error or truncated", async () => {
    const fetchPage = vi.fn(async (p: PageParams): Promise<PageResult> => (p.q ? ok([]) : ok([row(1)])));
    const { container } = render(<LogConsole fetchPage={fetchPage} storageKeyPrefix="lc-nomatch" />);
    await screen.findByText("line-1");
    expect(container.querySelector(".log-console-no-match")).toBeNull(); // rows on screen → no note

    fireEvent.change(screen.getByLabelText("contains"), { target: { value: "nothing-here" } });
    fireEvent.click(screen.getByText("search")); // only a submit commits — until then no committed filter exists
    const note = await screen.findByText(/no entries match/);
    expect(note.className).toContain("log-console-no-match");
    expect(note.textContent).toContain("relax the filters"); // wording points at the controls, like the truncated hint
    expect(container.querySelector(".log-console-truncated")).toBeNull(); // never together with the truncated banner…
    expect((container.querySelector(".log-console-error") as HTMLElement).textContent).toBe(""); // …nor does it fill the error line
  });

  it("a truncated page with rows shows only the truncated notice, never the no-match note", async () => {
    const fetchPage = vi.fn(async (_p: PageParams): Promise<PageResult> => ok([row(2), row(1)], { truncated: true, nextCursor: "c1" }));
    const { container } = render(<LogConsole fetchPage={fetchPage} initialHashState="#/logs?q=line" storageKeyPrefix="lc-trunc-nomatch" />);
    await screen.findByText(/more entries exist past them/);
    expect(container.querySelector(".log-console-no-match")).toBeNull();
  });

  it("a committed search the server refuses shows only the error line, never the no-match note", async () => {
    const fetchPage = vi.fn(async (p: PageParams): Promise<PageResult> => {
      if (p.q) throw new Error("bad 're' — invalid pattern");
      return ok([row(1)]);
    });
    const { container } = render(<LogConsole fetchPage={fetchPage} storageKeyPrefix="lc-err-nomatch" />);
    await screen.findByText("line-1");

    fireEvent.change(screen.getByLabelText("contains"), { target: { value: "(" } });
    fireEvent.click(screen.getByText("search"));
    const err = await screen.findByText(/invalid pattern/);
    expect(err.className).toContain("log-console-error"); // empty entries + error → the server text alone
    expect(container.querySelector(".log-console-no-match")).toBeNull();
  });

  it("mounting with no committed search and an empty tail does not claim no entries match", async () => {
    const fetchPage = vi.fn(async (_p: PageParams): Promise<PageResult> => ok([])); // e.g. a follow-mode console over an empty log
    const { container } = render(<LogConsole fetchPage={fetchPage} follow={{ pollNewer: async () => [] }} storageKeyPrefix="lc-empty-tail" />);
    await screen.findByText("search"); // the single boot load settled (button back from "searching…")
    expect(container.querySelector(".log-console-list")).toBeTruthy(); // console mounted and empty…
    expect(container.querySelector(".log-console-no-match")).toBeNull(); // …but nothing was searched, so no false claim
  });
});

// Plan #230: wrapped rows are taller than LOG_ROW_HEIGHT and the windowing MEASURES them. jsdom has no layout, so the row stub
// below is the measurement stand-in: a .log-console-row whose text carries "tall" reports a three-line height, the rest 24 px.
const offsetHeightNative = Object.getOwnPropertyDescriptor(HTMLElement.prototype, "offsetHeight");
function stubRowHeights(tallPx: number): () => void {
  Object.defineProperty(HTMLElement.prototype, "offsetHeight", {
    configurable: true,
    get(this: HTMLElement): number {
      if (!this.classList?.contains("log-console-row")) return 0;
      return this.textContent?.includes("tall") ? tallPx : LOG_ROW_HEIGHT;
    },
  });
  return () => { if (offsetHeightNative) Object.defineProperty(HTMLElement.prototype, "offsetHeight", offsetHeightNative); };
}

describe("LogConsole windowing over wrapped variable-height rows (plan #230)", () => {
  const OVERSCAN_ROWS = 20; // the component's fixed overscan — walked window math subtracts it

  it("keeps the top spacer equal to the summed measured heights while walking a mixed-height list", async () => {
    const restore = stubRowHeights(72);
    try {
      const rows = Array.from({ length: 600 }, (_, i) => row(599 - i, "info", i % 10 === 5 ? `tall line-${599 - i}` : `line-${599 - i}`)); // a 72 px row every tenth
      const fetchPage = vi.fn(async (_p: PageParams): Promise<PageResult> => ok(rows));
      const { container } = render(<LogConsole fetchPage={fetchPage} storageKeyPrefix="lc-wrap-window" />);
      await screen.findByText("line-599");

      // Walk in steps smaller than one viewport so every passed row renders — and is measured — once.
      const finalTop = 240 * 54; // the walk ends here — 12960 == offsets[450] EXACTLY: rowAt's `offsets[mid] <= y`
      // tie-break puts a boundary y into the next row, which the strict `>` loop below mirrors — keep the two in lockstep.
      for (let top = 240; top <= finalTop; top += 240) {
        scrollTo(container, top);
        await act(async () => { await Promise.resolve(); });
      }

      const heightOf = (i: number): number => (i % 10 === 5 ? 72 : 24); // the stub's truth after the walk measured every passed row
      let cum = 0;
      let atScroll = 0;
      for (let i = 0; i < 600; i++) { if (cum + heightOf(i) > finalTop) { atScroll = i; break; } cum += heightOf(i); }

      const rendered = Array.from(container.querySelectorAll<HTMLElement>(".log-console-row")).map((el) => Number(el.dataset.row));
      expect(rendered.length).toBeGreaterThan(0);
      expect(rendered[0]).toBe(atScroll - OVERSCAN_ROWS); // the slice window follows the MEASURED offsets, no blank gaps
      const topSpacer = container.querySelector<HTMLElement>(".log-console-list > div[aria-hidden]");
      expect(topSpacer).not.toBeNull();
      const expectedTop = Array.from({ length: rendered[0] }, (_, i) => heightOf(i)).reduce((a, b) => a + b, 0);
      expect(parseFloat(topSpacer!.style.height)).toBe(expectedTop); // spacer == Σ heights of the rows above the window (measured)
      expect(screen.queryByText("line-599")).toBeNull(); // the head row is far out of the window
    } finally { restore(); }
  });

  it("anchors the viewport on a follow prepend by the added rows' heights (estimate until first render, plan #230)", async () => {
    const restore = stubRowHeights(72);
    try {
      const A: WireLogEntry = { tsUtc: T(10), level: "info", message: "base A" };
      const fetchPage = vi.fn(async (_p: PageParams): Promise<PageResult> => ok([A]));
      const pollNewer = vi.fn(async (_s: string): Promise<WireLogEntry[]> => [
        { tsUtc: T(30), level: "info", message: "tall fresh one" }, // not rendered when the anchor is computed →
        { tsUtc: T(31), level: "info", message: "tall fresh two" }, // …both anchor at the LOG_ROW_HEIGHT estimate, never 0
      ]);
      const { container } = render(<LogConsole fetchPage={fetchPage} follow={{ pollNewer }} storageKeyPrefix="lc-wrap-anchor" />);
      await screen.findByText("base A");
      const list = container.querySelector<HTMLElement>(".log-console-list")!;
      scrollTo(container, 400);
      expect(list.scrollTop).toBe(400);

      vi.useFakeTimers();
      fireEvent.click(screen.getByLabelText("follow"));
      await act(async () => { await vi.advanceTimersByTimeAsync(2000); });

      expect(list.scrollTop).toBe(400 + 2 * 72); // estimate anchored the viewport at once (48 px), then the rendered 72 px
      // heights landed and the anchor corrected itself to the rows' true heights (plan #230; the old fixed-row world had
      // no estimate/measured split, so this two-stage hold is the wrap-era contract)
      const first = container.querySelector<HTMLElement>(".log-console-row")!;
      expect(first.textContent).toContain("tall fresh two"); // newest-first prepend order kept
    } finally { restore(); }
  });

  it("centers a match on its measured prefix offset when the rows above it wrapped (plan #230)", async () => {
    const restore = stubRowHeights(72);
    try {
      const rows = Array.from({ length: 40 }, (_, i) => row(39 - i, "info", i === 20 ? "needle here" : `tall fill-${i}`)); // idx 20 sits inside the window even after the tall rows shrink it
      const fetchPage = vi.fn(async (_p: PageParams): Promise<PageResult> => ok(rows));
      const { container } = render(<LogConsole fetchPage={fetchPage} storageKeyPrefix="lc-wrap-cycle" />);
      await screen.findByText("needle here");
      scrollTo(container, 0); // pins clientHeight 600 and starts at the head

      fireEvent.change(screen.getByLabelText("contains"), { target: { value: "needle" } });
      fireEvent.click(screen.getByText("search"));
      await screen.findByText("0/1"); // committed q found the one needle

      fireEvent.click(container.querySelector(".log-console-next") as HTMLElement);
      // Rows 0..19 measured at 72 px each → the needle's offset is 20×72; centering: offset − h/2 + LOG_ROW_HEIGHT.
      // The fixed-height math would have parked it at 20×24 − 300 + 24 = 204 instead.
      expect((container.querySelector(".log-console-list") as HTMLElement).scrollTop).toBe(20 * 72 - 300 + LOG_ROW_HEIGHT);
    } finally { restore(); }
  });

  it("hands a message with author newlines to the pre-wrap stylesheet intact (plan #230)", async () => {
    // The line break itself is CSS the jsdom never computes, so the test pins both halves of the contract: the DOM
    // delivers the raw message verbatim into `.lr-msg` (newlines and space runs survive), and the message cell
    // declares `pre-wrap` — pinned stylesheet-side like the other style guards.
    let dir = process.cwd(); // vitest runs from the app workspace; walk up to the repo root
    for (let up = 0; up < 8 && !existsSync(join(dir, "packages/ui/src/logconsole/LogConsole.css")); up++) {
      dir = join(dir, "..");
    }
    const css = readFileSync(join(dir, "packages/ui/src/logconsole/LogConsole.css"), "utf8").replace(/\/\*[\s\S]*?\*\//g, "");
    expect(css).toMatch(/\.log-console-row \.lr-msg\s*\{[^}]*white-space:\s*pre-wrap/);
    expect(css).toMatch(/\.log-console-row \.lr-msg\s*\{[^}]*overflow-wrap:\s*anywhere/);

    const msg = "stack frame one\n  indented cause   with runs\nlast";
    const fetchPage = vi.fn(async (_p: PageParams): Promise<PageResult> => ok([row(5, "error", msg)]));
    const { container } = render(<LogConsole fetchPage={fetchPage} storageKeyPrefix="lc-wrap-nl" />);
    await screen.findByText(/stack frame one/);
    expect(container.querySelector(".log-console-row .lr-msg")!.textContent).toBe(msg);
  });

  it("keeps a deep next-match on screen while wrapped rows above it are still being measured (plan #230)", async () => {
    // The hazard the fixed math never had: the click scrolls to the ESTIMATE prefix sum, then the rows that render around
    // the jump grow from the estimate to their measured heights and push the target down. The component must keep chasing
    // the match until the measurements land — otherwise next-match navigation silently lands pages below the hit.
    const restore = stubRowHeights(72);
    try {
      const rows = Array.from({ length: 220 }, (_, i) => row(219 - i, "info", i === 190 ? "needle here" : `tall fill-${i}`));
      const fetchPage = vi.fn(async (_p: PageParams): Promise<PageResult> => ok(rows));
      const { container } = render(<LogConsole fetchPage={fetchPage} storageKeyPrefix="lc-wrap-chase" />);
      await screen.findByText("tall fill-0");
      scrollTo(container, 0); // pins clientHeight 600

      fireEvent.change(screen.getByLabelText("contains"), { target: { value: "needle" } });
      fireEvent.click(screen.getByText("search"));
      await screen.findByText("0/1"); // one match, deep in the page and far below the rendered window

      fireEvent.click(container.querySelector(".log-console-next") as HTMLElement);
      await act(async () => { await new Promise((r) => setTimeout(r, 0)); }); // let the measure→chase cascade settle

      const list = container.querySelector(".log-console-list") as HTMLElement;
      const hit = container.querySelector<HTMLElement>('[data-row="190"]');
      expect(hit, "the matched row is inside the rendered window").not.toBeNull();
      // Its screen position, computed from the DOM's own truth: top spacer = Σ the rows above the window, and every row
      // between the window start and the hit renders at the stub's 72 px (the needle itself is below the sum).
      const first = Number(container.querySelector<HTMLElement>(".log-console-list > .log-console-row")!.dataset.row);
      const topSpacer = container.querySelector<HTMLElement>(".log-console-list > div[aria-hidden]")!;
      const offsetOfHit = parseFloat(topSpacer.style.height) + (190 - first) * 72;
      expect(offsetOfHit - list.scrollTop).toBeGreaterThanOrEqual(0); // not pushed below the fold…
      expect(offsetOfHit - list.scrollTop).toBeLessThanOrEqual(600 - LOG_ROW_HEIGHT); // …nor scrolled above it
    } finally { restore(); }
  });
});
