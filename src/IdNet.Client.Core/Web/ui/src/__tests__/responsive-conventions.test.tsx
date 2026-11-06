// The mobile markup conventions (plan mobile-responsive-web-ui task 04) that responsive.css's compact card tables rely on, swept over
// every page (+ Routing's sub-tabs) with data that gives each table at least one row: (a) every <table> is a card table
// (`rt`) with explicit ARIA roles — display:block in compact drops native table semantics; (b) every td carries a data-label equal to
// its column's header text (the card's label; "" for header-less action/checkbox columns; .rt-section group/family rows exempt);
// (c) a button with no visible text names itself through a .btn-label (shown in compact card action rows) or an aria-label.
import { existsSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { act, cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
});

const PAGES = ["connection", "dns", "routing", "firewall", "statistics", "updates", "diagnostics", "logs"];
// the tables in scope — each must render at least one body row from the seed below, or the sweep would prove nothing
const TABLES = ["profiles", "peers", "access-rules", "port-forwards", "drops", "exit-rules", "app-groups", "capture-table"];

const SEED = {
  "/api/state": {
    state: "connected",
    status: "connected",
    appVersion: "1.0",
    peers: [{ nodeId: "aa11", name: "peer-a", overlayIp: "10.0.0.2", dnsName: "peer-a.mesh", online: true, lanSubnets: ["192.168.1.0/24"] }],
    platform: { name: "Linux", apps: true, localExit: true, appExitNodes: true }, // plan traffic-rules-app-groups: the app groups table renders only with an app list
  },
  "/api/apps": { apps: [{ label: "Firefox", package: "firefox.desktop" }] },
  "/api/routing": {
    localSubnets: [],
    exitNodes: {
      default: "",
      groups: [{ name: "G", gateway: "gw1" }],
      rules: [{ id: "r1", pattern: "a\\.com", gateway: "gw1", group: "G" }],
      appGroups: [{ name: "Browsers", gateway: "gw1", apps: ["firefox.desktop"] }], // plan traffic-rules-app-groups: one group with a member row
    },
  },
  "/api/access-rules": { rules: [{ id: "ar1", nodeId: "aa11", action: "block", ports: [{ start: 22, end: 22 }] }] },
  "/api/port-forwards": { forwards: [{ id: "pf1", listenPort: 8080, targetIp: "10.0.0.2", targetPort: 80 }] },
  "/api/domains": {
    domains: [
      {
        domain: "www.example.com",
        count: 3,
        firstSeenUtc: "2026-01-01T00:00:00Z",
        lastSeenUtc: "2026-01-01T00:05:00Z",
        suggestedPattern: "(?:^|\\.)www\\.example\\.com$",
        domainGroup: "example.com",
        groupSuggestedPattern: "(?:^|\\.)example\\.com$",
      },
    ],
  },
  "/api/stats": {
    rxBps: 0,
    txBps: 0,
    ping: null,
    drops: [{ atUtc: "2026-01-01T00:00:00Z", reason: "timeout", detail: "no pong", linkUptimeSec: 60, downtimeSec: 2, reconnectAttempt: 1 }],
  },
  // the Diagnostics page (plan diagnostics-doctor-page task 08) mirrors GET /api/diag/last on mount — seed one finished run
  "/api/diag/last": {
    runId: "r1",
    startedUtc: "2026-01-01T00:00:00Z",
    durationMs: 3456,
    layers: [
      { layer: "server", checks: [{ id: "server-tcp", layer: "server", title: "Server reachable", status: "pass", detail: "rtt 12 ms", hint: null, durationMs: 12 }] },
      { layer: "dns", checks: [{ id: "doh-reachability", layer: "dns", title: "DoH reachability", status: "fail", detail: "timed out after 5 s", hint: "provider blocked via tunnel", durationMs: 5000 }] },
    ],
  },
};

const click = (root: HTMLElement, sel: string) => act(() => (root.querySelector(sel) as HTMLElement).click());

function checkRoles(root: HTMLElement, where: string) {
  for (const table of root.querySelectorAll("table")) {
    const name = `${where}: table#${table.id || "?"}`;
    expect(table.classList.contains("rt"), `${name} has class rt`).toBe(true); // (a)
    expect(table.getAttribute("role"), `${name} role`).toBe("table");
    for (const g of table.querySelectorAll("thead, tbody")) expect(g.getAttribute("role"), `${name} ${g.tagName} role`).toBe("rowgroup");
    for (const tr of table.querySelectorAll("tr")) {
      // the profile row is itself a button (click / Enter picks the profile) — that existing role wins over "row"
      if (!tr.classList.contains("prof-row")) expect(tr.getAttribute("role"), `${name} tr role`).toBe("row");
    }
    for (const th of table.querySelectorAll("th")) expect(th.getAttribute("role"), `${name} th role`).toBe("columnheader");
    for (const td of table.querySelectorAll("td")) expect(td.getAttribute("role"), `${name} td role`).toBe("cell");
  }
}

