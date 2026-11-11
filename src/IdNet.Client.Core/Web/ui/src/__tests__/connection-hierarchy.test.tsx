// Plan #74 task 02 — the Connection page's flipped hierarchy, driven through the real App + fakeServer like every page test here.
// With ≥1 profile and a connected frame: the Exit-node select line sits inside the #connect-bar container next to the toggle; Routing
// mode and Transport live inside a COLLAPSED <details> whose summary names when they apply (closed by default, every id inside); the
// profiles table precedes that block in #page-connection DOM order, so first paint shows the list above the fold; and the picker's
// status/hint ids (#gateway-status, the "how it works" Hint) stay in the Connection card. With no profile at all none of the
// machine-wide lines render — the connect bar holds just the profile label and the (disabled) toggle.
import { cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { NO_PROFILES, renderAuthed, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const GATEWAYS = [{ nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" }];
const CONNECTED = { state: "connected", status: "connected", meshOnly: false, routeMode: "full", peers: [], appVersion: "1.0", gateways: GATEWAYS };
const IDLE = { state: "idle", status: "idle", peers: [], appVersion: "1.0" };

async function renderPage(overrides: Record<string, unknown> = {}) {
  stubServer({ "/api/state": CONNECTED, ...overrides });
  const { view } = await renderAuthed();
  return view.container.querySelector<HTMLElement>("#page-connection")!;
}

describe("Connection page hierarchy (plan #74)", () => {
  it("first paint: the connect bar carries the Exit-node select; the status + 'how it works' stay in the card", async () => {
    const page = await renderPage();
    const bar = page.querySelector("#connect-bar")!;
    expect(bar.querySelector("#profile-label")).not.toBeNull(); // sanity: this is the hoisted bar (plan #113 D1: the label, not a select)
    expect(bar.querySelector("#toggle")).not.toBeNull();
    expect(bar.querySelector("#gateway-select")).not.toBeNull(); // the pick that acts live on a connected session, next to the toggle
    const settings = page.querySelector(".conn-settings")!;
    const card = settings.closest(".section")!;
    expect(card.querySelector("#import-cfg")).not.toBeNull(); // sanity: that is the Connection card
    // plan #92/#144: the hero line is the live auto-pick render, so the status mirror stays silent here
    expect(page.querySelector("#gateway-status")).toBeNull();
    expect(page.querySelector("#hero-exit")?.textContent).toContain("auto-selecting from 1 exit-node(s)");
    const hint = [...card.querySelectorAll("details.hint > summary")].find((s) => s.textContent === "how it works");
    expect(hint).not.toBeNull(); // the explanatory Hint stayed with the status lines
  });

  it("Routing mode + Transport sit in an open 'Advanced · applies at the next connect' details; the profile dropdown follows it", async () => {
    const page = await renderPage();
    const bar = page.querySelector("#connect-bar")!;
    const adv = page.querySelector("#route-mode")!.closest("details")!;
    expect(adv).not.toBeNull();
    expect(adv.open).toBe(true); // plan #144: settings are visible on first paint
    expect(adv.hasAttribute("open")).toBe(true);
    const summary = adv.querySelector("summary")!;
    expect(summary).not.toBeNull();
    expect(summary.textContent).toContain("Advanced");
    expect(summary.textContent).toContain("applies at the next connect");
    for (const id of ["#route-mode", "#route-mode-desc", "#transport-select"]) expect(adv.querySelector(id), id).not.toBeNull();
    const pick = page.querySelector("#profile-select-card")!; // plan #144: one dropdown on the right; settings stay left
    expect(bar.compareDocumentPosition(pick) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(adv.compareDocumentPosition(pick) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });

  it("the pending mode line renders inside the same collapsed block", async () => {
    // a live Full-tunnel session while Mesh only is stored → the #route-mode-pending line shows
    const page = await renderPage({ "/api/routing": { localSubnets: [], routeMode: "mesh", exitNodes: { default: "", rules: [] } } });
    const pending = page.querySelector("#route-mode-pending")!;
    expect(pending).not.toBeNull();
    const adv = pending.closest("details")!;
    expect(adv.querySelector("#route-mode")).not.toBeNull();
    expect(adv.querySelector("#transport-select")).not.toBeNull();
  });

  it("first run: no select in the bar, no Advanced block, one onboarding CTA", async () => {
    const page = await renderPage({ "/api/state": IDLE, "/api/profiles": NO_PROFILES });
    expect(page.querySelector("#gateway-select")).toBeNull(); // machine-wide lines wait for the first profile, bar included
    expect(page.querySelector(".conn-settings")).toBeNull();
    // plan #124: the DNS + Updates cards ride the page from the start and bring their own details — the sweep is about the settings block
    const stray = [...page.querySelectorAll("details")].filter((d) => !d.closest("#dns-card, #updates-card"));
    expect(stray).toEqual([]);
    const ctas = [...page.querySelectorAll("button")].filter((b) => b.textContent?.trim() === "import config");
    expect(ctas.map((b) => b.id)).toEqual(["profiles-empty-import"]);
  });
});
