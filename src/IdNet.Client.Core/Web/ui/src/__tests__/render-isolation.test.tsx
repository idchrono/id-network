// Render isolation for the selector store: the authed app shell runs against a mocked fetch + EventSource and SSE frames
// are pushed through the real App wiring. Every page is wrapped in a <Profiler> that counts its commits (the page AND
// everything under it); the heavy routing cards count their OWN render calls (a card's children, e.g. the capture
// table's live counter badge, are not the card). A `stats` frame must not re-render pages or cards that don't render
// stats (the rule editor and the capture table included). Plan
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
vi.mock("../pages/RoutingPage", async (orig) => wrap("routing", await orig()));
vi.mock("../pages/FirewallPage", async (orig) => wrap("firewall", await orig()));
vi.mock("../pages/StatisticsPage", async (orig) => wrap("statistics", await orig())); // Diagnostics sub-panels since plan #124 — the wrappers still count their commits
vi.mock("../pages/LogsPage", async (orig) => wrap("logs", await orig()));
vi.mock("../pages/dns/DnsCard", async (orig) => wrapSelf("dns", await orig())); // plan #124: the two cards moved back onto Connection — their isolation coverage moved with them
vi.mock("../pages/updates/UpdatesCard", async (orig) => wrapSelf("updates", await orig()));
vi.mock("../pages/routing/ExitRulesEditor", async (orig) => wrapSelf("exitRules", await orig()));
vi.mock("../pages/routing/AppGroupsEditor", async (orig) => wrapSelf("appGroups", await orig())); // plan traffic-rules-app-groups: the Traffic rules sub-tab's other editor
vi.mock("../pages/routing/CaptureTable", async (orig) => wrapSelf("capture", await orig()));
vi.mock("../pages/routing/DnsObservationPanel", async (orig) => wrapSelf("dnsObs", await orig()));
vi.mock("../pages/connection/StatusHero", async (orig) => wrapSelf("hero", await orig()));
vi.mock("../pages/connection/ProfilesTable", async (orig) => wrapSelf("profiles", await orig()));
vi.mock("../pages/connection/ExitNodeSetting", async (orig) => wrapSelf("exitNode", await orig()));

const reset = () => Object.keys(renders).forEach((k) => delete renders[k]);
const count = (id: string) => renders[id] || 0;

