// Plan route-mode-selector (task 06) against the real App wiring, reshaped by plan route-mode-combobox: the Connection page's
// "Routing mode" line is one native <select id="route-mode"> (Full tunnel / App split / Domain routing / Mesh only) plus a visible
// #route-mode-desc line — options the host cannot run stay listed but disabled with their reason, a pick is an optimistic PUT
// /api/routing { routeMode } reverted on failure, and a live session in another mode gets a status line. The stored mode then gates
// the other surfaces: AppsCard only in App split (warning on an empty list), the exit picker per mode (no "this device" in Full/App
// split, the unmatched-traffic target with persistence in Domain routing, hidden in Mesh only), and the Routing page's
// rule/group/observation controls only in Domain routing.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { MESH_ONLY_HINT } from "../pages/connection/meshOnly";
import { nextConnectRouteMode, parseRouteMode, routeModePending, routeModeUnavailable } from "../utils";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const GATEWAYS = [
  { nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" },
  { nodeId: "gw2", name: "amsterdam", overlayIp: "10.0.0.12" },
];
const PLATFORM_ALL = { name: "Linux", apps: true, localExit: true };
const connected = (extra: Record<string, unknown> = {}) => ({ state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: PLATFORM_ALL, gateways: GATEWAYS, ...extra });
const routing = (extra: Record<string, unknown> = {}) => ({ localSubnets: [], exitNodes: { default: "", groups: [{ name: "G", gateway: "gw1" }], rules: [{ id: "r1", pattern: "a\\.com", gateway: "gw1", group: "G" }] }, ...extra });

type FetchMock = ReturnType<typeof stubServer>;
const puts = (fm: FetchMock) => fm.mock.calls.filter(([p, init]) => p === "/api/routing" && init?.method === "PUT").map(([, init]) => JSON.parse(String(init!.body)));
const selects = (fm: FetchMock) => fm.mock.calls.filter(([p]) => p === "/api/gateway/select").map(([, init]) => JSON.parse(String(init!.body)));

async function boot(state: Record<string, unknown>, rt: Record<string, unknown>) {
  const fetchMock = stubServer({ "/api/state": state, "/api/routing": rt });
  const { view, es } = await renderAuthed();
  return { c: view.container, fetchMock, es };
}

// plan route-mode-combobox: the selector is one native <select>; picks are change events, never clicks
const sel = (c: HTMLElement) => c.querySelector<HTMLSelectElement>("#route-mode")!;
const opt = (c: HTMLElement, mode: string) => c.querySelector<HTMLOptionElement>(`#route-mode option[value="${mode}"]`)!;
const desc = (c: HTMLElement) => c.querySelector("#route-mode-desc")?.textContent;
const describedBy = (c: HTMLElement) => (sel(c).getAttribute("aria-describedby") ?? "").split(" ");
const pick = (c: HTMLElement, mode: string) => fireEvent.change(sel(c), { target: { value: mode } });

describe("route-mode helpers", () => {
  it("parses routeMode, falling back to the legacy fullTunnel flag for an old backend", () => {
    expect(parseRouteMode({ routeMode: "domains" })).toBe("domains");
    expect(parseRouteMode({ routeMode: " APPS " })).toBe("apps");
    expect(parseRouteMode({ routeMode: "bogus", fullTunnel: false })).toBe("mesh");
    expect(parseRouteMode({ fullTunnel: false })).toBe("mesh");
    expect(parseRouteMode({})).toBe("full");
  });

  it("names the reason a segment is unavailable — the host's own words first, a generic text otherwise", () => {
    expect(routeModeUnavailable("full", null)).toBeNull();
    expect(routeModeUnavailable("mesh", null)).toBeNull();
    expect(routeModeUnavailable("apps", { apps: true })).toBeNull();
    expect(routeModeUnavailable("apps", { apps: false, appsReason: "cgroup v1 host" })).toBe("cgroup v1 host");
    expect(routeModeUnavailable("apps", null)).toBe("not supported on this platform");
    expect(routeModeUnavailable("domains", { localExit: false, localExitReason: " no WFP " })).toBe("no WFP");
    expect(routeModeUnavailable("domains", { localExit: true })).toBeNull();
  });

  it("the next connect's mode mirrors the backend: degrade to full, empty App split runs mesh, exit nodes keep the stored mode", () => {
    const st = { state: "connected" as const, platform: { apps: true, localExit: true } };
    expect(nextConnectRouteMode({ st, routeMode: "apps", allowedApps: [] })).toBe("mesh");
    expect(nextConnectRouteMode({ st, routeMode: "apps", allowedApps: ["a"] })).toBe("apps");
    expect(nextConnectRouteMode({ st: { ...st, platform: { localExit: false } }, routeMode: "domains", allowedApps: [] })).toBe("full");
    expect(nextConnectRouteMode({ st: { ...st, exitNode: true, platform: null }, routeMode: "domains", allowedApps: [] })).toBe("domains");
    // pending compares against that effective mode, never while idle
    expect(routeModePending({ st: { ...st, routeMode: "mesh" }, routeMode: "apps", allowedApps: [] })).toBe(false);
    expect(routeModePending({ st: { ...st, routeMode: "full" }, routeMode: "mesh", allowedApps: [] })).toBe(true);
    expect(routeModePending({ st: { state: "idle" }, routeMode: "mesh", allowedApps: [] })).toBe(false);
  });
});

describe("routing mode selector", () => {
  it("renders a labelled select with the next-connect badge and the stored mode's description; the stored mode is selected", async () => {
    const { c } = await boot(connected(), routing({ routeMode: "domains" }));
    const select = sel(c);
    expect(select.tagName).toBe("SELECT");
    const label = select.closest("label")!;
    expect(label.classList.contains("conn-setting")).toBe(true); // laid out like the Transport line
    expect(label.htmlFor).toBe("route-mode");
    expect(label.textContent?.startsWith("Routing mode")).toBe(true);
    const options = [...select.options];
    expect(options.map((o) => o.value)).toEqual(["full", "apps", "domains", "mesh"]);
    expect(options.map((o) => o.textContent)).toEqual(["Full tunnel", "App split", "Domain routing", "Mesh only"]);
    expect(select.value).toBe("domains");
    expect(options.every((o) => !o.disabled)).toBe(true); // this host can do all four
    expect([...label.querySelectorAll(".apply-badge")].map((b) => b.getAttribute("data-apply"))).toEqual(["next-connect"]);
    expect(desc(c)).toBe("domain routing — only domains matched by your rules use their exit nodes, unmatched traffic goes to the picked target");
    expect(c.querySelector("#route-mode-desc")!.className).toBe("dim hint");
    expect(describedBy(c)).toEqual(["route-mode-desc"]); // nothing unavailable, nothing pending
    // the radio group is gone: no radio(group) role, no group label, no per-segment ids, no radio inputs (built selectors keep the
    // old literals out of the tree, so a repo grep for them stays empty)
    expect(c.querySelector('[role^="radio"]')).toBeNull();
    expect(c.querySelector("#route-mode-label")).toBeNull();
    expect(c.querySelectorAll(["full", "apps", "domains", "mesh"].map((m) => "#route-mode-" + m).join(", "))).toHaveLength(0);
    expect(c.querySelector('input[name="route-mode"]')).toBeNull();
    expect(c.querySelector("#full-tunnel-cb")).toBeNull(); // the old checkbox is gone
    expect(c.querySelector("#route-mode-unavailable")).toBeNull();
  });

  it("disables App split / Domain routing where the host cannot run them, with the reason as option title and described text", async () => {
    const { c } = await boot(connected({ platform: { name: "Windows", localExit: false, localExitReason: "no WFP filter" } }), routing());
    expect(opt(c, "full").disabled).toBe(false);
    expect(opt(c, "mesh").disabled).toBe(false);
    expect(opt(c, "apps").disabled).toBe(true); // still listed, just not pickable
    expect(opt(c, "domains").disabled).toBe(true);
    expect(opt(c, "apps").title).toBe("App split is not available here — not supported on this platform");
    expect(opt(c, "domains").title).toBe("Domain routing is not available here — no WFP filter");
    expect(opt(c, "full").title).toBe("full tunnel — all traffic through the exit node"); // an enabled option's title is its words
    expect(c.querySelector("#route-mode-why-domains")?.textContent).toContain("Domain routing: no WFP filter");
    expect(c.querySelector("#route-mode-why-apps")?.textContent).toContain("App split: not supported on this platform");
    expect(describedBy(c)).toEqual(["route-mode-desc", "route-mode-unavailable"]);
  });

  it("a stored but unavailable mode stays the selected value, with its description and the full-tunnel note", async () => {
    const { c } = await boot(connected({ platform: { name: "Windows", localExit: false, localExitReason: "no WFP filter" } }), routing({ routeMode: "domains" }));
    expect(sel(c).value).toBe("domains");
    expect(opt(c, "domains").disabled).toBe(true);
    expect(desc(c)).toContain("domain routing — only domains matched");
    expect(c.querySelector("#route-mode-why-domains")?.textContent).toContain("— connects run as full tunnel");
  });

  it("shows the host's own App split reason (Linux without cgroup v2)", async () => {
    const { c } = await boot(connected({ platform: { name: "Linux", apps: false, appsReason: "cgroup v2 is not mounted", localExit: true } }), routing());
    expect(opt(c, "apps").disabled).toBe(true);
    expect(opt(c, "apps").title).toContain("cgroup v2 is not mounted");
    expect(c.querySelector("#route-mode-why-apps")?.textContent).toContain("cgroup v2 is not mounted");
    expect(opt(c, "domains").disabled).toBe(false);
  });

  it("a pick PUTs { routeMode } optimistically and toasts that it applies at the next connect", async () => {
    const { c, fetchMock } = await boot(connected({ routeMode: "full" }), routing());
    expect(desc(c)).toBe("full tunnel — all traffic through the exit node");
    fetchMock.mockClear();
    pick(c, "mesh");
    expect(sel(c).value).toBe("mesh"); // optimistic
    expect(desc(c)).toBe("mesh only — peers reachable by overlay IP, nothing else on this machine is touched"); // follows the pick
    await settle();
    expect(puts(fetchMock)).toEqual([{ routeMode: "mesh" }]); // exactly one PUT, exactly the one field
    expect(document.body.textContent).toContain("mesh only — peers reachable by overlay IP, nothing else on this machine is touched; applies at the next connect");
    // the live session still runs Full tunnel: the status line says so, and the shell's banner lists the mode
    expect(c.querySelector("#route-mode-pending")?.textContent).toBe("this session runs Full tunnel — Mesh only applies at the next connect");
    expect(describedBy(c)).toEqual(["route-mode-desc", "route-mode-pending"]);
    expect(c.querySelector("#reconnect-banner")?.textContent).toContain("(routing mode)");
  });

  it("a rejected pick reverts the selector and its description and toasts the server's reason", async () => {
    const { c, fetchMock } = await boot(connected({ routeMode: "full" }), routing());
    const ok = fetchMock.getMockImplementation()!;
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) =>
      init?.method === "PUT" ? ({ status: 400, ok: false, statusText: "Bad Request", json: async () => ({ error: "unknown route mode 'x'" }) } as never) : ok(path, init),
    );
    pick(c, "domains");
    expect(desc(c)).toContain("domain routing"); // optimistic
    await settle();
    expect(sel(c).value).toBe("full");
    expect(desc(c)).toBe("full tunnel — all traffic through the exit node"); // reverted with the selection
    expect(document.body.textContent).toContain("unknown route mode 'x'");
    expect(c.querySelector("#route-mode-pending")).toBeNull();
    expect(describedBy(c)).toEqual(["route-mode-desc"]);
  });

  it("App split with an empty list (live: mesh) shows the empty-list warning, not a misleading pending line", async () => {
    const { c } = await boot(connected({ routeMode: "mesh", meshOnly: true }), routing({ routeMode: "apps" }));
    expect(c.querySelector("#route-mode-pending")).toBeNull();
    expect(c.querySelector("#reconnect-banner")).toBeNull();
    expect(c.querySelector("#apps-empty-warning")?.textContent).toBe("no apps selected — only the mesh is reachable, internet goes direct");
  });
});

