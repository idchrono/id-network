// Per-app VPN allowlist card gating + behavior (plan android-web-ui-parity task 09): the Connection page's #apps-card renders ONLY
// when /api/state.platform.name === "android", and on every other platform the SPA must not even FETCH /api/apps (the route answers
// 404 on desktop — the fetch itself is what the acceptance criterion pins away). On Android the card lists the enumerated apps with
// checkboxes reflecting routing.json's allowedApps slot, and toggling optimistically PUTs the whole list through the existing
// /api/routing contract.
import { cleanup, fireEvent, render, waitFor } from "@testing-library/react";
import { createElement } from "react";
import { afterEach, describe, expect, it } from "vitest";
import App from "../App";
import { settle, stubServer } from "./fakeServer";

type FetchMock = ReturnType<typeof stubServer>;

afterEach(cleanup); // house pattern (no auto-cleanup configured): every test boots its own App into document.body

const androidState = { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: { name: "Android" } }; // PackageManager reports "Android"
const linuxState = { ...androidState, platform: { name: "Linux" } };
const idleNoPlatform = { state: "idle", status: "idle", peers: [] }; // an old backend frame without any platform key
const apps = [
  { label: "Camera", package: "com.android.camera" },
  { label: "Chrome", package: "com.android.chrome" },
  { label: "Messages", package: "com.google.android.apps.messaging" },
];

async function boot(overrides: Record<string, unknown>): Promise<{ container: HTMLElement; fetchMock: FetchMock }> {
  const fetchMock = stubServer({ "/api/state": androidState, ...overrides });
  const view = render(createElement(App));
  await waitFor(() => expect(view.container.querySelector("#app")).not.toBeNull());
  await settle();
  return { container: view.container, fetchMock };
}

describe("per-app allowlist card (android-only surface)", () => {
  it("desktop platform: renders NO card and never fetches /api/apps", async () => {
    const { container, fetchMock } = await boot({ "/api/state": linuxState });
    expect(container.querySelector("#apps-card")).toBeNull();
    expect(fetchMock.mock.calls.filter((c) => String(c[0]).split("?")[0] === "/api/apps")).toHaveLength(0);
  });

  it("no platform info at all (old backend): same — no card, no fetch", async () => {
    const { container, fetchMock } = await boot({ "/api/state": idleNoPlatform });
    expect(container.querySelector("#apps-card")).toBeNull();
    expect(fetchMock.mock.calls.filter((c) => String(c[0]).split("?")[0] === "/api/apps")).toHaveLength(0);
  });

  it("android: lists launchable apps with checkboxes reflecting the saved allowlist", async () => {
    const { container } = await boot({ "/api/apps": { apps }, "/api/routing": { allowedApps: ["com.android.chrome"] } });
    const card = container.querySelector("#apps-card");
    expect(card).not.toBeNull();
    expect(card!.textContent).toContain("Chrome");
    expect((container.ownerDocument.getElementById("app-cb-com.android.chrome") as HTMLInputElement).checked).toBe(true);
    expect((container.ownerDocument.getElementById("app-cb-com.android.camera") as HTMLInputElement).checked).toBe(false);
    expect(card!.textContent).toContain("only 1 app routed through the VPN");
  });

  it("android: toggling PUTs the whole list via /api/routing and updates the summary optimistically", async () => {
    const { container, fetchMock } = await boot({ "/api/apps": { apps }, "/api/routing": { allowedApps: [] } });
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
    const { container, fetchMock } = await boot({ "/api/apps": { apps }, "/api/routing": { allowedApps: [] } });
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
