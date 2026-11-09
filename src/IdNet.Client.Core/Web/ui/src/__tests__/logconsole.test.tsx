// Component tests for the kit LogConsole (logconsole/LogConsole — log-search-console task 06, in @idnet/ui since plan #66 P6) driven by scripted fake
// fetchPage/contextFetcher/follow sources — mount loads exactly once with minimal params, commits sync the hash, windowing renders a fixed
// slice of a 5000-row dataset that programmatic scroll moves through deterministically, match cycling spans loaded pages, cursor paging and
// follow polling dedupe on ts|level|message, and server errors pass through verbatim. The server UI mirrors a smoke subset.
import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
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

describe("LogConsole errors + row detail", () => {
  it("surfaces the server's invalid-regex error text verbatim in the error slot", async () => {
    const fetchPage = vi.fn(async (_p: PageParams): Promise<PageResult> => { throw new Error("bad 're' — invalid pattern"); });
    render(<LogConsole fetchPage={fetchPage} storageKeyPrefix="lc-err" />);
    const p = await screen.findByText(/invalid pattern/);
    expect(p.className).toContain("log-console-error");
  });

  it("row click opens the pinned detail pane with ±context from contextFetcher; second click closes", async () => {
    const target = row(20, "warn", "boom here");
    const ctxBefore = row(19, "info", "before one");
    const ctxAfter = row(21, "error", "after one");
    const fetchPage = vi.fn(async (_p: PageParams): Promise<PageResult> => ok([target])); // display [target]
    const contextFetcher = vi.fn(async (from: string, to: string): Promise<WireLogEntry[]> => {
      expect(Date.parse(from)).toBeLessThan(Date.parse(target.tsUtc!)); // a real window around the anchor…
      expect(Date.parse(to)).toBeGreaterThan(Date.parse(target.tsUtc!)); // …in both directions
      return [ctxBefore, target, ctxAfter]; // chronological, like the filtered endpoint answers
    });
    const { container } = render(<LogConsole fetchPage={fetchPage} contextFetcher={contextFetcher} storageKeyPrefix="lc-detail" />);
    await screen.findByText("boom here");

    fireEvent.click(container.querySelector(".log-console-row") as HTMLElement);
    const full = await screen.findByText("boom here", { selector: ".lc-full" }); // detail <pre> carries the untruncated message
    expect(full).toBeTruthy();
    await waitFor(() => expect(contextFetcher).toHaveBeenCalledTimes(1));
    expect(await screen.findByText(/before one/)).toBeTruthy();
    expect(screen.getByText(/after one/)).toBeTruthy();
    expect((document.querySelector(".lc-ctx-current") as HTMLElement).textContent).toContain("boom here"); // anchor marked in its own slice

    fireEvent.click(container.querySelector(".log-console-row") as HTMLElement); // second click collapses
    await waitFor(() => expect(document.querySelector(".log-console-detail")).toBeNull());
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
