// Render isolation for the selector store: the authed app shell runs against a mocked fetch + EventSource and SSE frames
// are pushed through the real App wiring. Every page is wrapped in a <Profiler> that counts its commits (the page AND
// everything under it); the heavy routing cards count their OWN render calls (a card's children, e.g. the capture
// table's live counter badge, are not the card). A `stats` frame must not re-render pages or cards that don't render
// stats (the rule editor and the capture table included); a `log` line must re-render only the Logs page. Plan
// exit-node-picker-in-connection-card mounted the exit-node picker (ExitNodeSetting) INSIDE the Connection card: the card's DNS line
// must not drag the picker into its renders, and a state frame the picker follows must not re-render the card.
import { act, cleanup } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { ComponentType, ReactNode } from "react";
import { createStore, shallowEqual } from "../store";
import { renderAuthed, settle, stubServer } from "./fakeServer";

const { renders, ctxSeen, wrap, wrapSelf } = vi.hoisted(() => {
  const renders: Record<string, number> = {};
  const ctxSeen = new Set<unknown>(); // every ClientCtx value any page wrapper ever observed
  // eslint-disable-next-line @typescript-eslint/no-explicit-any -- wraps page AND card modules, whatever their props
  const wrap = async (id: string, mod: { default: ComponentType<any> }) => {
    const { Profiler, createElement } = await import("react");
    const { useClient } = await import("../client");
    const Inner = mod.default;
    const Counted = (props: object) => {
      ctxSeen.add(useClient()); // a changed context value would re-render this wrapper and land here
      return createElement(Profiler, { id, onRender: () => void (renders[id] = (renders[id] || 0) + 1) }, createElement(Inner, props));
    };
    return { ...mod, default: Counted };
  };
  // card granularity: count each call of the card's own function — it runs inside the wrapper, so its hooks are the wrapper's
  // eslint-disable-next-line @typescript-eslint/no-explicit-any -- any card, whatever its props
  const wrapSelf = async (id: string, mod: { default: (props: any) => ReactNode }) => {
    const Inner = mod.default;
    const Counted = (props: object) => {
      renders[id] = (renders[id] || 0) + 1;
      return Inner(props);
    };
    return { ...mod, default: Counted };
  };
  return { renders, ctxSeen, wrap, wrapSelf };
});

vi.mock("../pages/ConnectionPage", async (orig) => wrap("connection", await orig()));
vi.mock("../pages/DnsPage", async (orig) => wrap("dns", await orig())); // plan web-ui-dns-updates-pages: the moved cards keep their isolation coverage in their new homes
vi.mock("../pages/RoutingPage", async (orig) => wrap("routing", await orig()));
vi.mock("../pages/FirewallPage", async (orig) => wrap("firewall", await orig()));
vi.mock("../pages/StatisticsPage", async (orig) => wrap("statistics", await orig()));
vi.mock("../pages/UpdatesPage", async (orig) => wrap("updates", await orig()));
vi.mock("../pages/LogsPage", async (orig) => wrap("logs", await orig()));
vi.mock("../pages/routing/ExitRulesEditor", async (orig) => wrapSelf("exitRules", await orig()));
vi.mock("../pages/routing/AppGroupsEditor", async (orig) => wrapSelf("appGroups", await orig())); // plan traffic-rules-app-groups: the Traffic rules sub-tab's other editor
vi.mock("../pages/routing/CaptureTable", async (orig) => wrapSelf("capture", await orig()));
vi.mock("../pages/routing/DnsObservationPanel", async (orig) => wrapSelf("dnsObs", await orig()));
vi.mock("../pages/connection/StatusHero", async (orig) => wrapSelf("hero", await orig()));
vi.mock("../pages/connection/ProfilesTable", async (orig) => wrapSelf("profiles", await orig()));
vi.mock("../pages/connection/ConnectionCard", async (orig) => wrapSelf("connCard", await orig()));
vi.mock("../pages/connection/ExitNodeSetting", async (orig) => wrapSelf("exitNode", await orig()));
vi.mock("../components/Sparkline", async (orig) => wrapSelf("sparkline", await orig()));

const reset = () => Object.keys(renders).forEach((k) => delete renders[k]);
const count = (id: string) => renders[id] || 0;

beforeEach(() => {
  stubServer({
    // a non-empty editor and capture list, so "not re-rendered" is not vacuous
    "/api/routing": { localSubnets: [], exitNodes: { default: "", groups: [{ name: "G", gateway: "gw1" }], rules: [{ id: "r1", pattern: "a.com", gateway: "gw1", group: "G" }, { id: "r2", pattern: "b.com", gateway: "gw2" }] } },
    "/api/domains": { domains: [{ domain: "x.example.com", count: 3, firstSeenUtc: "2026-01-01T00:00:00Z", lastSeenUtc: "2026-01-01T00:00:01Z", suggestedPattern: "x", domainGroup: "example.com", groupSuggestedPattern: "e" }] },
  });
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  reset();
  ctxSeen.clear();
});