describe("AppsCard follows the route mode", () => {
  const appsFetches = (fm: FetchMock) => fm.mock.calls.filter(([p]) => String(p) === "/api/apps");

  it.each(["full", "domains", "mesh"])("%s: no card and no /api/apps fetch even on a capable host", async (mode) => {
    const { c, fetchMock } = await boot(connected(), routing({ routeMode: mode, allowedApps: ["firefox.desktop"] }));
    expect(c.querySelector("#apps-card")).toBeNull();
    expect(appsFetches(fetchMock)).toHaveLength(0);
  });

  it("apps: the card renders; a non-empty list has no warning", async () => {
    const { c, fetchMock } = await boot(connected(), routing({ routeMode: "apps", allowedApps: ["firefox.desktop"] }));
    expect(c.querySelector("#apps-card")).not.toBeNull();
    expect(c.querySelector("#apps-empty-warning")).toBeNull();
    expect(appsFetches(fetchMock)).toHaveLength(1);
  });

  it("switching the selector to App split brings the card in (empty list → warning)", async () => {
    const { c } = await boot(connected(), routing());
    expect(c.querySelector("#apps-card")).toBeNull();
    pick(c, "apps");
    await settle();
    expect(c.querySelector("#apps-card #apps-empty-warning")).not.toBeNull();
    expect(document.body.textContent).toContain("no apps selected yet: only the mesh is reachable");
  });
});

