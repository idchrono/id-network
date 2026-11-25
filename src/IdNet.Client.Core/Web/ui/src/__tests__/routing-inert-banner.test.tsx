// Plan #74 (Routing dedupe + hierarchy flip) against the real App wiring and store: the inert reason shows ONCE on the Routing page —
// the page-level #routing-inert banner. Pinned here: a host without per-destination routing has exactly one inert line across
// both (always-mounted) routingSub panels, with zero #app-groups-inert / #exit-rules-inert / #dns-obs-inert copies (the retired
// per-section hints), and a capable host shows none of them; the sub-tab
// Section renders ABOVE the collapsed Local subnets card.
import { act, cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const GATEWAYS = [{ nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" }];
const PLATFORM_ALL = { name: "Linux", apps: true, localExit: true };
const ANDROID = { name: "Android", apps: true, localExit: false, localExitReason: "VpnService routes are fixed at connect" };
const ANDROID_WHY = "domain and ip rows are not applied on Android — VpnService routes are fixed at connect; they are kept for the next capable session, app rows still steer the tunnel";
const OLD_IDS = ["#app-groups-inert", "#exit-rules-inert", "#dns-obs-inert"];

const connected = (extra: Record<string, unknown> = {}) => ({ state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: PLATFORM_ALL, gateways: GATEWAYS, ...extra });
const routing = (extra: Record<string, unknown> = {}) => ({
  localSubnets: [],
  exitNodes: { default: "", groups: [{ name: "G", gateway: "gw1" }], rules: [{ id: "r1", pattern: "a\\.com", gateway: "gw1", group: "G" }] },
  ...extra,
});

async function openRouting(state: Record<string, unknown>, rt: Record<string, unknown> = routing()) {
  stubServer({ "/api/state": state, "/api/routing": rt });
  const { view } = await renderAuthed();
  const c = view.container;
  act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
  await settle();
  return c;
}

describe("Routing page: one inert banner (plan #74)", () => {
  it("a host without per-destination routing: exactly ONE inert line across all three sub-tabs, zero per-section copies", async () => {
    const c = await openRouting(connected({ platform: ANDROID }));
    const check = () => {
      const page = c.querySelector("#page-routing")!;
      expect(page.querySelectorAll("#routing-inert")).toHaveLength(1);
      expect(OLD_IDS.filter((id) => page.querySelector(id))).toEqual([]);
      // the hint text itself occurs exactly once in the page — no section repeats it in any wording
      expect((page.textContent || "").split(ANDROID_WHY).length - 1).toBe(1);
    };
    check(); // Traffic rules, the default sub
    for (const sub of ["dns", "rules"]) {
      act(() => (c.querySelector(`#subtab-${sub}`) as HTMLButtonElement).click()); // the panels stay mounted — sweep every view
      await settle();
      check();
    }
  });

  it("a capable host (control): no banner anywhere", async () => {
    const c = await openRouting(connected());
    const page = c.querySelector("#page-routing")!;
    expect(page.querySelector("#routing-inert")).toBeNull();
    expect(OLD_IDS.filter((id) => page.querySelector(id))).toEqual([]);
  });

  it("the traffic policy strip renders above the sub-tab strip (plan one-routing-table #283)", async () => {
    const c = await openRouting(connected());
    const page = c.querySelector("#page-routing")!;
    const strip = page.querySelector(".ui-summary-strip")!;
    const subtabs = c.querySelector("#subtab-rules")!.closest("section")!;
    expect(strip.compareDocumentPosition(subtabs) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy(); // strip first, editor below
    expect(page.textContent).toContain("by block rows"); // the Refused tile speaks the block-row law
  });
});
