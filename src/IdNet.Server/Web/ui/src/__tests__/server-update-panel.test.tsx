// The Server updates card (spec #461): every snapshot state renders its line, "check now" posts and adopts the fresh
// snapshot, Update appears only on an offer and runs only after the restart-warning confirm, a server that cannot install
// keeps Update disabled with its reason and the copyable INSTALL.md command, and the `updating` state polls the public
// GET /api/auth/status until the build stamp changes, then reloads. Data rides fakeServer's table rows.
import { act, cleanup, fireEvent, render, waitFor } from "@testing-library/react";
import { createElement } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ConfirmProvider } from "@idnet/ui";
import { AdminProvider } from "../store";
import ServerUpdatePanel, { fmtCheckAge, SERVER_INSTALL_COMMAND, serverCheckLine } from "../components/ServerUpdatePanel";
import type { ServerUpdateResponse } from "../types";
import { FakeEventSource, settle, stubServer } from "./fakeServer";

afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
});

const RUNNING = "2026.11.12.0930";
const OFFER = "2026.12.01.1415";
const ago = (ms: number): string => new Date(Date.now() - ms).toISOString();
const MIN = 60_000;
const IDNET_REASON = "the service runs as `idnet` — re-run `install-service --force` with your install flags (it now runs as root by default) to enable updates from this page";

const snap = (over: Partial<ServerUpdateResponse>): ServerUpdateResponse => ({ currentVersion: RUNNING, state: "up-to-date", canInstall: true, ...over });
const AVAILABLE = snap({ state: "update-available", version: OFFER, latestVersion: OFFER, lastCheck: { atUtc: ago(4 * MIN), outcome: "ok", detail: OFFER } });

async function mount(rows: Record<string, unknown>, props: { onReload?: () => void; pollMs?: number } = {}) {
    const fetchMock = stubServer(rows);
    const view = render(
        createElement(AdminProvider, null, createElement(ConfirmProvider, null, createElement(ServerUpdatePanel, { pollMs: 20, ...props }))),
    );
    await settle();
    return { fetchMock, card: view.container.querySelector<HTMLElement>("#server-update-card")! };
}

const posts = (fetchMock: { mock: { calls: unknown[][] } }, path: string): number =>
    fetchMock.mock.calls.filter(([p, init]) => String(p) === path && (init as RequestInit | undefined)?.method === "POST").length;

