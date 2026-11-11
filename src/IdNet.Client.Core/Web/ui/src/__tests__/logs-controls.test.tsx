// Log-management controls on the client Logs page (plan sqlite-storage-and-server-dashboard task 14, mirroring the server admin UI's
// task-11 tests): the level bar loads the effective level + source from GET /api/logs/level at mount and PUTs a JSON body on change
// (adopting the endpoint's answer); while the source is a startup override ("flag"/"env") a warning says it wins again next restart;
// "clean older than 7 days" previews with one bounded query, asks through the shared LogManagement's accessible confirm BEFORE any POST
// (this SPA bans native confirm — modal-confirm.test.tsx scans for it), and toasts the deleted count afterwards; the .gz button fetches
// /api/logs/archive carrying the exact committed console filters. Since plan #42 the strip is the shared LogManagement wired through this
// host's api()/toast/fetch — these drive it through the real App to prove that wiring. Patterns follow logs-page.test.tsx.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { LOG_SEED_KEY, renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
  localStorage.clear(); // LogConsole persists its last committed search — never leak it across tests
});

const paramsOf = (url: string): URLSearchParams => new URLSearchParams(url.includes("?") ? url.slice(url.indexOf("?") + 1) : "");
type FetchMock = ReturnType<typeof stubServer>;
const callsTo = (fetchMock: FetchMock, path: string, method?: string): unknown[][] =>
  fetchMock.mock.calls.filter(([u, init]) => String(u).split("?")[0] === path && (method === undefined || (init as RequestInit | undefined)?.method === method));

const levelSelect = () => document.querySelector<HTMLSelectElement>("#logs-level")!;
const sourceBadge = () => document.querySelector("#logs-level-source");
const cleanBtn = () => document.querySelector<HTMLButtonElement>("#logs-clean")!;

// The console's own controls (ids/labels live in the shared LogConsole.tsx) — used to commit a filtered search like logs-page does.
const qInput = () => document.querySelector<HTMLInputElement>(".log-console-q")!;
const searchBtn = () => document.querySelector(".log-console-search")!;
// exclude hides behind the collapsed "advanced" disclosure (plan #74 task 03) — open it like a user, then fill it.
const openAdvanced = () => {
  const adv = document.querySelector("details.log-console-advanced") as HTMLDetailsElement;
  expect(adv.open).toBe(false); // collapsed by default
  fireEvent.click(adv.querySelector("summary")!);
  return adv;
};

const isoDaysAgo = (days: number): string => new Date(Date.now() - days * 86_400_000).toISOString();

async function openLogs(overrides: Record<string, unknown> = {}) {
  const fetchMock = stubServer({ "/api/logs": { lines: "" }, ...overrides });
  const r = await renderAuthed();
  act(() => (r.view.container.querySelector('[data-page="diagnostics"]') as HTMLButtonElement).click()); // plan #124: Logs is a Diagnostics sub-panel
  act(() => (r.view.container.querySelector('[data-diag-sub="logs"]') as HTMLButtonElement).click());
  await settle(); // the page's mount-time GETs (/api/logs seed + /api/logs/level) land before assertions run
  return { fetchMock, ...r };
}

describe("client logs page — level bar", () => {
  it("loads the effective level and source at mount; changing the select PUTs JSON and adopts the server answer", async () => {
    const { fetchMock } = await openLogs({ "/api/logs/level": { level: "info", source: "settings" } });

    expect(levelSelect()).not.toBeNull(); // GET /api/logs/level answered → the bar renders
    expect(levelSelect().value).toBe("info");
    expect(sourceBadge()?.textContent).toBe("source: settings");
    expect(callsTo(fetchMock, "/api/logs/level").length).toBe(1); // exactly one load GET on mount

    fireEvent.change(levelSelect(), { target: { value: "debug" } });
    await settle();

    const put = callsTo(fetchMock, "/api/logs/level", "PUT");
    expect(put.length).toBe(1); // change fires exactly one PUT…
    expect(JSON.parse(String((put[0][1] as RequestInit).body))).toEqual({ level: "debug" }); // …with the JSON body the endpoint parses
    expect(levelSelect().value).toBe("debug"); // controlled from the endpoint's answer (fake flips live state like StatsLogApi)
    expect(document.body.textContent).toContain("log level → debug"); // toast confirms the applied token
  });

  it("warns that a flag/env startup override wins again next restart — and stays quiet for settings/default sources", async () => {
    await openLogs({ "/api/logs/level": { level: "warn", source: "env" } });
    expect(sourceBadge()?.textContent).toBe("source: env");
    const warn = document.querySelector("#logs-level-warning");
    expect(warn?.textContent).toContain("wins again at the next restart"); // the plan's required wording for hard overrides
    cleanup();

    await openLogs({ "/api/logs/level": { level: "info", source: "settings" } });
    expect(document.querySelector("#logs-level-warning")).toBeNull(); // no override in play → no warning line
  });
});

