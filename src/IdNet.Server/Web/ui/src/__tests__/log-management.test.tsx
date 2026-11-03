// Shared LogManagement strip (plan #42 task 01) rendered directly with host-shaped props over the fakeServer's endpoint mirror: apiJson is
// a thin JSON wrapper on the stubbed fetch (throws the endpoint's {error} text like both hosts' api()), fetchBlob the raw auth'd fetch.
// Proves the parity smoke (equal props → identical markup, so both hosts render the same strip), the accessible clean confirm (cancel = no
// POST, confirm = POST + deleted count), the level PUT + override warning, and the .log download carrying the hash's committed filters only.
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import LogManagement from "@shared/logconsole/LogManagement";
import type { LogManagementProps } from "@shared/logconsole/LogManagement";
import { LOG_SEED_KEY, settle, stubServer } from "./fakeServer";

afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
    window.history.replaceState(null, "", "/");
    delete (URL as unknown as Record<string, unknown>).createObjectURL;
    delete (URL as unknown as Record<string, unknown>).revokeObjectURL;
});

const isoDaysAgo = (days: number): string => new Date(Date.now() - days * 86_400_000).toISOString();
const paramsOf = (url: string): URLSearchParams => new URLSearchParams(url.includes("?") ? url.slice(url.indexOf("?") + 1) : "");
const callsTo = (fetchMock: { mock: { calls: unknown[][] } }, path: string, method?: string): unknown[][] =>
    fetchMock.mock.calls.filter(([u, init]) => String(u).split("?")[0] === path && (method === undefined || (init as RequestInit | undefined)?.method === method));

// The mount-time GET /api/logs/level has landed once the bar is in the DOM — await that instead of a fixed sleep (racy under load).
const levelBarIn = (root: ParentNode = document): Promise<void> =>
    waitFor(() => expect(root.querySelector("#logs-level-bar")).not.toBeNull());

// Host-shaped props over the stubbed fetch — the server host wires the same three functions around its token'd api()/fetch.
function hostProps(toast = vi.fn()): LogManagementProps {
    return {
        apiJson: async <T,>(path: string, init?: { method?: string; body?: string }): Promise<T> => {
            const res = await fetch(path, init);
            if (!res.ok) throw new Error(((await res.json()) as { error?: string })?.error || "HTTP " + res.status);
            return (await res.json()) as T;
        },
        fetchBlob: (url: string) => fetch(url, { headers: { Authorization: "Bearer t" } }),
        toast,
        hostLabel: "server",
        logFilePrefix: "server-logs",
        archiveFilePrefix: "logs",
    };
}

describe("LogManagement — parity smoke", () => {
    it("two renders with equal props produce identical markup with the shared id scheme", async () => {
        stubServer({ "/api/logs/level": { level: "warn", source: "flag" } });
        const props = hostProps();
        const a = render(<LogManagement {...props} />);
        const b = render(<LogManagement {...props} />);
        await levelBarIn(a.container);
        await levelBarIn(b.container);

        expect(a.container.innerHTML).toBe(b.container.innerHTML);
        for (const id of ["logs-management", "logs-level-bar", "logs-level", "logs-level-source", "logs-level-warning", "logs-download", "logs-archive", "logs-clean"])
            expect(a.container.querySelector("#" + id), id).not.toBeNull();
        expect(a.container.querySelector("label[for=logs-level]")?.textContent).toBe("server log level source: flag");
    });
});

