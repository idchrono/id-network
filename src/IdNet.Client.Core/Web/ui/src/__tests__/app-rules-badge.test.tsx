// Plan #74 AC 3 — the App rules header carries ONE apply badge per host, not the old contradictory
// next-connect + live pair: a Linux / macOS host with apps gets a single live badge whose tooltip AND
// accessible name cover the nuance (edits reach new connections within seconds while the section is
// on; switching the section on/off applies at the next connect), while an Android / empty-assignment
// host keeps the single default next-connect badge. A host with no app list at all renders the
// inactive section — no badge, nothing there applies. Driven through the real AppGroupsEditor, on the
// same platform fixtures the app-groups suite uses (static per-exit-node sections since plan
// static-exit-node-groups — the assignments are flat {app,gateway} pairs, so an empty draft is `apps: []`).
import { act, cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

const GATEWAYS = [
  { nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" },
  { nodeId: "gw2", name: "amsterdam", overlayIp: "10.0.0.12" },
];
const LINUX = { name: "Linux", apps: true, localExit: true, appExitNodes: true }; // cgroup v2: apps + a node per app
const ANDROID10 = { name: "Android", apps: true, localExit: false, localExitReason: "VpnService routes are fixed at connect", appExitNodes: true };
const MACOS = { name: "macOS", apps: true, localExit: true, appExitNodes: true, appLocal: false, appLocalReason: "this device for app rules on macOS is awaiting verification on macOS 26", appPaths: true };
const WINDOWS_LIKE = { name: "Windows", localExit: true }; // no app flag: the section is inactive
const INVENTORY = [
  { label: "Firefox", package: "firefox.desktop" },
  { label: "Chromium", package: "chromium.desktop" },
];
const APPS = [{ app: "firefox.desktop", gateway: "gw1" }];
const DOMAIN = { default: "", rules: [{ id: "r1", pattern: "a\\.com", gateway: "gw1" }], domainOff: [] };

// Signs in on `platform` with `apps` saved and opens Routing (its default sub-tab: Traffic rules).
async function openAppRules(platform: unknown, apps: unknown[] = APPS) {
  stubServer({
    "/api/state": { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform, gateways: GATEWAYS, routeMode: "full" },
    "/api/routing": { localSubnets: [], routeMode: "full", exitNodes: { ...DOMAIN, apps, appOff: [] } },
    "/api/apps": { apps: INVENTORY },
  });
  const { view } = await renderAuthed();
  const c = view.container;
  act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
  await settle();
  return c;
}

const badgesIn = (c: HTMLElement) => [...c.querySelectorAll("#app-groups-editor .apply-badge")];

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

describe("App rules header — one apply badge per host (plan #74)", () => {
  it.each([
    ["Linux", LINUX],
    ["macOS", MACOS],
  ] as const)("%s with apps: exactly one live badge whose wording covers the section-switch nuance", async (_label, platform) => {
    const c = await openAppRules(platform);
    const bs = badgesIn(c);
    expect(bs).toHaveLength(1); // the old next-connect + live pair is gone
    const b = bs[0];
    expect(b.getAttribute("data-apply")).toBe("live");
    expect(b.className).toContain("apply-live"); // kind hooks keep working
    const title = b.getAttribute("title")!;
    expect(title).toContain("saved edits reach new connections within seconds"); // live while the section is on…
    expect(title).toContain("switching the section on or off applies at the next connect"); // …the switch nuance included
    expect(b.getAttribute("aria-label")).toBe("applies: " + title); // icon-only badge: the same words for screen readers
    expect(b.closest("h3")).toBe(c.querySelector("#app-groups-editor h3")); // it sits in the App rules header
    expect(b.querySelector("svg")).not.toBeNull(); // the kind glyph stays
  });

  it("Android with apps: exactly one next-connect badge with the existing next-connect wording", async () => {
    const c = await openAppRules(ANDROID10);
    const bs = badgesIn(c);
    expect(bs).toHaveLength(1);
    expect(bs[0].getAttribute("data-apply")).toBe("next-connect");
    expect(bs[0].getAttribute("title")).toBe("a live session keeps its current value — applies at the next connect");
    expect(bs[0].getAttribute("aria-label")).toBe("applies: next connect");
  });

  it("Android with no assignments yet: still exactly one next-connect badge", async () => {
    const c = await openAppRules(ANDROID10, []);
    expect(c.querySelector("#app-groups-empty")).not.toBeNull(); // the empty list — the badge rule does not change with it
    const bs = badgesIn(c);
    expect(bs).toHaveLength(1);
    expect(bs[0].getAttribute("data-apply")).toBe("next-connect");
    expect(bs[0].getAttribute("aria-label")).toBe("applies: next connect");
  });

  it("no app list on the host: the inactive section carries no apply badge", async () => {
    const c = await openAppRules(WINDOWS_LIKE, []);
    expect(c.querySelector("#app-groups-unavailable")).not.toBeNull();
    expect(badgesIn(c)).toHaveLength(0); // nothing here applies at all
  });
});
