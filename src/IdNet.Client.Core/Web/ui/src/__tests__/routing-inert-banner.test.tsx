// Plan #74 (Routing dedupe + hierarchy flip) against the real App wiring and store: the inert reason shows ONCE on the Routing page —
// the page-level #routing-inert banner — while every gated control keeps disabling itself locally. Pinned here: the Mesh-only frame has
// exactly one inert line across all three (always-mounted) routingSub panels, with zero #app-groups-inert / #exit-rules-inert /
// #capture-inert / #dns-obs-inert copies; the Android host reason lands in the SAME banner; the Full-tunnel frame shows none of them;
// the disabled Traffic-rules Save states its Mesh-only reason in a visible line under the bar (tooltip kept); and the sub-tab Section
// renders ABOVE the collapsed Local subnets / Advertised LANs cards.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { MESH_ONLY_HINT } from "../pages/connection/meshOnly";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const GATEWAYS = [{ nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" }];
const PLATFORM_ALL = { name: "Linux", apps: true, localExit: true };
const ANDROID = { name: "Android", apps: true, localExit: false, localExitReason: "VpnService routes are fixed at connect" };
const ANDROID_WHY = "domain rules are not available on Android — VpnService routes are fixed at connect; rules are kept, not applied";
const MESH_SAVE_REASON = "mesh only — traffic rules are kept, not applied; switch to Full tunnel to save them";
const OLD_IDS = ["#app-groups-inert", "#exit-rules-inert", "#capture-inert", "#dns-obs-inert"];

const connected = (extra: Record<string, unknown> = {}) => ({ state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: PLATFORM_ALL, gateways: GATEWAYS, routeMode: "full", ...extra });
const routing = (extra: Record<string, unknown> = {}) => ({
  localSubnets: [],
  exitNodes: { default: "", groups: [{ name: "G", gateway: "gw1" }], rules: [{ id: "r1", pattern: "a\\.com", gateway: "gw1", group: "G" }] },
  ...extra,
});

async function openRouting(state: Record<string, unknown>, rt: Record<string, unknown>) {
  stubServer({ "/api/state": state, "/api/routing": rt });
  const { view } = await renderAuthed();
  const c = view.container;
  act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
  await settle();
  return c;
}

describe("Routing page: one inert banner (plan #74)", () => {
  it("mesh only: exactly ONE inert line on the page across all three sub-tabs, zero per-section copies", async () => {
    const c = await openRouting(connected(), routing({ routeMode: "mesh" }));
    const check = () => {
      const page = c.querySelector("#page-routing")!;
      expect(page.querySelectorAll("#routing-inert")).toHaveLength(1);
      expect(OLD_IDS.filter((id) => page.querySelector(id))).toEqual([]);
      // the hint text itself occurs exactly once in the page — no section repeats it in any wording
      expect((page.textContent || "").split(MESH_ONLY_HINT).length - 1).toBe(1);
    };
    check(); // Traffic rules, the default sub
    for (const sub of ["dns", "capture", "rules"]) {
      act(() => (c.querySelector(`#subtab-${sub}`) as HTMLButtonElement).click()); // the panels stay mounted — sweep every view
      await settle();
      check();
    }
    expect(c.querySelector("#save-traffic-rules-reason")?.textContent).toBe(MESH_SAVE_REASON); // the bar's own reason line — not the hint, a different line with a different job
  });

  it("mesh only: the disabled Save states its reason in a visible line under the bar; the tooltip stays", async () => {
    stubServer({ "/api/state": connected(), "/api/routing": routing({ routeMode: "full" }) });
    const { view } = await renderAuthed();
    const c = view.container;
    act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    await settle();
    act(() => (c.querySelector("#exit-rules tr.er-group button[aria-expanded]") as HTMLButtonElement).click()); // unfold, then a real edit — the draft is dirty
    fireEvent.change(c.querySelector("#exit-rules .er-pattern")!, { target: { value: "z\\.com" } });
    expect(c.querySelector<HTMLButtonElement>("#save-traffic-rules")!.disabled).toBe(false);

    act(() => (c.querySelector('[data-page="connection"]') as HTMLButtonElement).click()); // switch the mode the way the user does
    fireEvent.change(c.querySelector("#route-mode")!, { target: { value: "mesh" } });
    await settle();
    act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    await settle();

    const save = c.querySelector<HTMLButtonElement>("#save-traffic-rules")!;
    expect(save.disabled).toBe(true); // dirty, yet Mesh only blocks the save
    expect(save.title).toBe(MESH_SAVE_REASON); // tooltip kept
    const line = c.querySelector("#save-traffic-rules-reason")!;
    expect(line.textContent).toBe(MESH_SAVE_REASON);
    expect(line.classList.contains("dim")).toBe(true);
    expect(line.closest("#traffic-rules-bar")).toBeNull(); // a line UNDER the bar, not inside the heading
  });

  it("full tunnel on a capable host (control): no banner anywhere", async () => {
    const c = await openRouting(connected(), routing({ routeMode: "full" }));
    const page = c.querySelector("#page-routing")!;
    expect(page.querySelector("#routing-inert")).toBeNull();
    expect(OLD_IDS.filter((id) => page.querySelector(id))).toEqual([]);
    expect(page.textContent || "").not.toContain(MESH_ONLY_HINT);
    expect(page.querySelector("#save-traffic-rules-reason")).toBeNull();
  });

  it("full tunnel without per-destination routing (Android): the host's own reason lands in the same single banner", async () => {
    const c = await openRouting(connected({ platform: ANDROID }), routing({ routeMode: "full" }));
    const page = c.querySelector("#page-routing")!;
    const banners = page.querySelectorAll("#routing-inert");
    expect(banners).toHaveLength(1);
    expect(banners[0]!.textContent).toBe(ANDROID_WHY);
    expect(OLD_IDS.filter((id) => page.querySelector(id))).toEqual([]);
  });

  it("the sub-tab Section renders above the collapsed Local subnets / Advertised LANs cards", async () => {
    const c = await openRouting(connected({ exitNode: true }), routing({ routeMode: "full" }));
    const page = c.querySelector("#page-routing")!;
    const subtabs = c.querySelector("#subtab-rules")!.closest("section")!;
    const cards = [...page.querySelectorAll(":scope > section > details")];
    expect(cards).toHaveLength(2); // Local subnets + Advertised LANs, each a closed-by-default <details>
    for (const card of cards) expect(subtabs.compareDocumentPosition(card) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });
});
