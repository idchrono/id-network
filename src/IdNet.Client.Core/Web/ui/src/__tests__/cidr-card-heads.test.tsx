// Plan #102 dedupe (AC2): a CIDR card's collapsed summary names the list once — after opening, NO second identical
// heading sits above the editor (the retired SectionHead title twin), and the card keeps exactly one full explanation:
// the bottom Hint (the retired headHint restated it). Save stays where it was.
import { act, cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

const STATE = { state: "connected", status: "connected", peers: [], appVersion: "1.0", exitNode: true, routeMode: "full" }; // an exit-node device — both cards render
const ROUTING = { localSubnets: ["192.168.1.0/24", "10.0.0.0/8"], advertisedSubnets: ["192.168.50.0/24"], routeMode: "full" };

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
  localStorage.clear();
});

async function openRouting() {
  const { view } = await renderAuthed();
  act(() => (view.container.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
  await settle();
  return view.container;
}

describe("CIDR card heads (plan #102)", () => {
  it("the collapsed summary names the list and carries the apply badge; opening shows no second title and keeps save", async () => {
    stubServer({ "/api/state": STATE, "/api/routing": ROUTING });
    const c = await openRouting();
    const card = c.querySelector("#save-local-subnets")!.closest("section")!;
    const det = card.querySelector("details")!;
    const summary = det.querySelector("summary")!;
    expect(summary.textContent).toContain("local subnets: 2"); // the single name/state line
    expect(summary.querySelector(".apply-badge")?.getAttribute("data-apply")).toBe("next-connect"); // when it applies rides the summary

    act(() => {
      det.open = true; // page-polish precedent: jsdom summary-click behaviour is not the point here
    });
    expect(det.open).toBe(true);
    // no heading in the card names the list again (the SectionHead title is gone; the head renders actions only)
    for (const h of card.querySelectorAll("h2, h3")) expect(h.textContent, "second heading").not.toMatch(/local subnets/i);
    expect(card.contains(c.querySelector("#save-local-subnets"))).toBe(true); // save stays
    // one full explanation: the headHint twin is gone, the bottom Hint keeps its copy
    expect(card.textContent).not.toContain("LAN bypass in full-tunnel mode");
    expect(card.textContent).toContain("stays on this machine's physical interface even in full-tunnel mode");
  });

  it("advertised LANs: same shape — summary + badge once, save inside, no second title", async () => {
    stubServer({ "/api/state": STATE, "/api/routing": ROUTING });
    const c = await openRouting();
    const card = c.querySelector("#advertised-lans-card")!;
    const det = card.querySelector("details")!;
    const summary = det.querySelector("summary")!;
    expect(summary.textContent).toContain("advertised LANs: 1");
    expect(summary.querySelector(".apply-badge")?.getAttribute("data-apply")).toBe("re-register");
    act(() => {
      det.open = true;
    });
    for (const h of card.querySelectorAll("h2, h3")) expect(h.textContent, "second heading").not.toMatch(/advertised LANs/i);
    expect(card.contains(c.querySelector("#save-advertised-subnets"))).toBe(true);
    expect(card.textContent).not.toContain("other mesh devices route to them through here"); // the retired headHint
  });
});
