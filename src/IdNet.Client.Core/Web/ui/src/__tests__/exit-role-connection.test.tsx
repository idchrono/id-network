// Plan exit-node-role honesty (#181), task 08: under the exit ROLE the Connection page stops offering an exit TARGET —
// the ConnectBar picker and the settings row (control + status mirror) are gone (the role forwards, it never selects), while
// the hero's #chip-mode pins the role in EVERY state — idle included (task 01 made st.exitNode process-wide). Without the
// role there is no chip at all — the "Full tunnel" mode badge was retired (#165), only the transport chip stays — and the
// picker renders as today.
import { cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const GATEWAYS = [
  { nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" },
  { nodeId: "gw2", name: "amsterdam", overlayIp: "10.0.0.12" },
];

async function open(state: Record<string, unknown>) {
  stubServer({ "/api/state": { peers: [], appVersion: "1.0", gateways: GATEWAYS, ...state } });
  const { view } = await renderAuthed();
  return view.container;
}

const chip = (c: HTMLElement) => c.querySelector("#chip-mode");
const pickerCount = (c: HTMLElement) => c.querySelectorAll("#gateway-select").length; // the settings row's Exit node control is the page's one #gateway-select (#458: the old ConnectBar picker is retired)

describe("Connection page under the exit role", () => {
  it("role ON, idle — EXIT NODE chip pinned, no picker, no settings row", async () => {
    const c = await open({ state: "idle", status: "idle", exitNode: true });
    expect(chip(c)).not.toBeNull(); // the #181 pin: the role chip shows while IDLE — process fact, not session fact
    expect(chip(c)!.textContent).toBe("EXIT NODE");
    expect(pickerCount(c)).toBe(0);
    expect(c.querySelector("#settings-card")!.textContent).not.toContain("Exit node");
    expect(c.querySelector("#gateway-status")).toBeNull(); // the status mirror stays quiet under the role too
  });

  it("role ON, connected — chip pinned, picker still absent", async () => {
    const c = await open({ state: "connected", status: "connected", exitNode: true });
    expect(chip(c)!.textContent).toBe("EXIT NODE");
    expect(pickerCount(c)).toBe(0);
  });

  it("role OFF — picker present and no mode chip, idle and connected", async () => {
    const idle = await open({ state: "idle", status: "idle", exitNode: false });
    expect(chip(idle)).toBeNull(); // the retired "Full tunnel" badge (#165): a plain session shows no mode chip
    expect(pickerCount(idle)).toBeGreaterThan(0);

    cleanup();
    const up = await open({ state: "connected", status: "connected", exitNode: false });
    expect(chip(up)).toBeNull(); // not even while connected — the transport chip is the badge the state line keeps
    expect(up.querySelector("#status-hero .hero2-state")!.textContent).toContain("UDP");
    expect(pickerCount(up)).toBeGreaterThan(0);
  });
});
