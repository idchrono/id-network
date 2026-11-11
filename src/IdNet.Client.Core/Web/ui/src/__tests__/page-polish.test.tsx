// Page polish: the sparkline's rateHistory ring, the firewall peer search/chips/sort helpers (and their persistence), the
// gateway-status helper moved out of the exit-node picker (since plan exit-node-picker-in-connection-card a Connection-card setting line), the self-update restart overlay's transitions (reducer, the
// 60 s fallback, the real App flow), the updates card's collapsed state summary, the DNS card's mesh-only warning on the Connection page (plan #124), profile-row selection by keyboard and mouse,
// and the ConnectionCard row split (primary action vs stacked setting lines: Routing mode, Transport, Exit node).
import { act, cleanup, fireEvent, render } from "@testing-library/react";
import { createElement } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { RESTART_FALLBACK_MS, RestartOverlay } from "../App"; // the overlay body is shell-side since plan #66 P5 (kit Overlay underneath)
import { ClientContext, type ClientCtx } from "../client";
import { StoreContext, createStore, initStore, reducer, type Store } from "../store";
import type { AccessRule, PeerInfo, StatsFrame } from "../types";
import { DEFAULT_PEER_VIEW, PEER_VIEW_KEY, RATE_HISTORY_CAP, filterPeers, gatewayStatusLine, parsePeerView, rateSparkProps, sortPeers } from "../utils";
import { renderAuthed, settle, stubServer } from "./fakeServer";

const store = (patch: Partial<Store> = {}): Store => ({ ...initStore(), ...patch });
const live = (rx: number, tx: number): StatsFrame => ({ rxBps: rx, txBps: tx, session: { uptimeSec: 1, rxBytes: 0, txBytes: 0, rxPackets: 0, txPackets: 0 } });

beforeEach(() => localStorage.clear());

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

describe("rateHistory ring", () => {
  it("appends one {rx,tx} per live stats frame, capped at the newest 60", () => {
    let s = store();
    for (let i = 1; i <= RATE_HISTORY_CAP + 10; i++) s = reducer(s, { type: "stats", stats: live(i, i * 2) });
    expect(RATE_HISTORY_CAP).toBe(60);
    expect(s.rateHistory).toHaveLength(60);
    expect(s.rateHistory[0]).toEqual({ rx: 11, tx: 22 }); // the 10 oldest fell off
    expect(s.rateHistory[59]).toEqual({ rx: 70, tx: 140 });
  });

  it("does not sample without a session and clears when the session ends", () => {
    let s = reducer(store(), { type: "stats", stats: { rxBps: 5, txBps: 5 } });
    expect(s.rateHistory).toEqual([]);
    s = reducer(s, { type: "stats", stats: live(1, 2) });
    s = reducer(s, { type: "stats", stats: { ...live(0, 0), rxBps: null } }); // a missing rate counts as 0
    expect(s.rateHistory).toEqual([{ rx: 1, tx: 2 }, { rx: 0, tx: 0 }]);
    s = reducer(s, { type: "stats", stats: { rxBps: 0, txBps: 0, session: null } });
    expect(s.rateHistory).toEqual([]);
    const idle = reducer(s, { type: "stats", stats: { rxBps: 0 } });
    expect(idle.rateHistory).toBe(s.rateHistory); // an empty ring stays the same reference — the sparkline doesn't re-render
  });

  it("rateSparkProps feeds the kit Sparkline two shared-scale series once the ring has a shape", () => {
    expect(rateSparkProps([{ rx: 1, tx: 2 }])).toBeNull(); // one sample — no shape yet, nothing renders (as the old wrapper)
    const sp = rateSparkProps([{ rx: 1, tx: 0 }, { rx: 0, tx: 5 }]);
    expect(sp?.series.map((s) => s.data)).toEqual([[1, 0], [0, 5]]); // ↓rx then ↑tx, oldest first, on the kit's shared [0, max] scale
    expect(sp?.ariaLabel).toContain("last 2 s"); // named from the ring: window + cap + peak
    expect(sp?.ariaLabel).toContain(`of ${RATE_HISTORY_CAP}`);
    expect(sp?.ariaLabel).toContain("5 B/s"); // the peak across BOTH series
  });
});

