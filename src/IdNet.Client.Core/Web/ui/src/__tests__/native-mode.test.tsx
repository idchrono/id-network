// Native shell mode (plan android-web-ui-parity task 08): window.__IDNET_NATIVE__ = true (injected at document start
// by the Android WebView shell) must (1) bypass the token gate, (2) send no Authorization header, and (3) route live
// events over the JS bridge instead of EventSource — while every desktop test in this suite keeps exercising the real
// EventSource path untouched (they never set the flag; see fakeServer.renderAuthed).
import { act, render, waitFor } from "@testing-library/react";
import { createElement } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import App from "../App";
import { openEventStream } from "../transport";
import { RESPONSES, settle } from "./fakeServer";

interface Call {
  path: string;
  init?: RequestInit;
}

/** jsdom stand-in for the native host: answers /api/* from the shared canned table, records every call's headers,
 *  and accepts the bridge control GETs. Deliberately does NOT store any token — native has none. */
function stubNativeHost() {
  localStorage.clear();
  history.replaceState(null, "", "/");
  const calls: Call[] = [];
  const fetchMock = vi.fn(async (path: string, init?: RequestInit) => {
    calls.push({ path: String(path), init });
    if (String(path).startsWith("/__idnet/")) return { status: 200, ok: true, statusText: "OK", json: async () => ({ ok: true }) };
    const body = RESPONSES[String(path).split("?")[0]] ?? {};
    return { status: 200, ok: true, statusText: "OK", json: async () => body };
  });
  vi.stubGlobal("fetch", fetchMock);
  // Any construction of the desktop transport in native mode is a bug → make it loud.
  vi.stubGlobal(
    "EventSource",
    class {
      constructor(public url: string) {
        throw new Error("desktop EventSource must not be constructed in native mode (url=" + url + ")");
      }
    },
  );
  return calls;
}

const setNative = (on: boolean) => ((window as unknown as Record<string, unknown>).__IDNET_NATIVE__ = on ? true : undefined);
const deliver = (id: number, name: string, data: string) =>
  (window as unknown as { __idnetEsDeliver: (id: number, name: string, data: string) => void }).__idnetEsDeliver(id, name, data);
const idOf = (u: string) => Number(/[?&]id=(\d+)/.exec(u)?.[1]);

afterEach(() => {
  setNative(false);
  delete (window as unknown as Record<string, unknown>).__IDNET_STARTUP_TOAST__;
  localStorage.clear();
  vi.unstubAllGlobals();
});

