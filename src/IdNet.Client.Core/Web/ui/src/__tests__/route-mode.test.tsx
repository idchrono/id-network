// Plan route-mode-selector (task 06) against the real App wiring, reshaped by plan route-mode-combobox and reduced to two modes by plan
// full-tunnel-app-domain-rules: the Connection page's "Routing mode" line is one native <select id="route-mode"> (Full tunnel / Mesh only)
// plus a visible #route-mode-desc line — a pick is an optimistic PUT /api/routing { routeMode } reverted on failure, and a live session in
// another mode gets a status line (Android's "this device" + no selected apps runs mesh only, which never reads as pending). Full tunnel's
// "Exit node" line is the unmatched-traffic TARGET picker (auto, the nodes, "this device (direct)" where the host can send traffic out its
// own internet) that persists ExitNodes.Default and live-selects; hidden in Mesh only. Plan exit-node-picker-in-connection-card moved it
// from its own Exit Node card into the Connection card's .conn-settings; plan #74 moved the select line itself into #connect-bar (its
// status/hint lines stay in the card, the Mesh-only hint rides with the select) and collapsed Routing mode + Transport into a closed
// "Advanced · applies at the next connect" details. The app list no longer renders on the Connection
// page. The Routing page's rule/group/observation/capture controls act in Full tunnel and are disabled in Mesh only.
// Plan static-exit-node-groups: every next-connect prediction (the Android "this device" + no
// tunnel app → mesh only fallback, the pending line, the reconnect banner) reads the SAVED per-node app sections, never an unsaved draft.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { MESH_ONLY_HINT } from "../pages/connection/meshOnly";
import type { AppAssignment } from "../types";
import { localTargetOffered, nextConnectRouteMode, parseRouteMode, routeModePending, unmatchedTarget, unmatchedTargetLabel } from "../utils";
import { persistRoutingPuts, renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const GATEWAYS = [
  { nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" },
  { nodeId: "gw2", name: "amsterdam", overlayIp: "10.0.0.12" },
];
const PLATFORM_ALL = { name: "Linux", apps: true, localExit: true };
const ANDROID = { name: "Android", apps: true, localExit: false, localExitReason: "VpnService routes are fixed at connect" };
const WINDOWS_NO_WFP = { name: "Windows", localExit: false, localExitReason: "no WFP filter" };
const connected = (extra: Record<string, unknown> = {}) => ({ state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: PLATFORM_ALL, gateways: GATEWAYS, routeMode: "full", ...extra });
const routing = (extra: Record<string, unknown> = {}, exitDefault = "", apps: { app: string; gateway: string }[] = []) => ({
  localSubnets: [],
  exitNodes: { default: exitDefault, rules: [{ id: "r1", pattern: "a\\.com", gateway: "gw1" }], apps, domainOff: [], appOff: [] },
  ...extra,
});
// the next-connect helpers read exitSaved — a saved snapshot with these assignments (the draft is irrelevant to them)
const saved = (...apps: AppAssignment[]) => ({ rules: [], apps, domainOff: [], appOff: [] });
const tunA = (app: string, gateway = "gw1"): AppAssignment => ({ uid: app + "@" + gateway, app, gateway });

type FetchMock = ReturnType<typeof stubServer>;
const puts = (fm: FetchMock) => fm.mock.calls.filter(([p, init]) => p === "/api/routing" && init?.method === "PUT").map(([, init]) => JSON.parse(String(init!.body)));
const selects = (fm: FetchMock) => fm.mock.calls.filter(([p]) => p === "/api/gateway/select").map(([, init]) => JSON.parse(String(init!.body)));

async function boot(state: Record<string, unknown>, rt: Record<string, unknown>, extra: Record<string, unknown> = {}) {
  const fetchMock = stubServer({ "/api/state": state, "/api/routing": rt, ...extra });
  const { view, es } = await renderAuthed();
  return { c: view.container, fetchMock, es };
}

// plan route-mode-combobox: the selector is one native <select>; picks are change events, never clicks
const sel = (c: HTMLElement) => c.querySelector<HTMLSelectElement>("#route-mode")!;
const desc = (c: HTMLElement) => c.querySelector("#route-mode-desc")?.textContent;
const describedBy = (c: HTMLElement) => (sel(c).getAttribute("aria-describedby") ?? "").split(" ");
const pick = (c: HTMLElement, mode: string) => fireEvent.change(sel(c), { target: { value: mode } });
const FULL_WORDS = "full tunnel — selected apps and domain rules first, the rest to the target below";
const MESH_WORDS = "mesh only — peers reachable by overlay IP, nothing else on this machine is touched";

describe("route-mode helpers", () => {
  it("parses routeMode (full | mesh, any case); an unknown or missing name reads as full", () => {
    expect(parseRouteMode({ routeMode: "full" })).toBe("full");
    expect(parseRouteMode({ routeMode: " MESH " })).toBe("mesh");
    expect(parseRouteMode({ routeMode: " DOMAINS " })).toBe("full");
    expect(parseRouteMode({})).toBe("full");
  });

  it("the next connect's mode mirrors DesktopApp.ConnectRouteMode: Android's 'this device' + no saved tunnel app runs mesh only", () => {
    const st = { state: "connected" as const, platform: ANDROID };
    expect(nextConnectRouteMode({ st, routeMode: "full", exitSaved: saved(), exitDefault: "local" })).toBe("mesh");
    expect(nextConnectRouteMode({ st, routeMode: "full", exitSaved: saved(tunA("com.a")), exitDefault: "local" })).toBe("full");
    expect(nextConnectRouteMode({ st, routeMode: "full", exitSaved: saved(tunA("com.a", "local")), exitDefault: "local" })).toBe("mesh"); // the "this device" section carries nothing into the tunnel
    expect(nextConnectRouteMode({ st, routeMode: "full", exitSaved: saved(tunA("com.a", "")), exitDefault: "local" })).toBe("full"); // the follow-target bucket still uses the tunnel
    expect(nextConnectRouteMode({ st, routeMode: "full", exitSaved: saved(), exitDefault: "" })).toBe("full"); // auto: every app in the tunnel
    expect(nextConnectRouteMode({ st, routeMode: "full", exitSaved: saved(), exitDefault: "gw1" })).toBe("full");
    expect(nextConnectRouteMode({ st: { ...st, platform: PLATFORM_ALL }, routeMode: "full", exitSaved: saved(), exitDefault: "local" })).toBe("full"); // per-destination routing: domains still apply
    expect(nextConnectRouteMode({ st: { ...st, exitNode: true }, routeMode: "full", exitSaved: saved(), exitDefault: "local" })).toBe("full"); // an exit node ignores apps/domains
    expect(nextConnectRouteMode({ st, routeMode: "mesh", exitSaved: saved(tunA("com.a")), exitDefault: "gw1" })).toBe("mesh");
  });

  it("pending compares the live mode against that effective mode, never while idle", () => {
    const st = { state: "connected" as const, platform: ANDROID };
    expect(routeModePending({ st: { ...st, routeMode: "mesh" }, routeMode: "full", exitSaved: saved(), exitDefault: "local" })).toBe(false); // the fallback ran — nothing pending
    expect(routeModePending({ st: { ...st, routeMode: "mesh" }, routeMode: "full", exitSaved: saved(tunA("com.a")), exitDefault: "local" })).toBe(true); // a tunnel app got saved since
    expect(routeModePending({ st: { ...st, routeMode: "full" }, routeMode: "mesh", exitSaved: saved(), exitDefault: "" })).toBe(true);
    expect(routeModePending({ st: { state: "idle" }, routeMode: "mesh", exitSaved: saved(), exitDefault: "" })).toBe(false);
  });

  it("the unmatched-traffic target: missing = auto, 'local' = this device (direct), else the node", () => {
    expect(unmatchedTarget("")).toBe("");
    expect(unmatchedTarget(null)).toBe("");
    expect(unmatchedTarget("local")).toBe("local");
    expect(unmatchedTarget("gw1")).toBe("gw1");
    expect(unmatchedTargetLabel("", GATEWAYS)).toBe("auto (first available)");
    expect(unmatchedTargetLabel("local", GATEWAYS)).toBe("this device (direct)");
    expect(unmatchedTargetLabel("gw1", GATEWAYS)).toBe("frankfurt");
    expect(localTargetOffered(PLATFORM_ALL)).toBe(true);
    expect(localTargetOffered(ANDROID)).toBe(true); // per-app tunnel
    expect(localTargetOffered({ name: "Linux", apps: false, localExit: true })).toBe(true);
    expect(localTargetOffered(WINDOWS_NO_WFP)).toBe(false);
    expect(localTargetOffered(null)).toBe(false);
  });
});

describe("routing mode selector", () => {
  it("renders a labelled select with exactly two options, the next-connect badge and the stored mode's description", async () => {
    const { c } = await boot(connected(), routing({ routeMode: "full" }));
    const select = sel(c);
    expect(select.tagName).toBe("SELECT");
    const label = c.querySelector<HTMLLabelElement>('label[for="route-mode"]')!; // plan #125 C1: the label is the row's htmlFor sibling, not a wrapper
    expect(label.classList.contains("conn-setting")).toBe(true); // laid out like the Transport line
    expect(label.htmlFor).toBe("route-mode");
    expect(label.textContent?.startsWith("Routing mode")).toBe(true);
    const options = [...select.options];
    expect(options.map((o) => o.value)).toEqual(["full", "mesh"]);
    expect(options.map((o) => o.textContent)).toEqual(["Full tunnel", "Mesh only"]);
    expect(options.map((o) => o.title)).toEqual([FULL_WORDS, MESH_WORDS]);
    expect(select.value).toBe("full");
    expect(options.every((o) => !o.disabled)).toBe(true);
    expect([...select.parentElement!.querySelectorAll(".apply-badge")].map((b) => b.getAttribute("data-apply"))).toEqual(["next-connect"]); // plan #125 C1: the badge sits with the control in the shared .row-cell
    expect(desc(c)).toBe(FULL_WORDS);
    expect(c.querySelector("#route-mode-desc")!.className).toBe("dim hint");
    expect(describedBy(c)).toEqual(["route-mode-desc"]); // nothing pending
    expect(c.querySelector('[role^="radio"]')).toBeNull(); // the radio group stays gone
    expect(c.querySelector("#full-tunnel-cb")).toBeNull(); // the old checkbox is gone
    expect(c.querySelector("#route-mode-unavailable")).toBeNull(); // both modes run on every host — no unavailable line
  });

  it("a host without per-destination routing or an app list still offers both modes, with no unavailable line", async () => {
    const { c } = await boot(connected({ platform: WINDOWS_NO_WFP }), routing());
    expect([...sel(c).options].map((o) => [o.value, o.disabled])).toEqual([
      ["full", false],
      ["mesh", false],
    ]);
    expect(c.querySelector("#route-mode-unavailable")).toBeNull();
    expect(describedBy(c)).toEqual(["route-mode-desc"]);
  });

  it("a pick PUTs { routeMode } optimistically and toasts that it applies at the next connect", async () => {
    const { c, fetchMock } = await boot(connected(), routing());
    expect(desc(c)).toBe(FULL_WORDS);
    fetchMock.mockClear();
    pick(c, "mesh");
    expect(sel(c).value).toBe("mesh"); // optimistic
    expect(desc(c)).toBe(MESH_WORDS); // follows the pick
    await settle();
    expect(puts(fetchMock)).toEqual([{ routeMode: "mesh" }]); // exactly one PUT, exactly the one field
    expect(document.body.textContent).toContain(`${MESH_WORDS}; applies at the next connect`);
    // the live session still runs Full tunnel: the status line says so, and the shell's banner lists the mode
    expect(c.querySelector("#route-mode-pending")?.textContent).toBe("this session runs Full tunnel — Mesh only applies at the next connect");
    expect(describedBy(c)).toEqual(["route-mode-desc", "route-mode-pending"]);
    expect(c.querySelector("#reconnect-banner")?.textContent).toContain("(routing mode)");
  });

  it("a rejected pick reverts the selector and its description and toasts the server's reason", async () => {
    const { c, fetchMock } = await boot(connected(), routing());
    const ok = fetchMock.getMockImplementation()!;
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) =>
      init?.method === "PUT" ? ({ status: 400, ok: false, statusText: "Bad Request", json: async () => ({ error: "unknown route mode 'x'" }) } as never) : ok(path, init),
    );
    pick(c, "mesh");
    expect(desc(c)).toBe(MESH_WORDS); // optimistic
    await settle();
    expect(sel(c).value).toBe("full");
    expect(desc(c)).toBe(FULL_WORDS); // reverted with the selection
    expect(document.body.textContent).toContain("unknown route mode 'x'");
    expect(c.querySelector("#route-mode-pending")).toBeNull();
    expect(describedBy(c)).toEqual(["route-mode-desc"]);
  });

  it("Android fallback: 'this device' + no tunnel app (live: mesh) is not pending; picking Full says it connects mesh only", async () => {
    const { c } = await boot(connected({ platform: ANDROID, routeMode: "mesh", meshOnly: true }), routing({ routeMode: "full" }, "local", [{ app: "com.a", gateway: "local" }])); // the "this device" section only
    expect(c.querySelector("#route-mode-pending")).toBeNull();
    expect(c.querySelector("#reconnect-banner")).toBeNull();

    const r = await boot(connected({ platform: ANDROID, routeMode: "mesh", meshOnly: true }), routing({ routeMode: "mesh" }, "local"));
    pick(r.c, "full");
    await settle();
    expect(document.body.textContent).toContain(`${FULL_WORDS}; applies at the next connect — unmatched traffic goes direct and no app uses the tunnel: only the mesh is reachable`);
  });

  it("Android fallback while a Full session runs: the pending line names why the next connect runs mesh only", async () => {
    const { c } = await boot(connected({ platform: ANDROID, routeMode: "full" }), routing({ routeMode: "full" }, "local"));
    expect(c.querySelector("#route-mode-pending")?.textContent).toBe(
      "this session runs Full tunnel — Mesh only (unmatched traffic goes direct and no app uses the tunnel) applies at the next connect",
    );
    expect(describedBy(c)).toEqual(["route-mode-desc", "route-mode-pending"]);
  });

  it("the reconnect banner and the pending line ignore an unsaved app-group draft — only the save moves them", async () => {
    const rt = routing({ routeMode: "full" }, "local", [{ app: "com.a", gateway: "gw1" }]); // Android, "this device" target, ONE tunnel app saved: the next connect runs Full
    const fetchMock = stubServer({ "/api/state": connected({ platform: { ...ANDROID, appExitNodes: true } }), "/api/routing": rt });
    persistRoutingPuts(fetchMock, rt);
    const { view } = await renderAuthed();
    const c = view.container;
    expect(c.querySelector("#reconnect-banner")).toBeNull();
    act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    await settle();
    act(() => (c.querySelector("#app-section-gw1 button[aria-expanded]") as HTMLButtonElement).click()); // unfold the frankfurt app section…
    act(() => (document.getElementById("app-remove-com.a") as HTMLButtonElement).click()); // …the DRAFT has no tunnel app now…
    expect(c.querySelector("#app-groups-empty-warning")).not.toBeNull(); // …the editor warns about the draft…
    expect(c.querySelector("#reconnect-banner")).toBeNull(); // …but nothing predicts a mode change from an unsaved draft
    act(() => (c.querySelector('[data-page="connection"]') as HTMLButtonElement).click());
    expect(c.querySelector("#route-mode-pending")).toBeNull();

    act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    await act(async () => (c.querySelector("#save-traffic-rules") as HTMLButtonElement).click());
    await settle();
    expect(c.querySelector("#reconnect-banner")?.textContent).toContain("(routing mode)"); // saved: the next connect runs mesh only
    act(() => (c.querySelector('[data-page="connection"]') as HTMLButtonElement).click());
    expect(c.querySelector("#route-mode-pending")?.textContent).toContain("no app uses the tunnel");
  });

  it("the app list no longer renders on the Connection page (and /api/apps is not fetched there), even in Full tunnel on a capable host", async () => {
    const { c, fetchMock } = await boot(connected(), routing({ routeMode: "full" }, "", [{ app: "firefox.desktop", gateway: "gw1" }]));
    expect(c.querySelector("#apps-card")).toBeNull();
    expect(c.querySelector("#app-groups")).not.toBeNull(); // mounted on the hidden Routing page…
    expect(fetchMock.mock.calls.filter(([p]) => String(p) === "/api/apps")).toHaveLength(0); // …but its inventory waits for Traffic rules to show
  });
});