describe("firewall peer helpers", () => {
  const peers: PeerInfo[] = [
    { nodeId: "cc33", name: "zeta", overlayIp: "10.0.0.3", online: true },
    { nodeId: "aa11", name: "Alpha", overlayIp: "10.0.0.1", dnsName: "alpha.idnet", online: false },
    { nodeId: "bb22", name: "beta", overlayIp: "10.0.0.2", dnsName: "box.idnet", online: true },
    { nodeId: "dd44", overlayIp: "10.0.0.4", online: false },
  ];
  const rules: AccessRule[] = [{ id: "r1", nodeId: "aa11", action: "block" }];

  it("searches name, overlay IP and dns name case-insensitively", () => {
    const ids = (q: string) => filterPeers(peers, rules, { query: q, chip: "all" }).map((p) => p.nodeId);
    expect(ids("ALPHA")).toEqual(["aa11"]);
    expect(ids("10.0.0.2")).toEqual(["bb22"]);
    expect(ids("BOX.id")).toEqual(["bb22"]);
    expect(ids("  ")).toEqual(["cc33", "aa11", "bb22", "dd44"]);
    expect(ids("nomatch")).toEqual([]);
  });

  it("chips: online, and blocked = peerDefaultAction says block (an all-nodes rule counts too)", () => {
    const ids = (chip: "all" | "online" | "blocked", r = rules) => filterPeers(peers, r, { query: "", chip }).map((p) => p.nodeId);
    expect(ids("online")).toEqual(["cc33", "bb22"]);
    expect(ids("blocked")).toEqual(["aa11"]);
    const star: AccessRule[] = [{ id: "s", nodeId: "*", action: "block" }, { id: "x", nodeId: "bb22", action: "allow" }];
    expect(ids("blocked", star)).toEqual(["cc33", "aa11", "dd44"]); // the exact-node allow outranks the "*" block
    expect(filterPeers(peers, rules, { query: "a", chip: "online" }).map((p) => p.nodeId)).toEqual(["cc33", "bb22"]); // search AND chip
  });

  it("sort: online first, then by name (node id when unnamed); off keeps the server order", () => {
    expect(sortPeers(peers, true).map((p) => p.nodeId)).toEqual(["bb22", "cc33", "aa11", "dd44"]);
    expect(sortPeers(peers, false)).toBe(peers);
  });

  it("parsePeerView tolerates missing / garbled storage", () => {
    expect(parsePeerView(null)).toEqual(DEFAULT_PEER_VIEW);
    expect(parsePeerView("{oops")).toEqual(DEFAULT_PEER_VIEW);
    expect(parsePeerView(JSON.stringify({ query: "x", chip: "blocked", onlineFirst: true }))).toEqual({ query: "x", chip: "blocked", onlineFirst: true });
    expect(parsePeerView(JSON.stringify({ chip: "nope", onlineFirst: "yes" }))).toEqual(DEFAULT_PEER_VIEW);
  });

  it("the Firewall page filters with the chips and persists the choices", async () => {
    stubServer({
      "/api/state": { state: "connected", status: "connected", peers, appVersion: "1.0" },
      "/api/access-rules": { rules },
    });
    const { view } = await renderAuthed();
    const root = view.container;
    const rows = () => [...root.querySelectorAll("#peers tbody td.name")].map((td) => td.textContent);
    expect(rows()).toHaveLength(4);
    // plan #102 dedupe (AC7): name + dim dns suffix in ONE cell — suffix beyond the name, full dns name when not a prefix, bare name without one
    expect(rows()).toEqual(["zeta", "Alpha.idnet", "beta box.idnet", "dd44…"]);
    expect(root.querySelectorAll("#peers thead th").length).toBe(5); // the "dns name" column is gone
    const chip = (label: string) => [...root.querySelectorAll("#page-firewall button.chip")].find((b) => (b.textContent ?? "").trim() === label) as HTMLButtonElement;
    act(() => chip("blocked").click());
    expect(rows()).toEqual(["Alpha.idnet"]); // plan #102: one name cell — the dns name's part beyond the name rides it (no "dns name" column)
    act(() => chip("online first").click());
    fireEvent.change(root.querySelector("#peer-search")!, { target: { value: "zzz" } });
    expect(root.querySelector("#peers-none-shown")).not.toBeNull();
    expect(JSON.parse(localStorage.getItem(PEER_VIEW_KEY)!)).toEqual({ query: "zzz", chip: "blocked", onlineFirst: true });
  });
});