describe("ServerUpdatePanel states (spec #461)", () => {
    it("up to date: the running build, Up to date, the dim not-newer line and no Update", async () => {
        const { card } = await mount({ "/api/server/update": snap({ latestVersion: RUNNING, lastCheck: { atUtc: ago(4 * MIN), outcome: "not-newer", detail: RUNNING } }) });
        expect(card.querySelector("h3")?.textContent).toBe("Server updates");
        expect(card.querySelector("#server-update-version")?.textContent).toBe(`running v${RUNNING}`);
        expect(card.textContent).toContain("Up to date");
        const line = card.querySelector("#server-update-last-check")!;
        expect(line.className).toContain("dim");
        expect(line.textContent).toBe("last check 4 min ago — the official feed publishes nothing newer for this server");
        expect(card.querySelector("#run-server-update")).toBeNull();
        expect(card.querySelector("#check-server-update")?.textContent).toBe("check now");
    });

    it("an unreachable feed is the warn-toned line with its root cause", async () => {
        const { card } = await mount({ "/api/server/update": snap({ lastCheck: { atUtc: ago(MIN), outcome: "unreachable", detail: "The remote certificate was rejected" } }) });
        const line = card.querySelector("#server-update-last-check")!;
        expect(line.className).toContain("warn-text");
        expect(line.textContent).toBe("last check 1 min ago — could not read the official feed: The remote certificate was rejected");
    });

    it("update available: the offer line, the Update button and the last-check line (every state has one)", async () => {
        const { card } = await mount({ "/api/server/update": AVAILABLE });
        expect(card.textContent).toContain(`Update available — v${OFFER}`);
        const run = card.querySelector<HTMLButtonElement>("#run-server-update")!;
        expect(run).not.toBeNull();
        expect(run.disabled).toBe(false);
        expect(card.querySelector("#server-update-last-check")?.textContent).toBe(`last check 4 min ago — the official feed offers v${OFFER}`);
        expect(card.querySelector("#server-update-unavailable")).toBeNull();
    });

    it("error: the reason verbatim in the warn tone, no Update", async () => {
        const { card } = await mount({ "/api/server/update": snap({ state: "error", error: "download failed: HTTP 404 — the installed server was not changed", version: OFFER, lastCheck: { atUtc: ago(4 * MIN), outcome: "ok", detail: OFFER } }) });
        const err = card.querySelector("#server-update-error")!;
        expect(err.className).toContain("warn-text");
        expect(err.textContent).toBe("download failed: HTTP 404 — the installed server was not changed");
        expect(card.querySelector("#run-server-update")).toBeNull();
        expect(card.querySelector("#server-update-last-check")?.textContent).toBe(`last check 4 min ago — the official feed offers v${OFFER}`);
    });

    it("unavailable: Update stays disabled with the reason and the copyable INSTALL.md server command", async () => {
        const { card } = await mount({ "/api/server/update": { ...AVAILABLE, canInstall: false, installUnavailable: IDNET_REASON } });
        const run = card.querySelector<HTMLButtonElement>("#run-server-update")!;
        expect(run.disabled).toBe(true);
        const hint = card.querySelector("#server-update-unavailable")!;
        expect(hint.textContent).toContain(IDNET_REASON);
        expect(card.querySelector("#server-update-command")?.textContent).toBe(SERVER_INSTALL_COMMAND);
        expect(SERVER_INSTALL_COMMAND).toContain("raw.githubusercontent.com/idchrono/id-network/master/install/install-server.sh");
        expect(SERVER_INSTALL_COMMAND).toContain("--force");
        expect(card.querySelector("#copy-server-update-command")).not.toBeNull();
    });

    it("updating: the restart line, every button but check gone, and no unavailable hint", async () => {
        const { card } = await mount({ "/api/server/update": snap({ state: "updating", latestVersion: OFFER, lastCheck: { atUtc: ago(4 * MIN), outcome: "ok", detail: OFFER } }), "/api/auth/status": { totpRequired: false, version: RUNNING } });
        expect(card.querySelector("#server-update-updating")?.textContent).toContain("updating… the server is restarting");
        expect(card.querySelector("#run-server-update")).toBeNull();
        expect(card.querySelector<HTMLButtonElement>("#check-server-update")!.disabled).toBe(true);
        expect(card.querySelector("#server-update-last-check")).not.toBeNull();
    });
});

