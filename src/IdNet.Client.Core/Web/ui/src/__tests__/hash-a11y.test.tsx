// The tab in location.hash (parse, initial load, nav writes, Back/Forward — Routing's sub-tabs included), the capture
// poll's visibility keying, plus the accessibility sweep: every form control on every page and in every modal has a label or aria-label, every <table> sits in a TableWrap, and the active nav button carries aria-current="page".
import { act, cleanup, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { initStore, pageFromHash, routingSubFromHash } from "../store";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  history.replaceState(null, "", "/");
});

const visiblePage = (root: HTMLElement) => [...root.querySelectorAll(".page")].filter((p) => !p.classList.contains("hidden")).map((p) => p.id);
const nav = (root: HTMLElement, page: string) => root.querySelector(`[data-page="${page}"]`) as HTMLButtonElement;

describe("hash routing", () => {
  it("parses #/<page> and the optional Routing sub-tab, rejecting anything else", () => {
    expect(pageFromHash("#/routing")).toBe("routing");
    expect(pageFromHash("#/routing/rules")).toBe("routing"); // the sub form parses to its page…
    expect(pageFromHash("#/routing/capture")).toBe("routing");
    expect(pageFromHash("#/logs")).toBe("logs");
    expect(pageFromHash("#/dns")).toBe("dns"); // plan web-ui-dns-updates-pages: the two tabs split out of Connection parse like any page…
    expect(pageFromHash("#/updates")).toBe("updates");
    expect(pageFromHash("")).toBeNull();
    expect(pageFromHash("#routing")).toBeNull();
    expect(pageFromHash("#/nope")).toBeNull();
    expect(pageFromHash("#/routing/bogus")).toBeNull(); // an unknown sub falls back like an unknown page does…
    expect(routingSubFromHash("#/routing/bogus")).toBe("rules"); // …and the view lands on the defaults
    expect(pageFromHash("#/connection/rules")).toBeNull(); // subs belong to routing only
    expect(pageFromHash("#/dns/rules")).toBeNull(); // — and never for dns/updates either (plan web-ui-dns-updates-pages)
    expect(pageFromHash("#/updates/logs")).toBeNull();
  });

  it("parses Routing's sub-tab; a bare or other hash means rules (Traffic rules)", () => {
    expect(routingSubFromHash("#/routing/capture")).toBe("capture");
    expect(routingSubFromHash("#/routing/dns")).toBe("dns");
    expect(routingSubFromHash("#/routing/apps")).toBe("rules"); // plan traffic-rules-app-groups: the retired Apps sub-tab lands on Traffic rules…
    expect(pageFromHash("#/routing/apps")).toBe("routing"); // …so an old bookmark still parses
    expect(pageFromHash("#/routing/constructor")).toBeNull(); // the alias lookup never walks the prototype
    expect(routingSubFromHash("#/routing/rules")).toBe("rules");
    expect(routingSubFromHash("#/routing")).toBe("rules"); // bare → default, no rewrite needed
    expect(routingSubFromHash("#/connection")).toBe("rules");
  });

  it("initStore reads the hash (page and sub-tab), falling back to connection", () => {
    history.replaceState(null, "", "/#/firewall");
    expect(initStore().page).toBe("firewall");
    history.replaceState(null, "", "/#/bogus");
    expect(initStore().page).toBe("connection");
    history.replaceState(null, "", "/#/routing/capture"); // a reload of the sub-tab URL reopens it (AC: Back/Forward + reload)
    const s = initStore();
    expect(s.page).toBe("routing");
    expect(s.routingSub).toBe("capture");
    history.replaceState(null, "", "/#/routing/apps"); // an old Apps bookmark reopens Traffic rules
    expect(initStore()).toMatchObject({ page: "routing", routingSub: "rules" });
  });

  it("a reload of #/routing opens Routing; nav writes the hash and marks aria-current", async () => {
    stubServer();
    history.replaceState(null, "", "/#/routing");
    const { view } = await renderAuthed();
    const root = view.container;
    expect(visiblePage(root)).toEqual(["page-routing"]);
    expect(nav(root, "routing").getAttribute("aria-current")).toBe("page");
    expect(nav(root, "connection").hasAttribute("aria-current")).toBe(false);

    act(() => nav(root, "statistics").click());
    expect(location.hash).toBe("#/statistics");
    expect(nav(root, "statistics").getAttribute("aria-current")).toBe("page");
  });

  it("renders eight tabs; clicking DNS/Updates switches the page and mirrors #/<page> (plan web-ui-dns-updates-pages)", async () => {
    stubServer();
    const { view } = await renderAuthed();
    const root = view.container;
    expect([...root.querySelectorAll(".tab-bar button")].map((b) => b.getAttribute("data-page"))).toEqual([
      "connection",
      "dns",
      "routing",
      "firewall",
      "statistics",
      "updates",
      "diagnostics", // plan diagnostics-doctor-page task 08: the doctor tab next to DNS/Updates
      "logs",
    ]);

    act(() => nav(root, "dns").click());
    expect(location.hash).toBe("#/dns"); // the hash mirrors the new tab…
    expect(visiblePage(root)).toEqual(["page-dns"]); // …and exactly that page is visible — every other one stays mounted-but-hidden
    expect(nav(root, "dns").getAttribute("aria-current")).toBe("page");

    act(() => nav(root, "updates").click());
    expect(location.hash).toBe("#/updates");
    expect(visiblePage(root)).toEqual(["page-updates"]);
  });

  it("Back/Forward (hashchange) switches the tab; an unknown hash falls back to connection", async () => {
    stubServer();
    const { view } = await renderAuthed();
    const root = view.container;
    expect(location.hash).toBe("#/connection"); // the first write replaces the bare URL

    act(() => {
      history.replaceState(null, "", "/#/logs");
      window.dispatchEvent(new HashChangeEvent("hashchange"));
    });
    expect(visiblePage(root)).toEqual(["page-logs"]);

    act(() => {
      history.replaceState(null, "", "/#/nope");
      window.dispatchEvent(new HashChangeEvent("hashchange"));
    });
    expect(visiblePage(root)).toEqual(["page-connection"]);
    expect(location.hash).toBe("#/connection");
  });

  it("entry strips ?token= but keeps the #/tab", async () => {
    stubServer();
    localStorage.clear();
    history.replaceState(null, "", "/?token=abc#/logs");
    const { view } = await renderAuthed();
    expect(location.search).toBe("");
    expect(location.hash).toBe("#/logs");
    expect(visiblePage(view.container)).toEqual(["page-logs"]);
  });

  it("re-entry (gate → token) keeps the current tab", async () => {
    stubServer();
    const { view } = await renderAuthed();
    const root = view.container;
    act(() => nav(root, "firewall").click());
    act(() => (root.querySelector("#logout") as HTMLButtonElement).click());
    expect(root.querySelector("#gate")).not.toBeNull();
    fireEvent.change(root.querySelector("#token-input")!, { target: { value: "t2" } });
    fireEvent.submit(root.querySelector("#gate-form")!);
    await waitFor(() => expect(root.querySelector("#app")).not.toBeNull());
    expect(visiblePage(root)).toEqual(["page-firewall"]);
  });

  it("Routing sub-tabs: switching toggles .hidden on the panels, drafts survive, Back/Forward walks subs", async () => {
    stubServer();
    history.replaceState(null, "", "/#/routing"); // bare → rules is the default sub-tab…
    const { view } = await renderAuthed();
    const root = view.container;
    expect(location.hash).toBe("#/routing"); // …and stays in that canonical form (no rewrite to "#/routing/rules")
    const panel = (sub: string) => root.querySelector(`[data-routing-panel="${sub}"]`) as HTMLElement;
    const tab = (sub: string) => root.querySelector<HTMLButtonElement>(`[data-routing-sub="${sub}"]`)!;
    // plan traffic-rules-app-groups: Rules + Apps merged into ONE Traffic rules sub-tab (internal key "rules")
    expect([...root.querySelectorAll("[data-routing-sub]")].map((b) => b.textContent)).toEqual(["Traffic rules", "DNS observation", "Capture"]);
    expect([...root.querySelectorAll("[data-routing-panel]")].map((p) => p.getAttribute("data-routing-panel"))).toEqual(["rules", "dns", "capture"]); // no Apps panel remains
    expect(panel("rules").classList.contains("hidden")).toBe(false); // exactly one visible surface at a time…
    expect(panel("dns").classList.contains("hidden")).toBe(true); // …the others mounted-but-hidden, ids queryable
    expect(panel("capture").classList.contains("hidden")).toBe(true);
    expect(tab("rules").getAttribute("aria-selected")).toBe("true");

    act(() => tab("capture").click());
    expect(location.hash).toBe("#/routing/capture"); // the hash mirrors the sub-tab (Back can walk it)
    expect(panel("rules").classList.contains("hidden")).toBe(true);
    expect(panel("dns").classList.contains("hidden")).toBe(true);
    expect(panel("capture").classList.contains("hidden")).toBe(false);
    expect(tab("capture").getAttribute("aria-selected")).toBe("true"); // segmented control semantics on the active tab

    fireEvent.change(root.querySelector("#capture-filter")!, { target: { value: "example" } }); // a component-local draft…
    act(() => tab("rules").click());
    expect(location.hash).toBe("#/routing"); // leaving back to the default sub restores the bare form
    act(() => (root.querySelector('[data-page="connection"]') as HTMLButtonElement).click()); // …and survives even a page switch — nothing unmounts
    act(() => nav(root, "routing").click());
    expect((root.querySelector("#capture-filter") as HTMLInputElement).value).toBe("example");

    act(() => {
      history.replaceState(null, "", "/#/routing/dns"); // Back/Forward (or a hand-edited hash) switches the sub-tab…
      window.dispatchEvent(new HashChangeEvent("hashchange"));
    });
    expect(panel("dns").classList.contains("hidden")).toBe(false);
    expect(tab("dns").getAttribute("aria-selected")).toBe("true");

    act(() => {
      history.replaceState(null, "", "/#/routing/bogus"); // …an unknown sub falls back like an unknown page does today
      window.dispatchEvent(new HashChangeEvent("hashchange"));
    });
    expect(visiblePage(root)).toEqual(["page-connection"]);
  });

  it("an old #/routing/apps link opens Traffic rules, rewritten IN PLACE to the bare #/routing (and fetches /api/apps on a capable host)", async () => {
    const fetchMock = stubServer({
      "/api/state": { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: { name: "Linux", apps: true, localExit: true, appExitNodes: true } },
      "/api/routing": { localSubnets: [], routeMode: "full", exitNodes: { default: "", rules: [], appGroups: [{ name: "Browsers", gateway: "local", apps: ["firefox.desktop"] }] } },
      "/api/apps": { apps: [{ label: "Firefox", package: "firefox.desktop" }] },
    });
    history.replaceState(null, "", "/#/routing/apps");
    const entries = history.length;
    const { view } = await renderAuthed();
    expect(location.hash).toBe("#/routing"); // the canonical form of the Traffic rules view…
    expect(history.length).toBe(entries); // …replaced, not pushed: no dead Back step onto the same view
    const rules = view.container.querySelector('[data-routing-panel="rules"]')!;
    expect(rules.classList.contains("hidden")).toBe(false);
    act(() => (rules.querySelector('#app-groups tr[data-app-group="Browsers"] button[aria-expanded]') as HTMLButtonElement).click());
    await waitFor(() => expect(rules.querySelector('#app-groups tr[data-app="firefox.desktop"]')!.textContent).toContain("Firefox"));
    expect(fetchMock.mock.calls.filter((c) => String(c[0]) === "/api/apps")).toHaveLength(1);
  });

  it("a reload of #/routing/capture reopens Capture", async () => {
    stubServer();
    history.replaceState(null, "", "/#/routing/capture"); // initStore seeds page+routingSub from the hash…
    const { view } = await renderAuthed();
    expect(location.hash).toBe("#/routing/capture"); // …and the write-back effect agrees — no rewrite to rules
    expect(view.container.querySelector('[data-routing-panel="capture"]')!.classList.contains("hidden")).toBe(false);
  });

  it("polls /api/domains only while routing+capture is visible", async () => {
    const fetchMock = stubServer();
    // timer bookkeeping so "stops when hidden" is proven without waiting for a real ~2 s tick: the poll's interval must
    // be created on activation and cleared by the effect cleanup on leaving — call counts alone can't see that. The spy
    // goes on globalThis (where module code resolves setInterval/clearInterval) so creation and clearing share handles.
    const delays: Record<string, number> = {};
    const cleared: string[] = [];
    const realSet = setInterval; // captured before the spy — passthrough to the genuine timer for observation only
    const realClear = clearInterval;
    vi.spyOn(globalThis, "setInterval").mockImplementation(((fn: TimerHandler, ms?: number): number => {
      const h = realSet(fn, ms);
      delays[String(h)] = ms ?? 0;
      return h;
    }) as typeof globalThis.setInterval);
    vi.spyOn(globalThis, "clearInterval").mockImplementation(((h?: ReturnType<typeof setInterval>) => {
      if (h !== undefined) cleared.push(String(h));
      realClear(h);
    }) as typeof globalThis.clearInterval);

    history.replaceState(null, "", "/#/routing"); // the rules sub-tab: capture is mounted but hidden…
    const { view } = await renderAuthed();
    const root = view.container;
    const domainsCalls = () => fetchMock.mock.calls.filter(([path]) => path === "/api/domains").length;
    const active2s = () => Object.keys(delays).filter((h) => delays[h] === 2000 && !cleared.includes(h));

    expect(domainsCalls()).toBe(0); // …no fetch…
    expect(active2s()).toEqual([]); // …and no interval armed either (the perf win of the re-keying)

    act(() => root.querySelector<HTMLButtonElement>('[data-routing-sub="capture"]')!.click());
    await settle();
    expect(domainsCalls()).toBeGreaterThan(0); // Capture visible → immediate poll…
    const handles = active2s();
    expect(handles).toHaveLength(1); // …plus exactly one running ~2 s interval

    act(() => root.querySelector<HTMLButtonElement>('[data-routing-sub="rules"]')!.click());
    await settle();
    for (const h of handles) expect(cleared).toContain(h); // leaving clears exactly that interval — no background polling

    const before = domainsCalls();
    act(() => nav(root, "connection").click());
    await settle();
    expect(domainsCalls()).toBe(before); // other pages fetch nothing either
  });
});