describe("gatewayStatusLine", () => {
  const gateways = [{ nodeId: "gw1aaaaaaaa", name: "berlin", overlayIp: "10.0.0.9" }, { nodeId: "gw2bbbbbbbb", overlayIp: null }];

  it("keeps the exit-node picker's exact strings", () => {
    expect(gatewayStatusLine({ activeGateway: "local", platform: { localExit: true } })).toBe(
      "routing via this device's own internet — only selected apps and domains sent to a mesh node enter the tunnel",
    );
    expect(gatewayStatusLine({ activeGateway: "local", platform: { name: "Windows", localExit: false, localExitReason: " no WFP " } })).toBe(
      "“this device” exit is not available on Windows (no WFP) — traffic follows the mesh default",
    );
    expect(gatewayStatusLine({ activeGateway: "local", platform: null })).toBe("“this device” exit is not available on this OS () — traffic follows the mesh default");
    expect(gatewayStatusLine({ activeGateway: "gw1aaaaaaaa", gateways })).toBe("routing via berlin (10.0.0.9)");
    expect(gatewayStatusLine({ activeGateway: "gw2bbbbbbbb", gateways })).toBe("routing via gw2bbbbb (?)"); // unnamed: short id
    expect(gatewayStatusLine({ activeGateway: "gone", gateways })).toBe("routing via gone… (?)"); // not in the live list: gatewayLabel's short form (plan #92 dedupe)
    expect(gatewayStatusLine({ activeGateway: null, gateways })).toBe("auto-selecting from 2 exit-node(s)");
    expect(gatewayStatusLine({ activeGateway: null, gateways: [] })).toBe("");
  });

  it("the live exit line shows ONCE on a connected session — the status hero; the Exit-node card copy steps back (plan #92 dedupe)", async () => {
    stubServer({ "/api/state": { state: "connected", status: "connected", peers: [], gateways, activeGateway: "gw1aaaaaaaa", overlayIp: "10.0.0.5", appVersion: "1.0" } });
    const { view } = await renderAuthed();
    const root = view.container;
    expect(root.querySelector("#hero-exit")?.textContent).toBe("exit: routing via berlin (10.0.0.9)"); // the hero carries the line
    expect(root.querySelector("#gateway-status")).toBeNull(); // …and the card's #gateway-status renders nothing it would repeat
    expect(root.querySelector("#status-hero #status")?.textContent).toBe("connected"); // the ids moved into the hero
    // the old glued #summary string is now individual chips: server (only on a cross-profile session — plan #101 C-7) · transport
    // (configured wording, no live plane) · mode
    expect(root.querySelector("#summary")).toBeNull();
    expect(root.querySelector("#status-hero #chip-server")).toBeNull(); // this frame carries no session profile label — the table is the single server render
    expect(root.querySelector("#status-hero #hero-transport")?.textContent).toBe("udp 2");
    expect(root.querySelector("#status-hero #chip-mode")?.textContent).toContain("full tunnel");
    expect(root.querySelector("#hero-ip")?.textContent).toBe("10.0.0.5"); // the overlay IP stays on its own line, not in a chip
  });
});

describe("status hero chips", () => {
  it("renders exit state and tunnel mode as one chip built exactly like the old summary string did", async () => {
    stubServer({ "/api/state": { state: "connected", status: "connected", peers: [], exitNode: true, meshOnly: false, appVersion: "1.0" } });
    const { view } = await renderAuthed();
    expect(view.container.querySelector("#chip-mode")?.textContent).toBe("EXIT NODE · full tunnel");
  });

  it("a TCP-fallback session keeps the warn-coloured transport chip with its text and title", async () => {
    stubServer({ "/api/state": { state: "connected", status: "connected", peers: [], transport: "udp", requestedTransport: "tcp", appVersion: "1.0" } });
    const { view } = await renderAuthed();
    const chip = view.container.querySelector("#hero-transport");
    expect(chip?.textContent).toBe("UDP ← TCP asked"); // the badge wording survives, now in the chip row
    expect(chip?.className).toContain("transport-fallback");
    expect(chip?.getAttribute("title")).toBe("TCP was requested but the server offers no data-link — this session runs on UDP");
  });
});

