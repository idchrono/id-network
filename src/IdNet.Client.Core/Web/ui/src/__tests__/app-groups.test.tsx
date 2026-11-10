// The Traffic rules sub-tab's App rules section (plan traffic-rules-app-groups; STATIC per-exit-node sections since plan
// static-exit-node-groups — the named app groups are gone: an assignment is a flat {app, gateway} pair and the gateway IS the
// section) against the real App wiring. Pinned here:
// - the static sections: one header row per advertised exit node, then "this device", then — only where the host cannot pick a node
//   per app — the "follow the Connection page target" bucket, then the offline tail (dimmed, sorted); each is folded by default and
//   keyed on the GATEWAY id, so a save never folds it; there is nothing to create, rename, re-point or delete, and no global add button;
// - "+ add app" on a header opens the picker PINNED to that section (no group select): apps already in ANY section are left out, the
//   pick lands at the end of its section's block, the section unfolds and says "added — press Save"; an app can be removed again;
// - drafts: nothing is sent until the ONE bar's save (nav dot + beforeunload meanwhile); the save is ONE PUT carrying exitNodes.rules and
//   — only when the app SET changed — exitNodes.apps (plus appOff / domainOff / a section switch when those moved); discard restores
//   assignments, off-lists and rules together; a server 400 keeps every draft; an assignment in the follow-target bucket blocks the save
//   on a host that picks a node per app (message, no request);
// - capability gating: no platform.apps (Windows-like, Linux cgroup v1, no platform info) → inactive with the reason and /api/apps never
//   fetched; Android 8–9-like (apps, no appExitNodes) → the target bucket renders (and nowhere else); Mesh only → inert; /api/apps is
//   fetched once, when the Traffic rules sub-tab is first shown on a capable host;
// - macOS (plan macos-app-groups): appLocal false → the host's reason under the head, "this device" still a listed section;
//   appPaths → the add-app modal's "add by path" row (absent without it); the macOS host hint.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { MESH_ONLY_HINT } from "../pages/connection/meshOnly";
import { persistRoutingPuts, renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  document.body.innerHTML = ""; // toasts / modals rendered outside the container go too
});

