// plan #125 C1 (task 06): the machine-wide Connection lines ("Routing mode", "Transport") are ONE rows-grid —
// the wrapper carries the kit class, each label is the row's htmlFor sibling (the wrapping label of plan
// route-mode-combobox is gone), and each control + its ApplyBadge sit in the shared .row-cell. That sibling
// markup IS the alignment: the label column is the grid's max-content track, so the controls start on one
// vertical whatever the label text is (jsdom has no layout — the geometry itself is screenshot-proved in the
// plan folder). The hint lines stay full-width .row-span rows; every id survives the restructure.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

const GATEWAY_BANDS = [
  { nodeId: "gw1", name: "office-gateway-frankfurt-primary-exit-node-01", overlayIp: "10.0.0.11" },
  { nodeId: "gw2", name: "lab", overlayIp: "10.0.0.12" },
];

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
});

const PLATFORM = { name: "Linux", apps: true, localExit: true };
const connected = { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: PLATFORM, gateways: [{ nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" }], routeMode: "full" };
const routing = { localSubnets: [], exitNodes: { default: "", rules: [], apps: [], domainOff: [], appOff: [] } };

async function boot(overrides: Record<string, unknown> = {}) {
  stubServer({ "/api/state": connected, "/api/routing": routing, ...overrides });
  const { view } = await renderAuthed();
  await settle();
  return view.container;
}

describe("connection settings (plan #146)", () => {
  it("Routing mode and Transport are segmented rows with their ApplyBadges", async () => {
    const c = await boot();
    const card = c.querySelector("#settings-card")!;
    expect(card).not.toBeNull();
    for (const [id, text] of [["route-mode", "Routing mode"], ["transport-select", "Transport"]] as const) {
      const control = c.querySelector(`#${id}`)!;
      expect(control.classList.contains("segmented")).toBe(true);
      expect(control.parentElement?.classList.contains("setting-control")).toBe(true);
      expect(control.parentElement?.querySelector(".apply-badge")?.getAttribute("data-apply")).toBe("next-connect");
      expect(card.textContent).toContain(text);
    }
    expect(c.querySelectorAll("#settings-card .setting")).toHaveLength(3);
  });

  it("the mode words live in the setting description", async () => {
    const c = await boot();
    const desc = c.querySelector("#route-mode-desc");
    expect(desc).not.toBeNull();
    expect(desc!.classList.contains("setting-desc")).toBe(true);
    expect(desc!.closest("#settings-card")).not.toBeNull();
  });
});

describe("traffic-rule bands share the grid contract (plan #125 C1)", () => {
  it("every .er-group-cell lays its controls out as direct grid cells: chevron | switch | name | meta | add", async () => {
    stubServer({
      "/api/state": { ...connected, gateways: GATEWAY_BANDS },
      "/api/routing": { localSubnets: [], exitNodes: { default: "", rules: [{ id: "r1", pattern: "a\\.com", gateway: "gw1" }], apps: [], domainOff: [], appOff: [] } },
    });
    history.replaceState(null, "", "/#/routing");
    const { view } = await renderAuthed();
    await settle();
    const c = view.container;
    const bands = [...c.querySelectorAll("#exit-rules .er-group-cell")];
    expect(bands.length).toBeGreaterThanOrEqual(2); // the two long/short-named gateway bands
    for (const cell of bands) {
      const kids = [...cell.children];
      expect(kids).toHaveLength(5); // no wrapper divs: the cells ARE the grid items
      expect(kids[0].tagName).toBe("BUTTON"); // fold chevron
      expect(kids[1].classList.contains("group-switch")).toBe(true); // the section switch
      expect(kids[2].classList.contains("er-gname")).toBe(true); // the 1fr name track
      expect(kids[3].classList.contains("er-gmeta")).toBe(true); // badges + count ride together
      expect(kids[4].tagName).toBe("BUTTON"); // "+ add rule" — the last track, shared across bands
      expect(kids[4].id).toMatch(/^add-rule-/);
    }
  });

  it("the add-app path row is a grid-toolbar: a .gt-fill input plus its button on fixed tracks", async () => {
    stubServer({
      "/api/state": { ...connected, gateways: [GATEWAY_BANDS[1]], platform: { name: "Linux", apps: true, localExit: true, appExitNodes: true, appPaths: true } },
      "/api/routing": { localSubnets: [], exitNodes: { default: "", rules: [], apps: [], domainOff: [], appOff: [] } },
      "/api/apps": { apps: [{ label: "Tool", package: "/usr/local/bin/tool" }] },
    });
    history.replaceState(null, "", "/#/routing");
    const { view } = await renderAuthed();
    await settle();
    act(() => (view.container.querySelector("#add-app-gw2") as HTMLButtonElement).click());
    const dlg = document.querySelector('[role="dialog"]')!;
    const input = dlg.querySelector<HTMLInputElement>("#add-app-path")!;
    expect(input.closest(".grid-toolbar")).not.toBeNull();
    expect(input.classList.contains("gt-fill")).toBe(true);
    const button = dlg.querySelector("#add-app-path-add")!;
    expect(button.parentElement).toBe(input.parentElement); // one toolbar, two cells
    fireEvent.change(input, { target: { value: "/usr/local/bin/tool" } });
    expect((dlg.querySelector("#add-app-path-add") as HTMLButtonElement).disabled).toBe(false);
  });
});

describe("hero + onboarding action tracks (plan #125 C2)", () => {
  it("the overlay-IP copy button is the line's own grid cell, not a flex sibling trailing the text", async () => {
    const c = await boot({ "/api/state": { ...connected, overlayIp: "10.77.0.1" } });
    const copy = c.querySelector("#hero-ip-copy");
    expect(copy, "the connected hero renders the overlay IP metric").not.toBeNull();
    const metric = copy!.closest(".metric");
    expect(metric, "the IP copy sits in its metric tile").not.toBeNull();
    expect(metric!.querySelector("#hero-ip")?.textContent).toBe("10.77.0.1");
    expect(metric!.textContent).toContain("Overlay IP");
  });

  it("first run: the import button keeps its slot next to the onboarding copy", async () => {
    const c = await boot({ "/api/profiles": { profiles: [] } });
    const box = c.querySelector("#profiles-empty");
    expect(box, "first-run onboarding block").not.toBeNull();
    expect(box!.classList.contains("profiles-empty")).toBe(true);
    const btn = c.querySelector("#profiles-empty-import");
    expect(btn!.parentElement).toBe(box); // direct action cell of the wrapper grid
    expect(box!.children).toHaveLength(3); // title | copy | action (plan #144 onboarding block)
  });
});
