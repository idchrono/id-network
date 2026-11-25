// Spec #321 item 16 (server half): a non-200 answer on /api/events (a proxy 502 while the server restarts) makes the browser
// give up on the EventSource for good — readyState CLOSED, no native retry. The store then probes the credential once per
// backoff step through the authenticated api() wrapper and reopens the stream when the probe passes, so live events resume
// without a reload; a probe answered 401 bounces to the gate through the wrapper instead of reconnecting.
import { act, cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { FakeEventSource, renderAuthed } from "./fakeServer";

afterEach(() => {
    vi.useRealTimers();
    cleanup();
    vi.unstubAllGlobals();
});

const EVENT_SOURCE_CLOSED = 2; // EventSource.CLOSED — the fake carries no readyState of its own until a test sets it

/** The browser's terminal failure: readyState CLOSED, then the one error event it still fires. */
function giveUp(es: FakeEventSource): void {
    (es as unknown as { readyState: number }).readyState = EVENT_SOURCE_CLOSED;
    act(() => es.onerror?.());
}

const connText = (root: HTMLElement): string => root.querySelector("#conn")?.textContent ?? "";

const answer = (status: number, body: unknown) => ({ status, ok: status < 300, statusText: String(status), json: async () => body });

/** Routes GET /api/clients — the store's probe — through `probe`, every other path through the fake server as before. */
function probeClientsWith(fetchMock: ReturnType<typeof vi.fn>, probe: () => ReturnType<typeof answer>): void {
    const real = fetchMock.getMockImplementation()!;
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) => (path === "/api/clients" ? probe() : real(path, init)));
}

describe("SSE reconnect after the browser closes the stream", () => {
    it("probes after the backoff, retries a failed probe later, and reopens the stream once the probe passes", async () => {
        const { fetchMock, view } = await renderAuthed();
        const root = view.container;
        const first = FakeEventSource.last!;
        act(() => first.onopen?.());
        expect(connText(root)).toBe("live");

        vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
        let probes = 0;
        probeClientsWith(fetchMock, () => (++probes === 1 ? answer(502, { error: "bad gateway" }) : answer(200, { clients: [] })));
        giveUp(first); // e.g. the reverse proxy answered 502 while the server restarted
        expect(connText(root)).toBe("live data paused — retrying");
        expect(FakeEventSource.last).toBe(first); // nothing reopened before the backoff

        await act(async () => {
            await vi.advanceTimersByTimeAsync(1000); // first backoff step → the probe still meets the 502
        });
        expect(probes).toBe(1);
        expect(FakeEventSource.last).toBe(first); // a failed probe reopens nothing…

        await act(async () => {
            await vi.advanceTimersByTimeAsync(1000);
        });
        expect(probes).toBe(1); // …and the next step waits longer than the first

        await act(async () => {
            await vi.advanceTimersByTimeAsync(1000); // 2 s after the failed probe: the second probe passes
        });
        expect(probes).toBe(2);
        const second = FakeEventSource.last!;
        expect(second).not.toBe(first); // a fresh EventSource on the same credential
        expect(second.url).toBe(first.url);

        act(() => second.onopen?.());
        expect(connText(root)).toBe("live"); // the header tells the truth again
    });

    it("a probe answered 401 ends at the gate and never reopens the stream", async () => {
        const { fetchMock, view } = await renderAuthed();
        const root = view.container;
        const first = FakeEventSource.last!;
        act(() => first.onopen?.());

        vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
        probeClientsWith(fetchMock, () => answer(401, { error: "unauthorized" })); // the token was rotated during the restart
        giveUp(first);
        await act(async () => {
            await vi.advanceTimersByTimeAsync(1000);
        });

        expect(root.querySelector("#app")?.className).toContain("hidden"); // bounced to the gate
        expect(root.querySelector("#gate-error")?.textContent).toBe("token rejected — enter a valid admin token");
        await act(async () => {
            await vi.advanceTimersByTimeAsync(60_000); // no retry loop left running behind the gate
        });
        expect(FakeEventSource.last).toBe(first);
    });
});