const GATEWAYS = [
  { nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" },
  { nodeId: "gw2", name: "amsterdam", overlayIp: "10.0.0.12" },
];
const LINUX = { name: "Linux", apps: true, localExit: true, appExitNodes: true }; // cgroup v2: apps + a node per app
const ANDROID10 = { name: "Android", apps: true, localExit: false, localExitReason: "VpnService routes are fixed at connect", appExitNodes: true };
const ANDROID9 = { ...ANDROID10, appExitNodes: false, appExitNodesReason: "choosing an exit node per app needs Android 10 or newer" };
const MAC_LOCAL_WHY = "this device for app rules on macOS is awaiting verification on macOS 26";
const MACOS = { name: "macOS", apps: true, localExit: true, appExitNodes: true, appLocal: false, appLocalReason: MAC_LOCAL_WHY, appPaths: true };
const INVENTORY = [
  { label: "Firefox", package: "firefox.desktop" },
  { label: "Chromium", package: "chromium.desktop" },
  { label: "Steam", package: "steam.desktop" },
  { label: "VLC", package: "vlc.desktop" },
];
const BASE_APPS = [
  { app: "firefox.desktop", gateway: "gw1" },
  { app: "steam.desktop", gateway: "local" },
];
const DOMAIN = { default: "", rules: [{ id: "r1", pattern: "a\\.com", gateway: "gw1" }], domainOff: [] };
const routing = (apps: unknown[] = BASE_APPS, extra: Record<string, unknown> = {}, exitDefault = "", appOff: string[] = []) => ({
  localSubnets: [],
  routeMode: "full",
  exitNodes: { ...DOMAIN, default: exitDefault, apps, appOff },
  ...extra,
});
const state = (platform: unknown, extra: Record<string, unknown> = {}) => ({ state: "connected", status: "connected", peers: [], appVersion: "1.0", platform, gateways: GATEWAYS, routeMode: "full", ...extra });

type FetchMock = ReturnType<typeof stubServer>;

// Signs in on `platform` + `rt` and opens Routing (its default sub-tab: Traffic rules). `persist` makes PUT /api/routing stateful.
async function openTraffic(platform: unknown, rt: Record<string, unknown> = routing(), opts: { persist?: boolean; hash?: string; state?: Record<string, unknown> } = {}) {
  const fetchMock = stubServer({ "/api/state": state(platform, opts.state), "/api/routing": rt, "/api/apps": { apps: INVENTORY } });
  if (opts.persist) persistRoutingPuts(fetchMock, rt);
  if (opts.hash) history.replaceState(null, "", "/" + opts.hash);
  const { view } = await renderAuthed();
  const c = view.container;
  if (!opts.hash) {
    act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    await settle();
  }
  return { c, fetchMock };
}

const appsFetches = (fm: FetchMock) => fm.mock.calls.filter(([p]) => String(p).split("?")[0] === "/api/apps");
const puts = (fm: FetchMock) => fm.mock.calls.filter(([p, init]) => p === "/api/routing" && init?.method === "PUT").map(([, init]) => JSON.parse(String(init!.body)));
// the section header rows: id is member-noun prefixed (both tables of the sub-tab are mounted) and data-section carries the raw gateway
const row = (c: HTMLElement, gateway: string) => c.querySelector<HTMLTableRowElement>(`#app-groups #app-section-${gateway}`)!;
const targetRow = (c: HTMLElement) => c.querySelector<HTMLTableRowElement>('#app-groups [data-section=""]')!; // the follow-the-target bucket
const sectionIds = (c: HTMLElement, table = "#app-groups") => [...c.querySelectorAll(`${table} tr.er-group`)].map((tr) => tr.getAttribute("data-section"));
const sectionLabel = (c: HTMLElement, gateway: string) => row(c, gateway).querySelector(".er-gname")!.textContent;
const chevron = (c: HTMLElement, gateway: string) => row(c, gateway).querySelector<HTMLButtonElement>("button[aria-expanded]")!;
const members = (c: HTMLElement) => [...c.querySelectorAll<HTMLElement>("#app-groups tr[data-app]")].map((tr) => tr.getAttribute("data-app"));
const memberSection = (c: HTMLElement, app: string) => {
  let el: Element | null = c.querySelector(`#app-groups tr[data-app="${app}"]`)!.previousElementSibling;
  while (el && !el.classList.contains("er-group")) el = el.previousElementSibling;
  return el!.getAttribute("data-section");
};
const saveBtn = (c: HTMLElement) => c.querySelector<HTMLButtonElement>("#save-traffic-rules")!;
const dialog = () => document.querySelector('[role="dialog"]');
const dot = (c: HTMLElement) => c.querySelector('[data-page="routing"] .dirty-dot');
const unloadPrevented = () => !window.dispatchEvent(new Event("beforeunload", { cancelable: true }));
// the section's own on/off switch + its "+ add app", both keyed on the gateway ("" = the follow-target bucket)
const appSwitch = (c: HTMLElement, gateway: string) => c.querySelector<HTMLInputElement>(`#app-section-enabled-${gateway}`)!;

async function save(c: HTMLElement) {
  await act(async () => saveBtn(c).click());
  await settle();
}

// Click a section header's "+ add app", pick from the modal, close it — the picker is pinned to that section (no group select).
// It runs its OWN act()s, so call it OUTSIDE act (a nested sync act would swallow the modal's render).
function pickApp(c: HTMLElement, gateway: string, app: string) {
  act(() => (c.querySelector(`#add-app-${gateway}`) as HTMLButtonElement).click());
  act(() => (document.getElementById(`add-app-pick-${app}`) as HTMLButtonElement).click()); // the id holds dots — getElementById only
  const note = dialog()!.querySelector("#add-app-added")!.textContent;
  act(() => (dialog()!.querySelector("#add-app-close") as HTMLButtonElement).click());
  return note;
}

// The next PUT /api/routing answers 400 with `error`; everything else as before.
function refuseNextPut(fm: FetchMock, error: string) {
  const ok = fm.getMockImplementation()!;
  let refused = false;
  fm.mockImplementation(async (path: string, init?: RequestInit) => {
    if (path === "/api/routing" && init?.method === "PUT" && !refused) {
      refused = true;
      return { status: 400, ok: false, statusText: "Bad Request", json: async () => ({ error }) } as never;
    }
    return ok(path, init);
  });
}

describe("Traffic rules → app rules: capability gating", () => {
  it.each([
    ["windows-like (no app flag)", { name: "Windows", localExit: true }, "app selection is not available on this device"],
    ["linux on cgroup v1 (apps: false, its own reason)", { name: "Linux", apps: false, appsReason: "cgroup v2 is not mounted", localExit: true }, "cgroup v2 is not mounted"],
    ["no platform info at all", null, "app selection is not available on this device"],
  ])("%s: the section is inactive with the reason, no table or buttons, and /api/apps is never fetched", async (_label, platform, reason) => {
    const { c, fetchMock } = await openTraffic(platform);
    expect(c.querySelector("#app-groups-editor h3")!.textContent).toBe("App rules"); // plan traffic-rules-switches: the section is "App rules"
    expect(c.querySelector("#app-groups-unavailable")!.textContent).toBe(reason);
    // the unmatched-traffic mirror sits above the sections, so a host without an app list still shows it — first under the bar
    expect(c.querySelector("#traffic-rules-bar")!.nextElementSibling!.querySelector("#exit-default")).not.toBeNull();
    expect(c.querySelector("#exit-default")!.compareDocumentPosition(c.querySelector("#app-groups-editor")!) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(c.querySelector("#routing-panel-rules")!.textContent).not.toMatch(/app groups/i); // the unavailable hint line says "App rules" too
    expect(c.querySelector("#app-groups")).toBeNull();
    expect(c.querySelectorAll("#app-groups-editor button")).toHaveLength(0); // no switches, no section headers, no "+ add app"
    expect(c.querySelector('[id^="add-app-"]')).toBeNull();
    expect(c.querySelectorAll("#app-groups-editor .apply-badge")).toHaveLength(0); // nothing here applies at all
    expect(appsFetches(fetchMock)).toHaveLength(0);
  });

  // plan traffic-rules-switches: the section is "App rules" everywhere it is named as a whole (head, bar, hint, empty line);
  // MACOS's appLocalReason is the host's own text, so that host only checks the capitalised form.
  it.each([
    ["linux", LINUX, /app groups/i],
    ["android 10", ANDROID10, /app groups/i],
    ["macos", MACOS, /App groups/],
  ] as const)("%s: no section-level 'App groups' wording is left on the sub-tab", async (_label, platform, banned) => {
    const { c } = await openTraffic(platform, routing([]));
    const panel = c.querySelector("#routing-panel-rules")!;
    expect(panel.textContent).not.toMatch(banned);
    expect(c.querySelector("#app-groups-editor h3")!.textContent).toMatch(/^App rules/);
    // plan #102 dedupe: the bar carries no subtitle — the priority sentence lives once, in the sub-tab's Hint
    expect(c.querySelector("#traffic-rules-bar")!.textContent).not.toContain("first, then the domain rules");
    expect(panel.textContent).toContain("App rules come first");
    expect(panel.textContent).toContain("the sections ARE the exit nodes"); // plan static-exit-node-groups says so once, in the same hint
  });

  it("/api/apps is fetched once, only when the Traffic rules sub-tab is first shown", async () => {
    const { c, fetchMock } = await openTraffic(LINUX, routing(), { hash: "#/routing/capture" });
    expect(appsFetches(fetchMock)).toHaveLength(0); // Routing is open, but on Capture — the editor is mounted-but-hidden
    act(() => c.querySelector<HTMLButtonElement>('[data-routing-sub="rules"]')!.click());
    await settle();
    expect(appsFetches(fetchMock)).toHaveLength(1);
    act(() => c.querySelector<HTMLButtonElement>('[data-routing-sub="dns"]')!.click());
    act(() => c.querySelector<HTMLButtonElement>('[data-routing-sub="rules"]')!.click());
    await settle();
    expect(appsFetches(fetchMock)).toHaveLength(1); // the answer is kept — no refetch per visit
  });

  it("another page in front: nothing fetched even with the Traffic rules sub-tab remembered", async () => {
    const fetchMock = stubServer({ "/api/state": state(LINUX), "/api/routing": routing(), "/api/apps": { apps: INVENTORY } });
    await renderAuthed(); // the Connection page — Routing's remembered sub is rules, but the page is hidden
    expect(appsFetches(fetchMock)).toHaveLength(0);
  });

  it("android 8–9-like (apps, no node per app): the follow-target bucket is a section of its own, the reason says why", async () => {
    const { c } = await openTraffic(ANDROID9, routing([{ app: "firefox.desktop", gateway: "" }]));
    expect(c.querySelector("#app-groups-nodes-unavailable")!.textContent).toContain("choosing an exit node per app needs Android 10 or newer");
    expect(c.querySelector("#app-groups-nodes-unavailable")!.textContent).toContain("apps route through the target bucket or out this device");
    expect(sectionIds(c)).toEqual(["gw1", "gw2", "local", ""]); // advertised → this device → the target bucket
    // NOTE (app bug, reported, not fixed): the bucket's words render as the unknown-id short form "…" — AppGroupsEditor.tsx:142 hands
    // gatewayLabel to the header where followLabel is due, so only the shape is pinned here (it accepts the fixed wording too).
    expect(sectionLabel(c, "")).toBe("follow the Connection page target"); // the bucket speaks, not gatewayLabel's short form (bug fixed with sectionLabel)
    expect(targetRow(c).textContent).toContain("1 app");
    expect(c.querySelector<HTMLButtonElement>('[id="add-app-"]')).not.toBeNull(); // the bucket has its own "+ add app"
    expect(appSwitch(c, "").checked).toBe(true);
    act(() => targetRow(c).querySelector<HTMLButtonElement>("button[aria-expanded]")!.click());
    expect(members(c)).toEqual(["firefox.desktop"]); // its assignment renders there, not in a node's section
    expect(memberSection(c, "firefox.desktop")).toBe("");
    expect(c.querySelector("#app-groups select")).toBeNull(); // and nothing re-points it: the section IS the gateway
  });

  it("linux: no target bucket and never the Android warning, whatever the draft says", async () => {
    const { c } = await openTraffic(LINUX, routing([{ app: "steam.desktop", gateway: "local" }], {}, "local"));
    expect(sectionIds(c)).toEqual(["gw1", "gw2", "local"]); // the bucket exists only where the host cannot pick a node per app…
    expect(c.querySelector("#app-groups-nodes-unavailable")).toBeNull();
    expect(c.querySelector("#app-groups-empty-warning")).toBeNull(); // …and Linux' "this device" apps still reach the mesh
    expect([...c.querySelectorAll("#app-groups-editor .apply-badge")].map((b) => b.getAttribute("data-apply"))).toEqual(["live"]); // plan #74: one badge per host
    expect(c.querySelector("#routing-panel-rules")!.textContent).toContain("idnet-client-linux run <id>");
  });

  it("android: 'this device' as the target with no tunnel app warns from the DRAFT, and a pick into a node's section clears it", async () => {
    const { c, fetchMock } = await openTraffic(ANDROID10, routing([{ app: "steam.desktop", gateway: "local" }], {}, "local"), { persist: true });
    expect(c.querySelector("#app-groups-empty-warning")!.textContent).toBe("no app uses the tunnel — only the mesh is reachable, internet goes direct");
    pickApp(c, "gw1", "chromium.desktop"); // one app into a node's section…
    expect(c.querySelector("#app-groups-empty-warning")).toBeNull();
    act(() => (document.getElementById("app-remove-chromium.desktop") as HTMLButtonElement).click()); // …removed again: the warning is back before any save
    expect(c.querySelector("#app-groups-empty-warning")).not.toBeNull();
    act(() => appSwitch(c, "local").click()); // an off LIST never turns a local section into a tunnel one
    expect(c.querySelector("#app-groups-empty-warning")).not.toBeNull();
    expect(puts(fetchMock)).toEqual([]); // all of it is a draft — the warning is the point, no save happened
  });

  it("mesh only: every app-rule control is inert with the mesh-only hint; folding still works", async () => {
    const { c } = await openTraffic(LINUX, routing(BASE_APPS, { routeMode: "mesh" }));
    // plan #74: the hint moved out of the section — one page-level #routing-inert banner carries it
    expect(c.querySelector("#app-groups-inert")).toBeNull();
    expect(c.querySelector("#routing-inert")!.textContent).toBe(MESH_ONLY_HINT);
    for (const id of ["#add-app-gw1", "#add-app-local", "#app-rules-enabled"]) expect(c.querySelector<HTMLButtonElement>(id)!.disabled).toBe(true);
    expect(appSwitch(c, "gw1").disabled).toBe(true);
    act(() => chevron(c, "gw1").click());
    expect(members(c)).toEqual(["firefox.desktop"]);
    expect((document.getElementById("app-remove-firefox.desktop") as HTMLButtonElement).disabled).toBe(true);
    expect(saveBtn(c).disabled).toBe(true);
  });
});

describe("Traffic rules → app rules: the static sections", () => {
  it("one section per exit node in fixed order, folded by default; the chevron shows its members (label + id + remove); a save keeps it unfolded", async () => {
    const { c, fetchMock } = await openTraffic(LINUX, routing(), { persist: true });
    expect(sectionIds(c)).toEqual(["gw1", "gw2", "local"]); // advertised order → this device → (target bucket) → offline tail
    expect(sectionLabel(c, "gw1")).toBe("frankfurt");
    expect(sectionLabel(c, "local")).toBe("this device (direct)");
    expect(members(c)).toEqual([]); // folded by default
    expect(row(c, "gw1").textContent).toContain("1 app");
    expect(row(c, "gw2").textContent).toContain("0 apps"); // an empty exit node still gets its section — nothing to create
    expect(chevron(c, "gw1").getAttribute("aria-label")).toBe("expand section frankfurt");
    act(() => chevron(c, "gw1").click());
    expect(chevron(c, "gw1").getAttribute("aria-label")).toBe("collapse section frankfurt");
    expect(members(c)).toEqual(["firefox.desktop"]);
    const member = c.querySelector('#app-groups tr[data-app="firefox.desktop"]')!;
    expect(member.textContent).toContain("Firefox");
    expect(member.textContent).toContain("firefox.desktop");
    expect(document.getElementById("app-remove-firefox.desktop")!.getAttribute("aria-label")).toBe("remove Firefox");
    expect(document.getElementById("app-remove-firefox.desktop")!.getAttribute("title")).toBe("remove Firefox from the frankfurt section");
    expect(row(c, "gw1").querySelector('button[aria-label*="move"]')).toBeNull(); // no ↑/↓ for app sections

    pickApp(c, "gw1", "chromium.desktop"); // an app edit, then save (stateful: the refetch mints new uids)
    await save(c);
    expect(puts(fetchMock)).toHaveLength(1);
    expect(members(c)).toEqual(["firefox.desktop", "chromium.desktop"]); // still unfolded after the refetch — the fold is gateway-keyed
    expect(chevron(c, "gw1").getAttribute("aria-label")).toBe("collapse section frankfurt");
  });

  it("an offline gateway keeps its stored app in a dimmed tail section, badge and all", async () => {
    const { c } = await openTraffic(LINUX, routing([{ app: "vlc.desktop", gateway: "gw9deadbeef" }, ...BASE_APPS]));
    expect(sectionIds(c)).toEqual(["gw1", "gw2", "local", "gw9deadbeef"]); // the tail sorts after the live sections
    const gone = row(c, "gw9deadbeef");
    expect(gone.classList.contains("dim")).toBe(true);
    expect(gone.querySelector(".group-off")!.textContent).toBe("offline");
    expect(gone.querySelector(".group-off")!.getAttribute("title")).toBe("this node is not advertised right now — its stored members are kept");
    expect(gone.querySelector(".er-gname")!.textContent).toBe("gw9deadbeef…"); // the short form of an unknown id
    act(() => chevron(c, "gw9deadbeef").click());
    expect(members(c)).toEqual(["vlc.desktop"]);
    expect(memberSection(c, "vlc.desktop")).toBe("gw9deadbeef");
    expect(document.getElementById("app-remove-vlc.desktop")!.getAttribute("title")).toBe("remove VLC from the gw9deadbeef… section"); // kept, removable
  });

  it("nothing of the group machinery is left: no names, no gateway pickers, no delete, no global '+ add app'", async () => {
    const { c } = await openTraffic(LINUX, routing());
    expect(c.querySelector("#app-groups-editor .er-gname input")).toBeNull();
    expect(c.querySelectorAll("#app-groups select")).toHaveLength(0);
    expect(c.querySelector("#new-app-group")).toBeNull();
    expect(c.querySelector("#add-app")).toBeNull(); // "+ add app" lives on the sections only
    expect(c.querySelectorAll('#app-groups button[aria-label*="delete"]')).toHaveLength(0);
    expect(c.querySelector('[id^="add-app-"]')!.id).toBe("add-app-gw1"); // the first section's own button
  });

  it("the empty line shows only when nothing is assigned — a section with no members still renders its header", async () => {
    const { c } = await openTraffic(LINUX, routing([]));
    expect(sectionIds(c)).toEqual(["gw1", "gw2", "local"]); // every exit node has a section to add into…
    expect(c.querySelector("#app-groups-empty")!.textContent).toContain("no app rules"); // …and until one is used the empty line says so
    act(() => (c.querySelector("#add-app-gw2") as HTMLButtonElement).click()); // so the picker is reachable right away
    expect(dialog()).not.toBeNull();
    act(() => (dialog()!.querySelector("#add-app-close") as HTMLButtonElement).click());

    const withOne = await openTraffic(LINUX, routing([{ app: "vlc.desktop", gateway: "gw1" }]));
    expect(withOne.c.querySelector("#app-groups-empty")).toBeNull();
  });
});

describe("Traffic rules → '+ add app' pinned to a section", () => {
  it("opens on the section whose header was clicked; apps in ANY section are left out; 'added — press Save'; the section unfolds", async () => {
    const { c, fetchMock } = await openTraffic(LINUX, routing());
    act(() => (c.querySelector("#add-app-gw1") as HTMLButtonElement).click());
    const dlg = dialog()!;
    expect(dlg.textContent).toContain("Add an app — frankfurt");
    expect(dlg.querySelector("#add-app-group")).toBeNull();
    const picks = () => [...dlg.querySelectorAll("[id^='add-app-pick-']")].map((b) => b.id.slice("add-app-pick-".length));
    expect(picks()).toEqual(["chromium.desktop", "vlc.desktop"]); // firefox (frankfurt) and steam (this device) are taken — by ANY section
    fireEvent.change(dlg.querySelector("#add-app-search")!, { target: { value: "VL" } });
    expect(picks()).toEqual(["vlc.desktop"]);
    act(() => (document.getElementById("add-app-pick-vlc.desktop") as HTMLButtonElement).click());
    expect(dlg.querySelector("#add-app-added")!.textContent).toBe("VLC added to “frankfurt” — press Save to keep it");
    expect(picks()).toEqual([]); // it left the list…
    expect(dlg.querySelector("#add-app-empty")!.textContent).toBe("no app matches the search");
    act(() => (dlg.querySelector("#add-app-close") as HTMLButtonElement).click());
    expect(dialog()).toBeNull();
    expect(members(c)).toEqual(["firefox.desktop", "vlc.desktop"]); // …appended at the END of frankfurt's block, which unfolded to show it
    expect(memberSection(c, "vlc.desktop")).toBe("gw1");
    expect(puts(fetchMock)).toEqual([]); // still a draft

    act(() => (c.querySelector("#add-app-local") as HTMLButtonElement).click()); // another section, its own label
    expect(dialog()!.textContent).toContain("Add an app — this device (direct)");
    expect([...dialog()!.querySelectorAll("[id^='add-app-pick-']")].map((b) => b.id)).toEqual(["add-app-pick-chromium.desktop"]);
  });

  it("remove: the app leaves its section (a draft); the picker offers it again", async () => {
    const { c, fetchMock } = await openTraffic(LINUX, routing());
    act(() => chevron(c, "gw1").click());
    act(() => (document.getElementById("app-remove-firefox.desktop") as HTMLButtonElement).click());
    expect(members(c)).toEqual([]);
    expect(row(c, "gw1").textContent).toContain("0 apps");
    expect(puts(fetchMock)).toEqual([]);
    act(() => (c.querySelector("#add-app-gw1") as HTMLButtonElement).click());
    expect(dialog()!.querySelector('[id="add-app-pick-firefox.desktop"]')).not.toBeNull();
  });

  it("an app already assigned somewhere else cannot join a second section — the picker lists only unassigned apps", async () => {
    const { c } = await openTraffic(LINUX, routing([{ app: "chromium.desktop", gateway: "gw2" }, { app: "vlc.desktop", gateway: "local" }]));
    act(() => (c.querySelector("#add-app-gw1") as HTMLButtonElement).click());
    const ids = [...dialog()!.querySelectorAll("[id^='add-app-pick-']")].map((b) => b.id);
    expect(ids).toEqual(["add-app-pick-firefox.desktop", "add-app-pick-steam.desktop"]);
  });

  it("an id the inventory no longer has shows the id alone; a failed /api/apps leaves every id without a label", async () => {
    const { c } = await openTraffic(LINUX, routing([{ app: "org.gone.app", gateway: "gw1" }]));
    act(() => chevron(c, "gw1").click());
    expect(c.querySelector('#app-groups tr[data-app="org.gone.app"] td')!.textContent).toBe("org.gone.app");
    expect(document.getElementById("app-remove-org.gone.app")!.getAttribute("aria-label")).toBe("remove org.gone.app");
    cleanup();

    const fetchMock = stubServer({ "/api/state": state(LINUX), "/api/routing": routing() });
    const ok = fetchMock.getMockImplementation()!;
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) =>
      path === "/api/apps" ? ({ status: 500, ok: false, statusText: "Internal Server Error", json: async () => ({ error: "enumeration failed" }) } as never) : ok(path, init),
    );
    history.replaceState(null, "", "/#/routing");
    const { view } = await renderAuthed();
    const c2 = view.container;
    act(() => chevron(c2, "gw1").click());
    expect(c2.querySelector('#app-groups tr[data-app="firefox.desktop"] td')!.textContent).toBe("firefox.desktop");
    act(() => (c2.querySelector("#add-app-gw1") as HTMLButtonElement).click());
    expect(document.getElementById("add-app-empty")!.textContent).toBe("the app list could not be loaded");
  });
});

