// Plan phase 3 — when settings take effect: the reconnect-banner reasons (pendingReconnect + the derived mode mismatch),
// the rules TABLE dirty tracking (isTrafficDirty / discard-exit-edits / nav dot / beforeunload — plan one-routing-table #283:
// the one table shares ONE Save bar), the reconnect thunk, and one ApplyBadge of the right kind on every persisted setting.
import { act, cleanup, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { ApiFn, ApiOptions } from "../api";
import { runReconnect } from "../reconnect";
import { createStore, initStore, reducer, type Store } from "../store";
import type { StateFrame } from "../types";
import { reconnectReasons } from "../utils";
import { persistRoutingPuts, renderAuthed, settle, stubServer } from "./fakeServer";

const connected: StateFrame = { state: "connected", status: "connected", peers: [] };
const idle: StateFrame = { state: "idle", status: "idle", peers: [] };

function store(patch: Partial<Store> = {}): Store {
  return { ...initStore(), ...patch };
}

beforeEach(() => localStorage.clear());

describe("pendingReconnect", () => {
  it("a next-connect save adds its reason only while connected, once", () => {
    let s = reducer(store({ st: connected }), { type: "reconnect-pending", reason: "dns" });
    s = reducer(s, { type: "reconnect-pending", reason: "transport" });
    s = reducer(s, { type: "reconnect-pending", reason: "dns" });
    expect(s.pendingReconnect).toEqual(["dns", "transport"]); // spec #345/#358: "subnets" is the LAN-bypass vocabulary — the table's save raises it when the local rows move, its own test below
    s = reducer(s, { type: "reconnect-pending", reason: "exit-node" });
    s = reducer(s, { type: "reconnect-pending", reason: "exit-node" });
    expect(s.pendingReconnect).toEqual(["dns", "transport", "exit-node"]); // spec #347: the frozen target's own reason, deduped like the rest
    const idleS = store({ st: idle });
    expect(reducer(idleS, { type: "reconnect-pending", reason: "dns" })).toBe(idleS); // the next connect applies it anyway
    expect(reducer(idleS, { type: "reconnect-pending", reason: "exit-node" })).toBe(idleS);
  });

  it("clears when a state frame transitions INTO connected, not on a connected → connected frame", () => {
    const pending = store({ st: connected, pendingReconnect: ["dns"] });
    expect(reducer(pending, { type: "state-frame", st: { ...connected, status: "still up" } }).pendingReconnect).toEqual(["dns"]);
    const down = reducer(pending, { type: "state-frame", st: idle });
    expect(down.pendingReconnect).toEqual(["dns"]); // the disconnect half of a reconnect keeps it…
    expect(reducer(down, { type: "state-frame", st: connected }).pendingReconnect).toEqual([]); // …the new session spends it
  });

  it("reconnectReasons lists the stored reasons in a fixed order and is empty unless connected", () => {
    const base = { st: connected, pendingReconnect: ["dns" as const] };
    expect(reconnectReasons(base)).toEqual(["dns"]);
    expect(reconnectReasons({ ...base, st: idle })).toEqual([]);
    expect(reconnectReasons({ ...base, pendingReconnect: ["transport", "dns"] })).toEqual(["dns", "transport"]); // plan tcp-data-transport: fixed order, transport last
    expect(reconnectReasons({ ...base, pendingReconnect: ["transport", "subnets", "dns"] })).toEqual(["dns", "subnets", "transport"]); // spec #345/#358: "subnets" (the LAN-bypass rows) between them
    expect(reconnectReasons({ ...base, pendingReconnect: ["transport", "exit-node", "dns"] })).toEqual(["dns", "exit-node", "transport"]); // spec #347: "exit-node" between dns and subnets
    expect(reconnectReasons({ ...base, pendingReconnect: ["transport", "subnets", "dns", "exit-node"] })).toEqual(["dns", "exit-node", "subnets", "transport"]);
  });
});

describe("runReconnect", () => {
  afterEach(() => vi.useRealTimers());

  const setup = (connLive: Store["connLive"] = "live") => {
    const st = createStore(reducer, store({ st: connected, connLive }));
    const calls: string[] = [];
    const bodies: (string | undefined)[] = [];
    const api = vi.fn(async (path: string, opts?: ApiOptions) => {
      calls.push(path);
      bodies.push(opts?.body);
      return path === "/api/state" ? (idle as unknown) : null;
    }) as unknown as ApiFn;
    const doConnect = vi.fn(async () => void calls.push("connect"));
    const toast = vi.fn();
    return { st, api, doConnect, toast, calls, bodies };
  };

  it("disconnect → waits for the SSE state change → connect", async () => {
    const { st, api, doConnect, toast, calls, bodies } = setup();
    const p = runReconnect({ store: st, api, doConnect, toast });
    await Promise.resolve();
    await Promise.resolve();
    expect(calls).toEqual(["/api/disconnect"]);
    expect(bodies[0]).toBe(JSON.stringify({ keepLeakGuard: true })); // the drop half never restores plain internet — the guard stands through the gap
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
  rules: [
    { id: "r1", kind: "domain", match: "a\\.com", action: "gateway", nodeId: "gw1", enabled: true },
    { id: "r2", kind: "domain", match: "b\\.com", action: "gateway", nodeId: "gw2", enabled: true },
    { id: "a1", kind: "app", match: "firefox", action: "gateway", nodeId: "gw1", enabled: true },
  ],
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
    expect(badgesIn(c.querySelector("#transport-select")?.parentElement)).toEqual(["next-connect"]); // Transport (plan tcp-data-transport), same cell
    expect(badgesIn(c.querySelector("#leak-guard-switch")?.parentElement)).toEqual(["next-connect"]); // Leak guard (issue #490), same cell
    expect(badgesIn(h2("Traffic rules"))).toEqual(["on-save"]); // the one table's single Save bar (plan one-routing-table #283)
    expect(badgesIn(c.querySelector("#gateway-select")?.parentElement)).toEqual(["next-connect"]); // the Exit node picker's row — static now (spec #347: the target applies at the next connect)
    expect(c.querySelectorAll(".apply-badge")).toHaveLength(4); // nothing else carries one (the Local network card's head left with the card, #358; the DNS page head with the page, #352)
    const PHRASE: Record<string, string> = { live: "live", "next-connect": "next connect", "on-save": "on save", "re-register": "next re-registration" };
    for (const b of c.querySelectorAll<HTMLElement>(".apply-badge")) {
      // icon-only badge: the kind words survive as the accessible name, not as a visible text chip
      expect(b.getAttribute("aria-label")).toBe("applies: " + PHRASE[b.getAttribute("data-apply")!]);
      expect(b.querySelector("svg")).not.toBeNull();
    }
  });

  it("saving the table whose ip → local rows moved while connected shows the banner on every page; a new session clears it", async () => {
    const initial = { rules: [{ id: "r1", kind: "domain", match: "a\\.com", action: "gateway", nodeId: "gw1", enabled: true }] };
    fetchMock = stubServer({ "/api/routing": initial });
    const getDoc = persistRoutingPuts(fetchMock, initial);
    const { view, es } = await renderAuthed();
    const c = view.container;
    expect(c.querySelector("#reconnect-banner")).toBeNull();
    act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    await settle();
    fireEvent.click(c.querySelector("#add-rule-ip")!); // a fresh ip row opens as `local` — the Direct group (the LAN bypass stays a table row, #358)
    fireEvent.change(c.querySelector("#routing-table .rr-match")!, { target: { value: "10.20.0.0/16" } }); // the new local row lands at the head (local rows lead)
    act(() => (c.querySelector("#save-traffic-rules") as HTMLButtonElement).click());
    await settle();
    const puts = fetchMock.mock.calls.filter(([p, init]) => p === "/api/routing" && init?.method === "PUT").map(([, init]) => JSON.parse(String(init!.body)));
    expect(puts).toHaveLength(1); // the table's ONE PUT — no second writer
    expect(puts[0]!.rules[0]).toMatchObject({ id: "", kind: "ip", match: "10.20.0.0/16", action: "local", nodeId: null, enabled: true }); // the new local row rides the PUT with "" — the store mints
    const stored = getDoc().rules as { id?: string }[];
    expect(stored[0]!.id).toMatch(/^m\d+$/); // and the row returns with its minted id
    expect([...c.querySelectorAll("#routing-table .rr-match")].map((e) => (e as HTMLInputElement).value)).toContain("10.20.0.0/16"); // the re-read lists it back
    expect((c.querySelector("#save-traffic-rules") as HTMLButtonElement).disabled).toBe(true); // re-synced clean against the server truth
    expect(document.body.textContent).toContain("routing table saved"); // the toast stays the table's own (trafficSavedMessage)
    expect(c.querySelector("#reconnect-banner")?.textContent).toContain("settings changed — reconnect to apply (local subnets)"); // #358: the inherited next-connect signal — the kernel carve-out freezes at connect
    act(() => (c.querySelector('[data-page="diagnostics"]') as HTMLButtonElement).click()); // any other page — Logs became a Diagnostics sub-panel (plan #124)
    expect(c.querySelector("#reconnect-banner")).not.toBeNull(); // shell-level, not per page
    act(() => es.emit("state", { state: "connecting", status: "connecting", peers: [] }));
    act(() => es.emit("state", { state: "connected", status: "connected", peers: [] }));
    await settle();
    expect(c.querySelector("#reconnect-banner")).toBeNull();
  });

  it("a table save whose effective local-row set did NOT move raises nothing — a reorder among the local rows moves no carve-out", async () => {
    fetchMock = stubServer({
      "/api/routing": {
        rules: [
          { id: "l1", kind: "ip", match: "192.168.1.0/24", action: "local", nodeId: null, enabled: true },
          { id: "l2", kind: "ip", match: "10.20.0.0/16", action: "local", nodeId: null, enabled: true },
          { id: "r1", kind: "domain", match: "a\\.com", action: "gateway", nodeId: "gw1", enabled: true },
        ],
      },
    });
    const { view } = await renderAuthed();
    const c = view.container;
    expect(c.querySelector("#reconnect-banner")).toBeNull();
    act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    await settle();
    act(() => (c.querySelector('#rules-direct button[aria-label="move row down"]') as HTMLButtonElement).click()); // swap the two local rows — the SET is unchanged, and the order is not the carve-out (#358's risk pin)
    act(() => (c.querySelector("#save-traffic-rules") as HTMLButtonElement).click()); // the draft IS dirty (order is match priority) — the save happens…
    await settle();
    expect(fetchMock.mock.calls.filter(([p, init]) => p === "/api/routing" && init?.method === "PUT")).toHaveLength(1); // …and writes the table…
    expect(c.querySelector("#reconnect-banner")).toBeNull(); // …but the effective local set never moved — no "subnets" reason, no banner
  });

  it("a duplicate ip → local row's multiplicity change raises nothing — the carve-out is a SET, duplicates collapse (#358)", async () => {
    fetchMock = stubServer({
      "/api/routing": {
        rules: [
          { id: "l1", kind: "ip", match: "192.168.1.0/24", action: "local", nodeId: null, enabled: true },
          { id: "l2", kind: "ip", match: "192.168.1.0/24", action: "local", nodeId: null, enabled: true },
          { id: "r1", kind: "domain", match: "a\\.com", action: "gateway", nodeId: "gw1", enabled: true },
        ],
      },
    });
    const { view } = await renderAuthed();
    const c = view.container;
    expect(c.querySelector("#reconnect-banner")).toBeNull();
    act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    await settle();
    const dupRow = c.querySelectorAll("#routing-table [id^='rule-row-']")[1]; // the second of the two identical local rows (local rows lead)
    act(() => (dupRow.querySelector('[role="switch"]') as HTMLButtonElement).click()); // one copy goes off — the effective SET {192.168.1.0/24} is unchanged (the kernel sees a CIDR once)
    act(() => (c.querySelector("#save-traffic-rules") as HTMLButtonElement).click()); // the draft IS dirty (a row switched off) — the save happens…
    await settle();
    expect(fetchMock.mock.calls.filter(([p, init]) => p === "/api/routing" && init?.method === "PUT")).toHaveLength(1); // …and writes the table…
    expect(c.querySelector("#reconnect-banner")).toBeNull(); // …but the deduped local-row set never moved — no "subnets" reason, no banner (#358: compared as a SET of matches)
  });

  it("an idle client's local-row save toasts but keeps the banner away — the reducer's gate", async () => {
    cleanup();
    stubServer({ "/api/routing": ROUTING, "/api/state": { state: "idle", status: "idle", peers: [] } });
    const { view } = await renderAuthed();
    const c = view.container;
    act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    await settle();
    fireEvent.click(c.querySelector("#add-rule-ip")!);
    fireEvent.change(c.querySelector("#routing-table .rr-match")!, { target: { value: "10.20.0.0/16" } });
    act(() => (c.querySelector("#save-traffic-rules") as HTMLButtonElement).click());
    await settle();
    expect(document.body.textContent).toContain("routing table saved"); // the save + toast stay unconditional
    expect(c.querySelector("#reconnect-banner")).toBeNull(); // idle: the next connect applies it anyway
  });

  it("the Transport selector reads routing.json, PUTs the choice and feeds the banner mid-session", async () => {
    const { view } = await renderAuthed();
    const c = view.container;
    const sel = () => c.querySelector("#transport-select")!;
    const picked = () => sel().querySelector<HTMLButtonElement>('button[aria-pressed="true"]')?.dataset.value;
    expect(picked()).toBe("udp"); // the ROUTING fixture has no transport key — a pre-feature file reads as udp
    expect([...sel().querySelectorAll("button[data-value]")].map((o) => o.textContent)).toEqual(["UDP", "TCP"]);
    fireEvent.click(sel().querySelector<HTMLButtonElement>('button[data-value="tcp"]')!);
    await settle();
    const puts = fetchMock.mock.calls.filter(([p, init]) => p === "/api/routing" && init?.method === "PUT").map(([, init]) => JSON.parse(String(init!.body)));
    expect(puts).toEqual([{ transport: "tcp" }]); // exactly the one field — nothing else in routing.json is rewritten
    expect(picked()).toBe("tcp");
    expect(c.querySelector("#reconnect-banner")?.textContent).toContain("(transport)"); // a live session keeps its transport
  });

  it("a rejected Transport save reverts the selector and toasts the server's reason", async () => {
    const { view } = await renderAuthed();
    const c = view.container;
    const ok = fetchMock.getMockImplementation()!;
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) =>
      init?.method === "PUT" ? ({ status: 400, ok: false, statusText: "Bad Request", json: async () => ({ error: "unknown transport" }) } as never) : ok(path, init),
    );
    fireEvent.click(c.querySelector<HTMLButtonElement>('#transport-select [data-value="tcp"]')!);
    await settle();
    expect(c.querySelector('#transport-select [aria-pressed="true"]')?.getAttribute("data-value")).toBe("udp");
    expect(document.body.textContent).toContain("unknown transport");
    expect(c.querySelector("#reconnect-banner")).toBeNull();
  });

  it("an idle client keeps the banner away; a stored tcp reads back as TCP", async () => {
    cleanup();
    stubServer({ "/api/routing": { ...ROUTING, transport: "tcp" }, "/api/state": { state: "idle", status: "idle", peers: [] } });
    const { view } = await renderAuthed();
    const c = view.container;
    expect(c.querySelector('#transport-select [aria-pressed="true"]')?.getAttribute("data-value")).toBe("tcp");
    fireEvent.click(c.querySelector<HTMLButtonElement>('#transport-select [data-value="udp"]')!);
    await settle();
    expect(c.querySelector("#reconnect-banner")).toBeNull(); // idle: the next connect applies it anyway
  });

  // ---- issue #490: the leak-guard opt-in toggle ------------------------------------------------------------

  it("the Leak-guard switch reads routing.json, PUTs the choice and feeds the banner mid-session", async () => {
    const { view } = await renderAuthed();
    const c = view.container;
    const sw = () => c.querySelector("#leak-guard-switch")!;
    expect(sw().getAttribute("aria-checked")).toBe("false"); // off by default — the ROUTING fixture has no leakGuard key
    expect(sw().parentElement?.querySelector(".apply-badge")?.getAttribute("data-apply")).toBe("next-connect");
    fireEvent.click(sw());
    await settle();
    const puts = fetchMock.mock.calls.filter(([p, init]) => p === "/api/routing" && init?.method === "PUT").map(([, init]) => JSON.parse(String(init!.body)));
    expect(puts).toEqual([{ leakGuard: true }]); // exactly the one field — nothing else in routing.json is rewritten
    expect(sw().getAttribute("aria-checked")).toBe("true");
    expect(c.querySelector("#reconnect-banner")?.textContent).toContain("(leak guard)"); // a live session keeps its block — frozen at connect
  });

  it("the Leak-guard switch is hidden on Android (the block is the VPN itself)", async () => {
    cleanup();
    stubServer({
      "/api/routing": ROUTING,
      "/api/state": { state: "connected", status: "connected", peers: [], platform: { name: "Android", leakGuard: false, leakGuardReason: "the VPN itself is the block on this device" } },
    });
    const { view } = await renderAuthed();
    expect(view.container.querySelector("#leak-guard-switch")).toBeNull();
  });

  // ---- spec #347: the exit-node target SAVES — a session's target is frozen until its next connect ------------------------

  const WITH_GATEWAY: StateFrame = { state: "connected", status: "connected", peers: [], gateways: [{ nodeId: "gw1", name: "eu", overlayIp: "10.0.0.11" }] };

  it("the Exit node picker PUTs the Default (never the retired select), toasts and feeds the banner", async () => {
    fetchMock = stubServer({ "/api/routing": ROUTING, "/api/state": WITH_GATEWAY });
    const { view } = await renderAuthed();
    const c = view.container;
    fireEvent.change(c.querySelector("#gateway-select") as HTMLSelectElement, { target: { value: "gw1" } });
    await settle();
    const puts = fetchMock.mock.calls.filter(([p, init]) => p === "/api/routing" && init?.method === "PUT").map(([, init]) => JSON.parse(String(init!.body)));
    expect(puts).toEqual([{ default: "gw1" }]); // the ONE wire call — the picker's save is the table's Default slot
    expect(fetchMock.mock.calls.some(([p]) => p === "/api/gateway/select")).toBe(false); // #347: the live-switch route is gone
    expect(document.body.textContent).toContain("exit node saved — applies at the next connect");
    expect(c.querySelector("#reconnect-banner")?.textContent).toContain("settings changed — reconnect to apply (exit node)");
  });

  it("the Routing toolbar's Default save rides the same pending, listed once; the picker's save is not double-listed", async () => {
    fetchMock = stubServer({ "/api/routing": ROUTING, "/api/state": WITH_GATEWAY });
    const { view } = await renderAuthed();
    const c = view.container;
    act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    await settle();
    expect(c.querySelector("#reconnect-banner")).toBeNull();

    fireEvent.change(c.querySelector("#routing-default-select") as HTMLSelectElement, { target: { value: "gw1" } });
    await settle();
    expect(c.querySelector("#reconnect-banner")).toBeNull(); // the draft moved — nothing saved yet, the banner follows the SAVE

    act(() => (c.querySelector("#save-traffic-rules") as HTMLButtonElement).click());
    await settle();
    const banner = c.querySelector("#reconnect-banner")?.textContent ?? "";
    expect(banner).toContain("settings changed — reconnect to apply (exit node)");
    expect(banner.match(/exit node/g)).toHaveLength(1); // the reason is listed exactly once
  });

  it("a no-op re-pick of the already-saved Default still PUTs and toasts, but raises no banner", async () => {
    // The server already holds gw1, so re-picking it is server-silent: the next connect freezes the SAME target.
    // The save and its toast stay unconditional; only the shell's reconnect banner follows an actual move.
    fetchMock = stubServer({ "/api/routing": { ...ROUTING, default: "gw1" }, "/api/state": WITH_GATEWAY });
    const { view } = await renderAuthed();
    const c = view.container;
    const sel = c.querySelector("#gateway-select") as HTMLSelectElement;
    expect(sel.value).toBe("gw1"); // the stored Default reads back into the picker…
    fireEvent.change(sel, { target: { value: "gw1" } }); // …and is re-picked unchanged
    await settle();
    const puts = fetchMock.mock.calls.filter(([p, init]) => p === "/api/routing" && init?.method === "PUT").map(([, init]) => JSON.parse(String(init!.body)));
    expect(puts).toEqual([{ default: "gw1" }]); // the save itself still happens
    expect(document.body.textContent).toContain("exit node saved — applies at the next connect");
    expect(c.querySelector("#reconnect-banner")).toBeNull(); // …but an equivalent re-set raises nothing
  });

  it("an idle client's Exit node save toasts but keeps the banner away", async () => {
    cleanup();
    stubServer({ "/api/routing": ROUTING, "/api/state": { state: "idle", status: "idle", peers: [], gateways: [{ nodeId: "gw1", name: "eu", overlayIp: "10.0.0.11" }] } });
    const { view } = await renderAuthed();
    const c = view.container;
    fireEvent.change(c.querySelector("#gateway-select") as HTMLSelectElement, { target: { value: "gw1" } });
    await settle();
    expect(document.body.textContent).toContain("exit node saved — applies at the next connect");
    expect(c.querySelector("#reconnect-banner")).toBeNull(); // idle: the next connect applies it anyway
  });

  it("the banner raised by an exit-node save reconnects through the same path", async () => {
    fetchMock = stubServer({ "/api/routing": ROUTING, "/api/state": WITH_GATEWAY });
    const { view, es } = await renderAuthed();
    const c = view.container;
    fireEvent.change(c.querySelector("#gateway-select") as HTMLSelectElement, { target: { value: "gw1" } });
    await settle();
    act(() => (c.querySelector("#reconnect-now") as HTMLButtonElement).click());
    await settle();
    const posted = () => fetchMock.mock.calls.filter(([, init]) => init?.method === "POST").map(([p]) => p);
    expect(posted()).toEqual(["/api/disconnect"]);
    act(() => es.emit("state", { state: "idle", status: "idle", peers: [] }));
    await waitFor(() => expect(posted()).toEqual(["/api/disconnect", "/api/connect"]));
  });

  it("the banner's Reconnect disconnects, waits for the drop and connects", async () => {
    const { view, es } = await renderAuthed();
    const c = view.container;
    act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    await settle();
    fireEvent.click(c.querySelector("#add-rule-ip")!); // raise the banner through the INHERITED signal (#358): a local-row move, saved
    fireEvent.change(c.querySelector("#routing-table .rr-match")!, { target: { value: "10.20.0.0/16" } });
    act(() => (c.querySelector("#save-traffic-rules") as HTMLButtonElement).click());
    await settle();
    expect(c.querySelector("#reconnect-banner")?.textContent).toContain("local subnets");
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

    const pattern = () => c.querySelector<HTMLInputElement>("#routing-table .rr-match")!; // the one table's rows are never folded
    expect(pattern().value).toBe("a\\.com"); // sanity: the first flow row

    fireEvent.change(pattern(), { target: { value: "x\\.com" } });
    expect(dot()?.getAttribute("aria-label")).toBe("unsaved traffic rules");
    expect(save().classList.contains("dirty")).toBe(true);
    expect(unloadPrevented()).toBe(true);

    act(() => (c.querySelector("#discard-traffic-rules") as HTMLButtonElement).click());
    await settle();
    expect(document.querySelector("#confirm-message")?.textContent).toContain("Every row — added, edited, moved, switched"); // the confirm speaks of the whole table (plan one-routing-table #283)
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
    expect(c.querySelector("#reconnect-banner")).toBeNull(); // a flow-row edit moves no local-row set and the Default is untouched — the banner gets no reason (#347, #358)
  });
});
