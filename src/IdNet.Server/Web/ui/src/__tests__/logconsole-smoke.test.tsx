// Smoke mirror of the shared LogConsole component under THIS host (plan log-search-console task 06): proves the same source mounts, loads
// exactly once with minimal params, renders newest-first rows and refetches + syncs the hash on commit here too. The full behavioral suite
// lives in the client SPA (logconsole.test.tsx) — no duplication intended, just both tsconfigs compiling and running the real component.
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { LogConsole } from "@idnet/ui"; // the kit LogConsole family (plan #66 P6)
import type { PageParams, PageResult, WireLogEntry } from "@idnet/ui";

afterEach(() => {
  cleanup();
  localStorage.clear();
  window.history.replaceState(null, "", "/");
});

const entry = (i: number, message?: string): WireLogEntry => ({
  tsUtc: new Date(Date.UTC(2026, 9, 19, 8, 0, i)).toISOString(), level: i === 1 ? "error" : "info", message: message ?? `row ${i}`,
});

describe("LogConsole smoke (server host)", () => {
  it("mounts with one minimal load, renders rows, and a committed search refetches + writes the hash", async () => {
    const fetchPage = vi.fn(async (p: PageParams): Promise<PageResult> =>
      p.q ? { entries: [entry(1, "boom matched")] } : { entries: [entry(2), entry(1)], truncated: true });
    const { container } = render(<LogConsole fetchPage={fetchPage} hashBase="#/logs" storageKeyPrefix="srv-smoke" />);

    await screen.findByText("row 2"); // newest-first head — the sort=newest page renders in wire order
    expect(fetchPage).toHaveBeenCalledTimes(1);
    expect(fetchPage).toHaveBeenCalledWith({ sort: "newest" });
    expect(container.querySelector(".log-console-truncated")?.textContent).toContain("narrow the window"); // banner like today's card
    expect(container.querySelectorAll(".lr-error").length).toBeGreaterThan(0); // level colouring rides the host tokens

    fireEvent.change(screen.getByLabelText("contains"), { target: { value: "boom" } });
    fireEvent.click(screen.getByText("search"));
    await waitFor(() => expect(fetchPage).toHaveBeenCalledTimes(2));
    expect(fetchPage.mock.calls[1][0]).toEqual({ q: "boom", sort: "newest" });
    // "boom matched" arrives split across <mark>+text by highlighting — match on the row's combined text, not an exact node
    await waitFor(() => expect(rowsWith(container, "boom matched").length).toBe(1));
    expect(window.location.hash).toBe("#/logs?q=boom");
  });

  it("debug rows get the dim lr-debug class and a [debug] tag; the debug facet unchecks into an explicit levels set", async () => {
    const fetchPage = vi.fn(async (_p: PageParams): Promise<PageResult> => ({
      entries: [{ tsUtc: new Date(Date.UTC(2026, 9, 19, 8, 0, 5)).toISOString(), level: "debug", message: "probe detail" }],
    }));
    const { container } = render(<LogConsole fetchPage={fetchPage} hashBase="#/logs" storageKeyPrefix="srv-smoke-debug" />);

    await waitFor(() => expect(rowsWith(container, "probe detail").length).toBe(1));
    const row = rowsWith(container, "probe detail")[0];
    expect(row.classList.contains("lr-debug")).toBe(true);
    expect(row.textContent).toContain("[debug]");

    const facet = screen.getByLabelText("level debug") as HTMLInputElement;
    expect(facet.checked).toBe(true); // all four checked by default
    fireEvent.click(facet);
    fireEvent.click(screen.getByText("search"));
    await waitFor(() => expect(fetchPage).toHaveBeenCalledTimes(2));
    expect(fetchPage.mock.calls[1][0]).toEqual({ levels: ["info", "warn", "error"], sort: "newest" });
  });
});

const rowsWith = (container: HTMLElement, text: string): Element[] =>
  Array.from(container.querySelectorAll(".log-console-row")).filter((el) => el.textContent?.includes(text));