function checkLabels(root: HTMLElement, where: string) {
  for (const table of root.querySelectorAll("table")) {
    const name = `${where}: table#${table.id || "?"}`;
    const headers = [...table.querySelectorAll("thead th")].map((th) => (th.textContent ?? "").trim());
    for (const tr of table.querySelectorAll("tbody tr")) {
      if (tr.classList.contains("rt-section")) continue; // group/family header rows render as section headers, not labelled cards
      [...tr.querySelectorAll("td")].forEach((td, i) => {
        expect(td.getAttribute("data-label"), `${name} row "${(tr.textContent ?? "").trim()}" cell ${i}`).toBe(headers[i]); // (b)
      });
    }
  }
}

function checkButtons(root: HTMLElement, where: string) {
  for (const b of root.querySelectorAll("button")) {
    const clone = b.cloneNode(true) as HTMLElement;
    for (const l of clone.querySelectorAll(".btn-label")) l.remove();
    if ((clone.textContent ?? "").trim()) continue; // has visible text of its own
    const label = (b.querySelector(".btn-label")?.textContent ?? "").trim() || (b.getAttribute("aria-label") ?? "").trim();
    expect(label, `${where}: icon-only button ${b.outerHTML.slice(0, 120)} needs a .btn-label or aria-label`).not.toBe(""); // (c)
  }
}

/** Signs in on SEED and visits every page (+ Routing's sub-tabs), running `check` at each stop; returns the root. */
async function sweep(check: (root: HTMLElement, where: string) => void): Promise<HTMLElement> {
  stubServer(SEED);
  const { view } = await renderAuthed();
  const root = view.container;
  for (const page of PAGES) {
    click(root, `[data-page="${page}"]`);
    await settle();
    if (page === "routing") {
      click(root, "#exit-rules tr.er-group button[aria-expanded]"); // unfold the group so its member rows (and their actions) render
      click(root, "#app-groups tr.er-group button[aria-expanded]"); // …and the app group (plan traffic-rules-app-groups)
    }
    const subs = page === "routing" ? ["rules", "dns", "capture"] : [];
    for (const sub of subs) {
      click(root, `[data-${page}-sub="${sub}"]`);
      await settle();
      check(root, `${page}/${sub}`);
    }
    check(root, page);
  }
  return root;
}

describe("responsive conventions", () => {
  it("every table is an rt card table with explicit ARIA roles (a)", async () => {
    await sweep(checkRoles);
  });

  it("every td carries data-label = its column header text (b)", async () => {
    await sweep(checkLabels);
  });

  it("every icon-only button has a .btn-label or aria-label (c); row-action icons carry a visible-in-compact .btn-label", async () => {
    const root = await sweep(checkButtons);
    expect([...root.querySelectorAll("#profiles .row-actions .btn-label")].map((l) => l.textContent)).toEqual(["edit", "delete"]);
    expect([...root.querySelectorAll("#exit-rules .row-actions .btn-label")].map((l) => l.textContent)).toEqual(["move rule up", "move rule down", "delete"]);
  });

  it("the seed renders every in-scope table with rows; group/family header rows are .rt-section", async () => {
    const root = await sweep(() => {});
    // the sweep is only meaningful if every in-scope table actually had rows to check (and member rows, not just headers)
    for (const id of TABLES) expect(root.querySelectorAll(`#${id} tbody tr`).length, `#${id} body rows`).toBeGreaterThan(0);
    expect(root.querySelector("#exit-rules tr.er-group")?.classList.contains("rt-section")).toBe(true);
    expect(root.querySelector("#app-groups tr.er-group")?.classList.contains("rt-section")).toBe(true);
    expect(root.querySelectorAll("#app-groups tbody tr:not(.er-group)").length, "app-group member rows").toBeGreaterThan(0);
    expect(root.querySelector("#capture-table tr.cap-family")?.classList.contains("rt-section")).toBe(true);
    expect(root.querySelectorAll("#exit-rules tbody tr:not(.er-group)").length, "exit-rule member rows").toBeGreaterThan(0);
    expect(root.querySelectorAll("#capture-table tbody tr.cap-member").length, "capture member rows").toBeGreaterThan(0);
  });

  it("the kit .tab-bar rule scrolls horizontally instead of clipping at 600–820 px (plan #74 — jsdom has no layout, so the rule text is pinned; physical sweep: NavBar story OverflowScroll/Default)", () => {
    // overflow-x alone also clips vertically, so the pair that keeps an 8-item bar whole is the scroller plus non-shrinking tabs
    let dir = process.cwd(); // vitest runs from the client workspace; walk up to the repo root, then the kit
    let css = "";
    for (let up = 0; up < 8 && !css; up++) {
      const p = join(dir, "packages/ui/src/ui.css");
      if (existsSync(p)) css = readFileSync(p, "utf8");
      else dir = join(dir, "..");
    }
    expect(css.length, "packages/ui/src/ui.css located").toBeGreaterThan(0);
    const bar = /\.tab-bar \{[^}]*\}/.exec(css)?.[0] ?? "";
    expect(bar).toContain("overflow-x: auto");
    const tab = /\.tab-bar \.tab \{[^}]*\}/.exec(css)?.[0] ?? "";
    expect(tab).toContain("flex: none"); // tabs keep their width — one line, the strip scrolls
  });
});
