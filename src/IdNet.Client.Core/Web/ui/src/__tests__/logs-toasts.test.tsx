// Logs page (follow/pause, filter, level colouring) and the toast stack (dedup counter, sticky errors, aria-live).
import { act, cleanup, fireEvent, render, renderHook } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import Toasts, { TOAST_MS, addToast, useToasts } from "../components/Toasts";
import { filterLogLines, isAtBottom, logLevel } from "../utils";
import { renderAuthed, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

describe("log helpers", () => {
  it("classifies by keyword, error/fail before warn, case-insensitively", () => {
    expect(logLevel("12:00:00.000 initial connect FAILED: timeout")).toBe("err");
    expect(logLevel("12:00:00.000 dns: Error resolving")).toBe("err");
    expect(logLevel("12:00:00.000 Warning: clock skew")).toBe("warn");
    expect(logLevel("12:00:00.000 connected")).toBe("");
  });

  it("filters by substring, case-insensitively; blank keeps everything", () => {
    const lines = ["a Connected", "b failed", "c connecting"];
    expect(filterLogLines(lines, "CONNECT")).toEqual(["a Connected", "c connecting"]);
    expect(filterLogLines(lines, "  ")).toBe(lines);
  });

  it("is at the bottom only within the 8 px slack", () => {
    expect(isAtBottom({ scrollTop: 800, scrollHeight: 1000, clientHeight: 200 })).toBe(true);
    expect(isAtBottom({ scrollTop: 792, scrollHeight: 1000, clientHeight: 200 })).toBe(true);
    expect(isAtBottom({ scrollTop: 791, scrollHeight: 1000, clientHeight: 200 })).toBe(false);
  });
});

describe("Logs page", () => {
  async function openLogs() {
    stubServer({ "/api/logs": { lines: "10:00:00.000 starting\n10:00:01.000 initial connect failed: x\n10:00:02.000 warn: slow" } });
    const r = await renderAuthed();
    act(() => (r.view.container.querySelector('[data-page="logs"]') as HTMLButtonElement).click());
    const box = r.view.container.querySelector("#log") as HTMLDivElement;
    // jsdom has no layout: give the box a fixed geometry and a writable scrollTop
    Object.defineProperty(box, "scrollHeight", { configurable: true, value: 1000 });
    Object.defineProperty(box, "clientHeight", { configurable: true, value: 200 });
    Object.defineProperty(box, "scrollTop", { configurable: true, writable: true, value: 800 });
    return { ...r, box };
  }

  it("follows the tail, pauses when scrolled up, and resumes via ↓ follow", async () => {
    const { view, es, box } = await openLogs();
    act(() => es.emit("log", { line: "one" }));
    expect(box.scrollTop).toBe(1000); // following: snapped to the bottom

    box.scrollTop = 100;
    fireEvent.scroll(box);
    const follow = () => view.container.querySelector("#log-follow") as HTMLButtonElement | null;
    expect(follow()).not.toBeNull();
    act(() => es.emit("log", { line: "two" }));
    expect(box.scrollTop).toBe(100); // paused: history stays where the user put it

    act(() => follow()!.click());
    expect(box.scrollTop).toBe(1000);
    expect(follow()).toBeNull();
  });

  it("filters lines and colours warn/error lines", async () => {
    const { view } = await openLogs();
    const lines = () => [...view.container.querySelectorAll("#log .log-line")];
    expect(lines().map((l) => l.className)).toEqual(["log-line", "log-line err", "log-line warn"]);
    fireEvent.change(view.container.querySelector("#log-filter")!, { target: { value: "FAILED" } });
    expect(lines().map((l) => l.textContent)).toEqual(["10:00:01.000 initial connect failed: x"]);
  });
});

describe("toasts", () => {
  it("folds an identical visible toast into a counter instead of stacking", () => {
    let r = addToast([], "saved", false, 1);
    r = addToast(r.list, "saved", false, 2);
    expect(r).toEqual({ list: [{ id: 1, msg: "saved", isErr: false, count: 2 }], id: 1 });
    r = addToast(r.list, "saved", true, 3); // same text, other kind: a separate toast
    expect(r.list.map((t) => [t.id, t.count])).toEqual([[1, 2], [3, 1]]);
  });

  it("auto-hides info toasts (a repeat restarts the timer) and keeps errors until dismissed", () => {
    vi.useFakeTimers();
    const { result } = renderHook(() => useToasts());
    act(() => result.current.toast("info"));
    act(() => result.current.toast("boom", true));
    act(() => vi.advanceTimersByTime(TOAST_MS - 1000));
    act(() => result.current.toast("info")); // ×2 — countdown restarts
    act(() => vi.advanceTimersByTime(TOAST_MS - 1));
    expect(result.current.toasts.map((t) => [t.msg, t.count])).toEqual([["info", 2], ["boom", 1]]);
    act(() => vi.advanceTimersByTime(1));
    expect(result.current.toasts.map((t) => t.msg)).toEqual(["boom"]); // info gone, the error stays
    act(() => vi.advanceTimersByTime(60_000));
    expect(result.current.toasts.map((t) => t.msg)).toEqual(["boom"]);
    act(() => result.current.dismiss(result.current.toasts[0].id));
    expect(result.current.toasts).toEqual([]);
  });

  it("renders ×N, a close button on errors only, inside an aria-live region", () => {
    const onDismiss = vi.fn();
    const { container } = render(
      <Toasts
        toasts={[
          { id: 1, msg: "saved", isErr: false, count: 3 },
          { id: 2, msg: "failed", isErr: true, count: 1 },
        ]}
        onDismiss={onDismiss}
      />,
    );
    expect(container.querySelector("#toasts")?.getAttribute("aria-live")).toBe("polite");
    expect(container.querySelector(".toast .toast-count")?.textContent).toBe("×3");
    const closes = container.querySelectorAll(".toast-close");
    expect(closes).toHaveLength(1);
    fireEvent.click(closes[0]);
    expect(onDismiss).toHaveBeenCalledWith(2);
  });
});