describe("accessibility sweep", () => {
  const unlabelled = (root: ParentNode) =>
    [...root.querySelectorAll<HTMLInputElement>("input, select, textarea")]
      .filter((el) => !(el.labels && el.labels.length) && !el.getAttribute("aria-label"))
      .map((el) => el.id || el.className || el.outerHTML);

  it("labels every form control on every page and in every modal; wraps every table", async () => {
    stubServer({
      "/api/state": { state: "connected", status: "connected", peers: [{ nodeId: "aa11", name: "peer-a" }], gateways: [{ nodeId: "gw1", name: "gw" }], appVersion: "1.0", platform: { name: "Linux", apps: true, localExit: true, appExitNodes: true, appPaths: true } }, // apps: true → the app groups editor and its modals join the sweep; appPaths (plan macos-app-groups) → the add-app modal's "add by path" input too
      "/api/apps": { apps: [{ label: "Firefox", package: "firefox.desktop" }, { label: "VLC", package: "vlc.desktop" }] },
      "/api/routing": { localSubnets: [], routeMode: "full", exitNodes: { default: "", groups: [{ name: "G", gateway: "gw1" }], rules: [{ id: "r1", pattern: "a.com", gateway: "gw1", group: "G" }], appGroups: [{ name: "Browsers", gateway: "gw1", apps: ["firefox.desktop"] }] } },
      "/api/domains": { domains: [{ domain: "x.example.com", count: 3, firstSeenUtc: "2026-01-01T00:00:00Z", lastSeenUtc: "2026-01-01T00:00:01Z", suggestedPattern: "x", domainGroup: "example.com", groupSuggestedPattern: "e" }] },
      "/api/stats": { rxBps: 0, txBps: 0, drops: [{ atUtc: "2026-01-01T00:00:00Z", reason: "r", linkUptimeSec: 1, reconnectAttempt: 1 }] },
    });
    const { view } = await renderAuthed();
    const root = view.container;
    act(() => nav(root, "routing").click()); // Traffic rules is the default sub-tab — its first show fetches the inventory for the add-app modal
    await settle();
    // the capture poll now keys off the Capture sub-tab (not just Routing), so open it to feed #capture-table — every id
    // stays queryable regardless because all three panels remain mounted under .hidden
    act(() => root.querySelector<HTMLButtonElement>('[data-routing-sub="capture"]')!.click());
    await settle();
    // sanity: the dynamic rows exist, so their controls are part of the sweep — member rows are folded by default now, unfold G and the app
    // group first
    act(() => (root.querySelector('#exit-rules tr.er-group button[aria-expanded]') as HTMLButtonElement).click());
    act(() => (root.querySelector('#app-groups tr.er-group button[aria-expanded]') as HTMLButtonElement).click());
    expect(root.querySelectorAll("#exit-rules .er-pattern").length).toBe(1);
    expect(root.querySelectorAll("#app-groups tr[data-app]").length).toBe(1);
    expect(root.querySelectorAll("#app-groups .er-gname").length).toBe(1);
    expect(root.querySelectorAll("#capture-table .cap-check").length).toBe(1);
    expect(root.querySelector("#gateway-select")).not.toBeNull();
    expect(unlabelled(root)).toEqual([]);

    for (const opener of ['#profiles button[aria-label="edit"]', "#import-cfg", "#add-access-rule", "#new-group", "#add-rule", "#new-app-group", "#add-app"]) { // the profile row's edit = the rename modal (plan import-only-profiles: its one input is the name); #add-rule = the exit-rules modal — its group pick + pattern input must be labelled too; #new-app-group / #add-app = the app groups modals (name + gateway; group pick + search box)
      act(() => (root.querySelector(opener) as HTMLButtonElement).click());
      const dlg = document.querySelector('[role="dialog"]')!;
      expect(dlg).not.toBeNull();
      expect(unlabelled(dlg)).toEqual([]);
      act(() => void fireEvent.keyDown(document.activeElement!, { key: "Escape" }));
      expect(document.querySelector('[role="dialog"]')).toBeNull();
    }

    const tables = [...root.querySelectorAll("table")];
    expect(tables.length).toBeGreaterThanOrEqual(6);
    expect(tables.filter((t) => !t.parentElement?.classList.contains("table-wrap")).map((t) => t.id)).toEqual([]);
  });
});
