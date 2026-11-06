// Host wiring of the shared LogManagement strip on the server Logs tab (plan #42 task 03): the strip itself is proven in
// log-management.test.tsx; these tests drive it through the real tab + useAdmin() wiring — the level bar talks through the token'd api(),
// "clean older than 7 days" asks in the shared accessible dialog (never a native confirm) BEFORE any POST and toasts through the app's
// toast, and both attachment buttons go through the host's fetchBlob (Bearer token, committed filters, a 401 bounces to the gate).
import { act, cleanup, fireEvent, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ADMIN_TOKEN, expireSession, LOG_SEED_KEY, openLogs, renderAtGate, renderAuthed, settle, VALID_CODE } from "./fakeServer";

afterEach(() => {
    vi.useRealTimers(); // the follow-tail tests run on a fake clock — restore before the next test's settle(), like the client console suite
    vi.restoreAllMocks(); // anchor-click spy from the archive test
    delete (URL as unknown as Record<string, unknown>).createObjectURL; // object-URL fakes are assigned, not spied — drop any leak
    delete (URL as unknown as Record<string, unknown>).revokeObjectURL;
    cleanup();
    vi.unstubAllGlobals();
});

const paramsOf = (url: string): URLSearchParams => new URLSearchParams(url.includes("?") ? url.slice(url.indexOf("?") + 1) : "");
const callsTo = (fetchMock: { mock: { calls: unknown[][] } }, path: string, method?: string): unknown[][] =>
    fetchMock.mock.calls.filter(([u, init]) => String(u).split("?")[0] === path && (method === undefined || (init as RequestInit | undefined)?.method === method));

const levelSelect = () => document.querySelector<HTMLSelectElement>("#logs-level")!;
const cleanBtn = () => document.querySelector<HTMLButtonElement>("#logs-clean")!;
// The mount-time GET /api/logs/level has landed once the bar is in the DOM.
const levelBarIn = (): Promise<void> => waitFor(() => expect(document.querySelector("#logs-level-bar")).not.toBeNull());

// The console's own controls (ids/labels live in LogConsole.tsx) — used to commit a filtered search like logs-modal.test.tsx does.
const qInput = () => document.querySelector('input[aria-label="contains"]')!;
const searchBtn = () => document.querySelector(".log-console-search")!;

const isoDaysAgo = (days: number): string => new Date(Date.now() - days * 86_400_000).toISOString();

describe("logs page — level bar", () => {
    it("labels the bar for the server and PUTs a change through the token'd api(), adopting the server answer", async () => {
        const { fetchMock } = await renderAuthed({ "/api/logs": { entries: [], truncated: false }, "/api/logs/level": { level: "info", source: "settings" } });
        await openLogs();
        await levelBarIn();

        expect(document.querySelector('label[for="logs-level"]')!.textContent).toContain("server log level"); // hostLabel="server"
        expect(callsTo(fetchMock, "/api/logs/level")).toHaveLength(1); // exactly one load GET on mount

        fireEvent.change(levelSelect(), { target: { value: "debug" } });
        await waitFor(() => expect(levelSelect().value).toBe("debug")); // controlled from the server's answer

        const put = callsTo(fetchMock, "/api/logs/level", "PUT");
        expect(put).toHaveLength(1);
        expect(((put[0][1] as RequestInit).headers as Record<string, string>).Authorization).toBe("Bearer t"); // api() carries the token
        expect(JSON.parse(String((put[0][1] as RequestInit).body))).toEqual({ level: "debug" });
        await waitFor(() => expect(document.body.textContent).toContain("log level → debug")); // the app's own toast
    });
});

describe("logs page — clean older than 7 days", () => {
    const seed = [
        { tsUtc: isoDaysAgo(40), level: "info" as const, message: "old boot" },
        { tsUtc: isoDaysAgo(20), level: "error" as const, message: "old crash" },
        { tsUtc: isoDaysAgo(1), level: "info" as const, message: "recent line" },
    ];

    it("cancel in the shared dialog means NO POST ever fires — and no native confirm is used", async () => {
        const confirmSpy = vi.fn(() => true);
        vi.stubGlobal("confirm", confirmSpy); // would let a stray native confirm() delete — it must never be called
        const { fetchMock } = await renderAuthed({ "/api/logs": { entries: [], truncated: false }, [LOG_SEED_KEY]: seed });
        await openLogs();
        await levelBarIn();

        fireEvent.click(cleanBtn());
        const dialog = await screen.findByRole("dialog", { name: "Clean logs" });
        expect(dialog.textContent).toContain("2 persisted log lines"); // the preview's doomed count, shown BEFORE anything destructive

        fireEvent.click(screen.getByText("cancel"));
        await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
        await waitFor(() => expect(cleanBtn().disabled).toBe(false)); // round trip over

        expect(callsTo(fetchMock, "/api/logs/clean", "POST")).toHaveLength(0);
        expect(confirmSpy).not.toHaveBeenCalled();
    });

    it("confirm in the shared dialog POSTs once and toasts the server's deleted count", async () => {
        const { fetchMock } = await renderAuthed({ "/api/logs": { entries: [], truncated: false }, [LOG_SEED_KEY]: seed });
        await openLogs();
        await levelBarIn();

        fireEvent.click(cleanBtn());
        await screen.findByRole("dialog", { name: "Clean logs" });
        fireEvent.click(screen.getByText("delete lines"));

        await waitFor(() => expect(document.body.textContent).toContain("deleted 2 log lines older than 7 days")); // the fake mirrors the endpoint's >7-day count
        expect(callsTo(fetchMock, "/api/logs/clean", "POST")).toHaveLength(1);
    });
});

