// The Routing page's Apps sub-tab (plan full-tunnel-app-domain-rules task 04 — the successor of the Connection page's per-app card,
// plan android-web-ui-parity task 09 / linux-per-app-split-tunnel task 07). Pinned here:
// - the gate: without /api/state.platform.apps === true the panel shows the host's reason (appsReason, else a generic line) and the
//   SPA never even FETCHES /api/apps (the route answers 404 there), whatever the platform name says;
// - with it, /api/apps is fetched once, only when the sub-tab is first shown, and the panel lists ONLY the selected apps (label + id
//   + remove; the id alone when the inventory no longer has it / could not be loaded) — the full inventory renders only inside the
//   "+ add app" modal, whose search narrows on label and id (case-insensitive) and leaves the selected apps out;
// - add/remove save at once via PUT /api/routing { allowedApps }, optimistic, reverted + toasted on failure; the modal stays open;
// - badges + hints per OS, the mesh-only disable, and Android's empty-list warning when the target is "this device".
// The panel is mounted on its own — the same store + client context the App provides, with the real fetch-backed api and a toast sink.
import { act, cleanup, fireEvent, render, waitFor } from "@testing-library/react";
import { createElement } from "react";
import { afterEach, describe, expect, it } from "vitest";
import { createApi } from "../api";
import { ClientContext, type ClientCtx } from "../client";
import AppsPanel from "../pages/routing/AppsPanel";
import { StoreContext, createStore, initStore, reducer, type ClientStore, type Store } from "../store";
import type { StateFrame } from "../types";
import { settle, stubServer } from "./fakeServer";

type FetchMock = ReturnType<typeof stubServer>;

afterEach(() => {
  cleanup(); // house pattern (no auto-cleanup configured): every test mounts its own panel into document.body
  document.body.innerHTML = ""; // …and the toast sink goes with it
});

const androidState = { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: { name: "Android", apps: true, localExit: false } }; // PackageManager reports "Android"
const androidNoFlag = { ...androidState, platform: { name: "Android" } }; // the capability flag decides, not the OS name
const linuxState = { ...androidState, platform: { name: "Linux", apps: true, localExit: true } }; // cgroup v2 host: GET /api/apps answers
const linuxNoApps = { ...androidState, platform: { name: "Linux", apps: false, appsReason: "cgroup v2 is not mounted" } }; // e.g. cgroup v1
const windowsState = { ...androidState, platform: { name: "Windows", localExit: true } }; // a desktop without the capability (flag absent)
const idleNoPlatform = { state: "idle", status: "idle", peers: [] }; // an old backend frame without any platform key
const apps = [
  { label: "Camera", package: "com.android.camera" },
  { label: "Chrome", package: "com.android.chrome" },
  { label: "Messages", package: "com.google.android.apps.messaging" },
];

interface Booted {
  container: HTMLElement;
  fetchMock: FetchMock;
  store: ClientStore;
  doc: Document;
}

// Boots Full tunnel on the Routing → Apps sub-tab unless the overrides say otherwise ("view" = the store's page/routingSub/…).
async function boot(overrides: Record<string, unknown>, view: Partial<Store> = {}): Promise<Booted> {
  const answers: Record<string, unknown> = { "/api/state": androidState, "/api/routing": { routeMode: "full" }, ...overrides };
  const fetchMock = stubServer(answers);
  const routing = answers["/api/routing"] as { routeMode?: "full" | "mesh"; allowedApps?: string[]; exitNodes?: { default?: string } };
  const store = createStore(reducer, {
    ...initStore(),
    page: "routing",
    routingSub: "apps",
    st: answers["/api/state"] as StateFrame,
    routeMode: routing.routeMode ?? "full",
    allowedApps: routing.allowedApps ?? [],
    exitDefault: routing.exitNodes?.default ?? "",
    ...view,
  });
  const sink = document.body.appendChild(document.createElement("div")); // the toast sink — tests read document.body's text
  const toast = (msg: string) => void sink.appendChild(document.createElement("p")).append(msg);
  const ctx = { d: store.dispatch, getState: store.getState, api: createApi(() => "t", () => {}), toast } as unknown as ClientCtx;
  const r = render(createElement(StoreContext.Provider, { value: store }, createElement(ClientContext.Provider, { value: ctx }, createElement(AppsPanel))));
  await settle();
  return { container: r.container, fetchMock, store, doc: r.container.ownerDocument };
}