describe("LogManagement — clean older than 7 days", () => {
    const seed = [
        { tsUtc: isoDaysAgo(40), level: "info" as const, message: "old boot" },
        { tsUtc: isoDaysAgo(20), level: "error" as const, message: "old crash" },
        { tsUtc: isoDaysAgo(1), level: "info" as const, message: "recent line" },
    ];

    it("previews once, asks through an accessible dialog, and cancel / Escape never POST; focus returns to the trigger", async () => {
        const fetchMock = stubServer({ [LOG_SEED_KEY]: seed });
        const confirmSpy = vi.fn(() => true);
        vi.stubGlobal("confirm", confirmSpy);
        render(<LogManagement {...hostProps()} />);
        await levelBarIn();

        const clean = document.querySelector<HTMLButtonElement>("#logs-clean")!;
        clean.focus();
        const before = Date.now();
        fireEvent.click(clean);
        const dialog = await screen.findByRole("dialog");
        const after = Date.now();
        expect(dialog.getAttribute("aria-modal")).toBe("true");
        expect(screen.getByRole("dialog", { name: "Clean logs" })).toBe(dialog); // labelled by its title
        expect(dialog.textContent).toContain("2 persisted log lines"); // doomed count from the preview…
        expect(dialog.textContent).toContain(seed[0].tsUtc); // …and the oldest doomed line's timestamp
        await waitFor(() => expect(document.activeElement?.id).toBe("logs-confirm-cancel")); // destructive dialog starts on cancel (focused in the mount effect)
        expect(clean.disabled).toBe(true);
        expect(clean.textContent).toBe("checking…");

        const preview = callsTo(fetchMock, "/api/logs").filter(([u]) => String(u).includes("to="));
        expect(preview.length).toBe(1);
        const p = paramsOf(String(preview[0][0]));
        const to = Date.parse(p.get("to")!); // cut at the fixed 7-day horizon, computed at click time (bounded, not a wall-clock tolerance)
        expect(to).toBeGreaterThanOrEqual(before - 7 * 86_400_000);
        expect(to).toBeLessThanOrEqual(after - 7 * 86_400_000);
        expect(p.get("limit")).toBe("500");
        expect(p.has("sort")).toBe(false); // oldest-first default: row 0 is the oldest doomed line

        fireEvent.click(screen.getByText("cancel"));
        await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
        await waitFor(() => expect(document.activeElement).toBe(clean)); // back on the re-enabled trigger
        expect(clean.disabled).toBe(false);

        fireEvent.click(clean);
        await screen.findByRole("dialog");
        fireEvent.keyDown(document, { key: "Escape" });
        await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());

        expect(callsTo(fetchMock, "/api/logs/clean", "POST")).toHaveLength(0);
        expect(confirmSpy).not.toHaveBeenCalled(); // no native confirm anywhere in the flow
    });

    it("confirm POSTs /api/logs/clean once and toasts the deleted count", async () => {
        const fetchMock = stubServer({ [LOG_SEED_KEY]: seed });
        const toast = vi.fn();
        render(<LogManagement {...hostProps(toast)} />);
        await levelBarIn();

        fireEvent.click(document.querySelector("#logs-clean")!);
        await screen.findByRole("dialog");
        fireEvent.click(screen.getByText("delete lines"));
        await waitFor(() => expect(toast).toHaveBeenCalledWith("deleted 2 log lines older than 7 days"));
        expect(callsTo(fetchMock, "/api/logs/clean", "POST")).toHaveLength(1);
    });

    it("nothing older than 7 days toasts instead of asking", async () => {
        const fetchMock = stubServer({ [LOG_SEED_KEY]: [seed[2]] });
        const toast = vi.fn();
        render(<LogManagement {...hostProps(toast)} />);
        await levelBarIn();

        fireEvent.click(document.querySelector("#logs-clean")!);
        await waitFor(() => expect(toast).toHaveBeenCalledWith("no log lines older than 7 days — nothing to delete"));
        await waitFor(() => expect(document.querySelector<HTMLButtonElement>("#logs-clean")!.disabled).toBe(false)); // round trip over
        expect(screen.queryByRole("dialog")).toBeNull();
        expect(callsTo(fetchMock, "/api/logs/clean", "POST")).toHaveLength(0);
    });
});

