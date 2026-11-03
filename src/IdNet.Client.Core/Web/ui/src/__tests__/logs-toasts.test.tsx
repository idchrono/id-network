// The toast stack (dedup counter, sticky errors, aria-live). The Logs page itself is the shared console since plan #42
// (logs-page.test.tsx); the Live panel's follow/filter/colouring helpers and their tests went with it.
import { act, cleanup, fireEvent, render, renderHook } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import Toasts, { TOAST_MS, addToast, useToasts } from "../components/Toasts";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.useRealTimers();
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
