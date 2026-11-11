// Plan import-only-profiles (#20): a fresh install has no profile — nothing is seeded, GET /api/profiles answers an empty list with
// activeId omitted. The ConnectBar's #profile-label then shows its "no profile yet" placeholder and #toggle cannot connect (plan #113 D1
// took the bar's #profile-select out — the profiles table's rows are the screen's ONE profile pick); the
// profile table gives way to #profiles-empty, whose "import config" button opens the same ImportModal as the card head's #import-cfg.
// Plan state-to-action (#72): that empty state is the card's single first-run onboarding block — it names where the one-time JSON
// comes from (the server's web UI, Add device), and until the first profile exists the head's #import-cfg and the machine-wide
// .conn-settings lines (Routing mode, Transport, Exit node) stay hidden, so the eye lands on exactly one "import config" CTA.
// Plan #74 keeps that count honest in BOTH states: with a profile the single CTA is the card head's #import-cfg — the duplicated
// where-it-comes-from Hint under the profile table is gone (its words now live only in the onboarding block).
import { act, cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { NO_PROFILES, renderAuthed, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const IDLE = { state: "idle", status: "idle", peers: [], appVersion: "1.0" };

async function renderEmpty() {
  const fetchMock = stubServer({ "/api/state": IDLE, "/api/profiles": NO_PROFILES });
  const { view } = await renderAuthed();
  return { fetchMock, page: view.container.querySelector<HTMLElement>("#page-connection")! };
}

describe("zero profiles: the Connection page's empty state", () => {
  it("#profile-label shows the 'no profile yet' placeholder — and the bar offers no selector (plan #113 D1)", async () => {
    const { page } = await renderEmpty();
    const label = page.querySelector<HTMLElement>("#profile-label")!;
    expect(label.textContent).toBe("no profile yet");
    expect(page.querySelectorAll("#connect-bar select")).toHaveLength(0); // the rows are the pick: with profiles they are its only form too (plan #124: the DNS card's selects ride the page, the bar stays select-free)
  });

  it("#toggle is disabled — a click never POSTs /api/connect", async () => {
    const { fetchMock, page } = await renderEmpty();
    const toggle = page.querySelector<HTMLButtonElement>("#toggle")!;
    expect(toggle.textContent).toBe("Connect");
    expect(toggle.disabled).toBe(true);
    act(() => toggle.click());
    expect(fetchMock.mock.calls.filter(([path]) => path === "/api/connect")).toEqual([]);
  });

  it("the profile table gives way to the empty state with an import action", async () => {
    const { page } = await renderEmpty();
    expect(page.querySelector("#profiles")).toBeNull();
    const empty = page.querySelector<HTMLElement>("#profiles-empty")!;
    expect(empty).not.toBeNull();
    expect(empty.textContent).toMatch(/no profiles yet/);
    expect(empty.querySelector("#profiles-empty-import")?.textContent?.trim()).toBe("import config");
  });

  it("the onboarding block names where the one-time config comes from", async () => {
    const { page } = await renderEmpty();
    const empty = page.querySelector<HTMLElement>("#profiles-empty")!;
    expect(empty.textContent).toMatch(/server's web ui/i);
    expect(empty.textContent).toMatch(/add device/i);
    expect(empty.textContent).toMatch(/one-time/i);
  });

  it("first run shows one onboarding block — a single import config CTA, the machine-wide setting lines hidden", async () => {
    const { page } = await renderEmpty();
    const ctas = [...page.querySelectorAll("button")].filter((b) => b.textContent?.trim() === "import config");
    expect(ctas.map((b) => b.id)).toEqual(["profiles-empty-import"]); // the head's #import-cfg waits for the first profile too
    expect(page.querySelector("#import-cfg")).toBeNull();
    expect(page.querySelector(".conn-settings")).toBeNull(); // no settings wall before the first profile exists
    expect(page.querySelector("#route-mode")).toBeNull();
    expect(page.querySelector("#transport-select")).toBeNull();
    expect(page.querySelector("#gateway-select")).toBeNull(); // plan #74: the select line joins the connect bar only once a profile exists
  });

  it("with a profile: exactly one import config CTA — the card head — and no duplicated where-it-comes-from text", async () => {
    // plan #74: the non-empty counterpart of the empty-state count above — ProfilesTable's bottom Hint re-said it, now the
    // entry point is exactly once per state and the one-time-JSON words survive only inside the onboarding block
    stubServer({ "/api/state": IDLE });
    const { view } = await renderAuthed();
    const page = view.container.querySelector<HTMLElement>("#page-connection")!;
    const ctas = [...page.querySelectorAll("button")].filter((b) => b.textContent?.trim() === "import config");
    expect(ctas.map((b) => b.id)).toEqual(["import-cfg"]);
    expect(page.textContent).not.toMatch(/one-time JSON/i);
  });

  it("the empty state's import config opens the ImportModal", async () => {
    const { page } = await renderEmpty();
    expect(document.querySelector('[role="dialog"]')).toBeNull();
    act(() => page.querySelector<HTMLButtonElement>("#profiles-empty-import")!.click());
    const dlg = document.querySelector<HTMLElement>('[role="dialog"]')!;
    expect(dlg).not.toBeNull();
    expect(dlg.querySelector("h2")?.textContent).toBe("Import device");
    expect(dlg.querySelector("#i-link")).not.toBeNull();
  });

  it("a live session with no profile left can still be disconnected", async () => {
    stubServer({ "/api/profiles": NO_PROFILES }); // the default state frame is connected
    const { view } = await renderAuthed();
    const toggle = view.container.querySelector<HTMLButtonElement>("#toggle")!;
    expect(toggle.textContent).toBe("Disconnect");
    expect(toggle.disabled).toBe(false);
  });

  it("with profiles: no placeholder, no empty state, the table and an enabled toggle", async () => {
    stubServer({ "/api/state": IDLE });
    const { view } = await renderAuthed();
    const page = view.container.querySelector<HTMLElement>("#page-connection")!;
    expect(page.querySelector<HTMLElement>("#profile-label")!.textContent).toBe("home"); // plan #113 D1: the bar labels the active profile, it no longer selects
    expect(page.querySelector("#profiles-empty")).toBeNull();
    expect(page.querySelector("#profiles .prof-row")).not.toBeNull();
    expect(page.querySelector<HTMLButtonElement>("#toggle")!.disabled).toBe(false);
    // plan state-to-action (#72): with a profile the machine-wide setting lines render as before, head's import button included
    expect(page.querySelector(".conn-settings")).not.toBeNull();
    expect(page.querySelector("#route-mode")).not.toBeNull();
    expect(page.querySelector("#transport-select")).not.toBeNull();
    expect(page.querySelector("#import-cfg")).not.toBeNull();
  });
});

// Plan #92 task 05: --connect-bar-h — what the compact page padding and toast lift compensate with — must follow the MEASURED
// bar: a long "Connect with <name>" grows the fixed compact bar past the 60 px fallback and the last card line hides under it.
// This is the single stubbed-ResizeObserver assertion that the measured height reaches the custom property, driven through the
// real shell. The rest of this file (plus hero-actions and session-profile-hero) render the same shell in jsdom, which has no
// ResizeObserver (probed): their greens ARE the fallback-path proof — nothing throws and nothing is written, so the :root
// 60 px declared value keeps governing.
describe("connect bar height (--connect-bar-h)", () => {
  it("a stubbed ResizeObserver drives the measured bar height into --connect-bar-h", async () => {
    const observed = new Map<Element, (contentHeight: number) => void>();
    class FakeRO {
      constructor(private cb: ResizeObserverCallback) {}
      observe(el: Element) {
        observed.set(el, (contentHeight) =>
          this.cb([{ target: el, contentRect: { height: contentHeight, width: 360 } } as unknown as ResizeObserverEntry], this as unknown as ResizeObserver),
        );
      }
      unobserve() {}
      disconnect() {}
    }
    vi.stubGlobal("ResizeObserver", FakeRO);
    stubServer({ "/api/state": IDLE });
    const { view } = await renderAuthed();
    const bar = view.container.querySelector<HTMLElement>("#connect-bar")!;
    expect(bar).not.toBeNull();
    expect(document.documentElement.style.getPropertyValue("--connect-bar-h")).toBe(""); // nothing written before the observer reports
    const report = observed.get(bar);
    expect(report).toBeTypeOf("function"); // the real shell's bar is the element observed
    act(() => report!(76)); // the bar content measures 76 px — a wrapped picker line over the fallback's 44 px
    // + 2 × s2 vertical padding (the fallback's semantics, safe-area excluded — the CSS formulas re-add env() themselves)
    expect(document.documentElement.style.getPropertyValue("--connect-bar-h")).toBe("92px");
  });
});
