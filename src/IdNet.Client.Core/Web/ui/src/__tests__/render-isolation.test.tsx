// Render isolation for the selector store: the authed app shell runs against a mocked fetch + EventSource and SSE frames
// are pushed through the real App wiring. Every page is wrapped in a <Profiler> that counts its commits (the page AND
// everything under it); the heavy routing cards AND the Connection page's live ConnectionHero ("hero") and
// ConnectionSettings ("connCard") count their OWN render calls (a card's children are not the card). A `stats` frame
// must not re-render pages or cards that don't render stats (the rules table included). Plan
// exit-node-picker-in-connection-card mounted the exit-node picker (ExitNodeSetting) INSIDE the Connection card: a
// state frame the picker follows must not re-render the card. Every zero-count below is preceded by a mounted check
// for its id (#458) — a moved page path or a lost mock target would leave a silent 0, so the counters prove they
// count before the zeros are trusted.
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
vi.mock("../pages/DevicesPage", async (orig) => wrap("devices", await orig()));
vi.mock("../pages/StatisticsPage", async (orig) => wrap("statistics", await orig())); // Diagnostics sub-panels since plan #124 — the wrappers still count their commits
vi.mock("../pages/LogsPage", async (orig) => wrap("logs", await orig()));
vi.mock("../pages/updates/UpdatePanel", async (orig) => wrapSelf("updates", await orig())); // the Connection page's Updates panel (plan #144) — a stats frame must not wake it either
vi.mock("../pages/routing/TrafficRulesPanel", async (orig) => wrapSelf("rulesPanel", await orig())); // plan one-routing-table #283: the one editor of the Traffic table (#353 retired the sub-tab strip around it)
vi.mock("../pages/connection/ConnectionHero", async (orig) => wrapSelf("hero", await orig())); // #458: the hero ConnectionPage actually renders — the pre-rebuild StatusHero it used to count has been deleted
vi.mock("../pages/connection/ConnectionSettings", async (orig) => wrapSelf("connCard", await orig())); // the settings card beside the hero — a state frame the picker follows must not re-render it
// #351: the profile card replaced the profile table — count the card's OWN renders so the isolation assertions below stay honest
vi.mock("../pages/connection/ProfileCard", async (orig) => {
  // eslint-disable-next-line @typescript-eslint/no-explicit-any -- the vi.mock factory hands the module back untyped; any card, whatever its props
  const mod = (await orig()) as { ProfileCardConnected: (props: any) => ReactNode };
  const Inner = mod.ProfileCardConnected;
  // eslint-disable-next-line @typescript-eslint/no-explicit-any -- wraps the card, whatever its props
  const Counted = (props: any) => {
    renders["profileCard"] = (renders["profileCard"] || 0) + 1;
    return Inner(props);
  };
  return { ...mod, ProfileCardConnected: Counted };
});
vi.mock("../pages/connection/ExitNodeSetting", async (orig) => wrapSelf("exitNode", await orig()));

const reset = () => Object.keys(renders).forEach((k) => delete renders[k]);
const count = (id: string) => renders[id] || 0;
// Mounted check (#458): call right after renderAuthed() in every case that later asserts a zero for those ids — the
// wrapper must have counted at sign-in, so a zero below means isolation held, not that the counter never ran.
const mounted = (...ids: string[]) => ids.forEach((id) => expect(count(id), id).toBeGreaterThan(0));

beforeEach(() => {
  stubServer({
    // a non-empty editor, so "not re-rendered" is not vacuous
    "/api/routing": { rules: [{ id: "r1", kind: "domain", match: "a.com", action: "gateway", nodeId: "gw1", enabled: true }] },
  });
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  reset();
  ctxSeen.clear();
});

