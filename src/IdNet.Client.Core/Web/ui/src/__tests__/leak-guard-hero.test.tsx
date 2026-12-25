// Plan leak-guard-desktop task 06 — the hero's blocked truth. While the OS leak guard stands and no session holds
// (`leakGuard && state !== "connected"`), #status states the felt truth — LAN only, retries continue, Disconnect
// restores — INSTEAD of the raw engine line. Issue #456: the badge, the restore button and the LAN-only route key on
// the GUARD (`st.leakGuard`), not on the error state — the host rewrites the engine's "error: … press Connect" line
// while the block stands, so `err` is false exactly in the blocked idle state. A guard-less host's error frame reads
// as lost ("Connection lost", "Retry now") with a plain "Disconnect" and the direct route — nothing is blocked.
// While the guard works (Connected) the hero changes NOTHING, and a frame without the flag renders today's wording.
import { act, cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
});

const SENTENCE = "connection lost — internet stays blocked by the leak guard (LAN only); retries continue, press Disconnect to restore";
const frame = (over: Record<string, unknown>) => ({ state: "idle", status: "idle", peers: [], appVersion: "1.0", ...over });

// The host's projected status for the standing block (DesktopApp's projection over the engine's exhausted-budget
// "press Connect" line) — the frame the blocked idle state really carries.
const PROJECTED = "leak guard active — internet blocked, retrying";
const EXHAUSTED = "error: reconnect failed after 20 attempts — press Connect";

async function render(state: Record<string, unknown>) {
  const fetchMock = stubServer({ "/api/state": state });
  const { view, es } = await renderAuthed();
  const hero = () => view.container.querySelector("#status-hero") as HTMLElement;
  const badge = () => [...hero().querySelectorAll(".badge")].find((b) => b.textContent === "Leak guard active") ?? null;
  const ghost = () => hero().querySelector(".btn-ghost") as HTMLButtonElement | null;
  const toggle = () => hero().querySelector("#toggle") as HTMLButtonElement;
  const route = () => hero().querySelector("#hero-exit") as HTMLElement | null;
  const posts = (path: string) => fetchMock.mock.calls.filter(([p, init]) => p === path && (init as RequestInit | undefined)?.method === "POST").length;
  return { view, es, hero, badge, ghost, toggle, route, posts };
}

describe("hero leak-guard truth", () => {
  it("armed + idle with the host's projected status shows the badge, the restore button and the LAN-only route", async () => {
    const { hero, badge, ghost, toggle, route, posts } = await render(frame({ leakGuard: true, status: PROJECTED }));
    expect(hero().querySelector("#status")?.textContent).toBe("Connection lost");
    expect(hero().querySelector("#hero-facts")?.textContent).toBe(SENTENCE); // the engine's exhausted-budget promise never reaches the hero while the block stands
    expect(hero().textContent).not.toContain("press Connect");
    expect(badge()).not.toBeNull(); // #456: keyed on the guard, not on `err` — the projected status is not an error state
    expect(ghost()?.textContent).toBe("Disconnect & restore internet");
    expect(route()?.textContent).toContain("LAN only");
    expect(route()?.textContent).toContain("internet blocked by the leak guard");
    expect(toggle().textContent).toBe("Retry now");
    // #456 AC: the press rides POST /api/disconnect exactly like the connected session's
    act(() => ghost()!.click());
    await settle();
    expect(posts("/api/disconnect")).toBe(1);
  });

  it("unverified lift: the idle frame after the press keeps the badge and the button (#349 keeps leakGuard true)", async () => {
    const { es, badge, ghost, route } = await render(frame({ leakGuard: true, status: PROJECTED }));
    act(() => es.emit("state", frame({ leakGuard: true, status: "disconnected" })));
    expect(badge()).not.toBeNull(); // the removal did not verify — the block may still stand, the hero keeps saying so
    expect(ghost()?.textContent).toBe("Disconnect & restore internet");
    expect(route()?.textContent).toContain("LAN only");
  });

  it("guard-less host: the engine's error frame reads as lost — no badge, a plain 'Disconnect', the direct route", async () => {
    const { hero, badge, ghost, toggle, route } = await render(frame({ leakGuard: false, status: EXHAUSTED }));
    expect(hero().querySelector("#status")?.textContent).toBe("Connection lost");
    expect(badge()).toBeNull(); // nothing is blocked — the guard's badge never claims it
    expect(ghost()?.textContent).toBe("Disconnect"); // the desire still stands: the only idle way to stop the retries stays, labelled by what it does
    expect(route()?.textContent).toContain("Direct internet");
    expect(route()?.textContent).toContain("not protected by the mesh");
    expect(toggle().textContent).toBe("Retry now");
  });

  it("armed + connecting: the sentence too — the dial rides behind the same block", async () => {
    const { hero, badge, ghost, route } = await render(frame({ state: "connecting", status: "connecting to 203.0.113.9:7098…", leakGuard: true }));
    expect(hero().querySelector("#status")?.textContent).toBe("Connecting…");
    expect(hero().querySelector("#hero-facts")?.textContent).toBe(SENTENCE);
    expect(badge()).not.toBeNull(); // #456: the guard stands from the press — the badge shows while the dial is in flight
    expect(ghost()).toBeNull(); // the toggle IS the live "Disconnect" aborting the attempt — no second button
    expect(route()?.textContent).toContain("Negotiating");
  });

  it("armed + connected: the guard is silent — no badge, no ghost button, the mesh route", async () => {
    const { hero, badge, ghost } = await render(frame({ state: "connected", status: "connected — 100.64.0.9", overlayIp: "100.64.0.9", leakGuard: true }));
    expect(hero().querySelector("#status")?.textContent).toBe("Connected");
    expect(hero().textContent).not.toContain(SENTENCE);
    expect(badge()).toBeNull(); // the guard works — it says nothing (#456: a connected frame shows none of the three)
    expect(ghost()).toBeNull();
  });

  it("no flag (guard-less host / after Disconnect): unchanged", async () => {
    const { hero } = await render(frame({}));
    expect(hero().querySelector("#status")?.textContent).toBe("Not connected");
  });

  it("flag false + idle: unchanged", async () => {
    const { hero } = await render(frame({ leakGuard: false }));
    expect(hero().querySelector("#status")?.textContent).toBe("Not connected");
  });
});