// Plan phase 3 — when settings take effect: the reconnect-banner reasons (pendingReconnect + the derived mode mismatch),
// the Traffic rules dirty tracking (isTrafficDirty / discard-exit-edits / nav dot / beforeunload — plan traffic-rules-app-groups: app groups,
// domain groups and rules share ONE Save bar), the reconnect thunk, and one ApplyBadge of the right kind on every persisted setting.
import { act, cleanup, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { ApiFn } from "../api";
import { runReconnect } from "../reconnect";
import { createStore, initStore, reducer, type Store } from "../store";
import type { AppGroupDraft, ExitGroup, ExitRule, StateFrame } from "../types";
import { isTrafficDirty, reconnectReasons } from "../utils";
import { renderAuthed, settle, stubServer } from "./fakeServer";

const rule = (uid: string, pattern: string, gateway = "gw1", group: string | null = null, id = "id-" + pattern): ExitRule => ({ uid, id, pattern, gateway, group });
const grp = (uid: string, name: string, gateway: string): ExitGroup => ({ uid, name, gateway });
const appGrp = (uid: string, name: string, gateway: string, apps: string[]): AppGroupDraft => ({ uid, name, gateway, apps });
const connected: StateFrame = { state: "connected", status: "connected", peers: [] };
const idle: StateFrame = { state: "idle", status: "idle", peers: [] };

function store(patch: Partial<Store> = {}): Store {
  return { ...initStore(), ...patch };
}

beforeEach(() => localStorage.clear());

describe("pendingReconnect", () => {
  it("a next-connect save adds its reason only while connected, once", () => {
    let s = reducer(store({ st: connected }), { type: "reconnect-pending", reason: "dns" });
    s = reducer(s, { type: "reconnect-pending", reason: "subnets" });
    s = reducer(s, { type: "reconnect-pending", reason: "dns" });
    expect(s.pendingReconnect).toEqual(["dns", "subnets"]);
    const idleS = store({ st: idle });
    expect(reducer(idleS, { type: "reconnect-pending", reason: "dns" })).toBe(idleS); // the next connect applies it anyway
  });

  it("clears when a state frame transitions INTO connected, not on a connected → connected frame", () => {
    const pending = store({ st: connected, pendingReconnect: ["dns"] });
    expect(reducer(pending, { type: "state-frame", st: { ...connected, status: "still up" } }).pendingReconnect).toEqual(["dns"]);
    const down = reducer(pending, { type: "state-frame", st: idle });
    expect(down.pendingReconnect).toEqual(["dns"]); // the disconnect half of a reconnect keeps it…
    expect(reducer(down, { type: "state-frame", st: connected }).pendingReconnect).toEqual([]); // …the new session spends it
  });

  it("reconnectReasons adds the derived mode mismatch and is empty unless connected", () => {
    const none = { groups: [], rules: [], appGroups: [] };
    const base = { st: { ...connected, meshOnly: false, routeMode: "full" as const }, routeMode: "full" as const, exitSaved: none, exitDefault: "", pendingReconnect: ["subnets" as const] };
    expect(reconnectReasons(base)).toEqual(["subnets"]);
    expect(reconnectReasons({ ...base, routeMode: "mesh" })).toEqual(["subnets", "mode"]); // mode switched to mesh-only mid-session
    expect(reconnectReasons({ ...base, st: { ...connected, meshOnly: true, routeMode: "mesh" }, routeMode: "mesh" })).toEqual(["subnets"]);
    // plan full-tunnel-app-domain-rules: Android's "this device" target with no tunnel app connects mesh-only — nothing pending…
    const android = { ...connected, meshOnly: true, routeMode: "mesh" as const, platform: { name: "Android", apps: true, localExit: false } };
    expect(reconnectReasons({ ...base, st: android, routeMode: "full", exitDefault: "local" })).toEqual(["subnets"]);
    const savedTunnel = { ...none, appGroups: [appGrp("a1", "Browsers", "gw1", ["com.a"])] };
    expect(reconnectReasons({ ...base, st: android, routeMode: "full", exitDefault: "local", exitSaved: savedTunnel })).toEqual(["subnets", "mode"]); // …until a tunnel app is SAVED
    // plan traffic-rules-app-groups: only the saved app groups count — a "this device" group carries nothing into the VPN
    expect(reconnectReasons({ ...base, st: android, routeMode: "full", exitDefault: "local", exitSaved: { ...none, appGroups: [appGrp("a2", "Local", "local", ["com.a"])] } })).toEqual(["subnets"]);
    expect(reconnectReasons({ ...base, st: { ...connected, meshOnly: true }, routeMode: "mesh" })).toEqual(["subnets"]); // a backend without st.routeMode: the meshOnly fallback
    expect(reconnectReasons({ ...base, st: idle, routeMode: "mesh" })).toEqual([]);
    expect(reconnectReasons({ ...base, pendingReconnect: ["transport", "dns"] })).toEqual(["dns", "transport"]); // plan tcp-data-transport: fixed order, transport last
  });
});

describe("traffic rules dirty tracking", () => {
  const savedGroups = [grp("g1", "Video", "gw1"), grp("g2", "Mail", "gw2")];
  const savedRules = [rule("u1", "a", "gw1", "Video"), rule("u2", "b", "gw2", "Mail"), rule("u3", "c")];
  const savedApps = [appGrp("a1", "Browsers", "gw1", ["firefox", "chromium"])];
  const clean = (): Store =>
    reducer(store(), {
      type: "routing-settings",
      settings: { ...store(), exitGroups: savedGroups, exitRules: savedRules, appGroups: savedApps },
    });

  it("routing-settings snapshots exitSaved (app groups included) — a fresh fetch is clean", () => {
    const s = clean();
    expect(s.exitSaved).toEqual({ groups: savedGroups, rules: savedRules, appGroups: savedApps, appRulesEnabled: true, domainRulesEnabled: true }); // plan traffic-rules-switches: the section switches are snapshotted too
    expect(isTrafficDirty(s)).toBe(false);
  });

  it("app-group edits are dirty too — one Save covers app groups, domain groups and rules", () => {
    const s = clean();
    expect(isTrafficDirty(reducer(s, { type: "add-app", groupUid: "a1", app: "vlc" }))).toBe(true);
    expect(isTrafficDirty(reducer(s, { type: "remove-app", groupUid: "a1", app: "firefox" }))).toBe(true);
    expect(isTrafficDirty(reducer(s, { type: "set-app-group-gateway", uid: "a1", gateway: "local" }))).toBe(true);
    expect(isTrafficDirty(reducer(s, { type: "rename-app-group", uid: "a1", to: "Web" }))).toBe(true);
    expect(isTrafficDirty(reducer(s, { type: "add-app-group", uid: "a2", name: "Work", gateway: "gw2" }))).toBe(true);
    expect(isTrafficDirty(reducer(s, { type: "delete-app-group", uid: "a1" }))).toBe(true);
    // removing then re-adding the same app restores a clean state: members compare as a set
    expect(isTrafficDirty(reducer(reducer(s, { type: "remove-app", groupUid: "a1", app: "firefox" }), { type: "add-app", groupUid: "a1", app: "firefox" }))).toBe(false);
  });

  it("uid-only differences are not dirty", () => {
    const s = clean();
    const reUid = { ...s, exitGroups: s.exitGroups.map((g) => ({ ...g, uid: g.uid + "x" })), exitRules: s.exitRules.map((r) => ({ ...r, uid: r.uid + "x" })) };
    expect(isTrafficDirty(reUid)).toBe(false);
  });

  it("pattern, gateway, order and group changes are dirty", () => {
    const s = clean();
    expect(isTrafficDirty(reducer(s, { type: "update-exit-rule", uid: "u3", patch: { pattern: "c2" } }))).toBe(true);
    expect(isTrafficDirty(reducer(s, { type: "update-exit-rule", uid: "u3", patch: { gateway: "gw9" } }))).toBe(true);
    expect(isTrafficDirty({ ...s, exitRules: [s.exitRules[1], s.exitRules[0], s.exitRules[2]] })).toBe(true); // rule order
    expect(isTrafficDirty({ ...s, exitGroups: [s.exitGroups[1], s.exitGroups[0]] })).toBe(true); // group order
    expect(isTrafficDirty(reducer(s, { type: "rename-group", uid: "g1", to: "Clips" }))).toBe(true);
    expect(isTrafficDirty(reducer(s, { type: "set-group-gateway", uid: "g2", gateway: "gw3" }))).toBe(true);
    expect(isTrafficDirty(reducer(s, { type: "add-group", uid: "g3", name: "New", gateway: "gw1" }))).toBe(true);
    expect(isTrafficDirty(reducer(s, { type: "delete-exit-rule", uid: "u1" }))).toBe(true);
    expect(isTrafficDirty({ ...s, exitRules: s.exitRules.map((r) => (r.uid === "u3" ? { ...r, group: "Mail" } : r)) })).toBe(true); // membership
  });

  it("discard-exit-edits restores the snapshot (app groups included) and leaves other fields and routingRev untouched", () => {
    const s0 = clean();
    let s = reducer(s0, { type: "update-exit-rule", uid: "u1", patch: { pattern: "changed" } });
    s = reducer(s, { type: "delete-group", uid: "g2" });
    s = reducer(s, { type: "remove-app", groupUid: "a1", app: "firefox" });
    s = reducer(s, { type: "add-app-group", uid: "a2", name: "Work", gateway: "gw2" });
    s = reducer(s, { type: "routing-patch", patch: { localSubnets: ["10.0.0.0/8"], observeDns: true } });
    s = { ...s, captureSelected: { "x.com": true } };
    const before = s;
    const after = reducer(s, { type: "discard-exit-edits" });
    expect(isTrafficDirty(after)).toBe(false);
    expect(after.exitGroups.map(({ name, gateway }) => ({ name, gateway }))).toEqual(savedGroups.map(({ name, gateway }) => ({ name, gateway })));
    expect(after.exitRules.map((r) => r.pattern)).toEqual(["a", "b", "c"]);
    expect(after.appGroups.map(({ name, gateway, apps }) => ({ name, gateway, apps }))).toEqual([{ name: "Browsers", gateway: "gw1", apps: ["firefox", "chromium"] }]);
    expect(after.routingRev).toBe(before.routingRev);
    const { exitGroups: _g, exitRules: _r, appGroups: _a, ...rest } = after;
    const { exitGroups: _g0, exitRules: _r0, appGroups: _a0, ...restBefore } = before;
    void [_g, _r, _a, _g0, _r0, _a0];
    expect(rest).toEqual(restBefore); // every other field (drafts, flags, capture selection, snapshot) unchanged
  });
});

describe("runReconnect", () => {
  afterEach(() => vi.useRealTimers());

  const setup = (connLive: Store["connLive"] = "live") => {
    const st = createStore(reducer, store({ st: connected, connLive }));
    const calls: string[] = [];
    const api = vi.fn(async (path: string) => {
      calls.push(path);
      return path === "/api/state" ? (idle as unknown) : null;
    }) as unknown as ApiFn;
    const doConnect = vi.fn(async () => void calls.push("connect"));
    const toast = vi.fn();
    return { st, api, doConnect, toast, calls };
  };

  it("disconnect → waits for the SSE state change → connect", async () => {
    const { st, api, doConnect, toast, calls } = setup();
    const p = runReconnect({ store: st, api, doConnect, toast });
    await Promise.resolve();
    await Promise.resolve();
    expect(calls).toEqual(["/api/disconnect"]);
    expect(doConnect).not.toHaveBeenCalled(); // still connected — it waits
    st.dispatch({ type: "state-frame", st: idle }); // the SSE frame
    await expect(p).resolves.toBe(true);
    expect(calls).toEqual(["/api/disconnect", "connect"]);
    expect(toast).not.toHaveBeenCalled();
  });

  it("polls /api/state every second while SSE is down", async () => {
    vi.useFakeTimers();
    const { st, api, doConnect, toast, calls } = setup("down");
    const p = runReconnect({ store: st, api, doConnect, toast });
    await vi.advanceTimersByTimeAsync(1000);
    await expect(p).resolves.toBe(true);
    expect(calls).toEqual(["/api/disconnect", "/api/state", "connect"]);
  });

  it("times out with an error toast when the session never drops", async () => {
    vi.useFakeTimers();
    const { st, api, doConnect, toast } = setup();
    const p = runReconnect({ store: st, api, doConnect, toast, timeoutMs: 20000 });
    await vi.advanceTimersByTimeAsync(20000);
    await expect(p).resolves.toBe(false);
    expect(doConnect).not.toHaveBeenCalled();
    expect(toast).toHaveBeenCalledWith(expect.stringMatching(/timed out/), true);
  });
});

// ---- against the real App wiring -------------------------------------------------------------------------------

const ROUTING = {
  localSubnets: [],
  routeMode: "full", // plan full-tunnel-app-domain-rules: the rule editor below acts in Full tunnel
  exitNodes: { default: "", groups: [{ name: "G", gateway: "gw1" }], rules: [{ id: "r1", pattern: "a\\.com", gateway: "gw1", group: "G" }, { id: "r2", pattern: "b\\.com", gateway: "gw2", group: null }] },
};

describe("in the app", () => {
  let fetchMock: ReturnType<typeof stubServer>;
  beforeEach(() => {
    fetchMock = stubServer({ "/api/routing": ROUTING });
  });
  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  it("every listed setting renders exactly one ApplyBadge of its kind", async () => {
    const { view } = await renderAuthed();
    const c = view.container;
    const badgesIn = (el: Element | null | undefined) => [...(el?.querySelectorAll(".apply-badge") ?? [])].map((b) => b.getAttribute("data-apply"));
    const h2 = (text: string) => [...c.querySelectorAll("h2")].find((h) => h.textContent?.startsWith(text));
    expect(badgesIn(c.querySelector("#save-dns")?.closest("section"))).toEqual(["next-connect"]); // DNS card
    expect(badgesIn(c.querySelector("#save-local-subnets")?.closest("section"))).toEqual(["next-connect"]); // Local subnets
    expect(badgesIn(c.querySelector("#route-mode")?.closest("label"))).toEqual(["next-connect"]); // Routing mode (plan route-mode-selector, was the Full tunnel box; a select in its label since plan route-mode-combobox)
    expect(badgesIn(c.querySelector('label[for="transport-select"]'))).toEqual(["next-connect"]); // Transport (plan tcp-data-transport)
    expect(badgesIn(c.querySelector("#observe-dns")?.closest("label"))).toEqual(["live"]); // observe-DNS
    expect(badgesIn(h2("Traffic rules"))).toEqual(["on-save"]); // the Traffic rules sub-tab's one Save bar (plan traffic-rules-app-groups; the app groups section adds its own only where it is active)
    expect(badgesIn(c.querySelector("#advertised-lans-card"))).toEqual(["re-register"]); // Advertised LANs
    expect(badgesIn(c.querySelector("#auto-update-toggle")?.closest("label"))).toEqual(["live"]); // auto-update
    expect(badgesIn(c.querySelector("#domain-rules-enabled")?.closest("label"))).toEqual(["live"]); // the Domain rules section switch (plan traffic-rules-switches) — live once saved
    expect(c.querySelectorAll(".apply-badge")).toHaveLength(9); // nothing else carries one (the retired exit-routing master switch stays gone)
    const PHRASE: Record<string, string> = { live: "live", "next-connect": "next connect", "on-save": "on save", "re-register": "next re-registration" };
    for (const b of c.querySelectorAll<HTMLElement>(".apply-badge")) {
      // icon-only badge: the kind words survive as the accessible name, not as a visible text chip
      expect(b.getAttribute("aria-label")).toBe("applies: " + PHRASE[b.getAttribute("data-apply")!]);
      expect(b.querySelector("svg")).not.toBeNull();
    }
  });

  it("saving DNS while connected shows the banner on every page; a new session clears it", async () => {
    const { view, es } = await renderAuthed();
    const c = view.container;
    expect(c.querySelector("#reconnect-banner")).toBeNull();
    act(() => (c.querySelector("#save-dns") as HTMLButtonElement).click());
    await settle();
    expect(c.querySelector("#reconnect-banner")?.textContent).toContain("settings changed — reconnect to apply (DNS)");
    act(() => (c.querySelector('[data-page="logs"]') as HTMLButtonElement).click());
    expect(c.querySelector("#reconnect-banner")).not.toBeNull(); // shell-level, not per page
    act(() => es.emit("state", { state: "connecting", status: "connecting", peers: [] }));
    act(() => es.emit("state", { state: "connected", status: "connected", peers: [] }));
    await settle();
    expect(c.querySelector("#reconnect-banner")).toBeNull();
  });

  it("a mid-session switch to Mesh only feeds the banner; #mode-pending-note is gone", async () => {
    const { view } = await renderAuthed();
    const c = view.container;
    fireEvent.change(c.querySelector("#route-mode")!, { target: { value: "mesh" } });
    await settle();
    expect(c.querySelector("#mode-pending-note")).toBeNull();
    expect(c.querySelector("#reconnect-banner")?.textContent).toContain("(routing mode)");
  });

  it("the Transport selector reads routing.json, PUTs the choice and feeds the banner mid-session", async () => {
    const { view } = await renderAuthed();
    const c = view.container;
    const sel = () => c.querySelector<HTMLSelectElement>("#transport-select")!;
    expect(sel().value).toBe("udp"); // the ROUTING fixture has no transport key — a pre-feature file reads as udp
    expect([...sel().options].map((o) => o.textContent)).toEqual(["UDP", "TCP"]);
    fireEvent.change(sel(), { target: { value: "tcp" } });
    await settle();
    const puts = fetchMock.mock.calls.filter(([p, init]) => p === "/api/routing" && init?.method === "PUT").map(([, init]) => JSON.parse(String(init!.body)));
    expect(puts).toEqual([{ transport: "tcp" }]); // exactly the one field — nothing else in routing.json is rewritten
    expect(sel().value).toBe("tcp");
    expect(c.querySelector("#reconnect-banner")?.textContent).toContain("(transport)"); // a live session keeps its transport
  });

  it("a rejected Transport save reverts the selector and toasts the server's reason", async () => {
    const { view } = await renderAuthed();
    const c = view.container;
    const ok = fetchMock.getMockImplementation()!;
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) =>
      init?.method === "PUT" ? ({ status: 400, ok: false, statusText: "Bad Request", json: async () => ({ error: "unknown transport" }) } as never) : ok(path, init),
    );
    fireEvent.change(c.querySelector("#transport-select")!, { target: { value: "tcp" } });
    await settle();
    expect(c.querySelector<HTMLSelectElement>("#transport-select")!.value).toBe("udp");
    expect(document.body.textContent).toContain("unknown transport");
    expect(c.querySelector("#reconnect-banner")).toBeNull();
  });

  it("an idle client keeps the banner away; a stored tcp reads back as TCP", async () => {
    cleanup();
    stubServer({ "/api/routing": { ...ROUTING, transport: "tcp" }, "/api/state": { state: "idle", status: "idle", peers: [] } });
    const { view } = await renderAuthed();
    const c = view.container;
    expect(c.querySelector<HTMLSelectElement>("#transport-select")!.value).toBe("tcp");
    fireEvent.change(c.querySelector("#transport-select")!, { target: { value: "udp" } });
    await settle();
    expect(c.querySelector("#reconnect-banner")).toBeNull(); // idle: the next connect applies it anyway
  });

  it("the banner's Reconnect disconnects, waits for the drop and connects", async () => {
    const { view, es } = await renderAuthed();
    const c = view.container;
    act(() => (c.querySelector("#save-local-subnets") as HTMLButtonElement).click());
    await settle();
    act(() => (c.querySelector("#reconnect-now") as HTMLButtonElement).click());
    await settle();
    const posted = () => fetchMock.mock.calls.filter(([, init]) => init?.method === "POST").map(([p]) => p);
    expect(posted()).toEqual(["/api/disconnect"]);
    act(() => es.emit("state", { state: "idle", status: "idle", peers: [] }));
    await waitFor(() => expect(posted()).toEqual(["/api/disconnect", "/api/connect"]));
  });

  it("an edit shows the nav dot, highlights save, guards unload; discard and save both clear it", async () => {
    const { view } = await renderAuthed();
    const c = view.container;
    act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    await settle();
    const dot = () => c.querySelector('[data-page="routing"] .dirty-dot');
    const save = () => c.querySelector("#save-traffic-rules") as HTMLButtonElement; // the Traffic rules sub-tab's one bar
    const unloadPrevented = () => !window.dispatchEvent(new Event("beforeunload", { cancelable: true }));
    expect(dot()).toBeNull();
    expect(unloadPrevented()).toBe(false);

    const pattern = () => c.querySelector<HTMLInputElement>("#exit-rules .er-pattern")!;
    act(() => (c.querySelector('#exit-rules tr.er-group button[aria-expanded]') as HTMLButtonElement).click()); // unfold G — member rows are hidden by default now, and the uid-keyed DOM below assumes they exist

    fireEvent.change(pattern(), { target: { value: "x\\.com" } });
    expect(dot()?.getAttribute("aria-label")).toBe("unsaved traffic rules");
    expect(save().classList.contains("dirty")).toBe(true);
    expect(unloadPrevented()).toBe(true);

    act(() => (c.querySelector("#discard-traffic-rules") as HTMLButtonElement).click());
    await settle();
    expect(document.querySelector("#confirm-message")?.textContent).toContain("app rules and the domain rules — every on/off switch, group, app and rule"); // the confirm speaks of the whole sub-tab (plan traffic-rules-switches: the switches too)
    act(() => (document.querySelector("#confirm-ok") as HTMLButtonElement).click()); // the confirm dialog
    await settle();
    expect(pattern().value).toBe("a\\.com");
    expect(dot()).toBeNull();
    expect(unloadPrevented()).toBe(false);

    fireEvent.change(pattern(), { target: { value: "y\\.com" } });
    expect(dot()).not.toBeNull();
    act(() => save().click()); // PUT, then the re-fetch resets the snapshot to server truth
    await settle();
    expect(dot()).toBeNull();
    expect(save().classList.contains("dirty")).toBe(false);
  });
});
