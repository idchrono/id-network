// Logs page sub-tabs (plan log-search-console task 07): Live | Search mirroring Routing's pattern. Proves switching
// preserves the Live buffer (and never re-subscribes SSE), Search lazy-boots with exactly ONE minimal request, typing q
// + submit fires exactly one refetch whose URL carries the wire params and mirrors into "#/logs/search?q=…", rendering
// with a pre-set hash restores the controls and boots straight from it, row expansion pulls ±context through the real
// from/to endpoint shape, and the incident modal still opens from Live after visiting Search.
import { act, cleanup, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { FakeEventSource, LOG_SEED_KEY, renderAuthed, settle, stubServer } from "./fakeServer";

const T = (sec: number): string => new Date(Date.UTC(2026, 9, 19, 12, 0, sec)).toISOString(); // stable stamps (month is 0-based)
interface SeedRow { tsUtc: string; level: "info" | "warn" | "error"; message: string }
const row = (i: number, level: "info" | "warn" | "error" = "info", message?: string): SeedRow => ({ tsUtc: T(i), level, message: message ?? `line-${i}` });

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
  localStorage.clear(); // LogConsole persists its last committed search — never leak it across tests
});

type FetchMock = ReturnType<typeof stubServer>;
const logCalls = (m: FetchMock): string[] => m.mock.calls.map(([u]) => String(u)).filter((u) => u === "/api/logs" || u.startsWith("/api/logs?"));
const paramsOf = (url: string): URLSearchParams => new URLSearchParams(url.split("?")[1] ?? "");
const subtab = (root: HTMLElement, sub: string) => root.querySelector<HTMLButtonElement>(`[data-logs-sub="${sub}"]`)!;
const panel = (root: HTMLElement, sub: string) => root.querySelector<HTMLElement>(`[data-logs-panel="${sub}"]`)!;

async function openLogs(overrides: Record<string, unknown> = {}) {
  const fetchMock = stubServer({ "/api/logs": { lines: "" }, ...overrides });
  const r = await renderAuthed();
  act(() => (r.view.container.querySelector('[data-page="logs"]') as HTMLButtonElement).click());
  return { fetchMock, ...r };
}

describe("Logs sub-tabs: Live", () => {
  it("switching to Search and back preserves the buffer — including lines that arrived while away — with one SSE subscription throughout", async () => {
    const { view, es } = await openLogs();
    expect(subtab(view.container, "live").getAttribute("aria-selected")).toBe("true"); // live is the default sub…
    expect(location.hash).toBe("#/logs"); // …and stays in the bare canonical form

    act(() => es.emit("log", { line: "buffer one", level: "info", tsUtc: T(1) }));
    act(() => subtab(view.container, "search").click());
    expect(location.hash).toBe("#/logs/search"); // the hash mirrors the sub-tab (Back can walk it, like Routing's subs)
    expect(panel(view.container, "live").classList.contains("hidden")).toBe(true);
    expect(panel(view.container, "search").classList.contains("hidden")).toBe(false);

    act(() => es.emit("log", { line: "arrived while hidden", level: "warn", tsUtc: T(2) })); // the store keeps tailing regardless
    act(() => subtab(view.container, "live").click());
    expect(location.hash).toBe("#/logs");
    const texts = [...view.container.querySelectorAll("#log .log-line")].map((l) => l.textContent);
    expect(texts).toEqual(["buffer one", "arrived while hidden"]); // nothing lost across the round-trip

    act(() => subtab(view.container, "search").click());
    act(() => subtab(view.container, "live").click());
    expect(FakeEventSource.constructed).toBe(1); // SSE lives in App — tab churn never re-subscribes
  });

  it("the incident modal still opens from Live after visiting Search", async () => {
    const { view, es } = await openLogs();
    act(() => es.emit("log", { line: "calm", level: "info", tsUtc: T(1) }));
    act(() => es.emit("log", { line: "kaboom", level: "error", tsUtc: T(2) }));
    act(() => subtab(view.container, "search").click());
    await settle(); // let the console boot…
    act(() => subtab(view.container, "live").click()); // …and come back

    fireEvent.click([...view.container.querySelectorAll<HTMLElement>("#log .log-line")][1]);
    expect(document.querySelector('[role="dialog"]')).not.toBeNull();
    expect(document.querySelector("#incident-lines")).not.toBeNull();
    expect(document.querySelector("#incident-lines .ir-current")!.textContent).toBe("kaboom");
    fireEvent.click(document.querySelector("#incident-close")!);
    expect(document.querySelector('[role="dialog"]')).toBeNull();
  });
});