describe("render isolation", () => {
  it("a stats frame re-renders Statistics but not Logs or Firewall", async () => {
    const { es } = await renderAuthed();
    reset();
    act(() => es.emit("stats", { rxBps: 100, txBps: 200, cumulative: { rxBytes: 1 } }));
    expect(count("statistics")).toBeGreaterThan(0); // sanity: the frame did land
    expect(count("logs")).toBe(0);
    expect(count("firewall")).toBe(0);
    expect(count("dns")).toBe(0); // plan web-ui-dns-updates-pages: a stats frame must not commit the two new pages either
    expect(count("updates")).toBe(0);
  });

  it("a stats frame re-renders neither the exit-rules editor, the app groups editor nor the capture table", async () => {
    const { view, es } = await renderAuthed();
    act(() => (view.container.querySelector('[data-page="routing"]') as HTMLButtonElement).click()); // the poll needs Routing's Capture sub-tab now…
    act(() => (view.container.querySelector('[data-routing-sub="capture"]') as HTMLButtonElement).click()); // …which starts it
    await settle();
    act(() => (view.container.querySelector('#exit-rules tr.er-group button[aria-expanded]') as HTMLButtonElement).click()); // unfold G — member rows are hidden by default now…
    expect(view.container.querySelectorAll("#exit-rules .er-pattern")).toHaveLength(1); // …sanity: the cards have content (the legacy ungrouped row never renders at all)
    expect(view.container.querySelectorAll("#capture-table .cap-member")).toHaveLength(1);
    reset();
    act(() => es.emit("stats", { rxBps: 100, txBps: 200, dns: { mode: "doh", forwardedQueries: 5, capturedDomainCount: 1 } }));
    expect(count("statistics")).toBeGreaterThan(0); // allowed: it renders stats
    expect(count("dnsObs")).toBeGreaterThan(0); // allowed — and proves the card counters do see card renders
    expect(count("exitRules")).toBe(0);
    expect(count("appGroups")).toBe(0); // plan traffic-rules-app-groups: the app groups editor ignores stats frames too
    expect(count("capture")).toBe(0);
    expect(view.container.querySelector("#capture-count")?.textContent).toBe("1"); // the badge did update, outside the table
  });

  it("a live stats frame re-renders the hero's rates + sparklines, not the hero itself or the profile table", async () => {
    const { view, es } = await renderAuthed();
    const session = { uptimeSec: 1, rxBytes: 0, txBytes: 0, rxPackets: 0, txPackets: 0 };
    act(() => es.emit("stats", { rxBps: 10, txBps: 20, session }));
    reset();
    act(() => es.emit("stats", { rxBps: 100, txBps: 200, session }));
    expect(count("sparkline")).toBeGreaterThan(0); // the ring grew — both sparklines (hero + Statistics) follow it
    expect(view.container.querySelector("#hero-rates")?.textContent).toContain("100 B/s"); // the rates did update
    expect(view.container.querySelector("#hero-spark")).not.toBeNull();
    expect(count("hero")).toBe(0);
    expect(count("profiles")).toBe(0);
  });

  it("a stats frame re-renders the hero's ping badge, not the hero itself or other pages", async () => {
    const { view, es } = await renderAuthed();
    expect(view.container.querySelector("#hero-ping")).toBeNull(); // idle — no session, no ping badge
    const session = { uptimeSec: 1, rxBytes: 0, txBytes: 0, rxPackets: 0, txPackets: 0 };
    act(() => es.emit("stats", { rxBps: 10, txBps: 20, session, ping: { lastMs: 42 } }));
    expect(view.container.querySelector("#hero-ping")?.textContent).toBe("42 ms");
    expect(view.container.querySelector("#hero-ping")?.getAttribute("title")).toBe("control-link round trip to the server"); // no atUtc — no age to show
    reset();
    act(() => es.emit("stats", { rxBps: 100, txBps: 200, session, ping: { lastMs: 44, avgMs: 45, jitterMs: 3 } }));
    expect(view.container.querySelector("#hero-ping")?.textContent).toBe("44 ms · avg 45 ±3"); // the badge did update
    expect(count("hero")).toBe(0);
    expect(count("profiles")).toBe(0);
    expect(count("logs")).toBe(0);
    expect(count("firewall")).toBe(0);
  });

  it("the ping badge shows last alone before 2 samples, the aggregates once they exist, and hides without a ping", async () => {
    const { view, es } = await renderAuthed();
    const session = { uptimeSec: 1, rxBytes: 0, txBytes: 0, rxPackets: 0, txPackets: 0 };
    act(() => es.emit("stats", { rxBps: 0, txBps: 0, session }));
    expect(view.container.querySelector("#hero-ping")).toBeNull(); // live session, no pong yet
    act(() => es.emit("stats", { rxBps: 0, txBps: 0, session, ping: { lastMs: 42, atUtc: new Date(Date.now() - 12_000).toISOString() } }));
    const badge = view.container.querySelector("#hero-ping");
    expect(badge?.textContent).toBe("42 ms"); // fewer than 2 samples — last alone
    expect(badge?.getAttribute("title")).toMatch(/^control-link round trip to the server — measured 1[2-9] s ago$/); // the sample age
    act(() => es.emit("stats", { rxBps: 0, txBps: 0, session, ping: { lastMs: 42, avgMs: 45, jitterMs: 3, atUtc: new Date().toISOString() } }));
    expect(view.container.querySelector("#hero-ping")?.textContent).toBe("42 ms · avg 45 ±3"); // aggregates landed
    act(() => es.emit("stats", { rxBps: 0, txBps: 0 })); // idle again — the session is gone
    expect(view.container.querySelector("#hero-ping")).toBeNull();
  });

  it("a stats frame that changes the Connection card's DNS line does not re-render the exit-node picker inside it", async () => {
    const { view, es } = await renderAuthed();
    expect(view.container.querySelector(".conn-settings #gateway-select")).not.toBeNull(); // sanity: the picker is mounted in the card
    act(() => es.emit("stats", { rxBps: 1, dns: { dnsMode: "system" } }));
    reset();
    act(() => es.emit("stats", { rxBps: 2, dns: { dnsMode: "direct-doh", dohProvider: "quad9", port: 5353 } }));
    expect(view.container.querySelector("#dns-mode-line")?.textContent).toContain("quad9"); // the line did change…
    expect(count("connCard")).toBeGreaterThan(0); // …so the card re-rendered (the counters are live)
    expect(count("exitNode")).toBe(0);
  });

  it("a state frame re-renders the exit-node picker, not the Connection card or the profile table", async () => {
    const { view, es } = await renderAuthed();
    reset();
    act(() => es.emit("state", { state: "connected", status: "connected", peers: [], appVersion: "1.0", gateways: [{ nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" }] }));
    await settle(); // the frame's /api/stats re-baseline lands too
    expect([...view.container.querySelectorAll("#gateway-select option")].map((o) => o.textContent)).toContain("frankfurt (10.0.0.11)"); // the picker followed
    expect(count("exitNode")).toBeGreaterThan(0);
    expect(count("connCard")).toBe(0);
    expect(count("profiles")).toBe(0);
  });

  it("a log line re-renders Logs but not Routing, Connection or Firewall", async () => {
    const { view, es } = await renderAuthed();
    reset();
    act(() => es.emit("log", { line: "third" }));
    expect(count("logs")).toBeGreaterThan(0);
    expect(count("routing")).toBe(0);
    expect(count("connection")).toBe(0);
    expect(count("firewall")).toBe(0);
    expect(count("dns")).toBe(0); // …same for the pages split out in plan web-ui-dns-updates-pages
    expect(count("updates")).toBe(0);
    expect([...view.container.querySelectorAll("#log .log-line")].map((l) => l.textContent)).toEqual(["first", "second", "third"]);
  });

  it("the ClientCtx value is referentially stable across entry, SSE frames and navigation", async () => {
    const { view, es } = await renderAuthed();
    act(() => es.emit("stats", { rxBps: 1 }));
    act(() => es.emit("log", { line: "x" }));
    act(() => es.emit("peers", { peers: [] }));
    act(() => (view.container.querySelector('[data-page="firewall"]') as HTMLButtonElement).click()); // re-renders the shell → every wrapper
    await settle();
    expect(ctxSeen.size).toBe(1);
  });
});

describe("createStore / shallowEqual", () => {
  it("notifies only when the reducer returns a new state", () => {
    const store = createStore((s: { n: number }, a: number) => (a === 0 ? s : { n: s.n + a }), { n: 0 });
    const l = vi.fn();
    const off = store.subscribe(l);
    store.dispatch(0);
    expect(l).not.toHaveBeenCalled();
    store.dispatch(2);
    expect(l).toHaveBeenCalledTimes(1);
    expect(store.getState()).toEqual({ n: 2 }); // synchronous
    off();
    store.dispatch(1);
    expect(l).toHaveBeenCalledTimes(1);
  });

  it("compares one level deep", () => {
    const arr = [1];
    expect(shallowEqual({ a: 1, b: arr }, { a: 1, b: arr })).toBe(true);
    expect(shallowEqual({ a: 1, b: arr }, { a: 1, b: [1] })).toBe(false);
    expect(shallowEqual({ a: 1 }, { a: 1, b: undefined })).toBe(false);
    expect(shallowEqual([1, 2], [1, 2])).toBe(true);
    expect(shallowEqual<unknown>([1], { 0: 1 })).toBe(false);
  });
});