describe("Traffic rules → one Save / Discard bar", () => {
  it("edits stay drafts: the nav dot and beforeunload guard come up, save highlights — nothing is sent until save", async () => {
    const { c, fetchMock } = await openTraffic(LINUX, routing(), { persist: true });
    expect(saveBtn(c).disabled).toBe(true); // clean: nothing to save
    expect(dot(c)).toBeNull();
    expect(unloadPrevented()).toBe(false);
    act(() => chevron(c, "gw1").click());
    act(() => (document.getElementById("app-remove-firefox.desktop") as HTMLButtonElement).click());
    expect(dot(c)?.getAttribute("aria-label")).toBe("unsaved traffic rules");
    expect(unloadPrevented()).toBe(true);
    expect(saveBtn(c).disabled).toBe(false);
    expect(saveBtn(c).classList.contains("dirty")).toBe(true);
    expect(puts(fetchMock)).toEqual([]);
    await save(c);
    expect(puts(fetchMock)).toHaveLength(1);
    expect(dot(c)).toBeNull(); // the refetch made the saved state the snapshot
    expect(unloadPrevented()).toBe(false);
    expect(saveBtn(c).disabled).toBe(true);
  });

  it("ONE PUT carries the domain rules AND the app assignments when the app part changed (no uid, no group keys)", async () => {
    const { c, fetchMock } = await openTraffic(LINUX, routing(), { persist: true });
    pickApp(c, "gw2", "vlc.desktop");
    act(() => (c.querySelector("#exit-rules #domain-section-gw1 button[aria-expanded]") as HTMLButtonElement).click());
    fireEvent.change(c.querySelector<HTMLInputElement>("#exit-rules .er-pattern")!, { target: { value: "b\\.com" } }); // and a domain edit
    await save(c);
    expect(puts(fetchMock)).toEqual([
      {
        exitNodes: {
          rules: [{ id: "r1", pattern: "b\\.com", gateway: "gw1" }],
          apps: [
            { app: "firefox.desktop", gateway: "gw1" },
            { app: "vlc.desktop", gateway: "gw2" }, // at the end of its section's block — table order is the wire order
            { app: "steam.desktop", gateway: "local" },
          ],
        },
      },
    ]); // exactly this body — one request, nothing else in it
    expect(document.body.textContent).toContain("traffic rules saved — rules apply live; app rules: new connections switch within a few seconds");
  });

  it("a domain-only save omits apps and both off-lists — the stored assignments are kept as they are", async () => {
    const { c, fetchMock } = await openTraffic(LINUX, routing([{ app: "firefox.desktop", gateway: "" }]), { persist: true }); // a follow-target assignment…
    act(() => (c.querySelector("#exit-rules #domain-section-gw1 button[aria-expanded]") as HTMLButtonElement).click());
    fireEvent.change(c.querySelector<HTMLInputElement>("#exit-rules .er-pattern")!, { target: { value: "b\\.com" } });
    await save(c);
    const body = puts(fetchMock).at(-1)!;
    expect(body.exitNodes).toEqual({ rules: [{ id: "r1", pattern: "b\\.com", gateway: "gw1" }] }); // …never blocks a rules save
    expect(document.body.textContent).toContain("traffic rules saved — rules apply live");
  });

  it("an app in the follow-target bucket blocks the save where a node can be picked (message, no request); moving it into a section unblocks it", async () => {
    const { c, fetchMock } = await openTraffic(LINUX, routing([{ app: "firefox.desktop", gateway: "" }]), { persist: true });
    expect(sectionLabel(c, "")).toBe("follow the Connection page target"); // the bucket speaks, not gatewayLabel's short form (bug fixed with sectionLabel) // a hand-edited "" stays editable here (see the note above on its words)
    pickApp(c, "gw1", "chromium.desktop"); // an app edit makes the app part dirty
    await save(c);
    expect(puts(fetchMock)).toEqual([]); // refused before any request
    expect(document.body.textContent).toContain("app “firefox.desktop” needs an exit node or this device — open its section and add it there, then save");
    expect(saveBtn(c).classList.contains("dirty")).toBe(true); // the draft is kept

    act(() => targetRow(c).querySelector<HTMLButtonElement>("button[aria-expanded]")!.click()); // the bucket is still listed — so is its app
    act(() => (document.getElementById("app-remove-firefox.desktop") as HTMLButtonElement).click()); // out of the bucket…
    expect(c.querySelector('#app-groups [data-section=""]')).toBeNull(); // …and with nothing naming it the bucket is gone
    await save(c);
    expect(puts(fetchMock).at(-1)!.exitNodes).toEqual({
      rules: DOMAIN.rules,
      apps: [{ app: "chromium.desktop", gateway: "gw1" }],
    });
  });

  it("android 8–9: an app in the target bucket saves (following the target is a valid choice there); the toast keeps the next-connect story", async () => {
    const { c, fetchMock } = await openTraffic(ANDROID9, routing([{ app: "firefox.desktop", gateway: "" }]), { persist: true });
    expect(saveBtn(c).disabled).toBe(true); // clean
    pickApp(c, "", "chromium.desktop");
    expect(saveBtn(c).disabled).toBe(false); // app edits enable save although the domain rules are inert on this host
    await save(c);
    expect(puts(fetchMock).at(-1)!.exitNodes).toEqual({
      rules: DOMAIN.rules,
      apps: [
        { app: "firefox.desktop", gateway: "" },
        { app: "chromium.desktop", gateway: "" },
      ],
    });
    expect(document.body.textContent).toContain("traffic rules saved; app rules apply at the next connect");
    expect(document.body.textContent).not.toContain("exit-node switch changes new connections live"); // no per-app node here
  });

  it("android: emptying the tunnel with 'this device' as the target toasts the mesh-only next connect", async () => {
    const { c } = await openTraffic(ANDROID10, routing([{ app: "firefox.desktop", gateway: "gw1" }], {}, "local"), { persist: true });
    act(() => chevron(c, "gw1").click());
    act(() => (document.getElementById("app-remove-firefox.desktop") as HTMLButtonElement).click());
    await save(c);
    expect(document.body.textContent).toContain("no app uses the tunnel — the next connect reaches only the mesh, internet goes direct");
  });

  it("discard (confirmed) restores app assignments, the off-lists and the rules together", async () => {
    const { c, fetchMock } = await openTraffic(LINUX, routing());
    act(() => chevron(c, "gw1").click());
    act(() => (document.getElementById("app-remove-firefox.desktop") as HTMLButtonElement).click()); // an app gone…
    act(() => appSwitch(c, "gw2").click()); // …a section switched off…
    act(() => (c.querySelector("#exit-rules #domain-section-gw1 button[aria-expanded]") as HTMLButtonElement).click());
    fireEvent.change(c.querySelector<HTMLInputElement>("#exit-rules .er-pattern")!, { target: { value: "z\\.com" } }); // …and a rule rewritten
    expect(members(c)).toEqual([]);

    act(() => (c.querySelector("#discard-traffic-rules") as HTMLButtonElement).click());
    await settle();
    expect(document.querySelector("#confirm-message")!.textContent).toBe("The app rules and the domain rules — every on/off switch, app and rule — go back to the last saved state; nothing else on this page changes.");
    act(() => (document.querySelector("#confirm-ok") as HTMLButtonElement).click());
    await settle();
    expect(sectionIds(c)).toEqual(["gw1", "gw2", "local"]);
    expect(appSwitch(c, "gw2").checked).toBe(true);
    expect(members(c)).toEqual(["firefox.desktop"]); // the stored app is back, and the gateway-keyed fold survived the discard
    expect(c.querySelector<HTMLInputElement>("#exit-rules .er-pattern")!.value).toBe("a\\.com");
    expect(c.querySelector("#discard-traffic-rules")).toBeNull();
    expect(dot(c)).toBeNull();
    expect(puts(fetchMock)).toEqual([]);
  });

  it("a server 400 writes nothing and keeps every draft", async () => {
    const { c, fetchMock } = await openTraffic(LINUX, routing());
    pickApp(c, "gw1", "chromium.desktop");
    refuseNextPut(fetchMock, 'app “chromium.desktop” is assigned to two gateways');
    await save(c);
    expect(puts(fetchMock)).toHaveLength(1);
    expect(document.body.textContent).toContain('app “chromium.desktop” is assigned to two gateways');
    expect(memberSection(c, "chromium.desktop")).toBe("gw1"); // the draft stays…
    expect(saveBtn(c).classList.contains("dirty")).toBe(true); // …unsaved
    expect(dot(c)).not.toBeNull();
  });

  it("the Capture tab's 'add selected to rules' persists only the added rule, leaving pending app edits unsaved", async () => {
    const fetchMock = stubServer({
      "/api/state": state(LINUX),
      "/api/routing": routing(),
      "/api/apps": { apps: INVENTORY },
      "/api/domains": { domains: [{ domain: "x.example.com", count: 3, firstSeenUtc: "2026-01-01T00:00:00Z", lastSeenUtc: "2026-01-01T00:00:01Z", suggestedPattern: "(?:^|\\.)x\\.example\\.com$", domainGroup: "example.com", groupSuggestedPattern: "(?:^|\\.)example\\.com$" }] },
    });
    persistRoutingPuts(fetchMock, routing());
    history.replaceState(null, "", "/#/routing");
    const { view } = await renderAuthed();
    const c = view.container;
    pickApp(c, "gw1", "chromium.desktop"); // a pending app edit…
    act(() => c.querySelector<HTMLButtonElement>('[data-routing-sub="capture"]')!.click());
    await settle();
    act(() => c.querySelector<HTMLInputElement>(".cap-gcheck")!.click());
    await act(async () => c.querySelector<HTMLButtonElement>("#capture-add")!.click());
    await settle();
    const body = puts(fetchMock);
    expect(body).toHaveLength(1); // ONE request for the add…
    expect(body[0].exitNodes.rules.map((r: { pattern: string }) => r.pattern)).toEqual(["a\\.com", "(?:^|\\.)example\\.com$"]); // the SAVED rules + the added one…
    expect(body[0].exitNodes.apps).toBeUndefined(); // …and no apps key — absent = kept server-side, so the app edit neither rides along nor is lost (plan 71-silent-state-traps)
    expect(body[0].exitNodes.appOff).toBeUndefined();
    act(() => c.querySelector<HTMLButtonElement>('[data-routing-sub="rules"]')!.click()); // back on Traffic rules: the pending app edit survived…
    await settle();
    expect(row(c, "gw1").textContent).toContain("2 app"); // …frankfurt still counts its stored app plus the unsaved one…
    expect(saveBtn(c).classList.contains("dirty")).toBe(true); // …and the bar still says unsaved
    expect(dot(c)).not.toBeNull();
  });
});

