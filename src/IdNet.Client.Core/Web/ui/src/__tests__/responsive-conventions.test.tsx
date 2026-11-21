// The mobile markup conventions (plan mobile-responsive-web-ui task 04) that responsive.css's compact card tables rely on, swept over
// every page (+ Routing's and Diagnostics' sub-tabs) with data that gives each table at least one row: (a) every <table> is a card table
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

const PAGES = ["connection", "profiles", "dns", "routing", "firewall", "diagnostics"]; // plan #144: six pages
// the tables in scope — each must render at least one body row from the seed below, or the sweep would prove nothing
const TABLES = ["peers", "access-rules", "port-forwards", "drops"]; // Traffic rules are RuleGroup cards now

const SEED = {
  "/api/state": {
    state: "connected",
    status: "connected",
    appVersion: "1.0",
    peers: [{ nodeId: "aa11", name: "peer-a", overlayIp: "10.0.0.2", dnsName: "peer-a.mesh", online: true }],
    platform: { name: "Linux", apps: true, localExit: true, appExitNodes: true }, // the App rules table renders only with an app list
  },
  "/api/apps": { apps: [{ label: "Firefox", package: "firefox.desktop" }] },
  "/api/routing": {
    // plan one-routing-table #283: one ordered table — a direct row, a domain flow row and an app flow row
    rules: [
      { id: "d1", kind: "ip", match: "192.168.1.0/24", action: "local", nodeId: null, enabled: true },
      { id: "r1", kind: "domain", match: "a\\.com", action: "gateway", nodeId: "gw1", enabled: true },
      { id: "a1", kind: "app", match: "firefox.desktop", action: "gateway", nodeId: "gw1", enabled: true },
    ],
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
    // plan one-routing-table #283: nothing to unfold — every row of the one table renders with its action trio
    const subs = page === "routing" ? ["rules", "dns"] : page === "diagnostics" ? ["checks", "stats", "logs"] : [];
    for (const sub of subs) {
      click(root, `[data-${page === "diagnostics" ? "diag" : "routing"}-sub="${sub}"]`);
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
    expect([...root.querySelectorAll("#routing-table .btn-label")].map((l) => l.textContent)).toEqual(["move row up", "move row down", "delete", "move row up", "move row down", "delete", "move row up", "move row down", "delete"]);
  });

  it("the seed renders every in-scope table with rows; group/family header rows are .rt-section", async () => {
    const root = await sweep(() => {});
    // the sweep is only meaningful if every in-scope table actually had rows to check (and member rows, not just headers)
    for (const id of TABLES) expect(root.querySelectorAll(`#${id} tbody tr`).length, `#${id} body rows`).toBeGreaterThan(0);
    // plan one-routing-table #283: the one table — the pinned Direct group card plus every row as a member
    expect(root.querySelector("#rules-direct.ui-rule-group")).not.toBeNull();
    expect(root.querySelectorAll("#routing-table .er-member").length, "rule rows").toBeGreaterThan(0);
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

  it("the compact bar's exit-node line is given min-width: 0 + a shrinkable flex basis so it cannot regress to intrinsic-min sizing, and its selects the appearance/ellipsis trio + drawn themed chevron so the collapsed value cannot regress to a mid-glyph clip (plan #98 — jsdom has no layout, so the rule text is pinned; physical sweep: demo fixture at 320/360/393 px)", () => {
    // the nowrap #connect-bar otherwise keeps label.conn-setting at its longest-<option> min-content width and the screen edge clips the select —
    // the same treatment #profile-select got (see the compact block), scoped to the bar so every other .conn-setting line is untouched;
    // Chromium paints a collapsed appearance:auto <select> mid-glyph with NO dots (task 03's UA reference), so the real ellipsis REQUIRES
    // appearance: none + text-overflow: ellipsis, and dropping the native appearance REQUIRES the drawn chevron + its padding room
    let dir = process.cwd(); // vitest runs from the client workspace; walk up in case the suite is launched higher in the tree
    let css = "";
    for (let up = 0; up < 8 && !css; up++) {
      const p = join(dir, "src/style.css");
      if (existsSync(p)) css = readFileSync(p, "utf8");
      else dir = join(dir, "..");
    }
    expect(css.length, "src/style.css located").toBeGreaterThan(0);
    const compact = /@media \(max-width: 599\.98px\) \{[\s\S]*?\n\}/.exec(css)?.[0] ?? "";
    expect(compact.length, "compact @media (max-width: 599.98px) block located").toBeGreaterThan(0);
    const pick = /#connect-bar \.conn-setting \{[^}]*\}/.exec(compact)?.[0] ?? "";
    expect(pick, "#connect-bar .conn-setting rule in the compact block").toContain("min-width: 0");
    expect(pick, "shrinkable flex basis — the kit select max-width: 100% finally has one to resolve against").toContain("flex: 1 1 auto");
    const sel = /#connect-bar select \{[^}]*\}/.exec(compact)?.[0] ?? "";
    expect(sel, "#connect-bar select rule in the compact block").toContain("appearance: none");
    expect(sel, "the pair Chromium still honours without the unprefixed longhand").toContain("-webkit-appearance: none");
    expect(sel, "the ellipsis itself — without it the collapsed value clips mid-glyph (task 03 proof)").toContain("text-overflow: ellipsis");
    expect(sel, "drawn chevron: an encoded-SVG background replacing the native arrow, kept on the kit var(--bg) fill").toContain("data:image/svg+xml");
    expect(sel, "chevron room — the value would run under the drawn arrow without it").toContain("padding-right:");
    // theme-awareness follows themes.css's own idiom: dark default, guarded OS-light switch, both attribute pins
    expect(compact, "OS-light switch guarded like themes.css so an explicit pin wins").toContain("@media (prefers-color-scheme: light)");
    expect(compact, "the :not([data-theme]) guard").toContain(":root:not([data-theme]) #connect-bar select");
    expect(compact, "light pin").toContain('[data-theme="light"] #connect-bar select');
    expect(compact, "dark pin").toContain('[data-theme="dark"] #connect-bar select');
    // desktop (≥600 px) must keep the native select — none of this may live outside the compact block
    expect(css.replace(compact, ""), "the appearance trio lives only inside the compact block").not.toContain("#connect-bar select");
  });

  it("the wide-table convention (plan #100): #peers carries .wide and responsive.css keeps what .wide triggers (jsdom has no layout, so the rule text is pinned; physical sweep: demo fixture at 601/768/900 px)", async () => {
    const root = await sweep(() => {});
    const peers = root.querySelector("#peers");
    expect(peers?.classList.contains("rt"), "#peers is an rt card table").toBe(true);
    expect(peers?.classList.contains("wide"), "#peers is marked .wide — its name+ip columns and block action clipped at 768 px").toBe(true);

    let dir = process.cwd(); // vitest runs from the client workspace; walk up to the repo root, then the kit
    let css = "";
    for (let up = 0; up < 8 && !css; up++) {
      const p = join(dir, "packages/ui/src/responsive.css");
      if (existsSync(p)) css = readFileSync(p, "utf8");
      else dir = join(dir, "..");
    }
    expect(css.length, "packages/ui/src/responsive.css located").toBeGreaterThan(0);
    // up to < 840 px a .wide table renders as the compact cards (the mirror of the < 600 block, which keeps converting all .rt tables)
    const cards = /@media \(max-width: 839\.98px\) \{([\s\S]*?)\n\}/.exec(css)?.[1] ?? "";
    expect(cards.length, "(max-width: 839.98px) block located").toBeGreaterThan(0);
    expect(cards, "the .wide table becomes a block of row-cards").toContain("table.rt.wide { display: block");
    expect(cards, "the card lines keep the td[data-label] caption contract").toContain('table.rt.wide td[data-label]:not([data-label=""])::before');
    expect(cards, "the row actions land in a wrapping action bar").toContain("table.rt.wide td.row-actions { justify-content: flex-end");
    // 840–1199.98 the table stays a table — its actions column pins to the scroller's right edge behind an edge shadow
    const pin = /@media \(min-width: 840px\) and \(max-width: 1199\.98px\) \{([\s\S]*?)\n\}/.exec(css)?.[1] ?? "";
    expect(pin.length, "(min-width: 840px) and (max-width: 1199.98px) block located").toBeGreaterThan(0);
    expect(pin, "the pinned column = head cell + actions cell").toContain("table.rt.wide th:last-child, table.rt.wide td.row-actions");
    expect(pin, "pinned to the right edge of the .table-wrap scroller").toContain("position: sticky; right: 0");
    expect(pin, "opaque over the content sliding under it").toContain("background: var(--panel)");
    expect(pin, "the edge shadow that announces the hidden columns").toContain("box-shadow:");
  });

  const readStyleCss = () => {
    let dir = process.cwd(); // vitest runs from the client workspace; walk up to the repo root, then the client app's style.css
    let css = "";
    for (let up = 0; up < 8 && !css; up++) {
      const p = join(dir, "src/IdNet.Client.Core/Web/ui/src/style.css");
      if (existsSync(p)) css = readFileSync(p, "utf8");
      else dir = join(dir, "..");
    }
    expect(css.length, "client src/style.css located").toBeGreaterThan(0);
    return css;
  };

  it("plan one-routing-table #283: the rule row's own style.css pins — shared tracks on desktop, a fold to two lines in the compact zone (jsdom has no layout, so the rule text is pinned)", async () => {
    const css = readStyleCss();
    expect(css, "the rule row sits on shared tracks — switch | kind | match | arrow | action | node | off").toContain("#routing-table .ui-rule-member-main { display: grid; grid-template-columns: max-content max-content minmax(0, 1fr) max-content max-content max-content max-content;");
    const compact = /@media \(max-width: 599\.98px\) \{([\s\S]*?)\n\}/.exec(css)?.[1] ?? "";
    expect(compact, "compact rule row located inside the < 600 block").toContain("#routing-table .ui-rule-member-main { display: flex; flex-wrap: wrap; align-items: center; gap: var(--s2); }"); // the phone folds with a WRAPPING flex — grid's max-content tracks overflowed the page (task 04's 390 px review); the test's first draft pinned the grid shape this replaced
  });

  it("plan #102 dedupe (retired with the group headers by plan one-routing-table #283): the 'via X' mirror cell is gone from style.css entirely — every row names its own node", async () => {
    const css = readStyleCss();
    expect(css, "no mirror cell, no mirror head column — the one table has no group header naming a gateway").not.toMatch(/er-gw/);
  });


});
