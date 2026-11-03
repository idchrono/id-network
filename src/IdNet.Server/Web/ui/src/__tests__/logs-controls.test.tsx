// Host wiring of the shared LogManagement strip on the server Logs tab (plan #42 task 03): the strip itself is proven in
// log-management.test.tsx; these tests drive it through the real tab + useAdmin() wiring — the level bar talks through the token'd api(),
// "clean older than 7 days" asks in the shared accessible dialog (never a native confirm) BEFORE any POST and toasts through the app's
// toast, and both attachment buttons go through the host's fetchBlob (Bearer token, committed filters, a 401 bounces to the gate).
import { cleanup, fireEvent, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { LOG_SEED_KEY, openLogs, renderAuthed, settle } from "./fakeServer";

afterEach(() => {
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
});