describe("client logs page — clean older than 7 days", () => {
  const seed = [
    { tsUtc: isoDaysAgo(40), level: "info" as const, message: "old boot" },
    { tsUtc: isoDaysAgo(20), level: "error" as const, message: "old crash" },
    { tsUtc: isoDaysAgo(1), level: "info" as const, message: "recent line" },
  ];

  it("preview query goes out first, and a declined confirm means NO POST ever fires", async () => {
    const { fetchMock } = await openLogs({ [LOG_SEED_KEY]: seed });

    fireEvent.click(cleanBtn());
    await settle();

    const preview = callsTo(fetchMock, "/api/logs").filter(([u]) => String(u).includes("to="));
    expect(preview.length).toBe(1); // one bounded oldest-first preview query over the persisted window…
    const p = paramsOf(String(preview[0][0]));
    expect(Date.parse(p.get("to")!)).toBeCloseTo(Date.now() - 7 * 86_400_000, -3); // …cut at the endpoint's fixed 7-day horizon
    expect(Number(p.get("limit"))).toBeLessThanOrEqual(500); // capped page — never an unbounded read for a dialog

    const msg = document.querySelector("#confirm-message"); // the shared accessible confirm dialog (native dialogs are banned)
    expect(msg).not.toBeNull(); // the operator saw the dialog BEFORE anything destructive could happen
    expect(msg!.textContent).toContain("2"); // doomed count from the preview…
    expect(msg!.textContent).toContain(seed[0].tsUtc); // …plus the oldest line's timestamp
    expect(callsTo(fetchMock, "/api/logs/clean", "POST")).toHaveLength(0); // declined → nothing was deleted yet
    await act(async () => void document.querySelector<HTMLButtonElement>("#confirm-cancel")!.click());
    await settle();
    expect(document.querySelector('[role="dialog"]')).toBeNull();
    expect(callsTo(fetchMock, "/api/logs/clean", "POST")).toHaveLength(0); // declined → still nothing was deleted
  });

  it("an accepted confirm POSTs once and toasts the server's deleted count", async () => {
    const { fetchMock } = await openLogs({ [LOG_SEED_KEY]: seed });

    fireEvent.click(cleanBtn());
    await settle();
    await act(async () => void document.querySelector<HTMLButtonElement>("#confirm-ok")!.click());
    await settle();

    const posts = callsTo(fetchMock, "/api/logs/clean", "POST");
    expect(posts.length).toBe(1); // exactly one clean after the yes…
    expect(document.body.textContent).toContain("deleted 2 log lines older than 7 days"); // …and the fake mirrors the endpoint's count of >7-day rows
  });
});

describe("client logs page — archive download", () => {
  // jsdom ships no URL.createObjectURL/revokeObjectURL — same fakes + anchor-click capture as the server-side controls test.
  afterEach(() => {
    delete (URL as unknown as Record<string, unknown>).createObjectURL;
    delete (URL as unknown as Record<string, unknown>).revokeObjectURL;
  });

  it("fetches /api/logs/archive with auth and the exact committed filters, saving a .log.gz name", async () => {
    const rows = [
      { tsUtc: isoDaysAgo(3), level: "info" as const, message: "one" },
      { tsUtc: isoDaysAgo(2), level: "warn" as const, message: "two" },
    ];
    const { fetchMock } = await openLogs({ [LOG_SEED_KEY]: rows });
    const adv = openAdvanced(); // plan #74 task 03: exclude rides the committed search from behind the disclosure
    fireEvent.change(adv.querySelector<HTMLInputElement>(".log-console-exclude")!, { target: { value: "noise" } });
    fireEvent.change(qInput(), { target: { value: "two" } }); // commit a filtered search so the carried filters are non-trivial
    fireEvent.click(searchBtn());
    await settle();

    let downloadName = "";
    vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(function (this: HTMLAnchorElement) {
      downloadName = this.download;
    });
    const createObjectURL = vi.fn(() => "blob:client-archive");
    const revokeObjectURL = vi.fn();
    (URL as unknown as Record<string, unknown>).createObjectURL = createObjectURL;
    (URL as unknown as Record<string, unknown>).revokeObjectURL = revokeObjectURL;

    fireEvent.click(document.querySelector("#logs-archive")!);
    await settle();

    const ar = callsTo(fetchMock, "/api/logs/archive");
    expect(ar.length).toBe(1); // plain <a href> can't carry auth — fetched with headers…
    expect(((ar[0][1] as RequestInit).headers as Record<string, string>).Authorization).toBe("Bearer t");
    const p = paramsOf(String(ar[0][0]));
    expect(p.get("q")).toBe("two"); // …carrying exactly the committed search's filters…
    expect(p.get("qnot")).toBe("noise"); // …including exclude, entered through the advanced disclosure, under its wire name
    expect(p.has("sort")).toBe(false); // paging never rides on an attachment
    expect(p.has("limit")).toBe(false);
    expect(downloadName.endsWith(".log.gz")).toBe(true); // gzipped sibling naming per task 13
    expect(revokeObjectURL).toHaveBeenCalledWith("blob:client-archive");
  });
});
