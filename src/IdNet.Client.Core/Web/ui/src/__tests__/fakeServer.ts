// Shared jsdom fakes for the App-level tests: a fetch that answers /api/* from a canned table (method-agnostic — a PUT
// gets the same body as the GET, which is all the UI reads back) and an EventSource whose frames the test pushes.
import { act, render, waitFor } from "@testing-library/react";
import { createElement } from "react";
import { expect, vi } from "vitest";
import App from "../App";
import { TOKEN_KEY } from "../store";

export const RESPONSES: Record<string, unknown> = {
  "/api/state": { state: "connected", status: "connected", peers: [{ nodeId: "aa11", name: "peer-a", overlayIp: "10.0.0.2" }], appVersion: "1.0" },
  "/api/profiles": { profiles: [{ id: "p1", name: "home", host: "h", tcpPort: 1, udpPort: 2 }], activeId: "p1" },
  "/api/logs": { lines: "first\nsecond" },
  "/api/stats": { rxBps: 0, txBps: 0, ping: null }, // the control-link RTT (plan client-web-ui-server-ping) — null while idle / before the first pong
  "/api/routing": { localSubnets: [], exitNodes: { default: "", rules: [] } },
  "/api/access-rules": { rules: [] },
  "/api/domains": { domains: [] },
  "/api/update": {},
};

export class FakeEventSource {
  static last: FakeEventSource | null = null;
  onopen: (() => void) | null = null;
  onerror: (() => void) | null = null;
  private listeners: Record<string, ((e: MessageEvent) => void)[]> = {};
  constructor(public url: string) {
    FakeEventSource.last = this;
  }
  addEventListener(type: string, fn: (e: MessageEvent) => void) {
    (this.listeners[type] ||= []).push(fn);
  }
  close() {}
  emit(type: string, data: unknown) {
    for (const fn of this.listeners[type] || []) fn({ data: JSON.stringify(data) } as MessageEvent);
  }
}

/** Signs in with a stored token against `overrides` on top of RESPONSES; returns the fetch mock (calls = [path, init]). */
export function stubServer(overrides: Record<string, unknown> = {}) {
  localStorage.clear();
  localStorage.setItem(TOKEN_KEY, "t"); // a stored token signs in on load
  history.replaceState(null, "", "/"); // no #/tab left over from a previous test — every test starts on connection
  const table = { ...RESPONSES, ...overrides };
  const fetchMock = vi.fn(async (path: string, _init?: RequestInit) => {
    void _init; // recorded by the mock for request-body assertions
    return { status: 200, ok: true, statusText: "OK", json: async () => table[path] ?? {} };
  });
  vi.stubGlobal("EventSource", FakeEventSource);
  vi.stubGlobal("fetch", fetchMock);
  return fetchMock;
}

export const settle = () => act(async () => void (await new Promise((r) => setTimeout(r, 20))));

export async function renderAuthed() {
  const view = render(createElement(App));
  await waitFor(() => expect(view.container.querySelector("#app")).not.toBeNull());
  await settle(); // the post-entry fetches (logs, stats, routing, access rules, update) land
  expect(FakeEventSource.last).not.toBeNull();
  return { view, es: FakeEventSource.last! };
}