describe("exit-node target picker", () => {
  const options = (c: HTMLElement) => [...c.querySelectorAll<HTMLOptionElement>("#gateway-select option")].map((o) => [o.value, o.textContent]);
  const gwSel = (c: HTMLElement) => c.querySelector<HTMLSelectElement>("#gateway-select")!;
  const pickTarget = (c: HTMLElement, v: string) => fireEvent.change(gwSel(c), { target: { value: v } });

  it("full: auto, the mesh nodes and 'this device (direct)' — auto selected while the default is unset, the live auto-pick in the status", async () => {
    const { c } = await boot(connected({ activeGateway: "gw2" }), routing());
    // plan exit-node-picker-in-connection-card: a .conn-settings line labelled "Exit node", no card of its own
    const label = c.querySelector<HTMLLabelElement>('label[for="gateway-select"]')!;
    expect(label.firstChild?.textContent?.trim()).toBe("Exit node");
    expect(label.classList.contains("conn-setting")).toBe(true);
    expect(label.contains(gwSel(c))).toBe(true);
    expect(label.title).toContain("unmatched traffic goes");
    expect([...c.querySelectorAll("#page-connection h2")].some((h) => /exit node/i.test(h.textContent || ""))).toBe(false); // the old card's heading is gone
    // plan #74: the select line sits in #connect-bar beside the toggle; the Connection card keeps only its status/hint lines
    expect(gwSel(c).closest("#connect-bar")).not.toBeNull();
    const card = c.querySelector(".conn-settings")!.closest(".section")!;
    expect(card.contains(gwSel(c))).toBe(false);
    expect(card.querySelector("#import-cfg")).not.toBeNull(); // the card still owns the import entry point
    expect(options(c)).toEqual([
      ["", "auto (first available)"],
      ["gw1", "frankfurt (10.0.0.11)"],
      ["gw2", "amsterdam (10.0.0.12)"],
      ["local", "this device (direct)"],
    ]);
    expect(gwSel(c).value).toBe(""); // the stored target, not the session's auto-picked node
    // plan #92 dedupe: the live auto-pick line rides the hero — the card's #gateway-status stays absent, no second copy
    expect(c.querySelector("#gateway-status")).toBeNull();
    expect(c.querySelector("#hero-exit")?.textContent).toBe("exit: routing via amsterdam (10.0.0.12)");
    expect(c.querySelector("#gateway-local-hint")).toBeNull(); // desktop: "this device" is plain direct
  });

  it("full: a pick persists ExitNodes.Default AND live-selects — a node, 'this device', and back to auto (null)", async () => {
    const { c, fetchMock } = await boot(connected(), routing());
    fetchMock.mockClear();
    pickTarget(c, "gw2");
    await settle();
    expect(puts(fetchMock)).toEqual([{ exitNodes: { default: "gw2" } }]);
    expect(selects(fetchMock)).toEqual([{ nodeIdHex: "gw2" }]);
    expect(gwSel(c).value).toBe("gw2"); // the stored default followed
    // plan #101: while the hero prints its exit line (here "auto-selecting from 2 exit-node(s)"), the mirror stays silent — the
    // select is the control naming the pick, the hero the single status sentence
    expect(c.querySelector("#gateway-status")).toBeNull();

    fetchMock.mockClear();
    pickTarget(c, "local");
    await settle();
    expect(puts(fetchMock)).toEqual([{ exitNodes: { default: "local" } }]);
    expect(selects(fetchMock)).toEqual([{ nodeIdHex: "local" }]);
    expect(c.querySelector("#gateway-status")).toBeNull(); // same: the hero's line still shows, no card copy

    fetchMock.mockClear();
    pickTarget(c, "");
    await settle();
    expect(puts(fetchMock)).toEqual([{ exitNodes: { default: null } }]);
    expect(selects(fetchMock)).toEqual([{ nodeIdHex: null }]);
    expect(gwSel(c).value).toBe("");
  });

  it("a failed save neither live-selects nor moves the picker", async () => {
    const { c, fetchMock } = await boot(connected(), routing());
    const ok = fetchMock.getMockImplementation()!;
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) =>
      init?.method === "PUT" ? ({ status: 400, ok: false, statusText: "Bad Request", json: async () => ({ error: "nope" }) } as never) : ok(path, init),
    );
    pickTarget(c, "gw1");
    await settle();
    expect(selects(fetchMock)).toEqual([]);
    expect(gwSel(c).value).toBe("");
    expect(document.body.textContent).toContain("nope");
  });

  it("the stored default is selected (an offline node stays renderable)", async () => {
    const { c } = await boot(connected(), routing({}, "gw9deadbeef"));
    expect(gwSel(c).value).toBe("gw9deadbeef");
    expect(options(c).find(([v]) => v === "gw9deadbeef")?.[1]).toContain("(offline)");
    // plan #101: the hero prints "auto-selecting from 2 exit-node(s)" for this connected frame — the mirror steps back,
    // the (offline) option in the select stays the render of the stored pick
    expect(c.querySelector("#hero-exit")?.textContent).toBe("exit: auto-selecting from 2 exit-node(s)");
    expect(c.querySelector("#gateway-status")).toBeNull();
  });

  it("plan #101 C-5: explicit target + live session — the node is printed twice at most: the bar's control + the hero sentence", async () => {
    // the demo fixture's shape: exitNodes.default = a node AND the live session routes through it
    const { c } = await boot(connected({ activeGateway: "gw2" }), routing({}, "gw2"));
    expect(gwSel(c).value).toBe("gw2"); // the control names the pick (render #1)
    expect(c.querySelector("#hero-exit")?.textContent).toBe("exit: routing via amsterdam (10.0.0.12)"); // the one status sentence (render #2)
    expect(c.querySelector("#gateway-status")).toBeNull(); // the mirror never repeats the node the hero just printed
    expect(c.querySelector("#gateway-local-hint")).toBeNull();
  });

  it("plan #101 C-5: an idle frame has no hero line — the card's mirror stays its single copy", async () => {
    const { c } = await boot({ state: "idle", status: "idle", peers: [], platform: PLATFORM_ALL }, routing({}, "gw2"));
    expect(c.querySelector("#hero-exit")).toBeNull();
    expect(c.querySelector("#gateway-status")?.textContent).toContain("unmatched traffic → ");
  });

  it("Android (an app list, no per-destination routing): 'this device' is offered with the selected-apps hint", async () => {
    const { c } = await boot(connected({ platform: ANDROID }), routing({}, "local"));
    expect(options(c).at(-1)).toEqual(["local", "this device (direct)"]);
    expect(gwSel(c).value).toBe("local");
    expect(c.querySelector("#gateway-local-hint")?.textContent).toBe("this device (direct): only the selected apps use the tunnel");
  });

  it("the picker's status, hint lines and 'how it works' stay inside the Connection card, after the select line in the bar", async () => {
    const { c } = await boot(connected({ platform: ANDROID, gateways: [] }), routing());
    const settings = c.querySelector(".conn-settings")!;
    const card = settings.closest(".section")!;
    expect(card.querySelector("#import-cfg")).not.toBeNull(); // sanity: that is the Connection card
    expect(card.contains(gwSel(c))).toBe(false); // plan #74: the select itself lives in #connect-bar
    for (const id of ["#gateway-status", "#gateway-local-hint", "#gateways-empty"]) {
      const el = c.querySelector(id)!;
      expect(el, id).not.toBeNull();
      expect(el.parentElement, id).toBe(settings); // dim hint lines stay in the card's setting lines, like #route-mode-desc
      expect(gwSel(c).compareDocumentPosition(el) & Node.DOCUMENT_POSITION_FOLLOWING, id).toBeTruthy(); // the bar sits above the card — the status still follows the select
    }
    const hint = [...settings.querySelectorAll("details.hint > summary")].find((s) => s.textContent === "how it works");
    // plan #102 dedupe: the card's hint is a one-liner pointing at the owner of the full explanation + its own apply semantics
    expect(hint?.parentElement?.textContent).toContain("the whole explanation lives on Routing → Traffic rules");
    expect(hint?.parentElement?.textContent).toContain("a live session switches right away");
    expect(hint?.parentElement?.textContent).not.toContain("auto (the first available exit-node), a mesh exit-node"); // the retired order paragraph
  });

  it("a host with neither per-destination routing nor an app list has no 'this device' target", async () => {
    const { c } = await boot(connected({ platform: WINDOWS_NO_WFP }), routing());
    expect(options(c).map(([v]) => v)).toEqual(["", "gw1", "gw2"]);
    // …unless one is already stored: it stays renderable, but cannot be picked here
    const r = await boot(connected({ platform: WINDOWS_NO_WFP }), routing({}, "local"));
    const local = r.c.querySelector<HTMLOptionElement>('#gateway-select option[value="local"]')!;
    expect(local.disabled).toBe(true);
    expect(local.title).toContain("no WFP filter");
  });

  it("a session that cannot switch live answers 'applies at the next connect' — shown as a toast, not an error", async () => {
    const message = "this exit target applies at the next connect — reconnect to switch";
    const { c, fetchMock } = await boot(connected({ platform: ANDROID }), routing(), { "/api/gateway/select": { ok: true, appliesAtNextConnect: true, message } });
    fetchMock.mockClear();
    pickTarget(c, "local");
    await settle();
    expect(puts(fetchMock)).toEqual([{ exitNodes: { default: "local" } }]);
    expect(selects(fetchMock)).toEqual([{ nodeIdHex: "local" }]);
    expect(document.body.textContent).toContain(message);
    expect(document.body.textContent).not.toContain("local exit node selected");
  });

  it("idle (or a live mesh-only session): the pick is stored and toasted for the next connect, never pushed into a session", async () => {
    const { c, fetchMock } = await boot({ state: "idle", status: "idle", peers: [], platform: PLATFORM_ALL }, routing());
    expect(options(c).map(([v]) => v)).toEqual(["", "local"]); // no live node list while idle — the target can still be set
    fetchMock.mockClear();
    pickTarget(c, "local");
    await settle();
    expect(puts(fetchMock)).toEqual([{ exitNodes: { default: "local" } }]);
    expect(selects(fetchMock)).toEqual([]);
    expect(document.body.textContent).toContain("unmatched traffic → this device (direct) — applies at the next connect");

    const r = await boot(connected({ routeMode: "mesh", meshOnly: true }), routing({ routeMode: "full" }));
    r.fetchMock.mockClear();
    pickTarget(r.c, "gw1");
    await settle();
    expect(puts(r.fetchMock)).toEqual([{ exitNodes: { default: "gw1" } }]);
    expect(selects(r.fetchMock)).toEqual([]);
  });

  it("mesh: no picker, the mesh-only hint instead — with the select's spot in the connect bar, none left in the card", async () => {
    const { c } = await boot(connected(), routing({ routeMode: "mesh" }));
    expect(c.querySelector("#gateway-select")).toBeNull();
    expect([...c.querySelectorAll("#page-connection h2")].some((h) => /exit node/i.test(h.textContent || ""))).toBe(false); // no separate Exit Node card either
    expect(c.querySelector("#connect-bar")!.textContent).toContain(MESH_ONLY_HINT); // plan #74: the replacement line stayed with the moved select
    expect(c.querySelector(".conn-settings")!.textContent).not.toContain(MESH_ONLY_HINT);
  });
});