describe("transport selection", () => {
  it("desktop (no flag): openEventStream returns the environment's real EventSource and fetches nothing", () => {
    const made: string[] = [];
    class FakeES {
      constructor(public url: string) {
        made.push(url);
      }
      addEventListener() {}
      close() {}
    }
    vi.stubGlobal("EventSource", FakeES);
    const fetchMock = vi.fn();
    vi.stubGlobal("fetch", fetchMock);
    const es = openEventStream("/api/events?token=t");
    expect(es).toBeInstanceOf(FakeES);
    expect(made).toEqual(["/api/events?token=t"]); // exactly today's call — desktop behavior untouched
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it("native: bridge opens via /__idnet/es-open, delivers pushed frames, closes via es-close", () => {
    setNative(true);
    const calls = stubNativeHost();
    const got: [string, string][] = [];
    const es = openEventStream("/api/events");
    es.addEventListener("state", (e) => got.push(["state", String(e.data)]));
    es.addEventListener("open", () => got.push(["open", ""]));
    es.addEventListener("error", () => got.push(["error", ""]));
    const openUrl = calls.find((c) => c.path.startsWith("/__idnet/es-open"))?.path;
    expect(openUrl).toBeDefined();
    const id = idOf(openUrl!);
    deliver(id, "__open", "");
    deliver(id, "state", '{"state":"connected"}');
    expect(got).toEqual([
      ["open", ""],
      ["state", '{"state":"connected"}'],
    ]);
    es.close();
    expect(calls.some((c) => c.path === "/__idnet/es-close?id=" + id)).toBe(true);
  });

  it("native: server-side close fires error and the bridge reopens after 3 s unless user-closed", () => {
    vi.useFakeTimers();
    try {
      setNative(true);
      const calls = stubNativeHost();
      let errors = 0;
      const es = openEventStream("/api/events");
      es.addEventListener("error", () => errors++);
      const firstId = idOf(calls.filter((c) => c.path.startsWith("/__idnet/es-open"))[0].path);
      deliver(firstId, "__closed", "");
      expect(errors).toBe(1);
      vi.advanceTimersByTime(2999);
      expect(calls.filter((c) => c.path.startsWith("/__idnet/es-open")).length).toBe(1); // not before the delay…
      vi.advanceTimersByTime(1);
      const opens = calls.filter((c) => c.path.startsWith("/__idnet/es-open")); // …and with a fresh stream id right after (task-04 contract)
      expect(opens.length).toBe(2);
      expect(idOf(opens[1].path)).not.toBe(firstId);
      es.close(); // stop the reconnect timer chain from leaking into later tests
      deliver(idOf(opens[1].path), "__closed", ""); // user-closed → no further reopen scheduled
    } finally {
      vi.useRealTimers();
    }
  });
});

describe("native app shell", () => {
  it("opens straight into the app — no token gate, no Authorization header anywhere, bridge transport only", async () => {
    setNative(true);
    const calls = stubNativeHost();
    const view = render(createElement(App));
    await waitFor(() => expect(view.container.querySelector("#app")).not.toBeNull()); // Gate never renders
    await settle();
    expect(view.container.querySelector("#gate-form")).toBeNull();
    expect(calls.some((c) => c.path === "/api/state")).toBe(true); // session bootstrapped without any token
    for (const c of calls.filter((c) => !c.path.startsWith("/__idnet/"))) {
      const headers = (c.init?.headers ?? {}) as Record<string, string>;
      expect(headers.Authorization ?? null).toBeNull();
    }
    expect(calls.some((c) => c.path.startsWith("/__idnet/es-open"))).toBe(true); // events went over the bridge
    expect(view.container.querySelector("#logout")).toBeNull(); // nothing to change: native has no token
  });

  it("shows and consumes the shell-injected startup toast (join deep-link import)", async () => {
    setNative(true);
    (window as unknown as Record<string, unknown>).__IDNET_STARTUP_TOAST__ = "profile 'task08-phone' imported";
    stubNativeHost();
    const view = render(createElement(App));
    await waitFor(() => expect(view.container.textContent).toContain("profile 'task08-phone' imported"));
    expect((window as unknown as Record<string, unknown>).__IDNET_STARTUP_TOAST__).toBeUndefined(); // consumed once
  });

  it("shows live shell messages on a reused instance and refetches profiles when asked", async () => {
    setNative(true);
    const calls = stubNativeHost();
    const view = render(createElement(App));
    await waitFor(() => expect(view.container.querySelector("#app")).not.toBeNull());
    const before = calls.filter((c) => c.path === "/api/profiles").length;
    act(() => window.dispatchEvent(new CustomEvent("idnet-shell-message", { detail: { message: "profile 'x' imported — press Connect", refreshProfiles: true } })));
    await waitFor(() => expect(view.container.textContent).toContain("profile 'x' imported — press Connect"));
    await settle();
    expect(calls.filter((c) => c.path === "/api/profiles").length).toBeGreaterThan(before); // the natively-imported profile lands in the list
  });

  // Issue #183: the auto-update switch is a desktop control — on the phone "auto" means a pre-download plus the system
  // install prompt (ApkUpdateHost / UpdateFlow), so the shared SPA must not render the switch inside the WebView shell.
  it("renders no auto-update switch while the panel itself still renders", async () => {
    setNative(true);
    stubNativeHost();
    const view = render(createElement(App));
    await waitFor(() => expect(view.container.querySelector("#app")).not.toBeNull());
    await settle();
    const card = view.container.querySelector("#updates-card");
    expect(card).not.toBeNull();
    expect(card!.querySelector("#auto-update-switch")).toBeNull();
    expect(card!.querySelector("#check-update")).not.toBeNull();
  });

  // Spec #237 S1 keeps the two-step flow DESKTOP-ONLY: the phone's single Install rides the host's pre-download + system
  // prompt (its snapshot carries no staged flag at all), so the WebView shell must keep the old one-button card.
  it("keeps the single Install button on a standing offer — Download never renders in the native shell", async () => {
    setNative(true);
    stubNativeHost();
    const previous = RESPONSES["/api/update"];
    RESPONSES["/api/update"] = { state: "update-available", version: "2099.01.01.000000", latestVersion: "2099.01.01.000000", autoUpdate: false }; // the host's own snapshot shape: no staged/downloading fields
    try {
      const view = render(createElement(App));
      await waitFor(() => expect(view.container.querySelector("#app")).not.toBeNull());
      await settle();
      const card = view.container.querySelector("#updates-card")!;
      expect(card.textContent).toContain("Update available");
      expect(card.querySelector("#run-update")?.textContent).toBe("Install"); // the single Install stands exactly as before…
      expect(card.querySelector("#download-update")).toBeNull(); // …and the desktop-only fetch half never appears
    } finally {
      RESPONSES["/api/update"] = previous;
    }
  });
});
