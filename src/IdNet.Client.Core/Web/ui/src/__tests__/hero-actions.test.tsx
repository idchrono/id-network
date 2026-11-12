// Plan 72-state-to-action task 01 — the Connection hero's action slot. While the session is down or the state carries an
// error the hero offers "Run diagnostics": the click navigates to #/diagnostics and starts the doctor run there through the
// one-shot store flag. A refused connect is decoded in place: the two known refusals (DesktopApp.NoProfileError's 400, the
// malformed-server-key 409) show a decoded one-liner plus an "Import config" button that opens the ImportModal; an unknown
// refusal changes nothing in the hero. The toast keeps firing for every refusal, and a connected frame buries the decoded line.
import { act, cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
});

const IDLE_ERROR = { state: "idle", status: "error: tunnel failure — no route to the server", peers: [], appVersion: "1.0" };
const IDLE = { state: "idle", status: "idle", peers: [], appVersion: "1.0" };
const CONNECTED = { state: "connected", status: "connected — 100.64.0.9", peers: [], appVersion: "1.0" };

/** stubServer with an idle session (the Connect button live) plus a POST /api/connect refusal answering `status` +
 *  `error` — the exact bytes TunnelApi serves when DesktopApp.RequestConnect returns a refusal (400 NoProfileError, 409 the rest). */
function stubConnectRefusal(status: number, error: string) {
  const base = stubServer({ "/api/state": IDLE });
  vi.stubGlobal(
    "fetch",
    vi.fn(async (path: string, init?: RequestInit) => {
      if (path === "/api/connect" && init?.method === "POST") return { status, ok: false, statusText: "Conflict", json: async () => ({ error }) };
      return base(path, init);
    }),
  );
}

const heroOf = (view: { container: HTMLElement }) => view.container.querySelector("#status-hero") as HTMLElement;

describe("hero action slot", () => {
  it("error frame: the hero offers Run diagnostics — the click lands on #/diagnostics and POSTs the doctor run", async () => {
    const RUN_REPORT = { runId: "r1", startedUtc: "2026-11-05T10:00:00Z", durationMs: 120, layers: [] };
    const fetchMock = stubServer({ "/api/state": IDLE_ERROR, "/api/diag/run": RUN_REPORT });
    const { view } = await renderAuthed();
    const hero = heroOf(view);
    expect(hero.querySelector("#status")?.textContent).toBe("Connection lost");
    expect(hero.querySelector("#hero-facts")?.textContent).toBe("error: tunnel failure — no route to the server"); // the raw state stays visible

    const btn = hero.querySelector("#hero-run-diagnostics") as HTMLButtonElement;
    expect(btn).not.toBeNull();
    act(() => btn.click());
    await settle();

    expect(location.hash).toBe("#/diagnostics");
    expect(view.container.querySelector("#page-diagnostics")?.classList.contains("hidden")).toBe(false);
    const posts = fetchMock.mock.calls.filter(([path, init]) => path === "/api/diag/run" && (init as RequestInit | undefined)?.method === "POST");
    expect(posts).toHaveLength(1); // the one-shot flag is consumed — the visible page starts exactly one run
  });

  it("no-profile 400: decoded one-liner + Import config opens the modal; a connected frame clears the line and the action row", async () => {
    stubConnectRefusal(400, "no profile — import a config first");
    const { view, es } = await renderAuthed();
    act(() => (view.container.querySelector<HTMLButtonElement>("#toggle") as HTMLButtonElement).click()); // the Connect button → doConnect → refusal
    await settle();

    const line = heroOf(view).querySelector("#hero-connect-error") as HTMLElement;
    expect(line).not.toBeNull();
    expect(line.textContent).toContain("no config imported yet");
    const importBtn = line.querySelector("#hero-import-cfg") as HTMLButtonElement;
    expect(importBtn).not.toBeNull();
    expect(view.container.querySelector("#toasts")?.textContent).toContain("no profile — import a config first"); // toast unchanged

    act(() => importBtn.click());
    await settle();
    expect(document.querySelector('[role="dialog"]')?.textContent).toContain("Import device");

    act(() => es.emit("state", CONNECTED)); // a live session buries the refusal…
    expect(heroOf(view).querySelector("#hero-connect-error")).toBeNull();
    expect(heroOf(view).querySelector("#hero-run-diagnostics")).not.toBeNull(); // the utility remains available while connected
  });

  it("malformed-server-key 409: decoded one-liner + the Import config action", async () => {
    stubConnectRefusal(409, "profile 'home': missing or malformed server key — import a fresh config from the server's web ui");
    const { view } = await renderAuthed();
    act(() => (view.container.querySelector<HTMLButtonElement>("#toggle") as HTMLButtonElement).click());
    await settle();

    const line = heroOf(view).querySelector("#hero-connect-error") as HTMLElement;
    expect(line).not.toBeNull();
    expect(line.textContent).toContain("no usable server key");
    expect(line.querySelector("#hero-import-cfg")).not.toBeNull();
  });

  it("unknown refusal: no decoded action, the hero's raw rendering unchanged, the toast still fires", async () => {
    stubConnectRefusal(409, "a session is already running — disconnect first");
    const { view } = await renderAuthed();
    const hero = heroOf(view);

    act(() => (view.container.querySelector<HTMLButtonElement>("#toggle") as HTMLButtonElement).click());
    await settle();

    expect(hero.querySelector("#hero-connect-error")).toBeNull(); // no decoded one-liner, no Import config button
    expect(hero.querySelector("#status")?.textContent).toBe("Connection lost");
    expect(hero.querySelector("#hero-facts")?.textContent).toBe("a session is already running — disconnect first");
    expect(view.container.querySelector("#toasts")?.textContent).toContain("already running");
  });
});

// Plan #113 D4 (#104 audit): one screen, one import CTA while an error leads — the card head's #import-cfg goes secondary (dim,
// clickable) exactly while the hero shows the decoded import fix, and stays normal when no such fix renders.
describe("card head import CTA follows the hero error", () => {
  it("a decoded import fix: the head's #import-cfg is dim, enabled, and still opens the ImportModal", async () => {
    stubConnectRefusal(409, "profile 'home': missing or malformed server key — import a fresh config from the server's web ui");
    const { view } = await renderAuthed();
    const head = view.container.querySelector<HTMLButtonElement>("#import-cfg")!;
    expect(head.classList.contains("cta-dim")).toBe(false); // sanity: no error yet, the head's CTA is normal

    act(() => (view.container.querySelector<HTMLButtonElement>("#toggle") as HTMLButtonElement).click());
    await settle();

    expect(heroOf(view).querySelector("#hero-connect-error")).not.toBeNull(); // the hero carries its own import CTA…
    expect(head.classList.contains("cta-dim")).toBe(true); // …so the head's twin renders secondary
    expect(head.disabled).toBe(false); // dim, never hidden, never dead
    act(() => head.click());
    await settle();
    expect(document.querySelector('[role="dialog"]')?.textContent).toContain("Import device"); // …and still opens the same modal
  });

  it("an unknown refusal decodes to nothing — the head's CTA stays normal", async () => {
    stubConnectRefusal(409, "a session is already running — disconnect first");
    const { view } = await renderAuthed();
    act(() => (view.container.querySelector<HTMLButtonElement>("#toggle") as HTMLButtonElement).click());
    await settle();

    expect(heroOf(view).querySelector("#hero-connect-error")).toBeNull();
    expect(view.container.querySelector("#import-cfg")!.classList.contains("cta-dim")).toBe(false);
  });
});