describe("Logs sub-tabs: Search", () => {
  it("lazy-boots on first visit with exactly one minimal request (no params at all → legacy shape renders as empty)", async () => {
    const { view, fetchMock } = await openLogs();
    expect(panel(view.container, "search")).toBeNull(); // not mounted until its first activation — no background load
    const before = logCalls(fetchMock).length; // entry's seed GET already landed; nothing else fired yet

    act(() => subtab(view.container, "search").click());
    await settle();
    const calls = logCalls(fetchMock);
    expect(calls.length).toBe(before + 1); // exactly ONE boot load…
    expect(calls[calls.length - 1]).toBe("/api/logs"); // …with NO query string — buildParams omits every default
    await waitFor(() => expect(view.container.querySelector(".log-console-empty")).not.toBeNull());
    expect(view.container.querySelector(".log-console-empty")!.textContent).toContain("no matching lines"); // the frozen {lines} answer yields no entries
  });

  it("typing q + submit fires exactly one refetch carrying the wire params and mirrors them into the hash", async () => {
    const seed = [row(5, "info", "needle alpha"), row(9, "warn", "noisy needle"), row(30, "error", "other failure")];
    const { view, fetchMock } = await openLogs({ [LOG_SEED_KEY]: seed });
    act(() => subtab(view.container, "search").click());
    await settle();

    const before = logCalls(fetchMock).length;
    fireEvent.change(view.container.querySelector(".log-console-q")!, { target: { value: "needle" } });
    fireEvent.click(view.container.querySelector(".log-console-search") as HTMLButtonElement);
    await settle();

    const calls = logCalls(fetchMock);
    expect(calls.length).toBe(before + 1); // exactly one refetch for the commit…
    const url = calls[calls.length - 1];
    expect(url.startsWith("/api/logs?")).toBe(true);
    const p = paramsOf(url);
    expect(p.get("q")).toBe("needle"); // task-05's buildParams output keys on the client endpoint
    expect([...p.keys()].sort()).toEqual(["q"]); // and nothing else — defaults stay off the wire
    expect(location.hash).toBe("#/logs/search?q=needle"); // committed query serializes INTO the route segment

    const body = panel(view.container, "search").textContent || "";
    expect(body).toContain("needle alpha"); // both matches render oldest-first (the endpoint default)…
    expect(body).toContain("noisy needle");
    expect(body).not.toContain("other failure"); // …and non-matches never arrive from the fake server's contract mirror
  });

  it("rendering with a pre-set #/logs/search hash restores the controls and boots straight from them", async () => {
    const now = Date.now(); // fresh stamps so the restored 15m preset actually covers the seeded rows
    const seed = [
      { tsUtc: new Date(now - 300_000).toISOString(), level: "info" as const, message: "boot sequence ok" },
      { tsUtc: new Date(now - 60_000).toISOString(), level: "warn" as const, message: "boot slow" },
    ];
    const fetchMock = stubServer({ "/api/logs": { lines: "" }, [LOG_SEED_KEY]: seed });
    history.replaceState(null, "", "/#/logs/search?q=boot&preset=15m"); // simulate the reload of a shared search URL…
    const r = await renderAuthed();
    act(() => (r.view.container.querySelector('[data-page="logs"]') as HTMLButtonElement).click()); // already logs — harmless echo
    await settle();

    expect(r.view.container.querySelector<HTMLElement>("[data-logs-panel='search']")!.classList.contains("hidden")).toBe(false); // lands on Search directly
    expect((r.view.container.querySelector(".log-console-q") as HTMLInputElement).value).toBe("boot"); // controls restored from the hash
    expect(location.hash).toBe("#/logs/search?q=boot&preset=15m"); // App's write-back effect leaves the params alone

    const filtered = logCalls(fetchMock).filter((u) => u.includes("/api/logs?"));
    expect(filtered.length).toBe(1); // exactly one boot load carried them
    const p = paramsOf(filtered[0]);
    expect(p.get("q")).toBe("boot");
    expect(p.get("from") && p.get("to")).toBeTruthy(); // preset resolved to a window at build time
    const body = r.view.container.textContent || "";
    expect(body).toContain("boot sequence ok");
    expect(body).toContain("boot slow");
  });

  it("row expansion fetches ±context through the same endpoint with from/to around the anchor", async () => {
    const seed = [row(4, "info", "before one"), row(9, "warn", "boom here"), row(12, "error", "after one")];
    const { view, fetchMock } = await openLogs({ [LOG_SEED_KEY]: seed });
    act(() => subtab(view.container, "search").click());
    await settle(); // let the one minimal boot load land before committing (LogConsole's documented flow)
    fireEvent.change(view.container.querySelector(".log-console-q")!, { target: { value: "boom" } });
    fireEvent.click(view.container.querySelector(".log-console-search") as HTMLButtonElement);
    await settle();
    const before = logCalls(fetchMock).length;

    fireEvent.click(view.container.querySelector(".log-console-row") as HTMLElement); // expand the anchor row…
    await settle();

    const ctx = logCalls(fetchMock).slice(before); // …one context GET with an inclusive window around its stamp…
    expect(ctx.length).toBe(1);
    const p = paramsOf(ctx[0]);
    expect(Date.parse(p.get("from")!)).toBeLessThan(Date.parse(T(9)));
    expect(Date.parse(p.get("to")!)).toBeGreaterThan(Date.parse(T(9)));
    const detail = document.querySelector(".log-console-detail")!; // …and the ±window renders chronologically with the anchor marked
    expect(detail.textContent).toContain("before one");
    expect(detail.textContent).toContain("after one");
    expect(document.querySelector(".lc-ctx-current")!.textContent).toContain("boom here");
  });
});
