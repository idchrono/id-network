// Plan #71 task 02: a connected session is named by the SESSION, not by the dropdown. GET /api/state carries the live session's
// profile label (`profile`, = the profile's name at connect time — the field the desktop host has always served); while a session
// is live the hero's #chip-server shows THAT value, and when the selection names a different profile the #toggle spells out the
// switch ("Connect with <selected name>", routed through doConnect) instead of the misleading "Disconnect". An idle frame — or a
// frame without the field — keeps the old selected-profile fallbacks.
import { act, cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

// Two profiles: "alpha" is selected (activeId), the live session belongs to "beta.srv:8787" — its stored name, like the host
// labels profiles by. The session frame is what /api/state answers while beta is connected.
const PROFILES = {
  profiles: [
    { id: "p1", name: "alpha", host: "alpha.example", tcpPort: 7443, udpPort: 7443 },
    { id: "p2", name: "beta.srv:8787", host: "beta.srv", tcpPort: 8787, udpPort: 8787 },
  ],
  activeId: "p1",
};
const LIVE = { state: "connected", status: "connected — 100.64.0.9", peers: [], appVersion: "1.0", profile: "beta.srv:8787" };
const IDLE = { state: "idle", status: "idle", peers: [], appVersion: "1.0" };

async function renderSession(state: Record<string, unknown> = LIVE) {
  const fetchMock = stubServer({ "/api/profiles": PROFILES, "/api/state": state });
  const { view, es } = await renderAuthed();
  const page = view.container.querySelector<HTMLElement>("#page-connection")!;
  return { fetchMock, page, es };
}

describe("the hero names the session profile (task 02)", () => {
  it("a live beta session with alpha selected: the chip shows the session's server, the toggle offers the switch", async () => {
    const { fetchMock, page } = await renderSession();
    expect(page.querySelector("#chip-server")?.textContent).toBe("beta.srv:8787");
    expect(page.querySelector<HTMLElement>("#toggle")?.textContent).toBe("Connect with alpha");
    // The click switches: POST /api/connect with the SELECTED profile — never the disconnect it no longer means.
    act(() => page.querySelector<HTMLButtonElement>("#toggle")!.click());
    await settle();
    const posts = fetchMock.mock.calls.filter(([path]) => path === "/api/connect");
    expect(posts).toHaveLength(1);
    expect(JSON.parse(String((posts[0][1] as RequestInit).body))).toEqual({ profileId: "p1" });
    expect(fetchMock.mock.calls.some(([path]) => path === "/api/disconnect")).toBe(false);
  });

  it("the disconnect frame falls back: the chip names the selection host:port, the toggle reads Connect", async () => {
    const { page, es } = await renderSession();
    expect(page.querySelector("#chip-server")?.textContent).toBe("beta.srv:8787");
    act(() => es.emit("state", IDLE)); // the SSE frame beta's session ended with
    expect(page.querySelector("#chip-server")?.textContent).toBe("alpha.example:7443");
    expect(page.querySelector<HTMLElement>("#toggle")?.textContent).toBe("Connect");
  });

  it("selection equal to the session label keeps Disconnect — no phantom switch offered", async () => {
    const { page } = await renderSession({ ...LIVE, profile: "alpha" });
    expect(page.querySelector("#chip-server")?.textContent).toBe("alpha"); // the live session's own name, as beta's was
    expect(page.querySelector<HTMLElement>("#toggle")?.textContent).toBe("Disconnect");
  });

  it("a live frame without profile (the null the desktop serializer drops) falls back with Disconnect", async () => {
    const { page } = await renderSession({ state: "connected", status: "connected — 100.64.0.9", peers: [], appVersion: "1.0" });
    expect(page.querySelector("#chip-server")?.textContent).toBe("alpha.example:7443");
    expect(page.querySelector<HTMLElement>("#toggle")?.textContent).toBe("Disconnect");
  });
});