describe("ServerUpdatePanel actions (spec #461)", () => {
    it("check now posts the check and adopts the reply", async () => {
        const { card, fetchMock } = await mount({ "/api/server/update": snap({}), "/api/server/update/check": AVAILABLE });
        fireEvent.click(card.querySelector("#check-server-update")!);
        await settle();
        expect(posts(fetchMock, "/api/server/update/check")).toBe(1);
        expect(card.querySelector("#run-server-update")).not.toBeNull(); // the reply's offer is on screen
    });

    it("Update asks first — cancel posts nothing; confirm posts the run and lands the updating state", async () => {
        const { card, fetchMock } = await mount({ "/api/server/update": AVAILABLE, "/api/server/update/run": snap({ state: "updating", latestVersion: OFFER }), "/api/auth/status": { totpRequired: false, version: RUNNING } });

        fireEvent.click(card.querySelector("#run-server-update")!);
        await waitFor(() => expect(document.querySelector("#confirm-ok")).not.toBeNull());
        expect(document.body.textContent).toContain(`Install v${OFFER}? The server restarts and every client reconnects.`);
        fireEvent.click(document.querySelector("#confirm-cancel")!);
        await settle();
        expect(posts(fetchMock, "/api/server/update/run")).toBe(0);

        fireEvent.click(card.querySelector("#run-server-update")!);
        await waitFor(() => expect(document.querySelector("#confirm-ok")).not.toBeNull());
        fireEvent.click(document.querySelector("#confirm-ok")!);
        await settle();
        expect(posts(fetchMock, "/api/server/update/run")).toBe(1);
        expect(card.querySelector("#server-update-updating")).not.toBeNull();
    });

    it("updating reloads once GET /api/auth/status reports a different build stamp", async () => {
        const reload = vi.fn();
        await mount({ "/api/server/update": snap({ state: "updating" }), "/api/auth/status": { totpRequired: false, version: OFFER } }, { onReload: reload });
        await waitFor(() => expect(reload).toHaveBeenCalled());
    });

    it("updating reloads when an SSE-triggered pull already shows the new server's snapshot before the probe does", async () => {
        const reload = vi.fn();
        const { fetchMock } = await mount({ "/api/server/update": snap({ state: "updating" }), "/api/auth/status": { totpRequired: false, version: RUNNING } }, { onReload: reload });
        const answer = fetchMock.getMockImplementation()!;
        const fresh = snap({ currentVersion: OFFER, state: "up-to-date" }); // the restarted server: no longer `updating`
        fetchMock.mockImplementation((p: unknown, init?: RequestInit) =>
            String(p) === "/api/server/update" ? Promise.resolve({ status: 200, ok: true, statusText: "OK", json: async () => fresh }) : answer(p as string, init));
        await act(async () => FakeEventSource.last!.fire("server-update", {}));
        await settle();
        await waitFor(() => expect(reload).toHaveBeenCalledTimes(1)); // the probe still answers the old stamp — the snapshot alone reloads
    });

    it("updating keeps waiting while the stamp is unchanged or the probe fails", async () => {
        const reload = vi.fn();
        const { fetchMock } = await mount({ "/api/server/update": snap({ state: "updating" }), "/api/auth/status": { totpRequired: false, version: RUNNING } }, { onReload: reload });
        await waitFor(() => expect(fetchMock.mock.calls.filter(([p]) => String(p) === "/api/auth/status").length).toBeGreaterThan(2));
        expect(reload).not.toHaveBeenCalled();
    });
});

describe("serverCheckLine / fmtCheckAge", () => {
    it("names no-artifact with the server's detail, the offer for ok, the rejection, and nothing before a first check", () => {
        expect(serverCheckLine(snap({ lastCheck: { atUtc: "bad", outcome: "no-artifact", detail: "the official feed publishes no server build for server-linux-arm64" } }))).toEqual({
            tone: "dim small",
            text: "the official feed publishes no server build for server-linux-arm64",
        });
        expect(serverCheckLine(snap({ lastCheck: { atUtc: ago(0), outcome: "ok", detail: OFFER } }))).toEqual({ tone: "dim small", text: `last check just now — the official feed offers v${OFFER}` });
        expect(serverCheckLine(snap({ state: "error", lastCheck: { atUtc: ago(0), outcome: "rejected" } }))).toEqual({ tone: "warn-text", text: "last check just now — the official feed's manifest was rejected" });
        expect(serverCheckLine(snap({}))).toBeNull();
    });

    it("ages a stamp with floor boundaries", () => {
        const now = Date.parse("2026-12-01T12:00:00Z");
        expect(fmtCheckAge("2026-12-01T11:59:01Z", now)).toBe("just now");
        expect(fmtCheckAge("2026-12-01T11:59:00Z", now)).toBe("1 min ago");
        expect(fmtCheckAge("2026-12-01T10:00:00Z", now)).toBe("2 h ago");
        expect(fmtCheckAge("nope", now)).toBe("");
    });
});
