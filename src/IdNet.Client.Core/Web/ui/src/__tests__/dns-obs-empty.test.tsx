// The DNS-observation tab's idle state (plan state-to-action, task 03): with the engine reporting no resolver yet (the
// stats frame carries no `dns` slice), Routing → DNS observation shows an EmptyState saying observation starts with a
// session instead of the old hidden blank panel; a live `dns` frame replaces it with the health dot, headline, counters
// and the recent names, and the empty state is gone.
import { act, cleanup } from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

/** Signs in, opens Routing and switches to the DNS observation sub-tab — the way a user reaches the panel. */
async function openDnsTab(overrides: Record<string, unknown> = {}) {
  stubServer(overrides); // defaults: connected state, stats GET without a `dns` slice — i.e. idle, no session yet
  const { view, es } = await renderAuthed();
  const c = view.container;
  act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
  await settle();
  act(() => (c.querySelector("#subtab-dns") as HTMLButtonElement).click());
  await settle();
  return { c, es };
}

it("idle: the DNS tab explains that observation starts with a session instead of a hidden blank", async () => {
  const { c } = await openDnsTab();
  expect(c.querySelector("#routing-panel-dns")!.className).not.toMatch("hidden"); // the sub-tab itself is the visible one
  expect(c.querySelector("#dns-obs")).toBeNull(); // no hidden-blank panel in the DOM anymore
  const empty = c.querySelector("#dns-obs-empty");
  expect(empty).not.toBeNull();
  expect(empty!.textContent).toMatch(/session/);
});

it("a live dns slice replaces the empty state with dot / head / counters / recent", async () => {
  // a saved rule in an on group — the applied-rule state the engine observes for, so the live frame reads as observing
  const routing = { localSubnets: [], exitNodes: { default: "", groups: [{ name: "G", gateway: "gw1" }], rules: [{ id: "r1", pattern: "a\\.com", gateway: "gw1", group: "G" }] } };
  const { c, es } = await openDnsTab({ "/api/routing": routing });
  const atUtc = new Date(Date.now() - 4000).toISOString();
  act(() =>
    es.emit("stats", {
      rxBps: 0,
      txBps: 0,
      dns: { mode: "doh", port: 53, redirectInstalled: true, forwardedQueries: 3, failedForwards: 1, mappedNames: 2, recent: [{ domain: "example.com", firstIp: "93.184.216.34", atUtc }] },
    }),
  );
  expect(c.querySelector("#dns-obs-empty")).toBeNull();
  const panel = c.querySelector("#dns-obs");
  expect(panel).not.toBeNull();
  expect(panel!.className).not.toMatch("hidden");
  expect(c.querySelector("#dns-obs-dot")!.getAttribute("style")).toContain("var(--accent)"); // observing → accent
  expect(c.querySelector("#dns-obs-head")!.textContent).toMatch(/^observing.*:53/);
  expect(c.querySelector("#dns-obs-counters")!.textContent).toBe("forwarded 3 · failed 1 · mapped names 2");
  expect(c.querySelector("#dns-obs-recent")!.textContent).toMatch(/example\.com → 93\.184\.216\.34 · \d+s ago/);
});
