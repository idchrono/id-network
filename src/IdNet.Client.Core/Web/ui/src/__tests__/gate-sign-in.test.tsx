// Spec #321 item 20: the client's sign-in against a host that rejects the token. A 401 on the sign-in probe shows the
// gate's own wording ("token rejected — enter a valid token"), never the wrapper's raw "unauthorized", and a candidate
// token reaches localStorage only once the host accepted it — a bad ?token= link must not erase the token stored earlier.
// Issue #455: only that 401 forgets the stored token. A failure that is NOT a rejection (a restarting host's 503, a
// dropped request) keeps it, says on the gate that it is retrying, and signs in by itself on the 1 s → 30 s ladder; a
// gate submit cancels the pending retry — and one that races an attempt still in flight leaves that attempt stale, so
// its failure schedules no zombie retry. The tests below pin the kept token, the automatic sign-in, the cancel, the
// stale-attempt guard and the ladder's doubling and 30 s cap.
import { act, cleanup, fireEvent, render, waitFor } from "@testing-library/react";
import { createElement } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import App from "../App";
import { TOKEN_KEY } from "../store";
import { settle, stubServer } from "./fakeServer";

afterEach(() => {
  vi.useRealTimers();
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
  localStorage.clear();
});

const unauthorized = { status: 401, ok: false, statusText: "Unauthorized", json: async () => ({ error: "unauthorized" }) };

/** The fake host accepts only `good`: any other bearer gets 401 on every route, like the client's token middleware. */
function hostAccepting(good: string) {
  const fetchMock = stubServer();
  const real = fetchMock.getMockImplementation()!;
  fetchMock.mockImplementation(async (path: string, init?: RequestInit) => {
    const auth = (init?.headers as Record<string, string> | undefined)?.Authorization;
    return auth === "Bearer " + good ? real(path, init) : unauthorized;
  });
  return fetchMock;
}

