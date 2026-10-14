// The tab in location.hash (parse, initial load, nav writes, Back/Forward, ?token= stripping, re-entry keeps the tab),
// plus the accessibility sweep: every form control on every page and in every modal has a label or aria-label, every
// <table> sits in a TableWrap, and the active nav button carries aria-current="page".
import { act, cleanup, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { initStore, pageFromHash } from "../store";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
});

const visiblePage = (root: HTMLElement) => [...root.querySelectorAll(".page")].filter((p) => !p.classList.contains("hidden")).map((p) => p.id);
const nav = (root: HTMLElement, page: string) => root.querySelector(`[data-page="${page}"]`) as HTMLButtonElement;

describe("hash routing", () => {
  it("parses #/<page> and rejects anything else", () => {
    expect(pageFromHash("#/routing")).toBe("routing");
    expect(pageFromHash("#/logs")).toBe("logs");
    expect(pageFromHash("")).toBeNull();
    expect(pageFromHash("#routing")).toBeNull();
    expect(pageFromHash("#/nope")).toBeNull();
  });

  it("initStore reads the hash, falling back to connection", () => {
    history.replaceState(null, "", "/#/firewall");
    expect(initStore().page).toBe("firewall");
    history.replaceState(null, "", "/#/bogus");
    expect(initStore().page).toBe("connection");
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
});

describe("accessibility sweep", () => {
  const unlabelled = (root: ParentNode) =>
    [...root.querySelectorAll<HTMLInputElement>("input, select, textarea")]
      .filter((el) => !(el.labels && el.labels.length) && !el.getAttribute("aria-label"))
      .map((el) => el.id || el.className || el.outerHTML);

  it("labels every form control on every page and in every modal; wraps every table", async () => {
    stubServer({
      "/api/state": { state: "connected", status: "connected", peers: [{ nodeId: "aa11", name: "peer-a" }], gateways: [{ nodeId: "gw1", name: "gw" }], appVersion: "1.0" },
      "/api/routing": { localSubnets: [], exitNodes: { default: "", groups: [{ name: "G", gateway: "gw1" }], rules: [{ id: "r1", pattern: "a.com", gateway: "gw1", group: "G" }, { id: "r2", pattern: "b.com", gateway: "gw1" }] } },
      "/api/domains": { domains: [{ domain: "x.example.com", count: 3, firstSeenUtc: "2026-01-01T00:00:00Z", lastSeenUtc: "2026-01-01T00:00:01Z", suggestedPattern: "x", domainGroup: "example.com", groupSuggestedPattern: "e" }] },
      "/api/stats": { rxBps: 0, txBps: 0, drops: [{ atUtc: "2026-01-01T00:00:00Z", reason: "r", linkUptimeSec: 1, reconnectAttempt: 1 }] },
    });
    const { view } = await renderAuthed();
    const root = view.container;
    act(() => nav(root, "routing").click());
    await settle();
    // sanity: the dynamic rows exist, so their controls are part of the sweep
    expect(root.querySelectorAll("#exit-rules .er-pattern").length).toBe(2);
    expect(root.querySelectorAll("#capture-table .cap-check").length).toBe(1);
    expect(root.querySelector("#gateway-select")).not.toBeNull();
    expect(unlabelled(root)).toEqual([]);

    for (const opener of ["#new-profile", "#import-cfg", "#add-access-rule", "#new-group"]) {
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