describe("LogManagement — level bar", () => {
    it("a change PUTs /api/logs/level and adopts the answer; the warning shows only for flag/env sources", async () => {
        const fetchMock = stubServer({ "/api/logs/level": { level: "info", source: "settings" } });
        const toast = vi.fn();
        render(<LogManagement {...hostProps(toast)} />);
        await levelBarIn();
        expect(document.querySelector("#logs-level-warning")).toBeNull();

        fireEvent.change(document.querySelector("#logs-level")!, { target: { value: "debug" } });
        await waitFor(() => expect(toast).toHaveBeenCalledWith("log level → debug"));

        const put = callsTo(fetchMock, "/api/logs/level", "PUT");
        expect(put.length).toBe(1);
        expect(JSON.parse(String((put[0][1] as RequestInit).body))).toEqual({ level: "debug" });
        expect(document.querySelector<HTMLSelectElement>("#logs-level")!.value).toBe("debug");
        expect(document.querySelector("#logs-level-source")?.textContent).toBe("source: settings");
        expect(toast).toHaveBeenCalledWith("log level → debug");
        cleanup();

        for (const source of ["flag", "env"]) {
            stubServer({ "/api/logs/level": { level: "warn", source } });
            render(<LogManagement {...hostProps()} />);
            await levelBarIn();
            expect(document.querySelector("#logs-level-warning")?.textContent).toContain("wins again at the next restart");
            expect(document.querySelector("#logs-level-warning")?.className).toBe("log-mgmt-warning");
            cleanup();
        }
    });

    it("a failed level read keeps the bar hidden", async () => {
        stubServer();
        const props = hostProps();
        render(<LogManagement {...props} apiJson={async <T,>(path: string): Promise<T> => {
            if (path === "/api/logs/level") throw new Error("not found");
            return {} as T;
        }} />);
        await settle(); // nothing observable to await for an absence: the throwing read rejects in a microtask, well inside this tick
        expect(document.querySelector("#logs-level-bar")).toBeNull();
        expect(document.querySelector("#logs-clean")).not.toBeNull(); // the rest of the strip still renders
    });
});

describe("LogManagement — download .log", () => {
    it("fetches /api/logs/download with the hash's committed filters and no paging keys, saving <prefix>-<stamp>.log", async () => {
        const fetchMock = stubServer({ [LOG_SEED_KEY]: [{ tsUtc: isoDaysAgo(1), level: "warn" as const, message: "two" }] });
        window.history.replaceState(null, "", "/#/logs?q=two&levels=warn,error&ci=1&preset=1h&sort=newest");
        let downloadName = "";
        vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(function (this: HTMLAnchorElement) {
            downloadName = this.download;
        });
        const revokeObjectURL = vi.fn();
        (URL as unknown as Record<string, unknown>).createObjectURL = vi.fn(() => "blob:log");
        (URL as unknown as Record<string, unknown>).revokeObjectURL = revokeObjectURL;
        render(<LogManagement {...hostProps()} />);
        await levelBarIn();

        const before = Date.now();
        fireEvent.click(document.querySelector("#logs-download")!);
        await waitFor(() => expect(revokeObjectURL).toHaveBeenCalledWith("blob:log")); // the whole fetch → blob → click → revoke chain ran
        const after = Date.now();

        const dl = callsTo(fetchMock, "/api/logs/download");
        expect(dl.length).toBe(1);
        expect(((dl[0][1] as RequestInit).headers as Record<string, string>).Authorization).toBe("Bearer t");
        const p = paramsOf(String(dl[0][0]));
        expect(p.get("q")).toBe("two");
        expect(p.get("levels")).toBe("warn,error");
        expect(p.get("ci")).toBe("1");
        const from = Date.parse(p.get("from")!); // the 1h preset resolved to concrete bounds at click time
        expect(from).toBeGreaterThanOrEqual(before - 3_600_000);
        expect(from).toBeLessThanOrEqual(after - 3_600_000);
        expect(p.has("sort") || p.has("limit") || p.has("cursor")).toBe(false);
        expect(downloadName).toMatch(/^server-logs-\d{4}-\d{2}-\d{2}T\d{2}-\d{2}-\d{2}-\d{3}Z\.log$/);
    });
});