describe("render isolation", () => {
  it("a stats frame re-renders Statistics but not Logs or Devices", async () => {
    const { es } = await renderAuthed();
    mounted("logs", "devices", "updates"); // sanity: the three counters are live, so their zeros below are not vacuous (#458)
    reset();
    act(() => es.emit("stats", { rxBps: 100, txBps: 200, cumulative: { rxBytes: 1 } }));
    expect(count("statistics")).toBeGreaterThan(0); // sanity: the frame did land
    expect(count("logs")).toBe(0);
    expect(count("devices")).toBe(0);
    expect(count("updates")).toBe(0);
  });

  it("a stats frame does not re-render the rules table", async () => {
    const { view, es } = await renderAuthed();
    act(() => (view.container.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    await settle();
    mounted("rulesPanel"); // #458: the editor is mounted on the routing page, so the zero below is isolation, not a missing mount
    expect(view.container.querySelectorAll("#routing-table .rr-match")).toHaveLength(1); // sanity: the one table has its row
    reset();
    act(() => es.emit("stats", { rxBps: 100, txBps: 200, dns: { mode: "doh", forwardedQueries: 5, capturedDomainCount: 1 } }));
    expect(count("statistics")).toBeGreaterThan(0); // allowed: it renders stats
    expect(count("rulesPanel")).toBe(0); // plan one-routing-table #283: the rules editor ignores stats frames — #353: a dns slice included (the DNS-observation panel that used to read it is retired)
  });

  it("a live stats frame re-renders the hero's rates + spark, not the hero itself or the profile card", async () => {
    const { view, es } = await renderAuthed();
    mounted("hero", "profileCard"); // #458: both counters live before the zeros below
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
    expect(count("profileCard")).toBe(0);
  });

  it("a stats frame re-renders the hero's ping badge, not the hero itself or other pages", async () => {
    const { view, es } = await renderAuthed();
    mounted("hero", "profileCard", "logs", "devices"); // #458: the live hero counter is pinned here — the zeros below prove isolation, not a missing mount
    expect(view.container.querySelector("#hero-ping")?.textContent).toBe("—"); // connected frame, no session stats yet
    const session = { uptimeSec: 1, rxBytes: 0, txBytes: 0, rxPackets: 0, txPackets: 0 };
    act(() => es.emit("stats", { rxBps: 10, txBps: 20, session, ping: { lastMs: 42 } }));
    expect(view.container.querySelector("#hero-ping")?.textContent).toBe("42 ms");
    reset();
    act(() => es.emit("stats", { rxBps: 100, txBps: 200, session, ping: { lastMs: 44, avgMs: 45, jitterMs: 3 } }));
    expect(view.container.querySelector("#hero-ping")?.textContent).toBe("44 ms"); // the metric did update
    expect(view.container.querySelector("#hero-ping")?.closest(".metric")?.textContent).toContain("avg 45 ms · ±3 ms");
    expect(count("hero")).toBe(0);
    expect(count("profileCard")).toBe(0);
    expect(count("logs")).toBe(0);
    expect(count("devices")).toBe(0);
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
    mounted("hero"); // #458: the hero counter is live before the zero below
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

  it("a state frame re-renders the exit-node picker, not the Connection card or the profile card", async () => {
    const { view, es } = await renderAuthed();
    mounted("connCard", "profileCard"); // #458: both counters live before the zeros below
    reset();
    act(() => es.emit("state", { state: "connected", status: "connected", peers: [], appVersion: "1.0", gateways: [{ nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" }] }));
    await settle(); // the frame's /api/stats re-baseline lands too
    expect([...view.container.querySelectorAll("#gateway-select option")].map((o) => o.textContent)).toContain("frankfurt (10.0.0.11)"); // the picker followed
    expect(count("exitNode")).toBeGreaterThan(0);
    expect(count("hero")).toBeGreaterThan(0); // positive control (#458): the hero DOES follow state frames — the connCard zero below is not a dead counter
    expect(count("connCard")).toBe(0);
    expect(count("profileCard")).toBe(0);
  });

  it("the ClientCtx value is referentially stable across entry, SSE frames and navigation", async () => {
    const { view, es } = await renderAuthed();
    act(() => es.emit("stats", { rxBps: 1 }));
    act(() => es.emit("peers", { peers: [] }));
    act(() => (view.container.querySelector('[data-page="devices"]') as HTMLButtonElement).click()); // re-renders the shell → every wrapper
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