describe("logs page — follow tail", () => {
    // Plan #81: follow must honour the COMMITTED search and a failing tail must say so. The real kit <LogConsole> drives the real host
    // pollNewer through the fake endpoint's filter mirror, so a follow request that drops levels/q would genuinely stream the filtered
    // rows back into the view — the assertions below are computed by the fake server, not by hand.
    const T = (sec: number): string => new Date(Date.UTC(2026, 9, 19, 12, 0, sec)).toISOString(); // stable stamps
    const rowsWith = (text: string): Element[] => // console rows whose combined text contains text (mark-split-safe)
        Array.from(document.querySelectorAll(".log-console-row")).filter((el) => el.textContent?.includes(text));
    const followNotice = (): Element | null => document.querySelector(".log-console-tailpaused");
    // The seed array is the very reference stubServer answers /api/logs?<filters> from — typed so a test can append "new" lines to it.
    type SeedRow = { tsUtc: string; level: "info" | "warn" | "error"; message: string };

    // Commit a levels=warn + q=disk search through the console's own controls, like an admin does.
    async function commitWarnDiskSearch(): Promise<void> {
        fireEvent.change(qInput(), { target: { value: "disk" } });
        for (const lv of ["debug", "info", "error"]) fireEvent.click(document.querySelector(`input[aria-label="level ${lv}"]`)!);
        fireEvent.click(searchBtn());
        await settle();
    }

    it("follow carries the committed levels/q alongside from/sort/limit and never prepends rows outside the filter", async () => {
        const seed: SeedRow[] = [{ tsUtc: T(10), level: "warn", message: "disk 80% full" }];
        const { fetchMock } = await renderAuthed({ [LOG_SEED_KEY]: seed });
        await openLogs();
        await commitWarnDiskSearch();

        // The fake server "appends" log lines after the commit (same seed array reference it answers from): one row that matches the
        // committed search and two outside it — all NEWER than the anchor, so only the committed filters keep them out of the tail.
        seed.push({ tsUtc: T(40), level: "warn", message: "disk 99% full" }); // matches both filters → must stream in
        seed.push({ tsUtc: T(50), level: "info", message: "disk quota rechecked" }); // wrong level — must never appear
        seed.push({ tsUtc: T(55), level: "warn", message: "cache eviction burst" }); // misses q — must never appear

        vi.useFakeTimers(); // after the real-timer settles above; the follow interval lands on the fake clock
        fireEvent.click(screen.getByLabelText("follow"));
        await act(async () => { await vi.advanceTimersByTimeAsync(2000); });

        const follows = callsTo(fetchMock, "/api/logs").filter(([u]) => String(u).includes("limit=")); // only the poll path sends limit
        expect(follows.length).toBeGreaterThanOrEqual(1);
        const p = paramsOf(String(follows[0][0]));
        expect(p.get("levels")).toBe("warn"); // the follow request carries the committed filters…
        expect(p.get("q")).toBe("disk"); // …exactly like the committed page request, alongside:
        expect(p.get("from")).toBe(T(10)); // `from` advanced to the poll anchor (newest loaded stamp)
        expect(p.get("sort")).toBe("newest");
        expect(p.get("limit")).toBe("200");

        expect(rowsWith("disk 99% full")).toHaveLength(1); // the matching new row streams into the filtered view
        expect(rowsWith("disk quota rechecked")).toHaveLength(0); // rows outside the committed filter are never prepended…
        expect(rowsWith("cache eviction burst")).toHaveLength(0); // …even when their timestamps are newer
        expect(followNotice()).toBeNull(); // healthy tail → no pause notice
    });

    it("two consecutive failed polls render “tail paused — retrying…”; the next success drops it and rows stream again", async () => {
        const seed: SeedRow[] = [{ tsUtc: T(10), level: "warn", message: "disk 80% full" }];
        const { fetchMock } = await renderAuthed({ [LOG_SEED_KEY]: seed });
        await openLogs();
        await commitWarnDiskSearch();
        seed.push({ tsUtc: T(40), level: "warn", message: "disk 99% full" }); // arrives on the first healthy poll

        // Fail ONLY follow polls — the poll path is the sole /api/logs caller that sends limit= (paged requests never do).
        let pollFail = false;
        vi.stubGlobal("fetch", vi.fn(async (path: string | URL, init?: RequestInit) => {
            if (pollFail && String(path).includes("limit=")) throw new Error("poll boom"); // like a dropped connection: api() rejects
            return fetchMock(path, init);
        }));

        vi.useFakeTimers();
        fireEvent.click(screen.getByLabelText("follow"));
        await act(async () => { await vi.advanceTimersByTimeAsync(2000); });
        expect(rowsWith("disk 99% full")).toHaveLength(1); // a healthy tail streams…
        expect(followNotice()).toBeNull(); // …and says nothing

        pollFail = true;
        await act(async () => { await vi.advanceTimersByTimeAsync(2000); }); // failure #1 — transient, stays quiet
        expect(followNotice()).toBeNull();
        await act(async () => { await vi.advanceTimersByTimeAsync(2000); }); // failure #2 — a frozen tail now admits it
        expect(followNotice()?.textContent).toContain("tail paused — retrying…");
        expect(document.querySelector(".log-console-error")?.textContent).toBe(""); // the tail's own line, not the paged-error slot

        pollFail = false;
        seed.push({ tsUtc: T(50), level: "warn", message: "disk 100% full" });
        await act(async () => { await vi.advanceTimersByTimeAsync(2000); }); // the next success clears the notice…
        expect(followNotice()).toBeNull();
        expect(rowsWith("disk 100% full")).toHaveLength(1); // …and rows stream again
    });
});

