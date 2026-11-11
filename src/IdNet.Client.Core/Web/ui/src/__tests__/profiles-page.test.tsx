// Plan #144: the Profiles page owns management; Connection owns the one profile pick. This test drives
// the real shell to the new route and checks the presentational dropdown separately.
import { cleanup, fireEvent, render } from "@testing-library/react";
import { createElement } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { Profile } from "../types";
import ProfileSelect from "../pages/connection/ProfileSelect";
import { renderAuthed, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
});

const PROFILES = {
  profiles: [
    { id: "p1", name: "home", host: "mesh.example.net", tcpPort: 7443, udpPort: 51820, serverPubHex: "ab".repeat(32), network: "corp" },
    { id: "p2", name: "lab", host: "10.0.0.5", tcpPort: 8443, udpPort: 8443, serverPubHex: null },
  ],
  activeId: "p1",
};

describe("Profiles page (plan #144)", () => {
  it("the nav opens #/profiles and renders management cards with statuses, no second pick", async () => {
    stubServer({ "/api/profiles": PROFILES, "/api/state": { state: "connected", status: "connected", peers: [], appVersion: "1", profile: "home" } });
    const { view } = await renderAuthed();
    fireEvent.click(view.container.querySelector<HTMLButtonElement>('[data-page="profiles"]')!);
    const page = view.container.querySelector("#page-profiles")!;
    expect(page.classList.contains("hidden")).toBe(false);
    expect(page.querySelectorAll(".profile-manage-card")).toHaveLength(2);
    expect(page.querySelector(".profile-manage-card.selected .pm-name")?.textContent).toBe("home");
    expect(page.querySelectorAll("#page-profiles select")).toHaveLength(0); // the dropdown is Connection's
    expect(page.querySelector("#profile-p1")?.textContent).toContain("In use");
    expect(page.querySelector("#profile-p2")?.textContent).toContain("no server key — re-import");
  });

  it("the page offers one import entry point and opens the import dialog", async () => {
    stubServer({ "/api/profiles": PROFILES });
    const { view } = await renderAuthed();
    fireEvent.click(view.container.querySelector<HTMLButtonElement>('[data-page="profiles"]')!);
    const page = view.container.querySelector("#page-profiles")!;
    const imports = [...page.querySelectorAll("button")].filter((b) => /import config/i.test(b.textContent || ""));
    expect(imports).toHaveLength(1);
    fireEvent.click(imports[0]);
    expect(document.querySelector('[role="dialog"]')?.textContent).toContain("Import device");
  });

  it("the Connection dropdown is the one pick and reports the chosen id", () => {
    const onSelect = vi.fn();
    render(createElement(ProfileSelect, { profiles: PROFILES.profiles as Profile[], activeId: "p2", connected: true, liveName: "home", onSelect, onManage: () => {} }));
    const select = document.querySelector<HTMLSelectElement>("#profile-select")!;
    expect(select).not.toBeNull();
    expect(document.querySelectorAll("select")).toHaveLength(1);
    expect(select.value).toBe("p2");
    fireEvent.change(select, { target: { value: "p1" } });
    expect(onSelect).toHaveBeenCalledWith("p1");
    expect(document.querySelector(".profile-select-card .profiles-note")?.textContent).toContain("live session uses home");
  });
});