describe("Routing page gating", () => {
  async function openRouting(rt: Record<string, unknown>, state = connected()) {
    const r = await boot(state, rt);
    act(() => (r.c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    await settle();
    return r;
  }
  // the domain-rule controls; the Traffic rules bar's save is checked on its own (disabled while nothing is dirty, in every mode)
  const controls = ["#add-rule-gw1", "#domain-section-enabled-gw1", "#observe-dns", "#capture-add"];
  const disabled = (c: HTMLElement) => controls.map((id) => [id, c.querySelector<HTMLButtonElement | HTMLInputElement>(id)!.disabled]);
  const appControls = ["#add-app-gw1", "#app-section-enabled-gw1"];
  const appDisabled = (c: HTMLElement) => appControls.map((id) => [id, c.querySelector<HTMLButtonElement | HTMLInputElement>(id)!.disabled]);
  const withApps = (extra: Record<string, unknown> = {}) => routing({ routeMode: "full", ...extra }, "", [{ app: "firefox.desktop", gateway: "gw1" }]);

  it("full: rule, group, app-group, observation and capture-add controls are enabled, no hint; the mirror reads auto while the default is unset", async () => {
    const { c } = await openRouting(withApps());
    expect(disabled(c)).toEqual(controls.map((id) => [id, false]));
    expect(appDisabled(c)).toEqual(appControls.map((id) => [id, false]));
    expect(c.querySelector<HTMLButtonElement>("#save-traffic-rules")!.disabled).toBe(true); // nothing to save yet
    act(() => (c.querySelector("#domain-section-gw1 button[aria-expanded]") as HTMLButtonElement).click());
    expect(c.querySelector<HTMLInputElement>("#exit-rules .er-pattern")!.disabled).toBe(false);
    expect(c.querySelector("#domain-section-gw1 .er-gname")!.textContent).toBe("frankfurt"); // a static label, never an input
    expect(c.querySelector("#exit-rules-inert")).toBeNull();
    expect(c.querySelector("#app-groups-inert")).toBeNull();
    expect(c.querySelector("#capture-inert")).toBeNull();
    expect(c.querySelector("#dns-obs-inert")).toBeNull();
    expect(c.querySelector('label[for="exit-default"]')?.textContent).toBe("unmatched traffic → (picked on the Connection page)");
    expect(c.querySelector<HTMLInputElement>("#exit-default")!.value).toBe("auto (first available)");
    // ONE merged "how it works" for the sub-tab: the order (app groups, then domain rules, then the target) and where each applies
    const panel = c.querySelector("#routing-panel-rules")!;
    expect(panel.querySelectorAll("details.hint")).toHaveLength(1);
    expect(panel.textContent).toContain("Traffic rules apply in Full tunnel");
    expect(panel.textContent).toContain("App rules come first");
    expect(panel.textContent).toContain("Then the domain rules");
    // plan #102 dedupe: where the default lives is named once in the viewport — the read-only mirror's label;
    // and the priority sentence survives once, in this Hint (not the bar/section subtitles)
    expect(panel.textContent!.match(/picked on the Connection page/g)).toHaveLength(1);
    expect(panel.textContent!.match(/App rules come first/g)).toHaveLength(1);
    expect(panel.textContent).not.toContain("ahead of the domain rules");
  });

  it.each([
    ["gw1", "frankfurt", "node gw1"],
    ["local", "this device (direct)", "this device's own internet — direct, outside the mesh"],
  ])("full with a stored default %s mirrors it as %s", async (def, shown, title) => {
    const { c } = await openRouting(routing({ routeMode: "full" }, def));
    expect(c.querySelector<HTMLInputElement>("#exit-default")!.value).toBe(shown);
    expect(c.querySelector<HTMLInputElement>("#exit-default")!.title).toBe(title);
  });

  // plan traffic-rules-switches: the unmatched-traffic target is the fallback of BOTH sections, so its read-only mirror sits under the
  // Traffic rules bar — above App rules, no longer inside Domain rules — and it shows in every mode. Plan #74: in Mesh only the bar's
  // visible Save-reason line (#save-traffic-rules-reason) sits between the bar and the mirror
  it.each(["full", "mesh"] as const)("%s: #exit-default sits under the bar, above App rules, not inside Domain rules", async (mode) => {
    const { c } = await openRouting(withApps({ routeMode: mode }));
    const def = c.querySelectorAll("#exit-default");
    expect(def).toHaveLength(1);
    const bar = c.querySelector("#traffic-rules-bar")!;
    const target = c.querySelector("#unmatched-target")!;
    const reason = c.querySelector("#save-traffic-rules-reason");
    expect(reason !== null).toBe(mode === "mesh"); // the visible mesh-only Save reason joins the bar area (plan #74)
    expect(bar.compareDocumentPosition(target) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    if (reason) expect(reason.compareDocumentPosition(target) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy(); // it moves between them in Mesh only
    expect(target.querySelector('label[for="exit-default"]')?.textContent).toBe("unmatched traffic → (picked on the Connection page)");
    expect(target.nextElementSibling!.id).toBe("app-groups-editor");
    // the Domain rules section starts at its head (h3) — the mirror precedes it, so nothing of the section holds it
    const domainHead = [...c.querySelectorAll("#routing-panel-rules h3")].find((h) => h.textContent === "Domain rules")!;
    expect(target.compareDocumentPosition(domainHead) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(c.querySelector<HTMLInputElement>("#exit-default")!.value).toBe("auto (first available)");
    expect(c.querySelector<HTMLInputElement>("#exit-default")!.title).toBe("auto — the first available exit-node");
    expect(c.querySelector("#traffic-rules-bar")!.textContent).not.toContain("first, then the domain rules"); // plan #102 dedupe: no facts ride the bar
  });

  it("mesh: everything disabled with the one page-level mesh-only banner (app groups and DNS observation included)", async () => {
    const { c } = await openRouting(withApps({ routeMode: "mesh" }));
    expect(disabled(c)).toEqual(controls.map((id) => [id, true]));
    expect(appDisabled(c)).toEqual(appControls.map((id) => [id, true]));
    expect(c.querySelector<HTMLButtonElement>("#save-traffic-rules")!.disabled).toBe(true);
    act(() => (c.querySelector("#domain-section-gw1 button[aria-expanded]") as HTMLButtonElement).click()); // folding stays available
    expect(c.querySelector<HTMLInputElement>("#exit-rules .er-pattern")!.disabled).toBe(true);
    expect(c.querySelector<HTMLInputElement>("#domain-section-enabled-gw1")!.disabled).toBe(true);
    // plan #74: the why lives ONCE — the page-level #routing-inert banner, no per-section copies
    const page = c.querySelector("#page-routing")!;
    expect(page.querySelectorAll("#routing-inert")).toHaveLength(1);
    expect(page.querySelector("#routing-inert")!.textContent).toBe(MESH_ONLY_HINT);
    expect(["#exit-rules-inert", "#app-groups-inert", "#capture-inert", "#dns-obs-inert"].filter((id) => page.querySelector(id))).toEqual([]);
  });

  it("full on a host without per-destination routing (Android): domain controls disabled with the host's own reason in the page banner — app groups stay live", async () => {
    const { c } = await openRouting(withApps(), connected({ platform: ANDROID }));
    expect(disabled(c)).toEqual(controls.map((id) => [id, true]));
    expect(c.querySelector("#routing-inert")?.textContent).toBe(
      "domain rules are not available on Android — VpnService routes are fixed at connect; rules are kept, not applied",
    );
    expect(appDisabled(c)).toEqual(appControls.map((id) => [id, false])); // the per-app tunnel is exactly what Android CAN do
    expect(c.querySelector("#app-groups-inert")).toBeNull(); // plan #74: no per-section hint copies left
  });
});