describe("restart overlay", () => {
  it("reducer: begin → link down → link live ends it; live without a drop does not", () => {
    let s = reducer(store({ connLive: "live" }), { type: "restart-begin", version: "2.0" });
    expect(s).toMatchObject({ restarting: "2.0", restartSawDown: false });
    s = reducer(s, { type: "conn-live", live: true }); // a stray (re)open before the old process went away
    expect(s.restarting).toBe("2.0");
    s = reducer(s, { type: "conn-live", live: false });
    expect(s).toMatchObject({ restarting: "2.0", restartSawDown: true, connLive: "down" });
    s = reducer(s, { type: "conn-live", live: true });
    expect(s).toMatchObject({ restarting: null, restartSawDown: false, connLive: "live" });
  });

  it("reducer: dismiss and logout clear it; dismiss with nothing pending is silent", () => {
    const s = reducer(store(), { type: "restart-begin", version: "2.0" });
    expect(reducer(s, { type: "restart-dismiss" }).restarting).toBeNull();
    expect(reducer(s, { type: "logout" }).restarting).toBeNull();
    const idle = store();
    expect(reducer(idle, { type: "restart-dismiss" })).toBe(idle);
  });

  it("falls back after 60 s to a reload hint with a dismiss button", () => {
    vi.useFakeTimers();
    const st = createStore(reducer, store());
    const ctx = { d: st.dispatch, getState: st.getState } as unknown as ClientCtx;
    const view = render(
      createElement(StoreContext.Provider, { value: st }, createElement(ClientContext.Provider, { value: ctx }, createElement(RestartOverlay))),
    );
    expect(view.container.querySelector("#restart-overlay")).toBeNull();
    act(() => st.dispatch({ type: "restart-begin", version: "2.0" }));
    expect(view.container.querySelector("#restart-overlay")?.textContent).toBe("restarting into v2.0…");
    act(() => void vi.advanceTimersByTime(RESTART_FALLBACK_MS - 1));
    expect(view.container.querySelector("#restart-overlay")?.textContent).toBe("restarting into v2.0…");
    act(() => void vi.advanceTimersByTime(1));
    expect(view.container.querySelector("#restart-overlay")?.textContent).toContain("still restarting — reload the page if this persists");
    act(() => (view.container.querySelector("#restart-dismiss") as HTMLButtonElement).click());
    expect(view.container.querySelector("#restart-overlay")).toBeNull();
    expect(st.getState().restarting).toBeNull();
  });

  it("App: a successful update run shows the overlay until the SSE link drops and comes back", async () => {
    stubServer({ "/api/update": { state: "update-available", version: "2.0", currentVersion: "1.0", autoUpdate: false } });
    const { view, es } = await renderAuthed();
    const root = view.container;
    act(() => (root.querySelector("#run-update") as HTMLButtonElement).click()); // details-head apply button, in the DOM inside the closed <details>
    await settle();
    expect(root.querySelector("#restart-overlay")?.textContent).toBe("restarting into v2.0…");
    act(() => es.onerror!()); // the old process exits
    expect(root.querySelector("#restart-overlay")).not.toBeNull();
    act(() => es.onopen!()); // the new build answers
    expect(root.querySelector("#restart-overlay")).toBeNull();
  });
});