describe("Traffic rules → app rules on macOS (plan macos-app-groups)", () => {
  const MAC_APPS = [{ app: "firefox.desktop", gateway: "gw1" }];
  const pathInput = () => dialog()!.querySelector<HTMLInputElement>("#add-app-path")!;
  const pathAdd = () => dialog()!.querySelector<HTMLButtonElement>("#add-app-path-add")!;

  it("appLocal false: the host's reason sits under the head, per-node sections stay live and 'this device' is still a section", async () => {
    const { c } = await openTraffic(MACOS, routing(MAC_APPS));
    expect(c.querySelector("#app-groups-local-unavailable")!.textContent).toContain(MAC_LOCAL_WHY);
    expect(c.querySelector("#app-groups-local-unavailable")!.textContent).toContain("apps route through an exit node for now");
    expect(c.querySelector("#app-groups-nodes-unavailable")).toBeNull(); // nodes per app work on macOS
    expect(sectionIds(c)).toEqual(["gw1", "gw2", "local"]); // the section is listed — it just cannot carry an app yet
  });

  it("appLocal false: a stored 'this device' assignment still renders its section and its member", async () => {
    const { c } = await openTraffic(MACOS, routing([{ app: "steam.desktop", gateway: "local" }]));
    act(() => chevron(c, "local").click());
    expect(members(c)).toEqual(["steam.desktop"]);
    expect(memberSection(c, "steam.desktop")).toBe("local");
    expect(c.querySelector("#app-groups-local-unavailable")).not.toBeNull();
  });

  it("appPaths: 'add by path' (labelled, absolute paths only) adds to the pinned section's draft like a pick; the member row shows the path", async () => {
    const { c, fetchMock } = await openTraffic(MACOS, routing(MAC_APPS), { persist: true });
    act(() => (c.querySelector("#add-app-gw1") as HTMLButtonElement).click());
    expect(pathInput().labels?.length).toBe(1);
    expect(pathInput().placeholder).toBe("/usr/local/bin/tool");
    expect(pathAdd().disabled).toBe(true); // empty
    fireEvent.change(pathInput(), { target: { value: "usr/local/bin/tool" } });
    expect(pathAdd().disabled).toBe(true); // relative — refused
    fireEvent.change(pathInput(), { target: { value: " /usr/local/bin/tool " } });
    expect(pathAdd().disabled).toBe(false);
    act(() => pathAdd().click());
    expect(dialog()!.querySelector("#add-app-added")!.textContent).toBe("/usr/local/bin/tool added to “frankfurt” — press Save to keep it");
    expect(pathInput().value).toBe(""); // cleared for the next one
    fireEvent.change(pathInput(), { target: { value: "/usr/bin/curl" } });
    fireEvent.keyDown(pathInput(), { key: "Enter" }); // Enter adds too
    expect(dialog()!.querySelector("#add-app-added")!.textContent).toBe("/usr/bin/curl added to “frankfurt” — press Save to keep it");
    act(() => (dialog()!.querySelector("#add-app-close") as HTMLButtonElement).click());
    expect(members(c)).toEqual(["firefox.desktop", "/usr/local/bin/tool", "/usr/bin/curl"]); // the section unfolded to show them
    expect(c.querySelector('#app-groups tr[data-app="/usr/local/bin/tool"] td')!.textContent).toBe("/usr/local/bin/tool"); // no inventory label — the path alone
    expect(document.getElementById("app-remove-/usr/local/bin/tool")!.getAttribute("aria-label")).toBe("remove /usr/local/bin/tool");
    expect(puts(fetchMock)).toEqual([]); // a draft until save
    await save(c);
    expect(puts(fetchMock)[0].exitNodes.apps).toEqual([
      { app: "firefox.desktop", gateway: "gw1" },
      { app: "/usr/local/bin/tool", gateway: "gw1" },
      { app: "/usr/bin/curl", gateway: "gw1" },
    ]);
  });

  it("appPaths: a path already in another section is refused with that section's name", async () => {
    const { c } = await openTraffic(MACOS, routing([{ app: "/usr/bin/curl", gateway: "gw2" }, ...MAC_APPS]));
    act(() => (c.querySelector("#add-app-gw1") as HTMLButtonElement).click());
    fireEvent.change(pathInput(), { target: { value: "/usr/bin/curl" } });
    act(() => pathAdd().click());
    expect(dialog()!.querySelector("#add-app-added")!.textContent).toBe("/usr/bin/curl already routes via amsterdam — remove it there first");
    expect(pathInput().value).toBe("/usr/bin/curl"); // kept, so it can be corrected
    act(() => (dialog()!.querySelector("#add-app-close") as HTMLButtonElement).click());
    expect(row(c, "gw1").textContent).toContain("1 app");
    expect(row(c, "gw2").textContent).toContain("1 app");
  });

  it("without appPaths (linux) there is no 'add by path' row", async () => {
    const { c } = await openTraffic(LINUX, routing());
    act(() => (c.querySelector("#add-app-gw1") as HTMLButtonElement).click());
    expect(dialog()!.querySelector("#add-app-path")).toBeNull();
    expect(dialog()!.querySelector("#add-app-path-add")).toBeNull();
  });

  it("the macOS host hint (new connections, background downloads vs attributed Safari/WebKit, CLI tools by path); ONE live badge", async () => {
    const { c } = await openTraffic(MACOS, routing(MAC_APPS));
    expect(c.querySelector("#traffic-hint-macos")!.textContent!.replace(/\s+/g, " ").trim()).toBe(
      "App rules apply to new connections; system background downloads may not be attributed to their app (Safari/WebKit are); CLI tools can be added by path.",
    );
    expect(c.querySelector("#routing-panel-rules")!.textContent).not.toContain("idnet-client-linux run");
    expect([...c.querySelectorAll("#app-groups-editor .apply-badge")].map((b) => b.getAttribute("data-apply"))).toEqual(["live"]); // plan #74: one badge per host on the App rules head
  });
});

