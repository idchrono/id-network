// The client Logs view in its unified shape (plan #42 task 04): one shared LogConsole under "#/diagnostics/logs" (plan #124 made
// Logs a Diagnostics sub-panel) below the shared LogManagement strip —
// the server admin UI's page shape. Driven through the real App over the fakeServer's /api/logs mirror: no sub-tab controls, a lazy boot
// with exactly ONE minimal request, a committed search mirrored into "#/diagnostics/logs?q=…" (replaceState) that a remount restores, no `sort` in hash
// or localStorage, the follow poll over own GET /api/logs, the .log download of the committed filters, and markup parity
// of the management strip with the server host's props (LogManagement's own behaviour is proven by the server's log-management.test.tsx), and
// the spec #99 saveBlob seam: a host hook gets the download's name/mime/bytes and the anchor path is skipped; without it, the anchor path is
// the untouched default (the download tests above).
import { act, cleanup, fireEvent, render, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { LogManagement } from "@idnet/ui";
import { LOG_SEED_KEY, renderAuthed, settle, stubServer } from "./fakeServer";

const T = (sec: number): string => new Date(Date.UTC(2026, 9, 19, 12, 0, sec)).toISOString(); // stable stamps (month is 0-based)
interface SeedRow { tsUtc: string; level: "info" | "warn" | "error"; message: string }
const row = (i: number, level: "info" | "warn" | "error" = "info", message?: string): SeedRow => ({ tsUtc: T(i), level, message: message ?? `line-${i}` });

afterEach(() => {
  cleanup();
  vi.useRealTimers(); // the follow test switches to fake timers mid-run
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  history.replaceState(null, "", "/");
  localStorage.clear(); // LogConsole persists its last committed search — never leak it across tests
  delete (URL as unknown as Record<string, unknown>).createObjectURL;
  delete (URL as unknown as Record<string, unknown>).revokeObjectURL;
});

type FetchMock = ReturnType<typeof stubServer>;
const logCalls = (m: FetchMock): string[] => m.mock.calls.map(([u]) => String(u)).filter((u) => u === "/api/logs" || u.startsWith("/api/logs?"));
const callsTo = (m: FetchMock, path: string): unknown[][] => m.mock.calls.filter(([u]) => String(u).split("?")[0] === path);
const paramsOf = (url: string): URLSearchParams => new URLSearchParams(url.split("?")[1] ?? "");
const page = (root: HTMLElement) => root.querySelector<HTMLElement>("#page-logs")!;
const rowMsgs = (root: HTMLElement): string[] => [...root.querySelectorAll(".log-console-row .lr-msg")].map((n) => n.textContent ?? "");

// plan #124: Logs is a sub-panel of Diagnostics — open the page, then its logs sub-tab.
async function openLogs(overrides: Record<string, unknown> = {}) {
  const fetchMock = stubServer({ "/api/logs": { lines: "" }, ...overrides });
  const r = await renderAuthed();
  act(() => (r.view.container.querySelector('[data-page="diagnostics"]') as HTMLButtonElement).click());
  act(() => (r.view.container.querySelector('[data-diag-sub="logs"]') as HTMLButtonElement).click());
  await settle(); // the console's one boot load + the strip's level GET land
  return { fetchMock, ...r };
}

async function commitSearch(root: HTMLElement, q: string) {
  fireEvent.change(root.querySelector(".log-console-q")!, { target: { value: q } });
  fireEvent.click(root.querySelector(".log-console-search") as HTMLButtonElement);
  await settle();
}

describe("client logs page — one view", () => {
  it("shows the management strip above one console and no sub-tab controls; the console lazy-boots with exactly one minimal request", async () => {
    const fetchMock = stubServer({ "/api/logs": { lines: "" } });
    const { view } = await renderAuthed();
    expect(page(view.container).querySelector(".log-console")).toBeNull(); // entering the app mounts nothing logs-side…
    expect(callsTo(fetchMock, "/api/logs/level")).toHaveLength(0); // …and fires no request nobody asked for
    const before = logCalls(fetchMock).length;
    expect(before).toBe(0); // not even the retired legacy {lines} seed of the old Live tail

    // plan #124: the console mounts LAZILY off the logs sub-tab — the Diagnostics page alone (checks sub) keeps it cold
    act(() => (view.container.querySelector('[data-page="diagnostics"]') as HTMLButtonElement).click());
    await settle();
    expect(page(view.container).querySelector(".log-console")).toBeNull();
    expect(logCalls(fetchMock).length).toBe(0);
    act(() => (view.container.querySelector('[data-diag-sub="logs"]') as HTMLButtonElement).click());
    await settle();
    expect(location.hash).toBe("#/diagnostics/logs");
    const root = page(view.container);
    expect(root.classList.contains("page")).toBe(false);  // the page root is #page-diagnostics now — the card keeps just its geometry (plan #124)…
    expect(root.classList.contains("ui-panel")).toBe(true);   // plan #146: the Logs card is the kit Panel primitive
    expect(root.querySelector(".card-block")).toBeNull(); // no card-block wrapper — strip and console sit directly in the card
    expect(root.querySelectorAll(".log-console")).toHaveLength(1); // ONE console…
    expect(root.querySelector("#logs-management")).not.toBeNull(); // …under the shared strip
    expect(root.querySelector("#logs-management")!.closest(".log-console-controls")).not.toBeNull(); // plan #146: actions live in the console toolbar
    expect(root.querySelector(".log-console")!.closest(".ui-panel-body")).not.toBeNull();
    for (const sel of ["[role=tablist]", "#subtab-live", "#subtab-search", "[data-logs-sub]", "[data-logs-panel]"]) expect(root.querySelector(sel), sel).toBeNull();

    const calls = logCalls(fetchMock);
    expect(calls.length).toBe(before + 1); // exactly ONE boot load…
    expect(calls[calls.length - 1]).toBe("/api/logs?sort=newest"); // …carrying only the constant page order (the entries-shape answer, not legacy {lines})
    const consoleParas = [...root.querySelectorAll(".log-console p")].map((p) => p.textContent!.trim()).filter(Boolean);
    expect(consoleParas).toEqual([]); // the settled empty answer renders no hint paragraph — just the empty list (plan #49)

    act(() => (view.container.querySelector('[data-page="connection"]') as HTMLButtonElement).click());
    act(() => (view.container.querySelector('[data-page="diagnostics"]') as HTMLButtonElement).click()); // back on Diagnostics…
    expect(root.querySelector(".log-console")).not.toBeNull(); // …the console stayed mounted through the page switch…
    act(() => (view.container.querySelector('[data-diag-sub="logs"]') as HTMLButtonElement).click());
    await settle();
    expect(logCalls(fetchMock).length).toBe(before + 1); // …and re-showing the sub-tab causes no reboot load
  });

  it("committing a search writes #/diagnostics/logs?q=… via replaceState, a remount from that hash restores the fields, and sort never persists", async () => {
    const seed = [row(5, "info", "needle alpha"), row(9, "warn", "noisy needle"), row(30, "error", "other failure")];
    const { view, fetchMock } = await openLogs({ [LOG_SEED_KEY]: seed });
    const pushes = vi.spyOn(history, "pushState");
    const before = logCalls(fetchMock).length;

    await commitSearch(view.container, "needle");
    const calls = logCalls(fetchMock);
    expect(calls.length).toBe(before + 1); // exactly one refetch for the commit…
    const p = paramsOf(calls[calls.length - 1]);
    expect([...p.keys()].sort()).toEqual(["q", "sort"]); // …with q + the constant page order, nothing else
    expect(p.get("q")).toBe("needle");
    expect(location.hash).toBe("#/diagnostics/logs?q=needle"); // committed query serializes under the route segment…
    expect(pushes).not.toHaveBeenCalled(); // …in place (replaceState) — no Back step per search
    expect(location.hash).not.toContain("sort");
    for (let i = 0; i < localStorage.length; i++) expect(localStorage.getItem(localStorage.key(i)!) ?? "", localStorage.key(i)!).not.toContain("sort");
    const body = page(view.container).textContent ?? "";
    expect(body).toContain("needle alpha");
    expect(body).toContain("noisy needle");
    expect(body).not.toContain("other failure");

    // remount from that hash (a reload of the link): stubServer wipes localStorage, so only the hash can restore the fields
    const hash = location.hash;
    cleanup();
    const fetch2 = stubServer({ "/api/logs": { lines: "" }, [LOG_SEED_KEY]: seed });
    history.replaceState(null, "", "/" + hash);
    const r = await renderAuthed();
    await settle();
    expect((r.view.container.querySelector(".log-console-q") as HTMLInputElement).value).toBe("needle"); // fields restored
    expect(location.hash).toBe("#/diagnostics/logs?q=needle"); // App's write-back effect leaves the params alone
    const boot = logCalls(fetch2);
    expect(boot.filter((u) => u.startsWith("/api/logs?"))).toHaveLength(1); // one boot load…
    expect(paramsOf(boot[boot.length - 1]).get("q")).toBe("needle"); // …straight from the restored query
    expect(rowMsgs(r.view.container)).toEqual(["noisy needle", "needle alpha"]); // newest-first, as the wire answers
  });

  it("a legacy #/logs/search?q=… link (the retired Logs tab) still lands on the logs sub-panel, restores its query and settles on #/diagnostics/logs?q=…", async () => {
    const seed = [row(5, "info", "needle alpha"), row(30, "error", "other failure")];
    const fetchMock = stubServer({ "/api/logs": { lines: "" }, [LOG_SEED_KEY]: seed });
    history.replaceState(null, "", "/#/logs/search?q=needle"); // an old bookmark / pasted link, reloaded
    const { view } = await renderAuthed();
    await settle();
    expect([...view.container.querySelectorAll(".page")].filter((p) => !p.classList.contains("hidden")).map((p) => p.id)).toEqual(["page-diagnostics"]); // plan #124: Logs rides the Diagnostics page…
    expect((view.container.querySelector('[data-page="diagnostics"]') as HTMLButtonElement).getAttribute("aria-current")).toBe("page"); // …its nav item lights up…
    expect((view.container.querySelector('[data-diag-sub="logs"]') as HTMLButtonElement).getAttribute("aria-selected")).toBe("true"); // …and the logs sub-tab is the active one
    expect(location.hash).toBe("#/diagnostics/logs?q=needle"); // rewritten in place to the new route, the query kept
    expect((view.container.querySelector(".log-console-q") as HTMLInputElement).value).toBe("needle");
    const calls = logCalls(fetchMock);
    expect(calls).toHaveLength(1); // one boot load, straight from the restored query
    expect(paramsOf(calls[0]).get("q")).toBe("needle");
    expect(rowMsgs(view.container)).toEqual(["needle alpha"]);
  });
});

describe("client logs page — follow", () => {
  it("polls GET /api/logs?from=<lastTs>&sort=newest&limit=200 every ~2 s and prepends new rows once; toggling off stops polling", async () => {
    const e1 = row(0, "info", "boot done");
    const e2 = row(5, "warn", "peer slow");
    // the boot page (exact key wins) predates e2; the follow polls are answered from the seed, which already holds it
    const { view, fetchMock } = await openLogs({ "/api/logs?sort=newest": { entries: [e1] }, [LOG_SEED_KEY]: [e1, e2] });
    expect(rowMsgs(view.container)).toEqual(["boot done"]);

    vi.useFakeTimers(); // deterministic cadence — LogConsole owns the interval, this test just advances it
    fireEvent.click(document.querySelector('[aria-label="follow"]')!);
    for (let tick = 0; tick < 3; tick++) await act(async () => void (await vi.advanceTimersByTimeAsync(2000)));

    const polls = logCalls(fetchMock).filter((u) => u.includes("limit=")); // follow polls are the only limited page requests here
    expect(polls).toHaveLength(3); // one request per ~2 s tick…
    for (const u of polls) {
      const p = paramsOf(u);
      expect([...p.keys()].sort()).toEqual(["from", "limit", "sort"]);
      expect(p.get("sort")).toBe("newest");
      expect(p.get("limit")).toBe("200");
    }
    expect(paramsOf(polls[0]).get("from")).toBe(e1.tsUtc); // …newest-since the newest loaded stamp (inclusive → the anchor echoes back)
    expect(paramsOf(polls[2]).get("from")).toBe(e2.tsUtc); // the anchor advances once the fresh row landed
    expect(rowMsgs(view.container)).toEqual(["peer slow", "boot done"]); // prepended exactly once across three ticks — echoes deduped

    fireEvent.click(document.querySelector('[aria-label="follow"]')!); // toggle off
    await act(async () => void (await vi.advanceTimersByTimeAsync(6000)));
    expect(logCalls(fetchMock).filter((u) => u.includes("limit="))).toHaveLength(3);
  });

  // Spec #321 item 18: the tail honours the committed search, like the server admin page (plan #81) — a follow poll that
  // dropped q/levels would stream every new line into a filtered view.
  it("follow carries the committed q and levels alongside from=<newest ts>; rows outside the search never stream in", async () => {
    const seed: SeedRow[] = [row(10, "error", "dns upstream timeout")];
    const { view, fetchMock } = await openLogs({ [LOG_SEED_KEY]: seed });
    fireEvent.change(view.container.querySelector(".log-console-q")!, { target: { value: "dns" } });
    for (const lv of ["debug", "info", "warn"]) fireEvent.click(document.querySelector(`input[aria-label="level ${lv}"]`)!);
    fireEvent.click(view.container.querySelector(".log-console-search") as HTMLButtonElement);
    await settle();
    expect(rowMsgs(view.container)).toEqual(["dns upstream timeout"]);

    // new lines land after the commit (the same seed array the fake answers from): one inside the search, two outside it
    seed.push(row(40, "error", "dns forwarder failed"), row(50, "info", "dns cache flushed"), row(55, "error", "tun write failed"));

    vi.useFakeTimers(); // after the real-timer settles above; the follow interval lands on the fake clock
    fireEvent.click(document.querySelector('[aria-label="follow"]')!);
    await act(async () => void (await vi.advanceTimersByTimeAsync(2000)));

    const polls = logCalls(fetchMock).filter((u) => u.includes("limit=")); // follow polls are the only limited page requests here
    expect(polls).toHaveLength(1);
    const p = paramsOf(polls[0]);
    expect(p.get("q")).toBe("dns");
    expect(p.get("levels")).toBe("error");
    expect(p.get("from")).toBe(T(10)); // newest-since the newest loaded stamp
    expect(p.get("sort")).toBe("newest");
    expect(p.get("limit")).toBe("200");
    expect(rowMsgs(view.container)).toEqual(["dns forwarder failed", "dns upstream timeout"]);
  });
});

describe("client logs page — download", () => {
  it("download .log fetches /api/logs/download with auth and the committed filters, saving idnet-client-<stamp>.log", async () => {
    const seed = [row(3, "info", "one"), row(4, "warn", "two")];
    const { view, fetchMock } = await openLogs({ [LOG_SEED_KEY]: seed });
    await commitSearch(view.container, "two");

    let downloadName = "";
    let saved: Blob | null = null;
    vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(function (this: HTMLAnchorElement) {
      downloadName = this.download;
    });
    (URL as unknown as Record<string, unknown>).createObjectURL = vi.fn((b: Blob) => {
      saved = b;
      return "blob:client-log";
    });
    const revoke = vi.fn();
    (URL as unknown as Record<string, unknown>).revokeObjectURL = revoke;

    fireEvent.click(document.querySelector("#logs-download")!);
    await waitFor(() => expect(revoke).toHaveBeenCalledWith("blob:client-log"));

    const dl = callsTo(fetchMock, "/api/logs/download");
    expect(dl).toHaveLength(1); // the server-rendered filtered content — not a dump of what happens to be loaded
    expect(((dl[0][1] as RequestInit).headers as Record<string, string>).Authorization).toBe("Bearer t");
    const p = paramsOf(String(dl[0][0]));
    expect([...p.keys()]).toEqual(["q"]); // exactly the committed filters; paging (sort/limit/cursor) never rides along
    expect(p.get("q")).toBe("two");
    expect(downloadName).toMatch(/^idnet-client-\d{4}-\d\d-\d\dT\d\d-\d\d-\d\d-\d{3}Z\.log$/);
    const text = await new Promise<string>((resolve) => { // jsdom's Blob has no .text() — FileReader reads it
      const fr = new FileReader();
      fr.onload = () => resolve(String(fr.result));
      fr.readAsText(saved!);
    });
    expect(text).toContain("two"); // the endpoint's filtered rendering is what lands on disk
    expect(text).not.toContain("one");
  });

  it("a 401 on the attachment bounces to the token gate", async () => {
    const { view, fetchMock } = await openLogs();
    fetchMock.mockImplementation(async (u: string) =>
      String(u).startsWith("/api/logs/download") ? { status: 401, ok: false, statusText: "Unauthorized", json: async () => ({}) } : { status: 200, ok: true, statusText: "OK", json: async () => ({}) },
    );
    fireEvent.click(document.querySelector("#logs-download")!);
    await waitFor(() => expect(view.container.textContent).toContain("token rejected — enter a valid token"));
  });

  it("clicking a console row opens nothing and fires no extra request — the row-detail pane was removed by request", async () => {
    const seed = [row(4, "info", "before one"), row(9, "warn", "boom here"), row(12, "error", "after one")];
    const { view, fetchMock } = await openLogs({ [LOG_SEED_KEY]: seed });
    await commitSearch(view.container, "boom");
    const before = logCalls(fetchMock).length;

    fireEvent.click(view.container.querySelector(".log-console-row") as HTMLElement);
    await settle();

    expect(logCalls(fetchMock).slice(before)).toHaveLength(0); // no context fetch hangs off a row click
    expect(document.querySelector(".log-console-detail")).toBeNull(); // no detail pane anywhere
  });
});

describe("client logs page — native save seam (#99)", () => {
  // The seam is a host prop, so — like the parity test below — the strip renders directly with the CLIENT page's props; the stub saveBlob is
  // what LogsPage's transport.downloadBlob resolves to per environment (true over the Android bridge, false/absent in a browser).
  async function openStrip(saveBlob: (fileName: string, mimeType: string, data: Blob) => Promise<boolean>, toast: (msg: string, isError?: boolean) => void = () => {}) {
    const fetchMock = stubServer({ [LOG_SEED_KEY]: [row(3, "info", "one"), row(4, "warn", "two")] });
    const api = async <T,>(path: string, init?: { method?: string; body?: string }): Promise<T> => (await (await fetch(path, init)).json()) as T;
    const r = render(<LogManagement apiJson={api} fetchBlob={(u) => fetch(u)} toast={toast} hostLabel="client" logFilePrefix="idnet-client" archiveFilePrefix="idnet-client" saveBlob={saveBlob} />);
    await settle(); // the strip's level GET lands
    return { fetchMock, ...r };
  }
  const blobText = (b: Blob): Promise<string> => new Promise((resolve) => { // jsdom's Blob has no .text() — FileReader reads it
    const fr = new FileReader();
    fr.onload = () => resolve(String(fr.result));
    fr.readAsText(b);
  });

  it("a saveBlob resolving true gets the idnet-client-<stamp>.log name, mime and byte-equal body; no object URL, no anchor click", async () => {
    const saved: { name: string; mime: string; blob: Blob }[] = [];
    const saveBlob = vi.fn(async (name: string, mime: string, blob: Blob) => { saved.push({ name, mime, blob }); return true; });
    const { fetchMock } = await openStrip(saveBlob);

    const createObjectURL = vi.fn(() => "blob:must-not-happen");
    (URL as unknown as Record<string, unknown>).createObjectURL = createObjectURL;
    const click = vi.spyOn(HTMLAnchorElement.prototype, "click");

    fireEvent.click(document.querySelector("#logs-download")!);
    await waitFor(() => expect(saveBlob).toHaveBeenCalledTimes(1));

    expect(saved[0].name).toMatch(/^idnet-client-\d{4}-\d\d-\d\dT\d\d-\d\d-\d\d-\d{3}Z\.log$/); // the very name the anchor would have carried
    expect(saved[0].mime).toBe("text/plain"); // the endpoint's type rides along
    expect(await blobText(saved[0].blob)).toBe(`${T(3)} one\n${T(4)} [warn] two\n`); // byte-equal to the fake server's rendered body
    expect(callsTo(fetchMock, "/api/logs/download")).toHaveLength(1); // fetched once through the host's auth'd fetchBlob
    expect(createObjectURL).not.toHaveBeenCalled(); // the WebView-dropped blob: path never runs…
    expect(click).not.toHaveBeenCalled(); // …and nothing is ever clicked
  });

  it("a saveBlob resolving false (browser mode) falls through to the untouched anchor path", async () => {
    const saveBlob = vi.fn(async () => false);
    await openStrip(saveBlob);

    let downloadName = "";
    vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(function (this: HTMLAnchorElement) {
      downloadName = this.download;
    });
    (URL as unknown as Record<string, unknown>).createObjectURL = vi.fn(() => "blob:client-hook-false");
    const revoke = vi.fn();
    (URL as unknown as Record<string, unknown>).revokeObjectURL = revoke;

    fireEvent.click(document.querySelector("#logs-download")!);
    await waitFor(() => expect(revoke).toHaveBeenCalledWith("blob:client-hook-false"));
    expect(saveBlob).toHaveBeenCalledTimes(1);
    expect(downloadName).toMatch(/^idnet-client-.*\.log$/); // object URL → anchor click → revoke, exactly as without the prop
  });

  it("a throwing saveBlob lands in the usual “download failed:” toast — no anchor click", async () => {
    const toasts: string[] = [];
    const saveBlob = vi.fn(async () => {
      throw new Error("bridge down");
    });
    await openStrip(saveBlob, (msg) => void toasts.push(msg));
    const click = vi.spyOn(HTMLAnchorElement.prototype, "click");

    fireEvent.click(document.querySelector("#logs-download")!);
    await waitFor(() => expect(toasts.some((m) => m.startsWith("download failed:") && m.includes("bridge down"))).toBe(true));
    expect(click).not.toHaveBeenCalled();
  });
});
