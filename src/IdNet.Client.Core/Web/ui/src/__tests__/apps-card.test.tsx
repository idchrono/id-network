// Per-app VPN allowlist card gating + behavior (plan android-web-ui-parity task 09, linux-per-app-split-tunnel task 07): the
// Connection page's #apps-card renders ONLY when /api/state.platform.apps === true (the host registered an app inventory — Android,
// Linux on cgroup v2), and without that flag the SPA must not even FETCH /api/apps (the route answers 404 there — the fetch itself
// is what the acceptance criterion pins away), whatever the platform name says. With the flag the card lists the enumerated apps
// with checkboxes reflecting routing.json's allowedApps slot, and toggling optimistically PUTs the whole list through the existing
// /api/routing contract. Wording/badges differ: Android applies every change at the next connect; Linux applies on/off at the next
// connect and edits-while-on live, and explains `idnet-client-linux run <id>` for terminal launches.
import { cleanup, fireEvent, render, waitFor } from "@testing-library/react";
import { createElement } from "react";
import { afterEach, describe, expect, it } from "vitest";
import App from "../App";
import { settle, stubServer } from "./fakeServer";

type FetchMock = ReturnType<typeof stubServer>;

afterEach(cleanup); // house pattern (no auto-cleanup configured): every test boots its own App into document.body

const androidState = { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: { name: "Android", apps: true } }; // PackageManager reports "Android"
const androidNoFlag = { ...androidState, platform: { name: "Android" } }; // the capability flag decides, not the OS name
const linuxState = { ...androidState, platform: { name: "Linux", apps: true } }; // cgroup v2 host: GET /api/apps answers
const linuxNoApps = { ...androidState, platform: { name: "Linux", apps: false } }; // e.g. cgroup v1 — no inventory registered
const windowsState = { ...androidState, platform: { name: "Windows" } }; // a desktop without the capability (flag absent)
const idleNoPlatform = { state: "idle", status: "idle", peers: [] }; // an old backend frame without any platform key
const apps = [
  { label: "Camera", package: "com.android.camera" },
  { label: "Chrome", package: "com.android.chrome" },
  { label: "Messages", package: "com.google.android.apps.messaging" },
];

// plan route-mode-selector: the card is the App split list — every boot stores that mode, so the capability flag alone decides below
async function boot(overrides: Record<string, unknown>): Promise<{ container: HTMLElement; fetchMock: FetchMock }> {
  const fetchMock = stubServer({ "/api/state": androidState, "/api/routing": { routeMode: "apps" }, ...overrides });
  const view = render(createElement(App));
  await waitFor(() => expect(view.container.querySelector("#app")).not.toBeNull());
  await settle();
  return { container: view.container, fetchMock };
}

const appsFetches = (fetchMock: FetchMock) => fetchMock.mock.calls.filter((c) => String(c[0]).split("?")[0] === "/api/apps");