describe("exit-node picker per mode", () => {
  const options = (c: HTMLElement) => [...c.querySelectorAll<HTMLOptionElement>("#gateway-select option")].map((o) => [o.value, o.textContent]);

  it.each(["full", "apps"])("%s: auto + mesh gateways, no 'this device'; a pick only live-selects, never writes the default", async (mode) => {
    const { c, fetchMock } = await boot(connected({ activeGateway: "gw2" }), routing({ routeMode: mode, allowedApps: ["a"] }));
    expect(options(c)).toEqual([
      ["", "auto (first available)"],
      ["gw1", "frankfurt (10.0.0.11)"],
      ["gw2", "amsterdam (10.0.0.12)"],
    ]);
    expect(c.querySelector<HTMLSelectElement>("#gateway-select")!.value).toBe("gw2");
    expect(c.querySelector('label[for="gateway-select"]')?.textContent).toBe(mode === "apps" ? "The selected apps go through" : "All traffic goes through");
    fetchMock.mockClear();
    fireEvent.change(c.querySelector("#gateway-select")!, { target: { value: "gw1" } });
    await settle();
    expect(selects(fetchMock)).toEqual([{ nodeIdHex: "gw1" }]);
    expect(puts(fetchMock)).toEqual([]); // ExitNodes.Default is never touched outside Domain routing
  });

  it("a stale 'local' pick in Full tunnel reads as auto", async () => {
    const { c } = await boot(connected({ activeGateway: "local" }), routing());
    expect(c.querySelector<HTMLSelectElement>("#gateway-select")!.value).toBe("");
  });

  it("mesh: no picker, the mesh-only hint instead", async () => {
    const { c } = await boot(connected(), routing({ routeMode: "mesh" }));
    expect(c.querySelector("#gateway-panel")).toBeNull();
    expect(c.querySelector("#page-connection")!.textContent).toContain(MESH_ONLY_HINT);
  });

  it("domains: labelled as the unmatched-traffic target, 'this device (direct)' first and selected while the default is unset", async () => {
    const { c } = await boot(connected({ routeMode: "domains" }), routing({ routeMode: "domains" }));
    expect(c.querySelector('label[for="gateway-select"]')?.textContent).toBe("Unmatched traffic goes to");
    expect(options(c)).toEqual([
      ["local", "this device (direct)"],
      ["gw1", "frankfurt (10.0.0.11)"],
      ["gw2", "amsterdam (10.0.0.12)"],
    ]);
    expect(c.querySelector<HTMLSelectElement>("#gateway-select")!.value).toBe("local");
    expect(c.querySelector("#gateway-status")?.textContent).toBe("unmatched traffic → this device (direct)");
  });

  it("domains: the stored default is selected (an offline node stays renderable)", async () => {
    const { c } = await boot(connected({ routeMode: "domains" }), routing({ routeMode: "domains", exitNodes: { default: "gw9deadbeef", groups: [], rules: [] } }));
    expect(c.querySelector<HTMLSelectElement>("#gateway-select")!.value).toBe("gw9deadbeef");
    expect(options(c).at(-1)?.[1]).toContain("(offline)");
  });

  it("domains: a pick persists ExitNodes.Default AND live-selects; 'this device' clears the default (null = direct)", async () => {
    const { c, fetchMock } = await boot(connected({ routeMode: "domains" }), routing({ routeMode: "domains" }));
    fetchMock.mockClear();
    fireEvent.change(c.querySelector("#gateway-select")!, { target: { value: "gw2" } });
    await settle();
    expect(puts(fetchMock)).toEqual([{ exitNodes: { default: "gw2" } }]);
    expect(selects(fetchMock)).toEqual([{ nodeIdHex: "gw2" }]);
    expect(c.querySelector<HTMLSelectElement>("#gateway-select")!.value).toBe("gw2"); // the stored default followed

    fetchMock.mockClear();
    fireEvent.change(c.querySelector("#gateway-select")!, { target: { value: "local" } });
    await settle();
    expect(puts(fetchMock)).toEqual([{ exitNodes: { default: null } }]);
    expect(selects(fetchMock)).toEqual([{ nodeIdHex: "local" }]);
  });

  it("domains stored while the live session runs Full tunnel: the pick is stored, not pushed into the session", async () => {
    const { c, fetchMock } = await boot(connected({ routeMode: "full" }), routing({ routeMode: "domains" }));
    fetchMock.mockClear();
    fireEvent.change(c.querySelector("#gateway-select")!, { target: { value: "local" } });
    await settle();
    expect(puts(fetchMock)).toEqual([{ exitNodes: { default: null } }]);
    expect(selects(fetchMock)).toEqual([]); // the engine would refuse "this device" outside Domain routing
    expect(document.body.textContent).toContain("unmatched traffic → this device (direct) — applies at the next connect");
  });

  it("domains on a host without per-destination routing degrades to the full-tunnel picker", async () => {
    const { c } = await boot(connected({ platform: { name: "Windows", localExit: false } }), routing({ routeMode: "domains" }));
    expect(options(c)[0]).toEqual(["", "auto (first available)"]);
    expect(options(c).some(([v]) => v === "local")).toBe(false);
  });
});