describe("updates card disclosure", () => {
  it("renders collapsed by default with a plain state summary; ids stay queryable inside the closed details", async () => {
    stubServer({ "/api/update": { state: "up-to-date", currentVersion: "1.0", latestVersion: "1.0", autoUpdate: false } });
    const { view } = await renderAuthed();
    const root = view.container;
    await settle();
    const det = root.querySelector("#updates-card details") as HTMLDetailsElement;
    expect(det).not.toBeNull();
    expect(det.open).toBe(false); // collapsed by default (content diet)
    expect(det.querySelector("summary")?.textContent).toBe("updates: up to date");
    expect(root.querySelector("#auto-update-toggle")).not.toBeNull(); // closed <details> keeps children in the DOM
    // plan #102 dedupe: up to date — the body states the source's version once, and never re-prints the build ("this build" is gone; the header #ver owns it)
    act(() => {
      det.open = true;
    });
    expect(det.querySelector("span.dim.mono")?.textContent).toBe("source latest v1.0");
    expect(det.textContent).not.toContain("this build");
  });

  it("the summary shows an available update version", async () => {
    stubServer({ "/api/update": { state: "update-available", version: "2.0", currentVersion: "1.0", latestVersion: "2.0", autoUpdate: false } });
    const { view } = await renderAuthed();
    await settle();
    expect(view.container.querySelector("#updates-card summary")?.textContent).toContain("update available v2.0");
    // plan #102 dedupe: the offer being the source's latest — the summary names that version once; the body repeats nothing
    const det = view.container.querySelector("#updates-card details") as HTMLDetailsElement;
    act(() => {
      det.open = true;
    });
    expect(det.textContent).not.toContain("source latest");
    expect(det.textContent).not.toContain("this build");
  });

  it("plan #90 correction: exactly one apply button — the details-head #run-update next to #check-update; the summary-row CTA is gone", async () => {
    const fetchMock = stubServer({
      "/api/update": { state: "update-available", version: "2.0", currentVersion: "1.0", latestVersion: "2.0", url: "https://dl.example/downloads/2.0/idnet-client-linux-x64", autoUpdate: false },
      "/api/update/run": { ok: true },
    });
    const { view } = await renderAuthed();
    const root = view.container;
    await settle();
    const det = root.querySelector("#updates-card details") as HTMLDetailsElement;

    // expanded: the details head holds the one and only apply button, riding next to "check now" — nothing in the summary row
    act(() => {
      det.open = true;
    });
    // no summary-row CTA anywhere (guards the deleted id without naming it — any other run-update* id fails here)
    expect(Array.from(det.querySelectorAll("[id^='run-update']")).every((el) => el.id === "run-update")).toBe(true);
    expect(det.querySelectorAll("#run-update").length).toBe(1);
    const run = det.querySelector("#run-update") as HTMLButtonElement;
    const check = det.querySelector("#check-update") as HTMLButtonElement;
    expect(run.disabled).toBe(false);
    expect(run.parentNode).toBe(check.parentNode); // both sit in the details head's actions row

    // clicking it still runs the update
    act(() => run.click());
    await settle();
    const runs = fetchMock.mock.calls.filter(([p, init]) => p === "/api/update/run" && (init as RequestInit | undefined)?.method === "POST");
    expect(runs.length).toBe(1);

    // no offer: the button is still there (the head never drops it) but disabled — and no summary CTA reappears
    stubServer({ "/api/update": { state: "up-to-date", currentVersion: "1.0", latestVersion: "1.0", autoUpdate: false } });
    const again = await renderAuthed();
    await settle();
    expect(again.view.container.querySelector("#updates-card [id^='run-update']:not([id='run-update'])")).toBeNull();
    expect((again.view.container.querySelector("#updates-card #run-update") as HTMLButtonElement).disabled).toBe(true);
  });

  it("check now posts /api/update/check and renders the snapshot it answers (plan off-mesh-updates #28)", async () => {
    const fetchMock = stubServer({
      "/api/update": { state: "up-to-date", currentVersion: "1.0", latestVersion: "1.0", autoUpdate: false },
      "/api/update/check": { state: "update-available", version: "2.0", currentVersion: "1.0", latestVersion: "2.0", url: "https://dl.example/downloads/2.0/idnet-client-linux-x64", autoUpdate: false }, // what a landed off-mesh offer looks like
    });
    const { view } = await renderAuthed();
    await settle();
    // plan #92 dedupe: the summary alone states the state — the body has no #update-state line for it…
    expect(view.container.querySelector("#updates-card summary")?.textContent).toBe("updates: up to date");
    expect(view.container.querySelector("#update-state")).toBeNull();

    act(() => (view.container.querySelector("#check-update") as HTMLButtonElement).click());
    await settle();
    const press = fetchMock.mock.calls.filter(([p, init]) => p === "/api/update/check" && (init as RequestInit | undefined)?.method === "POST");
    expect(press.length).toBe(1); // exactly one POST — the reply's fresh snapshot is rendered straight from it
    expect(view.container.querySelector("#updates-card summary")?.textContent).toContain("update available v2.0");
    expect(view.container.querySelector("#update-state")).toBeNull(); // …nor for the offer: the summary names it once
  });

  it("the error state keeps its body line — the unique u.error wording the summary never prints (plan #92 dedupe)", async () => {
    stubServer({ "/api/update": { state: "error", error: "download failed — hash mismatch", currentVersion: "1.0", latestVersion: "1.0", autoUpdate: false } });
    const { view } = await renderAuthed();
    await settle();
    expect(view.container.querySelector("#updates-card summary")?.textContent).toBe("updates: last run failed — open for details");
    expect(view.container.querySelector("#update-state")?.textContent).toBe("download failed — hash mismatch");
  });
});