describe("per-app allowlist card (gated on platform.apps)", () => {
  it.each([
    ["linux with apps: false", linuxNoApps],
    ["windows without the flag", windowsState],
    ["android without the flag", androidNoFlag],
    ["no platform info at all (old backend)", idleNoPlatform],
  ])("%s: renders NO card and never fetches /api/apps", async (_label, state) => {
    const { container, fetchMock } = await boot({ "/api/state": state });
    expect(container.querySelector("#apps-card")).toBeNull();
    expect(appsFetches(fetchMock)).toHaveLength(0);
  });

  it("linux with apps: true: lists menu apps, explains `run <id>`, shows next-connect AND live badges", async () => {
    const desktopApps = [
      { label: "Firefox", package: "firefox.desktop" },
      { label: "Terminal", package: "org.gnome.Terminal.desktop" },
    ];
    const { container, fetchMock } = await boot({ "/api/state": linuxState, "/api/apps": { apps: desktopApps }, "/api/routing": { routeMode: "apps", allowedApps: ["firefox.desktop"] } });
    const card = container.querySelector("#apps-card");
    expect(card).not.toBeNull();
    expect(appsFetches(fetchMock)).toHaveLength(1);
    expect((container.ownerDocument.getElementById("app-cb-firefox.desktop") as HTMLInputElement).checked).toBe(true);
    expect((container.ownerDocument.getElementById("app-cb-org.gnome.Terminal.desktop") as HTMLInputElement).checked).toBe(false);
    const text = card!.textContent!;
    expect(text).toContain("Apps from the application menu");
    expect(text).toContain("idnet-client-linux run <id>");
    expect(text).toContain("Turning the list on or off applies at the next connect; changing it while on applies live");
    expect(text).not.toContain("launcher icon"); // the Android wording stays Android's
    expect(card!.querySelector('[data-apply="next-connect"]')).not.toBeNull();
    expect(card!.querySelector('[data-apply="live"]')).not.toBeNull();
  });

  it("linux: editing the list while it is on toasts the live apply; emptying it warns that only the mesh stays reachable", async () => {
    const desktopApps = [
      { label: "Firefox", package: "firefox.desktop" },
      { label: "Terminal", package: "org.gnome.Terminal.desktop" },
    ];
    const { container } = await boot({ "/api/state": linuxState, "/api/apps": { apps: desktopApps }, "/api/routing": { routeMode: "apps", allowedApps: ["firefox.desktop"] } });
    const doc = container.ownerDocument;
    fireEvent.click(doc.getElementById("app-cb-org.gnome.Terminal.desktop")!); // 1 → 2 apps: list stays on
    await waitFor(() => expect(doc.body.textContent).toContain("2 apps will use the tunnel — their new connections switch within a few seconds"));
    fireEvent.click(doc.getElementById("app-cb-firefox.desktop")!); // 2 → 1
    fireEvent.click(doc.getElementById("app-cb-org.gnome.Terminal.desktop")!); // 1 → 0: list turned off
    await waitFor(() => expect(doc.body.textContent).toContain("no apps selected — the next connect reaches only the mesh, internet goes direct"));
    expect(container.querySelector("#apps-empty-warning")).not.toBeNull(); // and the card keeps saying so
  });

  it("android with apps: true keeps its wording and the single next-connect badge", async () => {
    const { container } = await boot({ "/api/apps": { apps }, "/api/routing": { routeMode: "apps", allowedApps: [] } });
    const card = container.querySelector("#apps-card");
    expect(card).not.toBeNull();
    expect(card!.textContent).toContain("Only apps with a launcher icon are listed.");
    expect(card!.textContent).toContain("Applies at the next connect.");
    expect(card!.textContent).not.toContain("idnet-client-linux");
    expect(card!.querySelector('[data-apply="next-connect"]')).not.toBeNull();
    expect(card!.querySelector('[data-apply="live"]')).toBeNull();
  });

  it("android: lists launchable apps with checkboxes reflecting the saved allowlist", async () => {
    const { container } = await boot({ "/api/apps": { apps }, "/api/routing": { routeMode: "apps", allowedApps: ["com.android.chrome"] } });
    const card = container.querySelector("#apps-card");
    expect(card).not.toBeNull();
    expect(card!.textContent).toContain("Chrome");
    expect((container.ownerDocument.getElementById("app-cb-com.android.chrome") as HTMLInputElement).checked).toBe(true);
    expect((container.ownerDocument.getElementById("app-cb-com.android.camera") as HTMLInputElement).checked).toBe(false);
    expect(card!.textContent).toContain("only 1 app routed through the VPN");
  });

  it("android: toggling PUTs the whole list via /api/routing and updates the summary optimistically", async () => {
    const { container, fetchMock } = await boot({ "/api/apps": { apps }, "/api/routing": { routeMode: "apps", allowedApps: [] } });
    fireEvent.click(container.ownerDocument.getElementById("app-cb-com.android.camera")!);
    await waitFor(() => {
      const put = fetchMock.mock.calls.find((c) => String(c[0]) === "/api/routing" && (c[1] as RequestInit)?.method === "PUT");
      expect(put).toBeDefined();
      expect(JSON.parse(String((put![1] as RequestInit).body))).toEqual({ allowedApps: ["com.android.camera"] });
    });
    expect((container.ownerDocument.getElementById("app-cb-com.android.camera") as HTMLInputElement).checked).toBe(true); // optimistic — already reflected
    expect(container.querySelector("#apps-card")!.textContent).toContain("only 1 app routed through the VPN");
  });

  it("android: a failed save reverts the checkbox so it never lies about state", async () => {
    const { container, fetchMock } = await boot({ "/api/apps": { apps }, "/api/routing": { routeMode: "apps", allowedApps: [] } });
    let refused = false;
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) => {
      if (String(path) === "/api/routing" && init?.method === "PUT" && !refused) {
        refused = true;
        return { status: 400, ok: false, statusText: "Bad Request", json: async () => ({ error: "nope" }) };
      }
      return { status: 200, ok: true, statusText: "OK", json: async () => ({}) };
    });
    fireEvent.click(container.ownerDocument.getElementById("app-cb-com.android.camera")!);
    await waitFor(() => expect((container.ownerDocument.getElementById("app-cb-com.android.camera") as HTMLInputElement).checked).toBe(false)); // reverted on failure
  });
});
