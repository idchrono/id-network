// issue #271: the header staleness flag. The stamp pair on the /api/state frame decides everything — the badge shows only
// when the client is STRICTLY older, presses land on the Connection page at the updates card, and a missing or dev-shaped
// stamp stays silent with no console noise. The retired nav "new" chip stays retired (pinned by page-menu.test) — the
// offer-driven surfaces are untouched here; only the stamp-driven flag is tested.
import { act, cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  history.replaceState(null, "", "/");
});

const OLD = { appVersion: "2026.11.16.001945", serverVersion: "2026.11.18.222915" }; // the #271 field pair

async function boot(extra: Record<string, unknown> = {}, hash = "/") {
  stubServer({ "/api/state": { state: "connected", status: "connected", peers: [], ...extra } });
  history.replaceState(null, "", hash);
  const { view } = await renderAuthed();
  await settle();
  return view.container;
}

const warnInVer = (c: HTMLElement) => c.querySelector("#ver .badge.warn");

// The press defers its scroll one animation frame so the page switch commits first; flush that frame rather than race it.
const flushFrame = () => act(async () => void (await new Promise<void>((r) => requestAnimationFrame(() => r()))));

describe("the header staleness flag (issue #271)", () => {
  it("a client strictly older than its server flags next to the version line, with an explaining title", async () => {
    const c = await boot(OLD);
    const badge = warnInVer(c);
    expect(badge).not.toBeNull();
    expect(badge!.getAttribute("title")).toContain("older than its server");
  });

  it("pressing the badge lands on the Connection page at the updates card and scrolls it into view", async () => {
    const c = await boot(OLD, "/#/routing"); // a page other than Connection — the press has somewhere to land
    expect(c.querySelector("#page-connection")!.classList.contains("hidden")).toBe(true);
    const card = c.querySelector("#updates-card") as HTMLElement & { scrollIntoView?: unknown };
    const spy = vi.fn();
    card.scrollIntoView = spy; // jsdom ships none
    act(() => (c.querySelector("#ver .stale-flag") as HTMLButtonElement).click());
    // The scroll waits for the commit: synchronously after the press nothing has scrolled yet — a call here would run
    // against the still-hidden #page-connection and be a no-op in a real browser.
    expect(spy).not.toHaveBeenCalled();
    await flushFrame();
    expect(c.querySelector("#page-connection")!.classList.contains("hidden")).toBe(false);
    expect(spy).toHaveBeenCalledTimes(1);
  });

  it("equal stamps, or a client NEWER than its server — no flag", async () => {
    cleanup();
    const eq = await boot({ appVersion: "2026.11.18.222915", serverVersion: "2026.11.18.222915" });
    expect(warnInVer(eq)).toBeNull();
    cleanup();
    const newer = await boot({ appVersion: "2026.11.18.222915", serverVersion: "2026.11.16.001945" });
    expect(warnInVer(newer)).toBeNull();
  });

  it("a missing serverVersion or a dev-shaped stamp never flags and never logs", async () => {
    const errSpy = vi.spyOn(console, "error").mockImplementation(() => {});
    const warnSpy = vi.spyOn(console, "warn").mockImplementation(() => {});
    cleanup();
    const noServer = await boot({ appVersion: "2026.11.16.001945" }); // never connected: no serverVersion yet
    expect(warnInVer(noServer)).toBeNull();
    cleanup();
    const dev = await boot({ appVersion: "2026.10.20-1a2b3c", serverVersion: "2026.11.18.222915" });
    expect(warnInVer(dev)).toBeNull();
    cleanup();
    const old = await boot(OLD); // and a genuine flag adds no console noise either
    expect(warnInVer(old)).not.toBeNull();
    expect(errSpy).not.toHaveBeenCalled();
    expect(warnSpy).not.toHaveBeenCalled();
  });

  it("the ☰ compact footer carries the same flag while stale", async () => {
    const c = await boot(OLD);
    act(() => (c.querySelector(".page-menu-toggle") as HTMLButtonElement).click());
    await settle();
    const footer = document.querySelector(".page-menu-footer");
    expect(footer).not.toBeNull();
    expect(footer!.querySelector(".badge.warn")).not.toBeNull();
  });

  it("a standing update offer keeps the flag (stamp-driven) — the offer path stays separate", async () => {
    stubServer({
      "/api/state": { state: "connected", status: "connected", peers: [], ...OLD },
      "/api/update": { state: "update-available", version: "2026.11.18.222915", url: "https://x/y.zip", autoUpdate: false, source: "https://x/downloads/" },
    });
    const { view } = await renderAuthed();
    await settle();
    expect(warnInVer(view.container)).not.toBeNull();
  });
});