const appsFetches = (fetchMock: FetchMock) => fetchMock.mock.calls.filter((c) => String(c[0]).split("?")[0] === "/api/apps");
const routingPuts = (fetchMock: FetchMock) =>
  fetchMock.mock.calls.filter((c) => String(c[0]) === "/api/routing" && (c[1] as RequestInit)?.method === "PUT").map((c) => JSON.parse(String((c[1] as RequestInit).body)));
const listIds = (c: HTMLElement) => [...c.querySelectorAll("#apps-list [data-app]")].map((li) => li.getAttribute("data-app"));
const dialog = () => document.querySelector('[role="dialog"]');

// The next PUT /api/routing answers 400; everything else 200.
function refuseNextPut(fetchMock: FetchMock) {
  let refused = false;
  fetchMock.mockImplementation(async (path: string, init?: RequestInit) => {
    if (String(path) === "/api/routing" && init?.method === "PUT" && !refused) {
      refused = true;
      return { status: 400, ok: false, statusText: "Bad Request", json: async () => ({ error: "nope" }) };
    }
    return { status: 200, ok: true, statusText: "OK", json: async () => ({}) };
  });
}

describe("Routing → Apps: gating on platform.apps", () => {
  it.each([
    ["linux with apps: false (its own reason)", linuxNoApps, "cgroup v2 is not mounted"],
    ["windows without the flag", windowsState, "app selection is not available on this device"],
    ["android without the flag", androidNoFlag, "app selection is not available on this device"],
    ["no platform info at all (old backend)", idleNoPlatform, "app selection is not available on this device"],
  ])("%s: shows the reason, no list, no add button, and never fetches /api/apps", async (_label, state, reason) => {
    const { container, fetchMock } = await boot({ "/api/state": state, "/api/routing": { routeMode: "full", allowedApps: ["com.android.chrome"] } });
    expect(container.querySelector("#apps-unavailable")!.textContent).toBe(reason);
    expect(container.querySelector("#apps-list")).toBeNull();
    expect(container.querySelector("#add-app")).toBeNull();
    expect(appsFetches(fetchMock)).toHaveLength(0);
  });

  it("fetches /api/apps only once the sub-tab is shown, and only once", async () => {
    const { store, fetchMock } = await boot({ "/api/apps": { apps } }, { routingSub: "rules" });
    expect(appsFetches(fetchMock)).toHaveLength(0); // mounted but hidden: nothing fetched yet
    act(() => store.dispatch({ type: "page", page: "routing", routingSub: "apps" }));
    await settle();
    expect(appsFetches(fetchMock)).toHaveLength(1);
    act(() => store.dispatch({ type: "page", page: "routing", routingSub: "dns" }));
    act(() => store.dispatch({ type: "page", page: "routing", routingSub: "apps" }));
    await settle();
    expect(appsFetches(fetchMock)).toHaveLength(1); // the answer is kept — no refetch per visit
  });

  it("another page in front: nothing fetched even with the apps sub-tab remembered", async () => {
    const { fetchMock } = await boot({ "/api/apps": { apps } }, { page: "connection", routingSub: "apps" });
    expect(appsFetches(fetchMock)).toHaveLength(0);
  });
});

