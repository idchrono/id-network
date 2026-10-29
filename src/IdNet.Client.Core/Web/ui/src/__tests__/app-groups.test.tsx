// The Traffic rules sub-tab's app groups (plan traffic-rules-app-groups — the successor of the Apps sub-tab's apps-panel tests) against
// the real App wiring. Pinned here:
// - editing: create (name + gateway) / rename in place (blur or Enter; empty reverts, a duplicate toasts + reverts) / gateway / delete
//   (a non-empty group confirms; its apps go with it) / fold (folded by default, name-keyed); "+ add app" puts an app into the CHOSEN group
//   (defaulting to the last used one), leaves out apps already in ANY group and says "added — press Save"; an app can be removed;
// - drafts: nothing is sent until the ONE bar's save (nav dot + beforeunload meanwhile); the save is ONE PUT carrying exitNodes.groups /
//   rules and — only when the app part is dirty — appGroups; discard restores app groups, domain groups and rules together; a server 400
//   keeps every draft; a "not chosen" ("") gateway blocks the save on a host that picks a node per app (message, no request);
// - capability gating: no platform.apps (Windows-like, Linux cgroup v1, an old backend) → inactive with the reason and /api/apps never
//   fetched; Android 8–9-like (apps, no appExitNodes) → app groups work, node options disabled with the reason; Mesh only → inert;
//   /api/apps is fetched once, when the Traffic rules sub-tab is first shown on a capable host;
// - macOS (plan macos-app-groups): appLocal true (what MacPlatform reports since Enablement task 01) → "this device" selectable with no
//   reason line; appLocal false (older builds still reporting it unsupported) → disabled with appLocalReason (a new group never starts on
//   it); appLocal absent (older backend) → as before; appPaths → the add-app modal's "add by path" row (absent without it); the macOS host hint.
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
const LINUX = { name: "Linux", apps: true, localExit: true, appExitNodes: true }; // cgroup v2: apps + a node per app group
const ANDROID10 = { name: "Android", apps: true, localExit: false, localExitReason: "VpnService routes are fixed at connect", appExitNodes: true };
const ANDROID9 = { ...ANDROID10, appExitNodes: false, appExitNodesReason: "choosing an exit node per app needs Android 10 or newer" };
const MAC_LOCAL_WHY = "this device for app groups on macOS is awaiting verification on macOS 26";
const MACOS = { name: "macOS", apps: true, localExit: true, appExitNodes: true, appLocal: false, appLocalReason: MAC_LOCAL_WHY, appPaths: true };
const INVENTORY = [
  { label: "Firefox", package: "firefox.desktop" },
  { label: "Chromium", package: "chromium.desktop" },
  { label: "Steam", package: "steam.desktop" },
  { label: "VLC", package: "vlc.desktop" },
];
const BASE_APP_GROUPS = [
  { name: "Browsers", gateway: "gw1", apps: ["firefox.desktop"] },
  { name: "Local", gateway: "local", apps: ["steam.desktop"] },
];
const DOMAIN = { default: "", groups: [{ name: "G", gateway: "gw1" }], rules: [{ id: "r1", pattern: "a\\.com", gateway: "gw1", group: "G" }] };
const routing = (appGroups: unknown[] = BASE_APP_GROUPS, extra: Record<string, unknown> = {}, exitDefault = "") => ({
  localSubnets: [],
  routeMode: "full",
  exitNodes: { ...DOMAIN, default: exitDefault, appGroups },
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
const groupNames = (c: HTMLElement) => [...c.querySelectorAll<HTMLInputElement>("#app-groups tr.er-group .er-gname")].map((i) => i.value);
const row = (c: HTMLElement, name: string) => c.querySelector<HTMLTableRowElement>(`#app-groups tr[data-app-group="${name}"]`)!;
const chevron = (c: HTMLElement, name: string) => row(c, name).querySelector<HTMLButtonElement>("button[aria-expanded]")!;
const gwSelect = (c: HTMLElement, name: string) => row(c, name).querySelector<HTMLSelectElement>("select")!;
const nameInput = (c: HTMLElement, name: string) => row(c, name).querySelector<HTMLInputElement>(".er-gname")!;
const members = (c: HTMLElement) => [...c.querySelectorAll("#app-groups tr[data-app]")].map((tr) => tr.getAttribute("data-app"));
const saveBtn = (c: HTMLElement) => c.querySelector<HTMLButtonElement>("#save-traffic-rules")!;
const dialog = () => document.querySelector('[role="dialog"]');
const dot = (c: HTMLElement) => c.querySelector('[data-page="routing"] .dirty-dot');
const unloadPrevented = () => !window.dispatchEvent(new Event("beforeunload", { cancelable: true }));
const options = (sel: HTMLSelectElement) => [...sel.options].map((o) => [o.value, o.textContent, o.disabled]);

async function save(c: HTMLElement) {
  await act(async () => saveBtn(c).click());
  await settle();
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

describe("Traffic rules → app groups: capability gating", () => {
  it.each([
    ["windows-like (no app flag)", { name: "Windows", localExit: true }, "app selection is not available on this device"],
    ["linux on cgroup v1 (apps: false, its own reason)", { name: "Linux", apps: false, appsReason: "cgroup v2 is not mounted", localExit: true }, "cgroup v2 is not mounted"],
    ["an old backend without any platform info", null, "app selection is not available on this device"],
  ])("%s: the section is inactive with the reason, no table or buttons, and /api/apps is never fetched", async (_label, platform, reason) => {
    const { c, fetchMock } = await openTraffic(platform);
    expect(c.querySelector("#app-groups-editor h3")!.textContent).toBe("App rules"); // plan traffic-rules-switches: the section is "App rules"
    expect(c.querySelector("#app-groups-unavailable")!.textContent).toBe(reason);
    // the unmatched-traffic mirror sits above the sections, so a host without an app list still shows it — first under the bar
    expect(c.querySelector("#traffic-rules-bar")!.nextElementSibling!.querySelector("#exit-default")).not.toBeNull();
    expect(c.querySelector("#exit-default")!.compareDocumentPosition(c.querySelector("#app-groups-editor")!) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(c.querySelector("#routing-panel-rules")!.textContent).not.toMatch(/app groups/i); // the unavailable hint line says "App rules" too
    expect(c.querySelector("#app-groups")).toBeNull();
    expect(c.querySelector("#new-app-group")).toBeNull();
    expect(c.querySelector("#add-app")).toBeNull();
    expect(c.querySelectorAll("#app-groups-editor .apply-badge")).toHaveLength(0); // nothing here applies at all
    expect(appsFetches(fetchMock)).toHaveLength(0);
  });

  // plan traffic-rules-switches: the section is "App rules" everywhere it is named as a whole (head, bar subtitle, hint, empty line);
  // texts about ONE group keep "app group". MACOS's appLocalReason is the host's own text, so that host only checks the capitalised form.
  it.each([
    ["linux", LINUX, /app groups/i],
    ["android 10", ANDROID10, /app groups/i],
    ["macos", MACOS, /App groups/],
  ] as const)("%s: no section-level 'App groups' wording is left on the sub-tab", async (_label, platform, banned) => {
    const { c } = await openTraffic(platform, routing([]));
    const panel = c.querySelector("#routing-panel-rules")!;
    expect(panel.textContent).not.toMatch(banned);
    expect(c.querySelector("#app-groups-editor h3")!.textContent).toMatch(/^App rules/);
    expect(c.querySelector("#traffic-rules-bar")!.textContent).toContain("app rules first, then the domain rules");
    expect(panel.textContent).toContain("App rules come first");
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

  it("android 8–9-like (apps, no node per app): app groups work, node options are disabled with the reason, 'follow the target' is selectable", async () => {
    const { c } = await openTraffic(ANDROID9, routing([{ name: "Apps", gateway: "", apps: ["firefox.desktop"] }]));
    expect(c.querySelector("#app-groups-nodes-unavailable")!.textContent).toContain("choosing an exit node per app needs Android 10 or newer");
    const sel = gwSelect(c, "Apps");
    expect(sel.value).toBe("");
    expect(options(sel)).toEqual([
      ["", "follow the Connection page target", false], // the one way into the tunnel here — selectable
      ["local", "this device (own internet)", false],
      ["gw1", "frankfurt", true],
      ["gw2", "amsterdam", true],
    ]);
    expect(sel.querySelector<HTMLOptionElement>('option[value="gw1"]')!.title).toBe("choosing an exit node per app needs Android 10 or newer");
    expect(row(c, "Apps").querySelector(".ag-pick")).toBeNull(); // no "pick an exit node" nag where none can be picked
    expect((c.querySelector("#new-app-group") as HTMLButtonElement).disabled).toBe(false);
    act(() => (c.querySelector("#new-app-group") as HTMLButtonElement).click());
    expect(dialog()!.querySelector<HTMLSelectElement>("#nag-gateway")!.value).toBe(""); // a new group starts on "follow the target" here
  });

  it("android: 'this device' says its apps stay outside the VPN; the empty-target warning follows the DRAFT", async () => {
    const { c } = await openTraffic(ANDROID10, routing([{ name: "Browsers", gateway: "gw1", apps: ["firefox.desktop"] }]));
    expect(c.querySelector("#app-groups-empty-warning")).toBeNull(); // target auto: every app uses the VPN anyway
    cleanup();

    const r = await openTraffic(ANDROID10, routing([{ name: "Browsers", gateway: "gw1", apps: ["firefox.desktop"] }], {}, "local"));
    expect(r.c.querySelector("#app-groups-empty-warning")).toBeNull(); // a tunnel app is in the draft
    fireEvent.change(gwSelect(r.c, "Browsers"), { target: { value: "local" } }); // the draft's only group now goes out this device…
    expect(row(r.c, "Browsers").querySelector(".ag-local-note")!.textContent).toBe("outside the VPN — no mesh access");
    expect(r.c.querySelector("#app-groups-empty-warning")!.textContent).toBe("no app group uses the tunnel — only the mesh is reachable, internet goes direct"); // …before any save
    expect(puts(r.fetchMock)).toEqual([]);
  });

  it("linux: no outside-the-VPN note and never the Android warning; next-connect AND live badges", async () => {
    const { c } = await openTraffic(LINUX, routing(BASE_APP_GROUPS, {}, "local"));
    expect(row(c, "Local").querySelector(".ag-local-note")).toBeNull(); // Linux "this device" apps still reach the mesh
    expect(c.querySelector("#app-groups-empty-warning")).toBeNull();
    expect([...c.querySelectorAll("#app-groups-editor .apply-badge")].map((b) => b.getAttribute("data-apply"))).toEqual(["next-connect", "live"]);
    expect(c.querySelector("#routing-panel-rules")!.textContent).toContain("idnet-client-linux run <id>");
  });

  it("mesh only: every app-group control is inert with the mesh-only hint; folding still works", async () => {
    const { c } = await openTraffic(LINUX, routing(BASE_APP_GROUPS, { routeMode: "mesh" }));
    expect(c.querySelector("#app-groups-inert")!.textContent).toBe(MESH_ONLY_HINT);
    for (const id of ["#new-app-group", "#add-app"]) expect(c.querySelector<HTMLButtonElement>(id)!.disabled).toBe(true);
    expect(nameInput(c, "Browsers").disabled).toBe(true);
    expect(gwSelect(c, "Browsers").disabled).toBe(true);
    expect(row(c, "Browsers").querySelector<HTMLButtonElement>("button.danger")!.disabled).toBe(true);
    act(() => chevron(c, "Browsers").click());
    expect(members(c)).toEqual(["firefox.desktop"]);
    expect((document.getElementById("app-remove-firefox.desktop") as HTMLButtonElement).disabled).toBe(true);
    expect(saveBtn(c).disabled).toBe(true);
  });
});

describe("Traffic rules → app groups: editing drafts", () => {
  it("groups start folded; the chevron shows the members (label + id + remove) and the fold survives a save (name-keyed)", async () => {
    const { c, fetchMock } = await openTraffic(LINUX, routing(), { persist: true });
    expect(groupNames(c)).toEqual(["Browsers", "Local"]);
    expect(members(c)).toEqual([]); // folded by default
    expect(row(c, "Browsers").textContent).toContain("1 app");
    expect(chevron(c, "Browsers").getAttribute("aria-label")).toBe("expand app group Browsers");
    act(() => chevron(c, "Browsers").click());
    expect(members(c)).toEqual(["firefox.desktop"]);
    const member = c.querySelector('#app-groups tr[data-app="firefox.desktop"]')!;
    expect(member.textContent).toContain("Firefox");
    expect(member.textContent).toContain("firefox.desktop");
    expect(document.getElementById("app-remove-firefox.desktop")!.getAttribute("aria-label")).toBe("remove Firefox");
    expect(row(c, "Browsers").querySelector('button[aria-label*="move"]')).toBeNull(); // no ↑/↓ for app groups

    fireEvent.change(gwSelect(c, "Browsers"), { target: { value: "gw2" } }); // any edit, then save (stateful: the refetch mints new uids)
    await save(c);
    expect(puts(fetchMock)).toHaveLength(1);
    expect(members(c)).toEqual(["firefox.desktop"]); // still unfolded after the refetch
  });

  it("create: '+ new group' takes a name and a gateway, refuses empty and duplicate names, and appends a draft", async () => {
    const { c, fetchMock } = await openTraffic(LINUX, routing());
    expect(c.querySelector("#new-app-group")!.textContent).toBe("+ new group"); // plan traffic-rules-switches: mirrors Domain rules' button (the id stays)
    act(() => (c.querySelector("#new-app-group") as HTMLButtonElement).click());
    const dlg = dialog()!;
    expect(dlg.querySelector<HTMLSelectElement>("#nag-gateway")!.value).toBe("gw1"); // the first node (no live pick)
    expect(options(dlg.querySelector<HTMLSelectElement>("#nag-gateway")!)).toEqual([
      ["local", "this device (own internet)", false],
      ["gw1", "frankfurt", false],
      ["gw2", "amsterdam", false],
    ]); // a host that picks a node per app never offers "not chosen" for a NEW group
    act(() => (dlg.querySelector("#nag-save") as HTMLButtonElement).click());
    expect(dlg.querySelector("#nag-error")!.textContent).toBe("give the app group a name");
    fireEvent.change(dlg.querySelector("#nag-name")!, { target: { value: " browsers " } });
    act(() => (dlg.querySelector("#nag-save") as HTMLButtonElement).click());
    expect(dlg.querySelector("#nag-error")!.textContent).toBe("an app group named “browsers” already exists"); // case-insensitive, like the server
    fireEvent.change(dlg.querySelector("#nag-name")!, { target: { value: "Work" } });
    fireEvent.change(dlg.querySelector("#nag-gateway")!, { target: { value: "gw2" } });
    act(() => (dlg.querySelector("#nag-save") as HTMLButtonElement).click());
    expect(dialog()).toBeNull();
    expect(groupNames(c)).toEqual(["Browsers", "Local", "Work"]);
    expect(gwSelect(c, "Work").value).toBe("gw2");
    expect(row(c, "Work").textContent).toContain("0 apps");
    expect(puts(fetchMock)).toEqual([]); // a draft — nothing sent
    expect(saveBtn(c).classList.contains("dirty")).toBe(true);
  });

  it("rename in place: blur or Enter commits; empty reverts; a duplicate toasts and reverts", async () => {
    const { c } = await openTraffic(LINUX, routing());
    const input = nameInput(c, "Browsers");
    fireEvent.change(input, { target: { value: "  " } });
    fireEvent.blur(input);
    expect(groupNames(c)).toEqual(["Browsers", "Local"]); // empty: reverted
    fireEvent.change(input, { target: { value: "local" } });
    fireEvent.blur(input);
    expect(groupNames(c)).toEqual(["Browsers", "Local"]); // duplicate (case-insensitive): reverted…
    expect(document.body.textContent).toContain("an app group named “local” already exists"); // …with a toast
    act(() => input.focus());
    fireEvent.change(input, { target: { value: " Web " } });
    fireEvent.keyDown(input, { key: "Enter" }); // Enter blurs → commit
    expect(groupNames(c)).toEqual(["Web", "Local"]);
    expect(row(c, "Web")).not.toBeNull();
  });

  it("gateway: the select offers this device and the nodes — incl. an offline node an app group names — and changes the draft", async () => {
    const { c } = await openTraffic(LINUX, routing([...BASE_APP_GROUPS, { name: "Away", gateway: "gw9deadbeef", apps: [] }]));
    expect(options(gwSelect(c, "Browsers"))).toEqual([
      ["local", "this device (own internet)", false],
      ["gw1", "frankfurt", false],
      ["gw2", "amsterdam", false],
      ["gw9deadbeef", "gw9deadbeef…", false], // offline, still renderable and selectable
    ]);
    fireEvent.change(gwSelect(c, "Browsers"), { target: { value: "local" } });
    expect(gwSelect(c, "Browsers").value).toBe("local");
    expect(saveBtn(c).classList.contains("dirty")).toBe(true);
  });

  it("delete: a group with apps asks first and takes them along; an empty group goes without a confirm", async () => {
    const { c } = await openTraffic(LINUX, routing([...BASE_APP_GROUPS, { name: "Empty", gateway: "gw2", apps: [] }]));
    act(() => row(c, "Browsers").querySelector<HTMLButtonElement>("button.danger")!.click());
    await settle();
    expect(document.querySelector("#confirm-message")!.textContent).toBe("delete app group “Browsers”? its 1 app(s) leave the traffic rules with it");
    act(() => (document.querySelector("#confirm-cancel") as HTMLButtonElement).click());
    await settle();
    expect(groupNames(c)).toEqual(["Browsers", "Local", "Empty"]); // cancelled — kept
    act(() => row(c, "Browsers").querySelector<HTMLButtonElement>("button.danger")!.click());
    await settle();
    act(() => (document.querySelector("#confirm-ok") as HTMLButtonElement).click());
    await settle();
    expect(groupNames(c)).toEqual(["Local", "Empty"]);
    act(() => row(c, "Empty").querySelector<HTMLButtonElement>("button.danger")!.click());
    await settle();
    expect(document.querySelector("#confirm-message")).toBeNull(); // nothing to lose — no question
    expect(groupNames(c)).toEqual(["Local"]);
    // the deleted group's app is free again: the picker offers it
    act(() => (c.querySelector("#add-app") as HTMLButtonElement).click());
    expect(dialog()!.querySelector('[id="add-app-pick-firefox.desktop"]')).not.toBeNull();
  });

  it("+ add app: a group select (last used / only group), apps in ANY group left out, search, 'added — press Save', the group unfolds", async () => {
    const { c, fetchMock } = await openTraffic(LINUX, routing());
    act(() => (c.querySelector("#add-app") as HTMLButtonElement).click());
    const dlg = dialog()!;
    const groupSel = dlg.querySelector<HTMLSelectElement>("#add-app-group")!;
    expect(groupSel.labels?.length).toBe(1);
    expect([...groupSel.options].map((o) => o.textContent)).toEqual(["Browsers", "Local"]);
    expect(groupSel.options[groupSel.selectedIndex].textContent).toBe("Browsers"); // nothing used yet: the first group
    const picks = () => [...dlg.querySelectorAll("[id^='add-app-pick-']")].map((b) => b.id.slice("add-app-pick-".length));
    expect(picks()).toEqual(["chromium.desktop", "vlc.desktop"]); // firefox (Browsers) and steam (Local) are taken — by ANY group
    fireEvent.change(dlg.querySelector("#add-app-search")!, { target: { value: "VL" } });
    expect(picks()).toEqual(["vlc.desktop"]);
    fireEvent.change(groupSel, { target: { value: [...groupSel.options].find((o) => o.textContent === "Local")!.value } });
    act(() => (document.getElementById("add-app-pick-vlc.desktop") as HTMLButtonElement).click());
    expect(dlg.querySelector("#add-app-added")!.textContent).toBe("VLC added to “Local” — press Save to keep it");
    expect(picks()).toEqual([]); // it left the list…
    expect(dlg.querySelector("#add-app-empty")!.textContent).toBe("no app matches the search");
    act(() => (dlg.querySelector("#add-app-close") as HTMLButtonElement).click());
    expect(dialog()).toBeNull();
    expect(members(c)).toEqual(["steam.desktop", "vlc.desktop"]); // …into Local, which unfolded to show it
    expect(puts(fetchMock)).toEqual([]); // still a draft

    act(() => (c.querySelector("#add-app") as HTMLButtonElement).click()); // reopened: the last used group is the default now
    const again = dialog()!.querySelector<HTMLSelectElement>("#add-app-group")!;
    expect(again.options[again.selectedIndex].textContent).toBe("Local");
  });

  it("+ add app waits for a group: disabled with a hint while there is none", async () => {
    const { c } = await openTraffic(LINUX, routing([]));
    const btn = c.querySelector<HTMLButtonElement>("#add-app")!;
    expect(btn.disabled).toBe(true);
    expect(btn.title).toBe("create an app group first");
    expect(c.querySelector("#app-groups-empty")!.textContent).toContain("no app rules");
  });

  it("remove: the app leaves its group (a draft); the inventory shows it again", async () => {
    const { c, fetchMock } = await openTraffic(LINUX, routing());
    act(() => chevron(c, "Browsers").click());
    act(() => (document.getElementById("app-remove-firefox.desktop") as HTMLButtonElement).click());
    expect(members(c)).toEqual([]);
    expect(row(c, "Browsers").textContent).toContain("0 apps");
    expect(puts(fetchMock)).toEqual([]);
    act(() => (c.querySelector("#add-app") as HTMLButtonElement).click());
    expect(dialog()!.querySelector('[id="add-app-pick-firefox.desktop"]')).not.toBeNull();
  });

  it("an id the inventory no longer has shows the id alone; a failed /api/apps leaves every id without a label", async () => {
    const { c } = await openTraffic(LINUX, routing([{ name: "Old", gateway: "gw1", apps: ["org.gone.app"] }]));
    act(() => chevron(c, "Old").click());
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
    act(() => chevron(c2, "Browsers").click());
    expect(c2.querySelector('#app-groups tr[data-app="firefox.desktop"] td')!.textContent).toBe("firefox.desktop");
    act(() => (c2.querySelector("#add-app") as HTMLButtonElement).click());
    expect(document.getElementById("add-app-empty")!.textContent).toBe("the app list could not be loaded");
  });
});

describe("Traffic rules → one Save / Discard bar", () => {
  it("edits stay drafts: the nav dot and beforeunload guard come up, save highlights — nothing is sent until save", async () => {
    const { c, fetchMock } = await openTraffic(LINUX, routing(), { persist: true });
    expect(saveBtn(c).disabled).toBe(true); // clean: nothing to save
    expect(dot(c)).toBeNull();
    expect(unloadPrevented()).toBe(false);
    act(() => chevron(c, "Browsers").click());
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

  it("ONE PUT carries the domain groups + rules AND the app groups when the app part changed (no uid, no allowed-apps key)", async () => {
    const { c, fetchMock } = await openTraffic(LINUX, routing(), { persist: true });
    fireEvent.change(gwSelect(c, "Browsers"), { target: { value: "gw2" } });
    act(() => (c.querySelector('#exit-rules tr.er-group button[aria-expanded]') as HTMLButtonElement).click());
    fireEvent.change(c.querySelector<HTMLInputElement>("#exit-rules .er-pattern")!, { target: { value: "b\\.com" } }); // and a domain edit
    await save(c);
    expect(puts(fetchMock)).toEqual([
      {
        exitNodes: {
          groups: [{ name: "G", gateway: "gw1" }],
          rules: [{ id: "r1", pattern: "b\\.com", gateway: "gw1", group: "G" }],
          appGroups: [
            { name: "Browsers", gateway: "gw2", apps: ["firefox.desktop"] },
            { name: "Local", gateway: "local", apps: ["steam.desktop"] },
          ],
        },
      },
    ]); // exactly this body — one request, nothing else in it
    expect(document.body.textContent).toContain("traffic rules saved — rules apply live; app rules: new connections switch within a few seconds");
  });

  it("a domain-only save omits appGroups — the stored app groups are kept as they are", async () => {
    const { c, fetchMock } = await openTraffic(LINUX, routing([{ name: "Apps", gateway: "", apps: ["firefox.desktop"] }]), { persist: true }); // a migrated "not chosen" group…
    act(() => (c.querySelector('#exit-rules tr.er-group button[aria-expanded]') as HTMLButtonElement).click());
    fireEvent.change(c.querySelector<HTMLInputElement>("#exit-rules .er-pattern")!, { target: { value: "b\\.com" } });
    await save(c);
    expect(puts(fetchMock)).toEqual([{ exitNodes: { groups: [{ name: "G", gateway: "gw1" }], rules: [{ id: "r1", pattern: "b\\.com", gateway: "gw1", group: "G" }] } }]); // …never blocks a rules save
    expect(document.body.textContent).toContain("traffic rules saved — rules apply live");
  });

  it("a 'not chosen' gateway blocks the save where a node can be picked (message, no request); picking one unblocks it", async () => {
    const { c, fetchMock } = await openTraffic(LINUX, routing([{ name: "Apps", gateway: "", apps: ["firefox.desktop"] }]), { persist: true });
    const sel = gwSelect(c, "Apps");
    expect(sel.value).toBe("");
    expect(sel.classList.contains("needs-gateway")).toBe(true); // highlighted…
    expect(row(c, "Apps").querySelector(".ag-pick")!.textContent).toBe("pick an exit node"); // …with the prompt
    expect(options(sel)[0]).toEqual(["", "follow the Connection page target", true]); // shown, not selectable here
    act(() => chevron(c, "Apps").click());
    act(() => (document.getElementById("app-remove-firefox.desktop") as HTMLButtonElement).click()); // an app edit makes the app part dirty
    await save(c);
    expect(puts(fetchMock)).toEqual([]); // refused before any request
    expect(document.body.textContent).toContain("app group “Apps” needs an exit node or this device");
    expect(saveBtn(c).classList.contains("dirty")).toBe(true); // the draft is kept

    fireEvent.change(gwSelect(c, "Apps"), { target: { value: "gw1" } });
    expect(row(c, "Apps").querySelector(".ag-pick")).toBeNull();
    await save(c);
    expect(puts(fetchMock)).toEqual([{ exitNodes: { groups: DOMAIN.groups, rules: DOMAIN.rules, appGroups: [{ name: "Apps", gateway: "gw1", apps: [] }] } }]);
  });

  it("android 8–9: a 'not chosen' group saves (follow the target is a valid choice there); the toast keeps the next-connect story", async () => {
    const { c, fetchMock } = await openTraffic(ANDROID9, routing([{ name: "Apps", gateway: "", apps: ["firefox.desktop"] }]), { persist: true });
    expect(saveBtn(c).disabled).toBe(true); // clean
    act(() => (c.querySelector("#add-app") as HTMLButtonElement).click());
    act(() => (document.getElementById("add-app-pick-chromium.desktop") as HTMLButtonElement).click());
    act(() => (document.querySelector("#add-app-close") as HTMLButtonElement).click());
    expect(saveBtn(c).disabled).toBe(false); // app edits enable save although the domain rules are inert on this host
    await save(c);
    expect(puts(fetchMock)).toEqual([{ exitNodes: { groups: DOMAIN.groups, rules: DOMAIN.rules, appGroups: [{ name: "Apps", gateway: "", apps: ["firefox.desktop", "chromium.desktop"] }] } }]);
    expect(document.body.textContent).toContain("traffic rules saved; app rules apply at the next connect");
  });

  it("android: emptying the tunnel with 'this device' as the target toasts the mesh-only next connect", async () => {
    const { c } = await openTraffic(ANDROID10, routing([{ name: "Browsers", gateway: "gw1", apps: ["firefox.desktop"] }], {}, "local"), { persist: true });
    act(() => chevron(c, "Browsers").click());
    act(() => (document.getElementById("app-remove-firefox.desktop") as HTMLButtonElement).click());
    await save(c);
    expect(document.body.textContent).toContain("no app group uses the tunnel — the next connect reaches only the mesh, internet goes direct");
  });

  it("discard (confirmed) restores app groups, domain groups and rules together", async () => {
    const { c, fetchMock } = await openTraffic(LINUX, routing());
    act(() => (c.querySelector("#new-app-group") as HTMLButtonElement).click());
    fireEvent.change(dialog()!.querySelector("#nag-name")!, { target: { value: "Work" } });
    act(() => (dialog()!.querySelector("#nag-save") as HTMLButtonElement).click());
    fireEvent.change(gwSelect(c, "Browsers"), { target: { value: "local" } });
    const gname = c.querySelector<HTMLInputElement>("#exit-rules .er-gname")!;
    fireEvent.change(gname, { target: { value: "H" } });
    fireEvent.blur(gname); // domain group renamed
    act(() => (c.querySelector('#exit-rules tr.er-group button[aria-expanded]') as HTMLButtonElement).click());
    fireEvent.change(c.querySelector<HTMLInputElement>("#exit-rules .er-pattern")!, { target: { value: "z\\.com" } }); // and a rule
    expect(groupNames(c)).toEqual(["Browsers", "Local", "Work"]);

    act(() => (c.querySelector("#discard-traffic-rules") as HTMLButtonElement).click());
    await settle();
    expect(document.querySelector("#confirm-message")!.textContent).toBe("The app rules and the domain rules — every on/off switch, group, app and rule — go back to the last saved state; nothing else on this page changes.");
    act(() => (document.querySelector("#confirm-ok") as HTMLButtonElement).click());
    await settle();
    expect(groupNames(c)).toEqual(["Browsers", "Local"]);
    expect(gwSelect(c, "Browsers").value).toBe("gw1");
    expect(c.querySelector<HTMLInputElement>("#exit-rules .er-gname")!.value).toBe("G");
    act(() => (c.querySelector('#exit-rules tr.er-group button[aria-expanded]') as HTMLButtonElement).click()); // the renamed key folded it; "G" opens again
    expect(c.querySelector<HTMLInputElement>("#exit-rules .er-pattern")!.value).toBe("a\\.com");
    expect(c.querySelector("#discard-traffic-rules")).toBeNull();
    expect(dot(c)).toBeNull();
    expect(puts(fetchMock)).toEqual([]);
  });

  it("a server 400 writes nothing and keeps every draft", async () => {
    const { c, fetchMock } = await openTraffic(LINUX, routing());
    fireEvent.change(gwSelect(c, "Browsers"), { target: { value: "gw2" } });
    refuseNextPut(fetchMock, "app groups can use at most 8 different exit nodes (found 9)");
    await save(c);
    expect(puts(fetchMock)).toHaveLength(1);
    expect(document.body.textContent).toContain("app groups can use at most 8 different exit nodes (found 9)");
    expect(gwSelect(c, "Browsers").value).toBe("gw2"); // the draft stays…
    expect(saveBtn(c).classList.contains("dirty")).toBe(true); // …unsaved
    expect(dot(c)).not.toBeNull();
  });

  it("the Capture tab's 'add selected to rules' saves pending app edits in the same PUT", async () => {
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
    fireEvent.change(gwSelect(c, "Browsers"), { target: { value: "local" } }); // a pending app edit…
    act(() => c.querySelector<HTMLButtonElement>('[data-routing-sub="capture"]')!.click());
    await settle();
    act(() => c.querySelector<HTMLInputElement>(".cap-gcheck")!.click());
    await act(async () => c.querySelector<HTMLButtonElement>("#capture-add")!.click());
    await settle();
    const body = puts(fetchMock);
    expect(body).toHaveLength(1); // …rides along with the new rule in ONE request
    expect(body[0].exitNodes.rules.map((r: { pattern: string }) => r.pattern)).toEqual(["a\\.com", "(?:^|\\.)example\\.com$"]);
    expect(body[0].exitNodes.appGroups[0]).toEqual({ name: "Browsers", gateway: "local", apps: ["firefox.desktop"] });
    expect(dot(c)).toBeNull();
  });
});

describe("Traffic rules → app groups on macOS (plan macos-app-groups)", () => {
  const MAC_GROUPS = [{ name: "Browsers", gateway: "gw1", apps: ["firefox.desktop"] }];
  const pathInput = () => dialog()!.querySelector<HTMLInputElement>("#add-app-path")!;
  const pathAdd = () => dialog()!.querySelector<HTMLButtonElement>("#add-app-path-add")!;

  it("appLocal false: 'this device' is listed but disabled with the host's reason, the reason shows under the head", async () => {
    const { c } = await openTraffic(MACOS, routing(MAC_GROUPS));
    const sel = gwSelect(c, "Browsers");
    expect(options(sel)).toEqual([
      ["local", "this device (own internet) — not available here", true],
      ["gw1", "frankfurt", false],
      ["gw2", "amsterdam", false],
    ]);
    expect(sel.querySelector<HTMLOptionElement>('option[value="local"]')!.title).toBe(MAC_LOCAL_WHY);
    expect(c.querySelector("#app-groups-local-unavailable")!.textContent).toContain(MAC_LOCAL_WHY);
    expect(c.querySelector("#app-groups-nodes-unavailable")).toBeNull(); // nodes per group work on macOS
  });

  it("appLocal false: a stored 'this device' group still renders its pick (disabled option), a new group starts on a node", async () => {
    const { c } = await openTraffic(MACOS, routing([{ name: "Old", gateway: "local", apps: [] }]));
    expect(gwSelect(c, "Old").value).toBe("local");
    act(() => (c.querySelector("#new-app-group") as HTMLButtonElement).click());
    const gw = dialog()!.querySelector<HTMLSelectElement>("#nag-gateway")!;
    expect(gw.value).toBe("gw1"); // the first node — never the disabled "this device"
    expect(gw.querySelector<HTMLOptionElement>('option[value="local"]')!.disabled).toBe(true);
  });

  it("appLocal false with no node online: a new group starts on the (disabled) 'follow the target', not on 'this device'", async () => {
    const noNodes = routing([], { exitNodes: { default: "", groups: [], rules: [], appGroups: [] } }); // no rule names a node either
    const { c } = await openTraffic(MACOS, noNodes, { state: { gateways: [] } });
    act(() => (c.querySelector("#new-app-group") as HTMLButtonElement).click());
    const gw = dialog()!.querySelector<HTMLSelectElement>("#nag-gateway")!;
    expect(gw.value).toBe("");
    expect(options(gw)).toEqual([
      ["", "follow the Connection page target", true],
      ["local", "this device (own internet) — not available here", true],
    ]);
  });

  it("appLocal absent (an older backend): 'this device' behaves as before — enabled, plain label, no reason line", async () => {
    const older = { name: "macOS", apps: true, localExit: true, appExitNodes: true };
    const { c } = await openTraffic(older, routing(MAC_GROUPS));
    expect(options(gwSelect(c, "Browsers"))[0]).toEqual(["local", "this device (own internet)", false]);
    expect(gwSelect(c, "Browsers").querySelector<HTMLOptionElement>('option[value="local"]')!.title).toBe("this device's own internet — direct, outside the tunnel");
    expect(c.querySelector("#app-groups-local-unavailable")).toBeNull();
    act(() => (c.querySelector("#new-app-group") as HTMLButtonElement).click());
    expect(options(dialog()!.querySelector<HTMLSelectElement>("#nag-gateway")!)[0]).toEqual(["local", "this device (own internet)", false]);
  });

  // plan macos-app-groups Enablement (task 01 flipped MacPlatform.AppLocalUnsupported to null): a current macOS host reports appLocal TRUE.
  it("appLocal true (a current macOS backend): 'this device' is selectable in row and modal, no unavailable line anywhere; the hint adds next-connect", async () => {
    const macOn = { name: "macOS", apps: true, localExit: true, appExitNodes: true, appLocal: true, appPaths: true };
    const { c } = await openTraffic(macOn, routing(MAC_GROUPS));
    const sel = gwSelect(c, "Browsers");
    expect(options(sel)).toEqual([
      ["local", "this device (own internet)", false], // enabled, plain label
      ["gw1", "frankfurt", false],
      ["gw2", "amsterdam", false],
    ]);
    expect(sel.querySelector<HTMLOptionElement>('option[value="local"]')!.title).toBe("this device's own internet — direct, outside the tunnel");
    expect(c.querySelector("#app-groups-local-unavailable")).toBeNull(); // no reason line under the head
    fireEvent.change(sel, { target: { value: "local" } }); // picking "this device" sticks…
    expect(gwSelect(c, "Browsers").value).toBe("local");
    act(() => (c.querySelector("#new-app-group") as HTMLButtonElement).click());
    const gw = dialog()!.querySelector<HTMLSelectElement>("#nag-gateway")!;
    expect(gw.value).toBe("gw1"); // a new group still starts on the first node (defaultAppGateway), but local is pickable…
    expect(options(gw)[0]).toEqual(["local", "this device (own internet)", false]);
    fireEvent.change(gw, { target: { value: "local" } });
    expect(dialog()!.querySelector<HTMLSelectElement>("#nag-gateway")!.value).toBe("local"); // …and not refused
    act(() => (dialog()!.querySelector("#nag-cancel") as HTMLButtonElement).click());
    const panel = c.querySelector("#routing-panel-rules")!.textContent!.replace(/\s+/g, " ");
    expect(panel).not.toContain("not available here"); // nothing on the sub-tab says "this device" is off
    // app mode now always applies on macOS: entering/leaving it waits for the next connect while group edits stay live
    expect(panel).toContain("open connections stay where they are; turning app rules on or off (any app in any group vs none) applies at the next connect.");
  });

  it("appPaths: 'add by path' (labelled, absolute paths only) adds to the chosen group's draft like a pick; the member row shows the path", async () => {
    const { c, fetchMock } = await openTraffic(MACOS, routing(MAC_GROUPS), { persist: true });
    act(() => (c.querySelector("#add-app") as HTMLButtonElement).click());
    expect(pathInput().labels?.length).toBe(1);
    expect(pathInput().placeholder).toBe("/usr/local/bin/tool");
    expect(pathAdd().disabled).toBe(true); // empty
    fireEvent.change(pathInput(), { target: { value: "usr/local/bin/tool" } });
    expect(pathAdd().disabled).toBe(true); // relative — refused
    fireEvent.change(pathInput(), { target: { value: " /usr/local/bin/tool " } });
    expect(pathAdd().disabled).toBe(false);
    act(() => pathAdd().click());
    expect(dialog()!.querySelector("#add-app-added")!.textContent).toBe("/usr/local/bin/tool added to “Browsers” — press Save to keep it");
    expect(pathInput().value).toBe(""); // cleared for the next one
    fireEvent.change(pathInput(), { target: { value: "/usr/bin/curl" } });
    fireEvent.keyDown(pathInput(), { key: "Enter" }); // Enter adds too
    expect(dialog()!.querySelector("#add-app-added")!.textContent).toBe("/usr/bin/curl added to “Browsers” — press Save to keep it");
    act(() => (dialog()!.querySelector("#add-app-close") as HTMLButtonElement).click());
    expect(members(c)).toEqual(["firefox.desktop", "/usr/local/bin/tool", "/usr/bin/curl"]); // the group unfolded to show them
    expect(c.querySelector('#app-groups tr[data-app="/usr/local/bin/tool"] td')!.textContent).toBe("/usr/local/bin/tool"); // no inventory label — the path alone
    expect(document.getElementById("app-remove-/usr/local/bin/tool")!.getAttribute("aria-label")).toBe("remove /usr/local/bin/tool");
    expect(puts(fetchMock)).toEqual([]); // a draft until save
    await save(c);
    expect(puts(fetchMock)[0].exitNodes.appGroups).toEqual([{ name: "Browsers", gateway: "gw1", apps: ["firefox.desktop", "/usr/local/bin/tool", "/usr/bin/curl"] }]);
  });

  it("appPaths: a path already in ANY group is refused with that group's name", async () => {
    const { c } = await openTraffic(MACOS, routing([{ name: "Tools", gateway: "gw2", apps: ["/usr/bin/curl"] }, ...MAC_GROUPS]));
    act(() => (c.querySelector("#add-app") as HTMLButtonElement).click());
    const groupSel = dialog()!.querySelector<HTMLSelectElement>("#add-app-group")!;
    fireEvent.change(groupSel, { target: { value: [...groupSel.options].find((o) => o.textContent === "Browsers")!.value } });
    fireEvent.change(pathInput(), { target: { value: "/usr/bin/curl" } });
    act(() => pathAdd().click());
    expect(dialog()!.querySelector("#add-app-added")!.textContent).toBe("/usr/bin/curl is already in “Tools”");
    expect(pathInput().value).toBe("/usr/bin/curl"); // kept, so it can be corrected
    act(() => (dialog()!.querySelector("#add-app-close") as HTMLButtonElement).click());
    expect(row(c, "Browsers").textContent).toContain("1 app");
    expect(row(c, "Tools").textContent).toContain("1 app");
  });

  it("without appPaths (linux) there is no 'add by path' row", async () => {
    const { c } = await openTraffic(LINUX, routing());
    act(() => (c.querySelector("#add-app") as HTMLButtonElement).click());
    expect(dialog()!.querySelector("#add-app-path")).toBeNull();
    expect(dialog()!.querySelector("#add-app-path-add")).toBeNull();
  });

  it("the macOS host hint (new connections, WebKit / background downloads, CLI tools by path); next-connect AND live badges", async () => {
    const { c } = await openTraffic(MACOS, routing(MAC_GROUPS));
    expect(c.querySelector("#traffic-hint-macos")!.textContent!.replace(/\s+/g, " ").trim()).toBe(
      "App rules apply to new connections; Safari/WebKit and system background downloads may not be attributed to their app; CLI tools can be added by path.",
    );
    expect(c.querySelector("#routing-panel-rules")!.textContent).not.toContain("idnet-client-linux run");
    expect([...c.querySelectorAll("#app-groups-editor .apply-badge")].map((b) => b.getAttribute("data-apply"))).toEqual(["next-connect", "live"]);
  });
});