describe("client sign-in against a rejected token", () => {
  it("a rejected token shows the gate's wording and stores nothing; an accepted one is stored", async () => {
    hostAccepting("good");
    localStorage.removeItem(TOKEN_KEY); // a first visit: nothing stored, the gate shows
    const view = render(createElement(App));
    const root = view.container;
    expect(root.querySelector("#gate")).not.toBeNull();

    fireEvent.change(root.querySelector("#token-input")!, { target: { value: "bad" } });
    fireEvent.submit(root.querySelector("#gate-form")!);
    await waitFor(() => expect(root.querySelector("#gate-error")?.textContent).toBe("token rejected — enter a valid token"));
    expect(localStorage.getItem(TOKEN_KEY)).toBeNull(); // the rejected candidate never reached storage

    fireEvent.change(root.querySelector("#token-input")!, { target: { value: "good" } });
    fireEvent.submit(root.querySelector("#gate-form")!);
    await waitFor(() => expect(root.querySelector("#app")).not.toBeNull());
    expect(localStorage.getItem(TOKEN_KEY)).toBe("good"); // stored once the host accepted it
  });

  it("a bad ?token= link leaves the stored token in place", async () => {
    hostAccepting("good");
    localStorage.setItem(TOKEN_KEY, "good");
    history.replaceState(null, "", "/?token=bad"); // the link's token wins over the stored one at boot
    const view = render(createElement(App));
    const root = view.container;
    await waitFor(() => expect(root.querySelector("#gate-error")?.textContent).toBe("token rejected — enter a valid token"));
    await settle();
    expect(localStorage.getItem(TOKEN_KEY)).toBe("good");
    expect(location.search).toBe(""); // the single-use query param is still dropped from the URL bar
  });

  // Issue #455: the host is only NOT READY (a 503 while it restarts), not rejecting — the stored token must survive and
  // the gate must sign in by itself once the host answers, on the retry ladder. Fails on the pre-#455 code, which forgot
  // the token on any failure (the gate-error line and the stored token below are both wrong there).
  it("a stored token survives a host that is not ready and the gate signs in by itself once it answers", async () => {
    const fetchMock = hostAccepting("good");
    let stateCalls = 0;
    const real = fetchMock.getMockImplementation()!;
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) => {
      if (path === "/api/state" && ++stateCalls === 1) return { status: 503, ok: false, statusText: "Service Unavailable", json: async () => ({ error: "the client is restarting" }) }; // the first probe meets a restarting host
      return real(path, init);
    });
    localStorage.setItem(TOKEN_KEY, "good"); // a stored token signs in on load
    const view = render(createElement(App));
    const root = view.container;
    await waitFor(() => expect(root.querySelector("#gate-error")?.textContent).toBe("cannot reach the client — retrying (the client is restarting)"));
    expect(localStorage.getItem(TOKEN_KEY)).toBe("good"); // …and the token is NOT forgotten — the host is unreachable, not rejecting
    await waitFor(() => expect(root.querySelector("#app")).not.toBeNull(), { timeout: 3000 }); // the ladder retries; the host answers; no input needed
    expect(localStorage.getItem(TOKEN_KEY)).toBe("good"); // still stored once the session landed
  });

  // Issue #455: a 401 IS a rejection — the token is forgotten and NO retry follows (a dead token starts no ladder).
  it("a stored token the host rejects is forgotten and not retried", async () => {
    const fetchMock = hostAccepting("good"); // the host answers 401 to everything but "good"
    let stateCalls = 0;
    const real = fetchMock.getMockImplementation()!;
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) => {
      if (path === "/api/state") stateCalls++;
      return real(path, init);
    });
    localStorage.setItem(TOKEN_KEY, "bad"); // a stored token the host will reject
    const view = render(createElement(App));
    const root = view.container;
    await waitFor(() => expect(root.querySelector("#gate-error")?.textContent).toBe("token rejected — enter a valid token"));
    expect(localStorage.getItem(TOKEN_KEY)).toBeNull(); // the rejected token is forgotten
    expect(stateCalls).toBe(1); // exactly one attempt — a 401 schedules no retry
    await new Promise((r) => setTimeout(r, 1500)); // wait past the first retry step
    expect(stateCalls).toBe(1); // …and still nothing: the rejected token starts no ladder
  });

  // Issue #455: while a retry is pending, a gate submit cancels it — only the submitted token is tried, and a 401 for it
  // leaves the DIFFERENT stored token in place (the "bad ?token= link" rule).
  it("a gate submit cancels the pending retry and only the submitted token is tried", async () => {
    const fetchMock = hostAccepting("good");
    let stateCalls = 0;
    const real = fetchMock.getMockImplementation()!;
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) => {
      if (path === "/api/state" && ++stateCalls === 1) return { status: 503, ok: false, statusText: "Service Unavailable", json: async () => ({ error: "the client is restarting" }) };
      return real(path, init);
    });
    localStorage.setItem(TOKEN_KEY, "good"); // the stored token the first (cancelled) attempt would have kept using
    const view = render(createElement(App));
    const root = view.container;
    await waitFor(() => expect(root.querySelector("#gate-error")?.textContent).toBe("cannot reach the client — retrying (the client is restarting)"));
    fireEvent.change(root.querySelector("#token-input")!, { target: { value: "bad" } }); // …while that retry is pending, the user submits a different token
    fireEvent.submit(root.querySelector("#gate-form")!);
    await waitFor(() => expect(root.querySelector("#gate-error")?.textContent).toBe("token rejected — enter a valid token")); // only "bad" is tried — and rejected
    expect(localStorage.getItem(TOKEN_KEY)).toBe("good"); // the rejected candidate leaves the DIFFERENT stored token in place
    await new Promise((r) => setTimeout(r, 1500)); // past the cancelled retry's step
    expect(root.querySelector("#app")).toBeNull(); // the cancelled retry never fired — the app is still at the gate
    expect(stateCalls).toBe(2); // the 503 probe + the submitted token's 401 — the cancelled retry added nothing
  });

  // Issue #455 (review F1): the cancel above only clears an ALREADY-SCHEDULED timer. A submit that races an attempt
  // still in flight must leave that attempt stale: when its probe finally fails it schedules no retry with the
  // superseded token (a zombie that would re-sign-in, overwrite localStorage) and dispatches no auth-fail (which
  // would kick a landed session back to the gate). The boot probe is held in flight until the test releases it.
  it("a gate submit during an in-flight boot attempt leaves that attempt stale — its failure schedules no zombie retry", async () => {
    const fetchMock = hostAccepting("good");
    let stateCalls = 0;
    let releaseBoot: () => void = () => {};
    const bootHeld = new Promise<void>((resolve) => { releaseBoot = resolve; });
    const real = fetchMock.getMockImplementation()!;
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) => {
      if (path === "/api/state" && ++stateCalls === 1) {
        await bootHeld; // the boot attempt's probe stays in flight — held until the test releases it
        return { status: 503, ok: false, statusText: "Service Unavailable", json: async () => ({ error: "the client is restarting" }) };
      }
      return real(path, init);
    });
    localStorage.setItem(TOKEN_KEY, "good"); // the stored token signs in on load — that attempt is held in flight
    const view = render(createElement(App));
    const root = view.container;
    expect(stateCalls).toBe(1); // the boot probe is in flight (the gate is up while it runs)

    fireEvent.change(root.querySelector("#token-input")!, { target: { value: "bad" } }); // the user submits WHILE the boot attempt is still in flight
    fireEvent.submit(root.querySelector("#gate-form")!);
    await waitFor(() => expect(root.querySelector("#gate-error")?.textContent).toBe("token rejected — enter a valid token")); // only "bad" is tried — and rejected
    expect(stateCalls).toBe(2); // the boot probe (still held) + the submitted token's probe

    releaseBoot(); // the held boot probe now answers 503 — its failure handler must see itself as stale
    await settle(); // the stale attempt's failure handler runs here
    expect(root.querySelector("#gate-error")?.textContent).toBe("token rejected — enter a valid token"); // the stale attempt overwrote no gate line…
    await new Promise((r) => setTimeout(r, 1500)); // …and past the first retry step a zombie would have used
    expect(root.querySelector("#app")).toBeNull(); // no zombie re-signed-in with the old token — still at the gate
    expect(localStorage.getItem(TOKEN_KEY)).toBe("good"); // the stored token untouched
    expect(stateCalls).toBe(2); // the stale attempt scheduled nothing — no third probe
  });

  // Issue #455 (review F5): the guard above covers the FAILURE side — the success side is symmetric. The host accepts the
  // stored token AND the submitted one, so the submitted attempt lands its session while the boot probe is still held;
  // releasing the held probe with a success lets the stale attempt's bootstrapSession resolve — its generation is stale,
  // so it writes no token and the landed session stays exactly where the submit put it.
  it("a gate submit during an in-flight boot attempt leaves that attempt stale — its success writes no token", async () => {
    const fetchMock = stubServer();
    let stateCalls = 0;
    let releaseBoot: () => void = () => {};
    const bootHeld = new Promise<void>((resolve) => { releaseBoot = resolve; });
    const real = fetchMock.getMockImplementation()!;
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) => {
      const auth = (init?.headers as Record<string, string> | undefined)?.Authorization;
      if (auth !== "Bearer good" && auth !== "Bearer fresh") return unauthorized; // the host accepts the stored token AND the submitted one — the success side of the race needs both to answer
      if (path === "/api/state" && ++stateCalls === 1) {
        await bootHeld; // the boot attempt's probe stays in flight — held until the test releases it
      }
      return real(path, init);
    });
    localStorage.setItem(TOKEN_KEY, "good"); // the stored token signs in on load — that attempt is held in flight
    const view = render(createElement(App));
    const root = view.container;
    expect(stateCalls).toBe(1); // the boot probe is in flight (the gate is up while it runs)

    fireEvent.change(root.querySelector("#token-input")!, { target: { value: "fresh" } }); // the user submits WHILE the boot attempt is still in flight
    fireEvent.submit(root.querySelector("#gate-form")!);
    await waitFor(() => expect(root.querySelector("#app")).not.toBeNull()); // the submitted token is accepted — its own attempt lands the session
    expect(localStorage.getItem(TOKEN_KEY)).toBe("fresh"); // the submitted token is stored once the host accepted it

    releaseBoot(); // the held boot probe now answers 200 — the stale attempt's bootstrapSession resolves
    await settle(); // the stale attempt's success handler runs here
    expect(localStorage.getItem(TOKEN_KEY)).toBe("fresh"); // …and writes nothing: the stale token never reaches storage
    expect(root.querySelector("#gate")).toBeNull(); // the landed session stays landed — the stale attempt re-landed nothing and kicked nobody
    await new Promise((r) => setTimeout(r, 1500)); // past the first retry step a zombie would have used
    expect(root.querySelector("#app")).not.toBeNull(); // still in the session
    expect(localStorage.getItem(TOKEN_KEY)).toBe("fresh"); // still the submitted token stored
    expect(stateCalls).toBe(2); // the stale attempt scheduled nothing — no third probe
  });

  // Issue #455 AC2: the ladder is the live stream's own doubling steps — attempts after 1 s, 2 s, 4 s … capped at 30 s.
  // The real-time tests above only ever see the first 1 s step; this fake-timer case (the recipe of
  // sse-reconnect.test.tsx) pins every step's width and the cap.
  it("the retry ladder doubles each step and caps at 30 s", async () => {
    const fetchMock = hostAccepting("good");
    let stateCalls = 0;
    const real = fetchMock.getMockImplementation()!;
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) => {
      if (path === "/api/state") {
        stateCalls++;
        return { status: 503, ok: false, statusText: "Service Unavailable", json: async () => ({ error: "the client is restarting" }) }; // the host never answers — the ladder climbs untouched
      }
      return real(path, init);
    });
    localStorage.setItem(TOKEN_KEY, "good");
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    const view = render(createElement(App));
    const root = view.container;
    await act(async () => { await vi.advanceTimersByTimeAsync(0); }); // the boot attempt fails; the first step (1 s) is scheduled
    expect(stateCalls).toBe(1);
    expect(root.querySelector("#gate-error")?.textContent).toBe("cannot reach the client — retrying (the client is restarting)");

    await act(async () => { await vi.advanceTimersByTimeAsync(1000); }); // attempt 2 at 1 s — the first step
    expect(stateCalls).toBe(2);
    await act(async () => { await vi.advanceTimersByTimeAsync(1000); }); // t = 2 s: the next step waits longer than the first — nothing yet
    expect(stateCalls).toBe(2);
    await act(async () => { await vi.advanceTimersByTimeAsync(1000); }); // attempt 3 at 3 s — the 2 s step
    expect(stateCalls).toBe(3);
    await act(async () => { await vi.advanceTimersByTimeAsync(4000); }); // attempt 4 at 7 s — the 4 s step
    expect(stateCalls).toBe(4);
    await act(async () => { await vi.advanceTimersByTimeAsync(8000); }); // attempt 5 at 15 s — the 8 s step
    expect(stateCalls).toBe(5);
    await act(async () => { await vi.advanceTimersByTimeAsync(16000); }); // attempt 6 at 31 s — the 16 s step
    expect(stateCalls).toBe(6);
    await act(async () => { await vi.advanceTimersByTimeAsync(30000); }); // attempt 7 at 61 s — 16 s doubled would be 32 s; the cap holds it at 30 s
    expect(stateCalls).toBe(7);
    await act(async () => { await vi.advanceTimersByTimeAsync(30000); }); // attempt 8 at 91 s — still capped at 30 s steps
    expect(stateCalls).toBe(8);
  });
});