describe("Routing page gating", () => {
  async function openRouting(rt: Record<string, unknown>, state = connected()) {
    const r = await boot(state, rt);
    act(() => (r.c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    await settle();
    return r;
  }
  const controls = ["#new-group", "#add-rule", "#save-exit-nodes", "#observe-dns", "#capture-add"];
  const disabled = (c: HTMLElement) => controls.map((id) => [id, c.querySelector<HTMLButtonElement | HTMLInputElement>(id)!.disabled]);

  it("the master switch is gone in every mode", async () => {
    const { c } = await openRouting(routing({ routeMode: "domains", exitRulesEnabled: false }));
    expect(c.querySelector("#exit-enabled")).toBeNull();
    expect(c.querySelector("#page-routing")!.textContent).not.toContain("per-domain exit routing (off");
  });

  it.each(["full", "apps"])("%s: rule, group, observation and capture-add controls are disabled with the Domain-routing hint", async (mode) => {
    const { c } = await openRouting(routing({ routeMode: mode }));
    expect(disabled(c)).toEqual(controls.map((id) => [id, true]));
    act(() => (c.querySelector('#exit-rules tr.er-group button[aria-expanded]') as HTMLButtonElement).click()); // folding stays available
    expect(c.querySelector<HTMLInputElement>("#exit-rules .er-pattern")!.disabled).toBe(true);
    expect(c.querySelector<HTMLInputElement>("#exit-rules .er-gname")!.disabled).toBe(true);
    expect(c.querySelector("#exit-rules-inert")?.textContent).toContain("applies only in Domain routing");
    expect(c.querySelector("#capture-inert")?.textContent).toContain("applies only in Domain routing");
  });

  it("mesh: disabled with the mesh-only hint", async () => {
    const { c } = await openRouting(routing({ routeMode: "mesh" }));
    expect(disabled(c)).toEqual(controls.map((id) => [id, true]));
    expect(c.querySelector("#exit-rules-inert")?.textContent).toBe(MESH_ONLY_HINT);
  });

  it("domains: everything enabled, no hint; the mirror reads the unmatched-traffic target", async () => {
    const { c } = await openRouting(routing({ routeMode: "domains" }));
    expect(disabled(c)).toEqual(controls.map((id) => [id, false]));
    expect(c.querySelector("#exit-rules-inert")).toBeNull();
    expect(c.querySelector("#capture-inert")).toBeNull();
    expect(c.querySelector('label[for="exit-default"]')?.textContent).toContain("unmatched traffic →");
    expect(c.querySelector<HTMLInputElement>("#exit-default")!.value).toBe("this device (direct)");
  });

  it("domains with a stored node default mirrors that node", async () => {
    const { c } = await openRouting(routing({ routeMode: "domains", exitNodes: { default: "gw1", groups: [], rules: [] } }));
    expect(c.querySelector<HTMLInputElement>("#exit-default")!.value).toBe("frankfurt");
  });
});
