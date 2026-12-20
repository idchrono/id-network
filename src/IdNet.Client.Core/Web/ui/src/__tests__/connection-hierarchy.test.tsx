// Plan #146: the Connection page uses the mock's hero + two-column settings composition. There is no
// ConnectBar; the hero owns the primary action and metrics, and the Exit-node picker lives in the left
// settings card together with the segmented Transport control.
import { cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { NO_PROFILES, renderAuthed, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const GATEWAYS = [{ nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" }];
const CONNECTED = { state: "connected", status: "connected", peers: [], appVersion: "1.0", gateways: GATEWAYS };
const IDLE = { state: "idle", status: "idle", peers: [], appVersion: "1.0" };

async function renderPage(overrides: Record<string, unknown> = {}) {
  stubServer({ "/api/state": CONNECTED, ...overrides });
  const { view } = await renderAuthed();
  return view.container.querySelector<HTMLElement>("#page-connection")!;
}

describe("Connection page hierarchy (plan #146)", () => {
  it("hero owns the primary action, metrics and route; the old ConnectBar is gone", async () => {
    const page = await renderPage();
    const hero = page.querySelector("#status-hero")!;
    expect(page.querySelector("#connect-bar")).toBeNull();
    expect(hero.querySelector("#toggle")).not.toBeNull();
    expect(hero.querySelector(".metrics")).not.toBeNull();
    expect(hero.querySelector("#hero-exit")).not.toBeNull();
    expect(hero.querySelector("#hero-run-diagnostics")).not.toBeNull();
    const settings = page.querySelector("#settings-card")!;
    expect(settings.querySelector("#gateway-select")).not.toBeNull();
    expect(settings.querySelector("#transport-select")).not.toBeNull();
    // the exit-node line speaks without the retired mode name (#165): help tooltip on the row, tunnel wording in the Hint
    expect([...settings.querySelectorAll<HTMLElement>("[title]")].map((e) => e.title)).toContain("Where unmatched traffic goes — traffic no row of the routing table claims");
    expect(settings.textContent).toContain("One ordered table decides");
    expect(page.querySelector("#hero-connect-error")).toBeNull();
  });

  it("settings sit left of the Profile card, which follows the hero in DOM order", async () => {
    const page = await renderPage();
    const settings = page.querySelector("#settings-card")!;
    const card = page.querySelector("#profile-card")!; // #351: the static ProfileCard replaced the profile dropdown
    expect(settings.compareDocumentPosition(card) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(page.querySelector("#transport-select")!.classList.contains("segmented")).toBe(true);
  });

  it("first run: no picker/settings, one onboarding CTA", async () => {
    const page = await renderPage({ "/api/state": IDLE, "/api/profiles": NO_PROFILES });
    expect(page.querySelector("#gateway-select")).toBeNull();
    expect(page.querySelector("#settings-card")).toBeNull();
    const ctas = [...page.querySelectorAll("button")].filter((b) => b.textContent?.trim() === "import config");
    expect(ctas.map((b) => b.id)).toEqual(["profiles-empty-import"]);
  });
});
