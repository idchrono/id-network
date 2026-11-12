// Plan leak-guard-desktop task 06 — the hero's blocked truth. While the OS leak guard stands and no session holds
// (`leakGuard && state !== "connected"`), #status states the felt truth — LAN only, retries continue, Disconnect
// restores — INSTEAD of the raw engine line. While the guard works (Connected) the hero changes NOTHING, and a frame
// without the flag (Android, guard-less hosts) renders exactly today's wording.
import { cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
});

const SENTENCE = "connection lost — internet stays blocked by the leak guard (LAN only); retries continue, press Disconnect to restore";
const frame = (over: Record<string, unknown>) => ({ state: "idle", status: "idle", peers: [], appVersion: "1.0", ...over });

async function heroStatus(state: Record<string, unknown>): Promise<{ status: string | null; facts: string | null; hero: HTMLElement }> {
  stubServer({ "/api/state": state });
  const { view } = await renderAuthed();
  const hero = view.container.querySelector("#status-hero") as HTMLElement;
  return { status: hero.querySelector("#status")?.textContent ?? null, facts: hero.querySelector("#hero-facts")?.textContent ?? null, hero };
}

describe("hero leak-guard truth", () => {
  it("armed + idle: the sentence replaces the plain idle line", async () => {
    const { status, facts, hero } = await heroStatus(frame({ leakGuard: true, status: "error: reconnect failed after 20 attempts — press Connect" }));
    expect(status).toBe("Connection lost");
    expect(facts).toBe(SENTENCE); // the engine's exhausted-budget promise never reaches the hero while the block stands
    expect(hero.textContent).not.toContain("press Connect");
  });

  it("armed + connecting: the sentence too — the dial rides behind the same block", async () => {
    const { status, facts } = await heroStatus(frame({ state: "connecting", status: "connecting to 203.0.113.9:7098…", leakGuard: true }));
    expect(status).toBe("Connecting…");
    expect(facts).toBe(SENTENCE);
  });

  it("armed + connected: the guard is silent — rendering matches today's", async () => {
    const { status, hero } = await heroStatus(frame({ state: "connected", status: "connected — 100.64.0.9", overlayIp: "100.64.0.9", leakGuard: true }));
    expect(status).toBe("Connected");
    expect(hero.textContent).not.toContain(SENTENCE);
  });

  it("no flag (guard-less host / after Disconnect): unchanged", async () => {
    const { status } = await heroStatus(frame({}));
    expect(status).toBe("Not connected");
  });

  it("flag false + idle: unchanged", async () => {
    const { status } = await heroStatus(frame({ leakGuard: false }));
    expect(status).toBe("Not connected");
  });
});
