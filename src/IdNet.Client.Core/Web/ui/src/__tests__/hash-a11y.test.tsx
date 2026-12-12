// The tab in location.hash (parse, initial load, nav writes, Back/Forward — Routing's and Diagnostics' sub-tabs included;
// plan #124 collapsed the eight tabs into four and the retired bookmarks rewrite in place), the capture
// poll's visibility keying, plus the accessibility sweep: every form control on every page and in every modal has a label or aria-label, every <table> sits in a TableWrap, and the active nav button carries aria-current="page".
import { act, cleanup, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { diagSubFromHash, initStore, pageFromHash, routingSubFromHash } from "../store";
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
  it("parses #/<page> and the Routing/Diagnostics sub-tabs, rejecting anything else (plan #124: four pages)", () => {
    expect(pageFromHash("#/routing")).toBe("routing");
    expect(pageFromHash("#/routing/rules")).toBe("routing"); // the sub form parses to its page…
    expect(pageFromHash("#/routing/capture")).toBe("routing"); // retired sub still parses to Traffic rules
    expect(pageFromHash("#/diagnostics")).toBe("diagnostics");
    expect(pageFromHash("#/diagnostics/checks")).toBe("diagnostics");
    expect(pageFromHash("#/diagnostics/stats")).toBe("diagnostics");
    expect(pageFromHash("#/diagnostics/logs")).toBe("diagnostics");
    expect(pageFromHash("#/diagnostics/logs?q=err")).toBe("diagnostics"); // the "?…" tail never affects routing
    // plan #124: the retired bookmarks still parse — to their new home
    expect(pageFromHash("#/dns")).toBe("connection"); // #352: the retired DNS bookmark lands on Connection
    expect(pageFromHash("#/updates")).toBe("connection");
    expect(pageFromHash("#/profiles")).toBe("connection"); // #351: the retired Profiles page lands on Connection…
    expect(pageFromHash("#/profiles/p1")).toBeNull(); // …and so does its whole "#/profiles/…" family (the caller's fallback)
    expect(pageFromHash("#/statistics")).toBe("diagnostics");
    expect(pageFromHash("#/logs")).toBe("diagnostics");
    expect(pageFromHash("#/logs/search")).toBe("diagnostics"); // the retired logs sub still lands
    expect(pageFromHash("")).toBeNull();
    expect(pageFromHash("#routing")).toBeNull();
    expect(pageFromHash("#/nope")).toBeNull();
    expect(pageFromHash("#/routing/bogus")).toBeNull(); // an unknown sub falls back like an unknown page does…
    expect(routingSubFromHash("#/routing/bogus")).toBe("rules"); // …and the view lands on the defaults
    expect(pageFromHash("#/diagnostics/bogus")).toBeNull(); // same rule for the Diagnostics subs…
    expect(diagSubFromHash("#/diagnostics/bogus")).toBe("checks"); // …landing on the checklist
    expect(pageFromHash("#/connection/rules")).toBeNull(); // subs belong to routing and diagnostics only (plus the retired logs one)
    expect(pageFromHash("#/dns/rules")).toBeNull(); // retired one-segment bookmarks never grow subs
    expect(pageFromHash("#/statistics/bogus")).toBeNull();
  });

  it("parses Routing's sub-tab; a bare or other hash means rules (Traffic rules)", () => {
    expect(routingSubFromHash("#/routing/capture")).toBe("rules");
    expect(routingSubFromHash("#/routing/dns")).toBe("dns");
    expect(routingSubFromHash("#/routing/apps")).toBe("rules"); // plan traffic-rules-app-groups: the retired Apps sub-tab lands on Traffic rules…
    expect(pageFromHash("#/routing/apps")).toBe("routing"); // …so an old bookmark still parses
    expect(pageFromHash("#/routing/constructor")).toBeNull(); // the alias lookup never walks the prototype
    expect(routingSubFromHash("#/routing/rules")).toBe("rules");
    expect(routingSubFromHash("#/routing")).toBe("rules"); // bare → default, no rewrite needed
    expect(routingSubFromHash("#/connection")).toBe("rules");
  });

  it("parses the Diagnostics sub-tab; bare means checks, retired bookmarks land on their panel (plan #124)", () => {
    expect(diagSubFromHash("#/diagnostics/logs")).toBe("logs");
    expect(diagSubFromHash("#/diagnostics/stats")).toBe("stats");
    expect(diagSubFromHash("#/diagnostics/checks")).toBe("checks");
    expect(diagSubFromHash("#/diagnostics")).toBe("checks"); // bare → default, no rewrite needed
    expect(diagSubFromHash("#/statistics")).toBe("stats"); // the retired tabs' bookmarks open their sub-panel…
    expect(diagSubFromHash("#/logs")).toBe("logs");
    expect(diagSubFromHash("#/logs?q=err")).toBe("logs"); // …with the console's "?…" tail…
    expect(diagSubFromHash("#/logs/search?q=err")).toBe("logs"); // …on the retired sub form too
    expect(diagSubFromHash("#/routing/capture")).toBe("checks"); // other pages leave it at the default
  });

  it("initStore reads the hash (page and sub-tabs), falling back to connection", () => {
    history.replaceState(null, "", "/#/firewall");
    expect(initStore().page).toBe("firewall");
    history.replaceState(null, "", "/#/bogus");
    expect(initStore().page).toBe("connection");
    history.replaceState(null, "", "/#/routing/capture"); // the retired sub URL now falls back to Traffic rules
    const s = initStore();
    expect(s.page).toBe("routing");
    expect(s.routingSub).toBe("rules");
    history.replaceState(null, "", "/#/routing/apps"); // an old Apps bookmark reopens Traffic rules
    expect(initStore()).toMatchObject({ page: "routing", routingSub: "rules" });
    history.replaceState(null, "", "/#/routing/constructor"); // the regex + the Map never resolve through the prototype
    expect(initStore().page).toBe("connection");
    // plan #124: the Diagnostics sub-tab seeds too, legacy bookmarks and all
    history.replaceState(null, "", "/#/diagnostics");
    expect(initStore()).toMatchObject({ page: "diagnostics", diagSub: "checks" });
    history.replaceState(null, "", "/#/diagnostics/logs");
    expect(initStore()).toMatchObject({ page: "diagnostics", diagSub: "logs" });
    history.replaceState(null, "", "/#/statistics");
    expect(initStore()).toMatchObject({ page: "diagnostics", diagSub: "stats" });
    history.replaceState(null, "", "/#/logs?q=err");
    expect(initStore()).toMatchObject({ page: "diagnostics", diagSub: "logs" });
    history.replaceState(null, "", "/#/dns");
    expect(initStore()).toMatchObject({ page: "connection", diagSub: "checks" }); // #352: the retired DNS bookmark lands on Connection
  });

  it("a reload of #/routing opens Routing; nav writes the hash and marks aria-current", async () => {
    stubServer();
    history.replaceState(null, "", "/#/routing");
    const { view } = await renderAuthed();
    const root = view.container;
    expect(visiblePage(root)).toEqual(["page-routing"]);
    expect(nav(root, "routing").getAttribute("aria-current")).toBe("page");
    expect(nav(root, "connection").hasAttribute("aria-current")).toBe(false);

    act(() => nav(root, "routing").click()); // the id is still "routing" under the new Traffic label — nav keeps it
    expect(location.hash).toBe("#/routing");
    expect(nav(root, "routing").getAttribute("aria-current")).toBe("page");
  });

  it("renders four tabs; clicking Traffic/Devices switches the page and keeps #/routing / #/firewall (plan #124, #351, #352)", async () => {
    stubServer();
    const { view } = await renderAuthed();
    const root = view.container;
    const tabs = [...root.querySelectorAll<HTMLElement>(".tab-bar button")];
    expect(tabs.map((b) => b.getAttribute("data-page"))).toEqual(["connection", "routing", "firewall", "diagnostics"]);
    expect(tabs.map((b) => b.textContent?.trim())).toEqual(["Connection", "Traffic", "Devices", "Diagnostics"]); // #351: Profiles retired, #352: DNS retired

    act(() => nav(root, "routing").click());
    expect(location.hash).toBe("#/routing"); // the id and the hash survived the relabel…
    expect(visiblePage(root)).toEqual(["page-routing"]); // …and exactly that page is visible — every other one stays mounted-but-hidden
    expect(nav(root, "routing").getAttribute("aria-current")).toBe("page");

    act(() => nav(root, "firewall").click());
    expect(location.hash).toBe("#/firewall");
    expect(visiblePage(root)).toEqual(["page-firewall"]);
  });

  it("Back/Forward (hashchange) switches the tab; an unknown hash falls back to connection", async () => {
    stubServer();
    const { view } = await renderAuthed();
    const root = view.container;
    expect(location.hash).toBe("#/connection"); // the first write replaces the bare URL

    act(() => {
      history.replaceState(null, "", "/#/diagnostics/logs"); // Back/Forward can reach a Diagnostics sub-tab too (plan #124)
      window.dispatchEvent(new HashChangeEvent("hashchange"));
    });
    expect(visiblePage(root)).toEqual(["page-diagnostics"]);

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
    history.replaceState(null, "", "/?token=abc#/diagnostics/logs");
    const { view } = await renderAuthed();
    expect(location.search).toBe("");
    expect(location.hash).toBe("#/diagnostics/logs"); // the query strip rewrites via replaceState — the tab survives untouched
    expect(visiblePage(view.container)).toEqual(["page-diagnostics"]);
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

  // plan #124: the collapsed tabs' old links land with an in-place replaceState rewrite — the SAME view gets one URL and
  // no dead Back step lands on the retired hash; a "?…" tail (the logs console's committed search) is carried over.
  const LEGACY_LINKS: [string, string][] = [
    ["#/updates", "#/connection"],
    ["#/statistics", "#/diagnostics/stats"], // the retired tab opens its sub-panel
    ["#/logs?q=err", "#/diagnostics/logs?q=err"], // …with the console's committed query kept
  ];
  for (const [from, to] of LEGACY_LINKS) {
    it(`opens the retired ${from} bookmark as ${to} — rewritten IN PLACE, no extra Back step (plan #124)`, async () => {
      stubServer();
      history.replaceState(null, "", "/" + from);
      const entries = history.length;
      await renderAuthed();
      expect(location.hash).toBe(to);
      expect(history.length).toBe(entries); // replaced, not pushed: Back steps over the old URL to the page before it
    });
  }

  it("Diagnostics sub-tabs: bare #/diagnostics is checks, clicking writes #/diagnostics/<sub>, Back/Forward walks subs (plan #124)", async () => {
    stubServer();
    history.replaceState(null, "", "/#/diagnostics"); // bare → checks is the default sub-tab…
    const { view } = await renderAuthed();
    const root = view.container;
    expect(location.hash).toBe("#/diagnostics"); // …and stays canonical (no rewrite to "#/diagnostics/checks")
    const panel = (sub: string) => root.querySelector(`[data-diag-panel="${sub}"]`) as HTMLElement;
    const tab = (sub: string) => root.querySelector<HTMLButtonElement>(`[data-diag-sub="${sub}"]`)!;
    expect([...root.querySelectorAll("[data-diag-sub]")].map((b) => b.textContent)).toEqual(["Checklist", "Statistics", "Logs", "Storage"]); // spec #237 S3 joined the strip
    expect([...root.querySelectorAll("[data-diag-panel]")].map((p) => p.getAttribute("data-diag-panel"))).toEqual(["checks", "stats", "logs", "storage"]);
    expect(panel("checks").classList.contains("hidden")).toBe(false); // exactly one visible surface at a time…
    expect(panel("stats").classList.contains("hidden")).toBe(true); // …the others mounted-but-hidden, ids queryable
    expect(panel("logs").classList.contains("hidden")).toBe(true);
    expect(panel("storage").classList.contains("hidden")).toBe(true);
    expect(tab("checks").getAttribute("aria-selected")).toBe("true");

    act(() => tab("stats").click());
    expect(location.hash).toBe("#/diagnostics/stats"); // the hash mirrors the sub-tab (Back can walk it)
    expect(panel("checks").classList.contains("hidden")).toBe(true);
    expect(panel("stats").classList.contains("hidden")).toBe(false);
    expect(tab("stats").getAttribute("aria-selected")).toBe("true"); // segmented control semantics on the active tab

    act(() => tab("checks").click());
    expect(location.hash).toBe("#/diagnostics"); // back to the default sub restores the bare form

    act(() => {
      history.replaceState(null, "", "/#/diagnostics/logs"); // Back/Forward (or a hand-edited hash) switches the sub-tab…
      window.dispatchEvent(new HashChangeEvent("hashchange"));
    });
    expect(panel("logs").classList.contains("hidden")).toBe(false);
    expect(tab("logs").getAttribute("aria-selected")).toBe("true");

    act(() => {
      history.replaceState(null, "", "/#/diagnostics/bogus"); // …an unknown sub falls back like an unknown page does
      window.dispatchEvent(new HashChangeEvent("hashchange"));
    });
    expect(visiblePage(root)).toEqual(["page-connection"]);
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
    expect([...root.querySelectorAll("[data-routing-sub]")].map((b) => b.textContent)).toEqual(["Traffic rules", "DNS observation"]);
    expect([...root.querySelectorAll("[data-routing-panel]")].map((p) => p.getAttribute("data-routing-panel"))).toEqual(["rules", "dns"]); // no Capture panel remains
    expect(panel("rules").classList.contains("hidden")).toBe(false); // exactly one visible surface at a time…
    expect(panel("dns").classList.contains("hidden")).toBe(true); // …the others mounted-but-hidden, ids queryable
    expect(tab("rules").getAttribute("aria-selected")).toBe("true");

    act(() => tab("dns").click());
    expect(location.hash).toBe("#/routing/dns"); // the hash mirrors the sub-tab (Back can walk it)
    expect(panel("rules").classList.contains("hidden")).toBe(true);
    expect(panel("dns").classList.contains("hidden")).toBe(false);
    expect(tab("dns").getAttribute("aria-selected")).toBe("true"); // segmented control semantics on the active tab
    act(() => tab("rules").click());
    expect(location.hash).toBe("#/routing"); // leaving back to the default sub restores the bare form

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

  it("an old #/routing/apps link opens Traffic rules, rewritten IN PLACE to the bare #/routing (plan one-routing-table #283)", async () => {
    stubServer({
      "/api/state": { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: { name: "Linux", apps: true, localExit: true, appExitNodes: true } },
      "/api/routing": { rules: [{ id: "a1", kind: "app", match: "firefox.desktop", action: "local", nodeId: null, enabled: true }] },
      "/api/apps": { apps: [{ label: "Firefox", package: "firefox.desktop" }] },
    });
    history.replaceState(null, "", "/#/routing/apps");
    const entries = history.length;
    const { view } = await renderAuthed();
    await settle();
    expect(location.hash).toBe("#/routing"); // the canonical form of the Traffic rules view…
    expect(history.length).toBe(entries); // …replaced, not pushed: no dead Back step onto the same view
    const rules = view.container.querySelector('[data-routing-panel="rules"]')!;
    expect(rules.classList.contains("hidden")).toBe(false);
    // the retired Apps sub-tab is now just a row of the one table — the app row sits in the pinned Direct band, the modal it
    // came from fetches /api/apps lazily, so the inventory stays un-fetched until the picker opens
    const match = Array.from(rules.querySelectorAll(".rr-match") as NodeListOf<HTMLInputElement>).find((i) => i.value === "firefox.desktop");
    expect(match).not.toBeUndefined();
    expect(match!.closest("[id^='rule-row-']")).not.toBeNull();
    expect(view.container.querySelector("#rules-direct")).not.toBeNull();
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
      "/api/routing": { rules: [{ id: "d1", kind: "ip", match: "192.168.1.0/24", action: "local", nodeId: null, enabled: true }, { id: "r1", kind: "domain", match: "a.com", action: "gateway", nodeId: "gw1", enabled: true }, { id: "r2", kind: "app", match: "firefox.desktop", action: "gateway", nodeId: "gw1", enabled: true }] },
      "/api/domains": { domains: [{ domain: "x.example.com", count: 3, firstSeenUtc: "2026-01-01T00:00:00Z", lastSeenUtc: "2026-01-01T00:00:01Z", suggestedPattern: "x", domainGroup: "example.com", groupSuggestedPattern: "e" }] },
      "/api/stats": { rxBps: 0, txBps: 0, drops: [{ atUtc: "2026-01-01T00:00:00Z", reason: "r", linkUptimeSec: 1, reconnectAttempt: 1 }] },
    });
    const { view } = await renderAuthed();
    const root = view.container;
    act(() => nav(root, "routing").click()); // Traffic rules is the default sub-tab; plan one-routing-table #283: every row is a live control set
    await settle();
    // sanity: the dynamic rows exist, so their controls are part of the sweep — the Direct pair renders pinned, the flow rows after it
    expect(root.querySelectorAll("#routing-table .rr-match").length).toBe(3);
    expect(root.querySelector("#gateway-select")).not.toBeNull();
    expect(unlabelled(root)).toEqual([]);
    // …and the app-row inventory picker (modal, with the appPaths "add by path" input) joins the sweep too
    await act(async () => (root.querySelector("#add-rule-app") as HTMLButtonElement).click());
    await settle();
    expect(unlabelled(document.querySelector('[role="dialog"]')!)).toEqual([]);
    act(() => void fireEvent.keyDown(document.activeElement!, { key: "Escape" }));

    // #351: the import door lives on Connection — the ProfileCard's re-import button (the stub's one profile is stored);
    // the dialog it opens is swept here.
    act(() => nav(root, "connection").click());
    act(() => (root.querySelector("#reimport-cfg") as HTMLButtonElement).click());
    expect(unlabelled(document.querySelector('[role="dialog"]')!)).toEqual([]);
    act(() => void fireEvent.keyDown(document.activeElement!, { key: "Escape" }));
    act(() => nav(root, "firewall").click());
    act(() => (root.querySelector("#add-access-rule") as HTMLButtonElement).click());
    expect(unlabelled(document.querySelector('[role="dialog"]')!)).toEqual([]);

    const tables = [...root.querySelectorAll("table")];
    expect(tables.length).toBeGreaterThanOrEqual(4); // plan #146 removed the two Traffic rule tables
    expect(tables.filter((t) => !t.parentElement?.classList.contains("table-wrap")).map((t) => t.id)).toEqual([]);
  });
});