// plan static-exit-node-groups: the Domain rules table lost its group headers the same way — the sections are the gateways, so there
// is nothing to reorder; what stays is the per-section block and its ↑/↓ edges (table order IS match priority).
describe("Domain rules sections are static too (plan static-exit-node-groups)", () => {
  const domainSections = (c: HTMLElement) => sectionIds(c, "#exit-rules");
  const patterns = (c: HTMLElement, gateway: string) =>
    [...c.querySelectorAll<HTMLInputElement>("#exit-rules .er-pattern")].filter((i) => {
      let el: Element | null = i.closest("tr")!;
      do el = el!.previousElementSibling; while (el && !el.classList.contains("er-group"));
      return el!.getAttribute("data-section") === gateway;
    }).map((i) => i.value);

  it("sections in advertisement order with the offline tail after them; ↑/↓ stay inside one section's block", async () => {
    const two = routing([], {}, "", []);
    (two.exitNodes as Record<string, unknown>).rules = [
      { id: "r1", pattern: "p1", gateway: "gw2" },
      { id: "r2", pattern: "p2", gateway: "gw2" },
      { id: "r3", pattern: "p3", gateway: "gw1" },
      { id: "r4", pattern: "p4", gateway: "gw9deadbeef" },
    ];
    const { c } = await openTraffic(LINUX, two);
    expect(domainSections(c)).toEqual(["gw1", "gw2", "local", "gw9deadbeef"]); // the load canonicalized the file order into section order
    expect(c.querySelector("#exit-rules #domain-section-gw9deadbeef")!.classList.contains("dim")).toBe(true);
    act(() => c.querySelector<HTMLButtonElement>("#exit-rules #domain-section-gw2 button[aria-expanded]")!.click());
    act(() => c.querySelector<HTMLButtonElement>("#exit-rules #domain-section-gw1 button[aria-expanded]")!.click());
    expect(patterns(c, "gw1")).toEqual(["p3"]);
    expect(patterns(c, "gw2")).toEqual(["p1", "p2"]);

    const up = [...c.querySelectorAll<HTMLButtonElement>('#exit-rules button[aria-label="move rule up"]')];
    const down = [...c.querySelectorAll<HTMLButtonElement>('#exit-rules button[aria-label="move rule down"]')];
    const rows = [...c.querySelectorAll("#exit-rules tbody tr:not(.er-group)")]; // document order: p3 (gw1), p1, p2 (gw2)
    expect(rows).toHaveLength(3);
    const [p3, p1] = rows;
    expect(p3.querySelector<HTMLButtonElement>('button[aria-label="move rule up"]')!.disabled).toBe(true); // first of its section…
    expect(p3.querySelector<HTMLButtonElement>('button[aria-label="move rule down"]')!.disabled).toBe(true); // …and last of it: no edge is ever crossed
    expect(p1.querySelector<HTMLButtonElement>('button[aria-label="move rule up"]')!.disabled).toBe(true); // top of gw2's block, though gw1 is above
    expect(up).toHaveLength(3);
    expect(down).toHaveLength(3);
  });
});