describe("logs page — attachments", () => {
    it("download .gz fetches /api/logs/archive with the Bearer token and the committed filters, saving logs-<stamp>.log.gz", async () => {
        const rows = [
            { tsUtc: isoDaysAgo(3), level: "info" as const, message: "one" },
            { tsUtc: isoDaysAgo(2), level: "warn" as const, message: "two" },
        ];
        const { fetchMock } = await renderAuthed({ "/api/logs": { entries: [], truncated: false }, [LOG_SEED_KEY]: rows });
        await openLogs();

        fireEvent.change(qInput(), { target: { value: "two" } }); // commit a filtered search so the carried filters are non-trivial
        fireEvent.click(searchBtn());
        await settle();

        let downloadName = "";
        vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(function (this: HTMLAnchorElement) {
            downloadName = this.download;
        });
        const revokeObjectURL = vi.fn();
        (URL as unknown as Record<string, unknown>).createObjectURL = vi.fn(() => "blob:server-archive");
        (URL as unknown as Record<string, unknown>).revokeObjectURL = revokeObjectURL;

        fireEvent.click(document.querySelector("#logs-archive")!);
        await waitFor(() => expect(revokeObjectURL).toHaveBeenCalledWith("blob:server-archive"));

        const ar = callsTo(fetchMock, "/api/logs/archive");
        expect(ar).toHaveLength(1);
        expect(((ar[0][1] as RequestInit).headers as Record<string, string>).Authorization).toBe("Bearer t");
        expect(paramsOf(String(ar[0][0])).get("q")).toBe("two");
        expect(downloadName).toMatch(/^logs-.+\.log\.gz$/); // archiveFilePrefix="logs"
    });

    it("a 401 on an attachment bounces to the gate with the token-rejected reason and saves nothing", async () => {
        const { fetchMock } = await renderAuthed({ "/api/logs": { entries: [], truncated: false } });
        await openLogs();

        const createObjectURL = vi.fn(() => "blob:never");
        (URL as unknown as Record<string, unknown>).createObjectURL = createObjectURL;
        vi.stubGlobal(
            "fetch",
            vi.fn(async (path: string | URL, init?: RequestInit) =>
                String(path).startsWith("/api/logs/download") ? ({ status: 401, ok: false, json: async () => ({}) } as Response) : fetchMock(path, init),
            ),
        ); // the server rejects the stored token on the attachment route only

        fireEvent.click(document.querySelector("#logs-download")!);

        await waitFor(() => expect(document.querySelector("#gate-error")?.textContent).toBe("token rejected — enter a valid admin token"));
        expect(document.querySelector("#app")?.className).toContain("hidden");
        expect(createObjectURL).not.toHaveBeenCalled();
    });

    it("with 2FA on and the session expired, the attachment 401 says the session expired — never that the token was rejected", async () => {
        const { view } = await renderAtGate({ requireTotp: true }); // the fake server runs the real central session gate on /api/*
        const root = view.container;
        fireEvent.change(root.querySelector("#token-input")!, { target: { value: ADMIN_TOKEN } });
        fireEvent.change(root.querySelector("#code-input")!, { target: { value: VALID_CODE } });
        fireEvent.submit(root.querySelector("#gate-form") as HTMLFormElement);
        await settle(); // logged in: the SESSION credential is stored, the app opens
        await openLogs();

        expireSession(); // the sliding TTL runs out while the admin browses the Logs tab
        const createObjectURL = vi.fn(() => "blob:never");
        (URL as unknown as Record<string, unknown>).createObjectURL = createObjectURL;

        fireEvent.click(document.querySelector("#logs-download")!); // the raw Bearer fetch now rides a dead session → real 401

        await waitFor(() => expect(document.querySelector("#gate-error")?.textContent).toBe("session expired — sign in again"));
        expect(document.body.textContent).not.toContain("token rejected"); // the admin token is fine — retyping it could never help
        expect(document.querySelector("#app")?.className).toContain("hidden"); // same gate bounce as always
        expect(createObjectURL).not.toHaveBeenCalled(); // the strip stops — nothing is saved
    });
});