describe("dns + updates cards on the Connection page (plan #124)", () => {
  it("both cards render inside #page-connection in the pinned order; mesh-only stays visible with an in-card note, editable and saveable", async () => {
    stubServer({ "/api/routing": { routeMode: "mesh", localSubnets: [], exitNodes: { default: "", rules: [] } } });
    const { view } = await renderAuthed();
    const root = view.container;

    // the move itself: plan #124 put both cards back ON the Connection page — no tab click needed, nothing hides them
    const conn = root.querySelector<HTMLElement>("#page-connection")!;
    const card = root.querySelector<HTMLElement>("#dns-card")!;
    const updates = root.querySelector<HTMLElement>("#updates-card")!;
    expect(conn.contains(card)).toBe(true);
    expect(conn.contains(updates)).toBe(true);
    // spec AC2 order: hero → connect bar → profiles table (+ settings card) → DNS card → Updates card, pinned in DOM order
    const follows = (a: Element, b: Element) => (a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0;
    const hero = conn.firstElementChild!;
    const bar = conn.querySelector("#connect-bar")!;
    const table = conn.querySelector("#profiles")!;
    expect([hero, bar, table, card, updates].every(Boolean)).toBe(true);
    expect(follows(hero, bar) && follows(bar, table) && follows(table, card) && follows(card, updates)).toBe(true);

    const dns = conn.querySelector<HTMLElement>("#dns-card")!;
    expect(dns.classList.contains("hidden")).toBe(false); // mesh-only no longer hides anything — the self-hiding .hidden class is gone…
    expect(dns.closest(".hidden")).toBeNull(); // …and nothing above it (its page section) hides either

    const warn = dns.querySelector("p.warn-text"); // instead an explicit in-card warning names Mesh Only
    expect(warn?.textContent).toContain("Mesh Only");
    expect((root.querySelector("#save-dns") as HTMLButtonElement).disabled).toBe(false); // controls stay enabled — the values apply at the next full-tunnel connect
  });

  it("with full tunnel (the default) no mesh-only warning is rendered", async () => {
    stubServer(); // /api/routing without a routeMode key reads as full, like routing.json itself
    const { view } = await renderAuthed();
    expect(view.container.querySelector("#dns-card p.warn-text")).toBeNull();
  });
});

describe("profile rows", () => {
  const selections = (fetchMock: ReturnType<typeof stubServer>) =>
    fetchMock.mock.calls.filter(([p]) => p === "/api/selection").map(([, init]) => JSON.parse(String(init?.body)).profileId);

  it("Enter / Space / click select a row — since plan #113 the rows are the screen's ONE profile pick; the row's buttons never select it", async () => {
    const fetchMock = stubServer({
      "/api/profiles": { profiles: [{ id: "p1", name: "home", host: "h", tcpPort: 1, udpPort: 2 }, { id: "p2", name: "work", host: "w", tcpPort: 3, udpPort: 4 }], activeId: "p1" },
    });
    const { view } = await renderAuthed();
    const root = view.container;
    const rows = () => [...root.querySelectorAll<HTMLTableRowElement>("#profiles tbody tr")];
    // plan #113 D1: no bar select to read — the selection truth is the rows' aria-pressed (+ the persisted /api/selection POSTs)
    const pressed = () => rows().map((r) => r.getAttribute("aria-pressed"));
    expect(rows().map((r) => [r.getAttribute("role"), r.tabIndex])).toEqual([["button", 0], ["button", 0]]);

    rows()[1].focus();
    fireEvent.keyDown(rows()[1], { key: "Enter" });
    expect(pressed()).toEqual(["false", "true"]);
    expect(rows()[1].classList.contains("active-prof")).toBe(true);
    expect(selections(fetchMock)).toEqual(["p2"]);

    const space = fireEvent.keyDown(rows()[0], { key: " " });
    expect(space).toBe(false); // preventDefault — Space doesn't scroll the page
    expect(pressed()).toEqual(["true", "false"]);

    fireEvent.keyDown(rows()[0], { key: "Enter" }); // already active: a no-op, like re-picking the same option
    fireEvent.keyDown(rows()[0], { key: "x" });
    expect(selections(fetchMock)).toEqual(["p2", "p1"]);

    const editBtn = rows()[1].querySelector("button")!;
    fireEvent.keyDown(editBtn, { key: "Enter" }); // bubbles to the row — but belongs to the button
    act(() => editBtn.click()); // opens the edit modal, does not select
    expect(pressed()).toEqual(["true", "false"]);
    expect(document.querySelector('[role="dialog"]')).not.toBeNull();
    act(() => void fireEvent.keyDown(document.activeElement!, { key: "Escape" }));

    act(() => (rows()[1].querySelector("button.danger") as HTMLButtonElement).click()); // delete → confirm, not select
    expect(pressed()).toEqual(["true", "false"]);
    act(() => void fireEvent.keyDown(document.activeElement!, { key: "Escape" }));

    act(() => (rows()[1].querySelector("td.name") as HTMLElement).click());
    expect(pressed()).toEqual(["false", "true"]);
    expect(selections(fetchMock)).toEqual(["p2", "p1", "p2"]);
  });
});

describe("connection card rows", () => {
  it("profile label + the big toggle + the Exit-node picker share .conn-primary; Routing mode and Transport collapse in the card below it", async () => {
    stubServer(); // a stored token signs in on load — renderAuthed needs the fetch/EventSource stubs first
    const { view } = await renderAuthed();
    const c = view.container;
    const primary = c.querySelector(".conn-primary")!;
    expect(primary.contains(c.querySelector("#profile-label"))).toBe(true); // plan #113 D1: the bar LABELS the active profile (the old #profile-select is gone)
    expect(primary.contains(c.querySelector("#toggle"))).toBe(true);
    expect(primary.contains(c.querySelector("#gateway-select"))).toBe(true); // plan #74: the Exit-node select line joins the bar
    // plan #74: Routing mode + Transport collapse into a closed "Advanced" details in the card's .conn-settings
    const advanced = c.querySelector<HTMLDetailsElement>(".conn-settings > details.conn-advanced")!;
    expect(advanced.open).toBe(false);
    for (const id of ["#route-mode", "#transport-select"]) {
      const el = c.querySelector(id)!;
      expect(el, id).not.toBeNull();
      expect(primary.contains(el)).toBe(false); // machine-wide settings never join the primary row
      expect(el.closest(".conn-setting")?.parentElement).toBe(advanced); // stacked setting lines live inside the details
    }
    // plan exit-node-picker-in-connection-card, reshaped by plan #74: the picker left, its status line stayed
    const settings = c.querySelector(".conn-settings")!;
    expect(settings.contains(c.querySelector("#gateway-status"))).toBe(true);
    expect(settings.contains(c.querySelector("#gateway-select"))).toBe(false);
    expect(c.querySelectorAll("#profile-label, #toggle, #route-mode, #transport-select, #gateway-select")).toHaveLength(5); // all ids present and unique (plan #113 D1: #profile-select → #profile-label)
  });
});
