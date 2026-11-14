// Plan lan-direct #178: the Devices list badges every same-subnet peer with LAN (shown even under direct=off — it is a
// reachability fact, not a traffic mode), and the badge's tooltip says whether the direct path is actually carrying
// traffic. Relay-only peers stay clean.
import { cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const LAN_STATE = {
  state: "connected",
  status: "connected",
  appVersion: "1.0",
  peers: [
    { nodeId: "aa11", name: "nas-lan", overlayIp: "10.77.0.2", online: true, sameSubnet: true, directActive: true },
    { nodeId: "bb22", name: "laptop-lan", overlayIp: "10.77.0.3", online: true, sameSubnet: true },
    { nodeId: "cc33", name: "vps-relay", overlayIp: "10.77.0.4", online: true },
  ],
};

async function openDevices() {
  stubServer({ "/api/state": LAN_STATE });
  const { view } = await renderAuthed();
  fireEvent.click(view.container.querySelector<HTMLElement>('[data-page="firewall"]')!);
  await settle();
  return view;
}

function badgeFor(view: { container: HTMLElement }, peerName: string): HTMLElement | null {
  const row = [...view.container.querySelectorAll("#peers tbody tr")].find((r) => r.textContent?.includes(peerName));
  const badge = [...(row?.querySelectorAll<HTMLElement>("td.name .badge") ?? [])].find((b) => b.textContent === "LAN");
  return badge ?? null;
}

describe("Devices list: LAN badge (plan lan-direct #178)", () => {
  it("badges both same-subnet peers and leaves the relay peer clean", async () => {
    const view = await openDevices();
    const badges = [...view.container.querySelectorAll("#peers .badge")].filter((b) => b.textContent === "LAN");
    expect(badges).toHaveLength(2); // nas-lan + laptop-lan; vps-relay never grows one
    expect(badgeFor(view, "nas-lan")?.textContent).toBe("LAN");
    expect(badgeFor(view, "laptop-lan")?.textContent).toBe("LAN");
    const relayRow = [...view.container.querySelectorAll("#peers tbody tr")].find((r) => r.textContent?.includes("vps-relay"))!;
    expect([...relayRow.querySelectorAll(".badge")].some((b) => b.textContent === "LAN")).toBe(false);
  });

  it("the tooltip tells a pinned direct path from a merely local peer", async () => {
    const view = await openDevices();
    expect(badgeFor(view, "nas-lan")?.getAttribute("title")).toBe("same local network — direct path active");
    expect(badgeFor(view, "laptop-lan")?.getAttribute("title")).toBe("same local network");
  });
});