describe("Routing → Apps: the selected list", () => {
  it("lists ONLY the selected apps (label + id + remove) — the inventory renders only inside the modal", async () => {
    const { container, doc } = await boot({ "/api/apps": { apps }, "/api/routing": { routeMode: "full", allowedApps: ["com.android.chrome"] } });
    expect(listIds(container)).toEqual(["com.android.chrome"]);
    const row = container.querySelector('#apps-list [data-app="com.android.chrome"]')!;
    expect(row.textContent).toContain("Chrome");
    expect(row.textContent).toContain("com.android.chrome");
    const rm = doc.getElementById("app-remove-com.android.chrome")!;
    expect(rm.getAttribute("aria-label")).toBe("remove Chrome");
    expect(doc.body.textContent).not.toContain("Camera"); // the rest of the inventory is nowhere on the page…
    expect(doc.body.textContent).not.toContain("com.android.camera");
    expect(container.querySelector('input[type="checkbox"]')).toBeNull(); // …and there is no checkbox list any more

    fireEvent.click(doc.getElementById("add-app")!);
    const dlg = dialog()!;
    expect(dlg).not.toBeNull();
    expect(dlg.textContent).toContain("Camera"); // …only the modal shows it, minus the selected app
    expect(dlg.textContent).toContain("Messages");
    expect(dlg.querySelector('[id="add-app-pick-com.android.chrome"]')).toBeNull();
  });

  it("an id the inventory no longer has shows the id alone; an empty list says so", async () => {
    const { container, doc, store } = await boot({ "/api/apps": { apps }, "/api/routing": { routeMode: "full", allowedApps: ["org.gone.app"] } });
    const row = container.querySelector('#apps-list [data-app="org.gone.app"]')!;
    expect(row.textContent).toBe("org.gone.app");
    expect(doc.getElementById("app-remove-org.gone.app")!.getAttribute("aria-label")).toBe("remove org.gone.app");
    act(() => store.dispatch({ type: "routing-patch", patch: { allowedApps: [] } }));
    expect(listIds(container)).toEqual([]);
    expect(container.querySelector("#apps-list")!.textContent).toBe("no apps selected");
  });

  it("a failed /api/apps leaves the selected ids without labels, and the modal says the list could not be loaded", async () => {
    const { container, fetchMock, doc, store } = await boot({ "/api/routing": { routeMode: "full", allowedApps: ["com.android.chrome"] } }, { routingSub: "rules" });
    fetchMock.mockImplementation(async (path: string) =>
      String(path) === "/api/apps"
        ? { status: 500, ok: false, statusText: "Internal Server Error", json: async () => ({ error: "enumeration failed" }) }
        : { status: 200, ok: true, statusText: "OK", json: async () => ({}) },
    );
    act(() => store.dispatch({ type: "page", page: "routing", routingSub: "apps" })); // first shown → the (failing) fetch
    await settle();
    expect(appsFetches(fetchMock)).toHaveLength(1);
    expect(container.querySelector('#apps-list [data-app="com.android.chrome"]')!.textContent).toBe("com.android.chrome");
    fireEvent.click(doc.getElementById("add-app")!);
    expect(doc.getElementById("add-app-empty")!.textContent).toBe("the app list could not be loaded");
  });
});

