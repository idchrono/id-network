// Plan lan-direct #178: the Devices list badges every same-subnet peer with LAN (shown even under direct=off — it is a
// reachability fact, not a traffic mode), and the badge's tooltip says whether the direct path is actually carrying
// traffic. Relay-only peers stay clean. Plan tcp-badge #186: the badge greys when either side is on the tcp transport —
// a direct path is impossible by design there ("direct needs UDP on both sides").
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
    { nodeId: "dd44", name: "desk-tcp", overlayIp: "10.77.0.5", online: true, sameSubnet: true, directEligible: false }, // #186: a tcp-side peer — grey badge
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
  it("badges every same-subnet peer and leaves the relay peer clean", async () => {
    const view = await openDevices();
    const badges = [...view.container.querySelectorAll("#peers .badge")].filter((b) => b.textContent === "LAN");
    expect(badges).toHaveLength(3); // nas-lan + laptop-lan + desk-tcp (#186 grey); vps-relay never grows one — req 3: cross-subnet stays badge-less
    expect(badgeFor(view, "nas-lan")?.textContent).toBe("LAN");
    expect(badgeFor(view, "laptop-lan")?.textContent).toBe("LAN");
    expect(badgeFor(view, "desk-tcp")?.textContent).toBe("LAN");
    const relayRow = [...view.container.querySelectorAll("#peers tbody tr")].find((r) => r.textContent?.includes("vps-relay"))!;
    expect([...relayRow.querySelectorAll(".badge")].some((b) => b.textContent === "LAN")).toBe(false);
  });

  it("the tooltip tells a pinned direct path from a merely local peer", async () => {
    const view = await openDevices();
    expect(badgeFor(view, "nas-lan")?.getAttribute("title")).toBe("same local network — direct path active");
    expect(badgeFor(view, "laptop-lan")?.getAttribute("title")).toBe("same local network");
  });

  // Plan tcp-badge #186: the tone and tooltip follow directEligible — green while both sides are UDP, grey on a tcp side.
  it("greys the badge when a tcp side rules out a direct path", async () => {
    const view = await openDevices();
    const grey = badgeFor(view, "desk-tcp")!;
    expect(grey.getAttribute("title")).toBe("same local network — direct needs UDP on both sides");
    expect(grey.className).not.toContain("accent"); // the neutral base look — no tone class
    const green = badgeFor(view, "nas-lan")!;
    expect(green.className).toContain("accent"); // udp+udp keeps the accent badge (req 1: unchanged)
  });

  it("an absent directEligible reads as eligible (old payloads keep the green badge)", async () => {
    const view = await openDevices();
    expect(badgeFor(view, "laptop-lan")!.className).toContain("accent"); // fixture peer carries no directEligible key at all
  });
});