beforeEach(() => {
  stubServer({
    // a non-empty editor and capture list, so "not re-rendered" is not vacuous
    "/api/routing": { localSubnets: [], exitNodes: { default: "", rules: [{ id: "r1", pattern: "a.com", gateway: "gw1" }], apps: [], domainOff: [], appOff: [] } },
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
    expect(count("dns")).toBe(0); // plan #124: a stats frame must not commit the two cards moved onto Connection either
    expect(count("updates")).toBe(0);
  });

  it("a stats frame re-renders neither the exit-rules editor nor the app groups editor", async () => {
    const { view, es } = await renderAuthed();
    act(() => (view.container.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    await settle();
    act(() => (view.container.querySelector("#domain-section-gw1 button[aria-expanded]") as HTMLButtonElement).click()); // unfold the gw1 section — member rows are hidden by default now…
    expect(view.container.querySelectorAll("#exit-rules .er-pattern")).toHaveLength(1); // …sanity: the cards have content
    reset();
    act(() => es.emit("stats", { rxBps: 100, txBps: 200, dns: { mode: "doh", forwardedQueries: 5, capturedDomainCount: 1 } }));
    expect(count("statistics")).toBeGreaterThan(0); // allowed: it renders stats
    expect(count("dnsObs")).toBeGreaterThan(0); // allowed — and proves the card counters do see card renders
    expect(count("exitRules")).toBe(0);
    expect(count("appGroups")).toBe(0); // plan traffic-rules-app-groups: the app groups editor ignores stats frames too
  });

  it("a live stats frame re-renders the hero's rates + spark, not the hero itself or the profile table", async () => {
    const { view, es } = await renderAuthed();
    const session = { uptimeSec: 1, rxBytes: 0, txBytes: 0, rxPackets: 0, txPackets: 0 };
    act(() => es.emit("stats", { rxBps: 10, txBps: 20, session }));
    reset();
    act(() => es.emit("stats", { rxBps: 100, txBps: 200, session }));
    const spark = view.container.querySelector(".hero-spark"); // the kit Sparkline (plan #66 P3): it appears once the ring has 2 samples
    expect(spark).not.toBeNull(); // the ring grew — the hero's spark follows it (the ONE sparkline; plan #74 dropped the Statistics page's duplicate)
    expect(spark?.getAttribute("aria-label")).toContain("last 2 s"); // and it re-rendered with the grown ring
    expect(view.container.querySelectorAll(".metric-value")[0]?.textContent).toContain("100 B/s"); // the rates did update
    expect(view.container.querySelector(".st-spark")).toBeNull(); // no second live sparkline on Statistics
    expect(count("hero")).toBe(0);
    expect(count("profiles")).toBe(0);
  });

  it("a stats frame re-renders the hero's ping badge, not the hero itself or other pages", async () => {
    const { view, es } = await renderAuthed();
    expect(view.container.querySelector("#hero-ping")?.textContent).toBe("—"); // connected frame, no session stats yet
    const session = { uptimeSec: 1, rxBytes: 0, txBytes: 0, rxPackets: 0, txPackets: 0 };
    act(() => es.emit("stats", { rxBps: 10, txBps: 20, session, ping: { lastMs: 42 } }));
    expect(view.container.querySelector("#hero-ping")?.textContent).toBe("42 ms");
    reset();
    act(() => es.emit("stats", { rxBps: 100, txBps: 200, session, ping: { lastMs: 44, avgMs: 45, jitterMs: 3 } }));
    expect(view.container.querySelector("#hero-ping")?.textContent).toBe("44 ms"); // the metric did update
    expect(view.container.querySelector("#hero-ping")?.closest(".metric")?.textContent).toContain("avg 45 ms · ±3 ms");
    expect(count("hero")).toBe(0);
    expect(count("profiles")).toBe(0);
    expect(count("logs")).toBe(0);
    expect(count("firewall")).toBe(0);
  });

  it("the ping badge shows last alone before 2 samples, the aggregates once they exist, and hides without a ping", async () => {
    const { view, es } = await renderAuthed();
    const session = { uptimeSec: 1, rxBytes: 0, txBytes: 0, rxPackets: 0, txPackets: 0 };
    act(() => es.emit("stats", { rxBps: 0, txBps: 0, session }));
    expect(view.container.querySelector("#hero-ping")?.textContent).toBe("—"); // live session, no pong yet
    act(() => es.emit("stats", { rxBps: 0, txBps: 0, session, ping: { lastMs: 42, atUtc: new Date(Date.now() - 12_000).toISOString() } }));
    const badge = view.container.querySelector("#hero-ping");
    expect(badge?.textContent).toBe("42 ms"); // fewer than 2 samples — last alone
    act(() => es.emit("stats", { rxBps: 0, txBps: 0, session, ping: { lastMs: 42, avgMs: 45, jitterMs: 3, atUtc: new Date().toISOString() } }));
    expect(view.container.querySelector("#hero-ping")?.textContent).toBe("42 ms");
    expect(view.container.querySelector("#hero-ping")?.closest(".metric")?.textContent).toContain("avg 45 ms · ±3 ms");
    act(() => es.emit("stats", { rxBps: 0, txBps: 0 })); // idle again — the session is gone
    expect(view.container.querySelector("#hero-ping")?.textContent).toBe("—");
  });

  it("the exit-ping tile follows its slice: last alone, aggregates, honest absence — and no hero re-render", async () => {
    const { view, es } = await renderAuthed();
    act(() => es.emit("state", { state: "connected", status: "connected", peers: [], appVersion: "1.0", gateways: [{ nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" }] }));
    await settle();
    const session = { uptimeSec: 1, rxBytes: 0, txBytes: 0, rxPackets: 0, txPackets: 0 };
    act(() => es.emit("stats", { rxBps: 0, txBps: 0, session }));
    expect(view.container.querySelector("#hero-exit-ping")).toBeNull(); // no exitPing frame → the tile is absent, not a dash (settled in #190)
    act(() => es.emit("stats", { rxBps: 0, txBps: 0, session, exitPing: { lastMs: 18, atUtc: new Date().toISOString(), nodeId: "gw1" } }));
    expect(view.container.querySelector("#hero-exit-ping")?.textContent).toBe("18 ms"); // one sample: last alone…
    expect(view.container.querySelector("#hero-exit-ping")?.closest(".metric")?.textContent).toContain("awaiting more samples");
    expect(view.container.querySelector("#hero-exit-ping")?.closest(".metric")?.getAttribute("title")).toContain("frankfurt"); // the tooltip names the measured node
    reset();
    act(() => es.emit("stats", { rxBps: 1, txBps: 1, session, exitPing: { lastMs: 18, avgMs: 16, jitterMs: 2, atUtc: new Date().toISOString(), nodeId: "gw1" } }));
    expect(view.container.querySelector("#hero-exit-ping")?.closest(".metric")?.textContent).toContain("avg 16 ms · ±2 ms"); // …aggregates once they exist
    expect(count("hero")).toBe(0);
    act(() => es.emit("stats", { rxBps: 1, txBps: 1, session })); // the probe goes silent → the tile disappears
    expect(view.container.querySelector("#hero-exit-ping")).toBeNull();
  });

  it("the exit-ping tile is hidden for the exit role and a local target even when a frame carries a value", async () => {
    const { view, es } = await renderAuthed();
    const gateways = [{ nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" }];
    const session = { uptimeSec: 1, rxBytes: 0, txBytes: 0, rxPackets: 0, txPackets: 0 };
    const exitPing = { lastMs: 18, avgMs: 16, jitterMs: 2, nodeId: "gw1" };
    act(() => es.emit("state", { state: "connected", status: "connected", peers: [], appVersion: "1.0", gateways }));
    await settle();
    act(() => es.emit("stats", { rxBps: 0, txBps: 0, session, exitPing }));
    expect(view.container.querySelector("#hero-exit-ping")?.textContent).toBe("18 ms"); // sanity: with a gateway target it shows
    act(() => es.emit("state", { state: "connected", status: "connected", peers: [], appVersion: "1.0", gateways, exitNode: true })); // this process IS the exit node
    await settle();
    act(() => es.emit("stats", { rxBps: 0, txBps: 0, session, exitPing }));
    expect(view.container.querySelector("#hero-exit-ping")).toBeNull();
    act(() => es.emit("state", { state: "connected", status: "connected", peers: [], appVersion: "1.0", gateways, activeGateway: "local" })); // "this device" has nothing to echo
    await settle();
    act(() => es.emit("stats", { rxBps: 0, txBps: 0, session, exitPing }));
    expect(view.container.querySelector("#hero-exit-ping")).toBeNull();
  });

  it("a stats frame that changes the Connection card's DNS line does not re-render the exit-node picker inside it", async () => {
    const { view, es } = await renderAuthed();
    expect(view.container.querySelector("#settings-card #gateway-select")).not.toBeNull(); // sanity: the picker is mounted in settings
    act(() => es.emit("stats", { rxBps: 1, dns: { doH: { errorCount: 1, lastErrorMessage: "refused" } } }));
    reset();
    act(() => es.emit("stats", { rxBps: 2, dns: { doH: { errorCount: 3, lastErrorMessage: "timeout" } } })); // plan #102: the line is the DoH warning — an error frame moves it…
    expect(view.container.querySelector("#dns-summary .mini-warn")?.textContent).toContain("3 DoH error(s), last: timeout"); // …the summary line did change…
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

  it("the ClientCtx value is referentially stable across entry, SSE frames and navigation", async () => {
    const { view, es } = await renderAuthed();
    act(() => es.emit("stats", { rxBps: 1 }));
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