describe("Routing → Apps: add-app modal", () => {
  it("search narrows by label and id, case-insensitively, over the unselected apps", async () => {
    const { doc } = await boot({ "/api/apps": { apps }, "/api/routing": { routeMode: "full", allowedApps: ["com.android.chrome"] } });
    fireEvent.click(doc.getElementById("add-app")!);
    const search = doc.getElementById("add-app-search") as HTMLInputElement;
    expect(search.labels?.length).toBe(1); // labelled
    expect(doc.activeElement).toBe(search); // focused on open
    const picks = () => [...dialog()!.querySelectorAll("[id^='add-app-pick-']")].map((b) => b.id.slice("add-app-pick-".length));
    expect(picks()).toEqual(["com.android.camera", "com.google.android.apps.messaging"]);
    fireEvent.change(search, { target: { value: "CAM" } }); // label, other case
    expect(picks()).toEqual(["com.android.camera"]);
    fireEvent.change(search, { target: { value: "google.ANDROID" } }); // id substring, other case
    expect(picks()).toEqual(["com.google.android.apps.messaging"]);
    fireEvent.change(search, { target: { value: "chrome" } }); // the selected app never shows up, even when it matches
    expect(picks()).toEqual([]);
    expect(doc.getElementById("add-app-empty")!.textContent).toBe("no app matches the search");
  });

  it("clicking an entry adds + saves at once (optimistic) and keeps the modal open; close ends it", async () => {
    const { container, fetchMock, doc } = await boot({ "/api/apps": { apps }, "/api/routing": { routeMode: "full", allowedApps: [] } });
    fireEvent.click(doc.getElementById("add-app")!);
    fireEvent.click(doc.getElementById("add-app-pick-com.android.camera")!);
    expect(listIds(container)).toEqual(["com.android.camera"]); // optimistic — before the PUT lands
    expect(dialog()).not.toBeNull(); // still open…
    expect(doc.getElementById("add-app-pick-com.android.camera")).toBeNull(); // …without the picked app
    fireEvent.click(doc.getElementById("add-app-pick-com.google.android.apps.messaging")!); // a second pick in a row keeps the first
    expect(listIds(container)).toEqual(["com.android.camera", "com.google.android.apps.messaging"]);
    await waitFor(() => expect(routingPuts(fetchMock)).toEqual([{ allowedApps: ["com.android.camera"] }, { allowedApps: ["com.android.camera", "com.google.android.apps.messaging"] }]));
    await waitFor(() => expect(doc.body.textContent).toContain("2 apps will use the tunnel — applies at the next connect"));
    fireEvent.click(doc.getElementById("add-app-close")!);
    expect(dialog()).toBeNull();
  });

  it("remove saves at once without the removed app", async () => {
    const { container, fetchMock, doc } = await boot({ "/api/apps": { apps }, "/api/routing": { routeMode: "full", allowedApps: ["com.android.chrome", "com.android.camera"] } });
    fireEvent.click(doc.getElementById("app-remove-com.android.chrome")!);
    expect(listIds(container)).toEqual(["com.android.camera"]);
    await waitFor(() => expect(routingPuts(fetchMock)).toEqual([{ allowedApps: ["com.android.camera"] }]));
  });

  it("a failed add reverts the list and toasts the server's reason", async () => {
    const { container, fetchMock, doc } = await boot({ "/api/apps": { apps }, "/api/routing": { routeMode: "full", allowedApps: ["com.android.chrome"] } });
    refuseNextPut(fetchMock);
    fireEvent.click(doc.getElementById("add-app")!);
    fireEvent.click(doc.getElementById("add-app-pick-com.android.camera")!);
    expect(listIds(container)).toEqual(["com.android.chrome", "com.android.camera"]); // optimistic first…
    await waitFor(() => expect(listIds(container)).toEqual(["com.android.chrome"])); // …reverted on failure
    expect(doc.body.textContent).toContain("nope");
  });

  it("a failed remove puts the app back", async () => {
    const { container, fetchMock, doc } = await boot({ "/api/apps": { apps }, "/api/routing": { routeMode: "full", allowedApps: ["com.android.chrome"] } });
    refuseNextPut(fetchMock);
    fireEvent.click(doc.getElementById("app-remove-com.android.chrome")!);
    expect(listIds(container)).toEqual([]);
    await waitFor(() => expect(listIds(container)).toEqual(["com.android.chrome"]));
    expect(doc.body.textContent).toContain("nope");
  });
});

describe("Routing → Apps: per-OS wording, mesh, Android warning", () => {
  it("linux: menu apps + `run <id>`, apps beat domain rules, next-connect AND live badges; edits while on toast the live apply", async () => {
    const desktopApps = [
      { label: "Firefox", package: "firefox.desktop" },
      { label: "Terminal", package: "org.gnome.Terminal.desktop" },
    ];
    const { container, doc } = await boot({ "/api/state": linuxState, "/api/apps": { apps: desktopApps }, "/api/routing": { routeMode: "full", allowedApps: ["firefox.desktop"] } });
    const text = container.textContent!;
    expect(text).toContain("beat the domain rules");
    expect(text).toContain("idnet-client-linux run <id>");
    expect(text).toContain("Turning the list on or off applies at the next connect; changing it while on applies live");
    expect(text).not.toContain("launcher icon"); // the Android wording stays Android's
    expect(container.querySelector('[data-apply="next-connect"]')).not.toBeNull();
    expect(container.querySelector('[data-apply="live"]')).not.toBeNull();
    fireEvent.click(doc.getElementById("add-app")!);
    fireEvent.click(doc.getElementById("add-app-pick-org.gnome.Terminal.desktop")!); // 1 → 2 apps: the list stays on
    await waitFor(() => expect(doc.body.textContent).toContain("2 apps will use the tunnel — their new connections switch within a few seconds"));
    expect(container.querySelector("#apps-empty-warning")).toBeNull(); // Linux has per-destination routing — never the Android warning
  });

  it("android: launcher wording, apps beat domain rules, the single next-connect badge", async () => {
    const { container } = await boot({ "/api/apps": { apps }, "/api/routing": { routeMode: "full", allowedApps: [] } });
    expect(container.textContent).toContain("Only apps with a launcher icon are listed.");
    expect(container.textContent).toContain("beat the domain rules");
    expect(container.textContent).toContain("Applies at the next connect.");
    expect(container.textContent).not.toContain("idnet-client-linux");
    expect(container.querySelector('[data-apply="next-connect"]')).not.toBeNull();
    expect(container.querySelector('[data-apply="live"]')).toBeNull();
  });

  it("android: an empty list warns only while the target is \"this device\"; emptying it there toasts the mesh-only connect", async () => {
    const auto = await boot({ "/api/apps": { apps }, "/api/routing": { routeMode: "full", allowedApps: [] } }); // target auto
    expect(auto.container.querySelector("#apps-empty-warning")).toBeNull();
    cleanup();
    document.body.innerHTML = "";

    const { container, doc } = await boot({ "/api/apps": { apps }, "/api/routing": { routeMode: "full", allowedApps: ["com.android.chrome"], exitNodes: { default: "local" } } });
    expect(container.querySelector("#apps-empty-warning")).toBeNull(); // a non-empty list: no warning
    fireEvent.click(doc.getElementById("app-remove-com.android.chrome")!);
    expect(container.querySelector("#apps-empty-warning")!.textContent).toBe("no apps selected — only the mesh is reachable, internet goes direct");
    await waitFor(() => expect(doc.body.textContent).toContain("no apps selected — the next connect reaches only the mesh, internet goes direct"));
  });

  it("mesh only: add and remove are disabled with the mesh-only hint; the list still shows", async () => {
    const { container, doc } = await boot({ "/api/apps": { apps }, "/api/routing": { routeMode: "mesh", allowedApps: ["com.android.chrome"] } });
    expect((doc.getElementById("add-app") as HTMLButtonElement).disabled).toBe(true);
    expect((doc.getElementById("app-remove-com.android.chrome") as HTMLButtonElement).disabled).toBe(true);
    expect(container.querySelector("#apps-inert")!.textContent).toBe("mesh only — internet, DNS and exit routing are untouched");
    expect(listIds(container)).toEqual(["com.android.chrome"]);
  });

  it("full tunnel: no inert hint, controls enabled", async () => {
    const { container, doc } = await boot({ "/api/apps": { apps }, "/api/routing": { routeMode: "full", allowedApps: ["com.android.chrome"] } });
    expect(container.querySelector("#apps-inert")).toBeNull();
    expect((doc.getElementById("add-app") as HTMLButtonElement).disabled).toBe(false);
    expect((doc.getElementById("app-remove-com.android.chrome") as HTMLButtonElement).disabled).toBe(false);
  });
});
