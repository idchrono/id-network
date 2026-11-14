// Plan #144: Updates is an inline panel — no modal, no source form, no separate window.
// Plan #183: the panel is always visible — a state line + check in every state, Install only while an offer stands.
// Issue #183 adds the desktop-only auto-update switch: one settings POST + a snapshot re-pull after every flip, the
// deploy pin rendering it disabled (autoUpdatePinned), and nothing rendered inside the Android WebView shell.
import { cleanup, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
});

const OFFER = { state: "update-available", version: "2026.10.26-9f8e7d", latestVersion: "2026.10.26-9f8e7d", source: "https://updates.example", sourceInsecure: false, autoUpdate: false };
const CURRENT = { state: "up-to-date", version: "2026.10.26-9f8e7d", latestVersion: "2026.10.26-9f8e7d", autoUpdate: false };
const ERROR = { state: "error", version: "2026.10.26-9f8e7d", latestVersion: "2026.10.26-9f8e7d", error: "download failed: sha256 mismatch on 2026.10.26-9f8e7d", autoUpdate: false };

type Calls = [string, RequestInit | undefined][];
const callsOf = (fetchMock: ReturnType<typeof stubServer>) => fetchMock.mock.calls as unknown as Calls;
const settingsPosts = (fetchMock: ReturnType<typeof stubServer>) => callsOf(fetchMock).filter(([p, init]) => p === "/api/update/settings" && init?.method === "POST");
const updateGets = (fetchMock: ReturnType<typeof stubServer>) => callsOf(fetchMock).filter(([p]) => p === "/api/update");

describe("Connection updates panel (plans #144, #183)", () => {
  it("shows the offer with one inline Install and check while an update exists", async () => {
    stubServer({ "/api/update": OFFER });
    const { view } = await renderAuthed();
    const page = view.container.querySelector("#page-connection")!;
    expect(page.querySelector("#updates-card")).not.toBeNull();
    expect(page.textContent).toContain("Update available");
    expect(page.textContent).toContain("v2026.10.26-9f8e7d");
    expect(page.querySelectorAll("#updates-card #run-update")).toHaveLength(1);
    expect(page.querySelector("#updates-card #run-update")!.textContent).toBe("Install");
    expect(page.querySelectorAll("#updates-card #check-update")).toHaveLength(1);
    expect(document.querySelector('[role="dialog"]')).toBeNull();
  });

  it("with no offer the panel stays visible, saying 'Up to date' with only check", async () => {
    stubServer({ "/api/update": CURRENT });
    const { view } = await renderAuthed();
    const card = view.container.querySelector("#updates-card")!;
    expect(card.textContent).toContain("Up to date");
    expect(card.textContent).not.toContain("Update available");
    expect(card.querySelectorAll("#check-update")).toHaveLength(1);
    expect(card.querySelector("#run-update")).toBeNull();
  });

  it("on an error state the panel shows the server wording verbatim with check, no Install", async () => {
    stubServer({ "/api/update": ERROR });
    const { view } = await renderAuthed();
    const card = view.container.querySelector("#updates-card")!;
    expect(card.textContent).toContain(ERROR.error);
    expect(card.querySelectorAll("#check-update")).toHaveLength(1);
    expect(card.querySelector("#run-update")).toBeNull();
  });

  it("before the first snapshot arrives the panel waits quietly with check disabled", async () => {
    stubServer({ "/api/update": new Promise(() => {}) }); // a never-answering GET — the panel's snapshot stays null
    const { view } = await renderAuthed();
    const card = view.container.querySelector("#updates-card")!;
    expect(card.textContent).toContain("checking…");
    expect(card.querySelector<HTMLButtonElement>("#check-update")!.disabled).toBe(true);
  });

  it("check posts /api/update/check once and reads 'checking…' disabled while it is in flight", async () => {
    const fetchMock = stubServer({ "/api/update": CURRENT });
    const { view } = await renderAuthed();
    const btn = view.container.querySelector<HTMLButtonElement>("#check-update")!;
    fireEvent.click(btn);
    expect(btn.textContent).toBe("checking…"); // the POST is still in flight — no re-entry
    expect(btn.disabled).toBe(true);
    await waitFor(() =>
      expect(fetchMock.mock.calls.filter(([p, init]) => p === "/api/update/check" && init?.method === "POST")).toHaveLength(1),
    );
    await settle(); // the reply re-renders the panel from the fresh snapshot
    expect(btn.disabled).toBe(false);
    expect(btn.textContent).toBe("check");
  });

  it("a check reply carrying an offer flips the panel to Install without reload", async () => {
    const fetchMock = stubServer({ "/api/update": CURRENT });
    const { view } = await renderAuthed();
    // the next fetch (the check POST — fired by the click below) answers the offer; everything else keeps the table
    fetchMock.mockImplementationOnce(async () => ({ status: 200, ok: true, statusText: "OK", json: async () => OFFER }));
    fireEvent.click(view.container.querySelector("#check-update")!);
    await waitFor(() => expect(view.container.querySelector("#updates-card #run-update")).not.toBeNull());
    expect(view.container.querySelector("#updates-card")!.textContent).toContain("Update available");
  });

  it("Install posts /api/update/run once", async () => {
    const fetchMock = stubServer({ "/api/update": OFFER });
    const { view } = await renderAuthed();
    fireEvent.click(view.container.querySelector("#run-update")!);
    await waitFor(() => expect(fetchMock.mock.calls.some(([p, init]) => p === "/api/update/run" && init?.method === "POST")).toBe(true));
  });
});

// Issue #183: the persisted opt-in — the switch writes ONLY update-settings.json (POST /api/update/settings), then the
// panel re-pulls GET /api/update so a deploy pin keeps the displayed (effective) value honest.
describe("Connection updates panel — auto-update switch (issue #183)", () => {
  it("renders one switch, off by default, with the install-and-restart hint", async () => {
    const fetchMock = stubServer({ "/api/update": CURRENT });
    const { view } = await renderAuthed();
    const card = view.container.querySelector("#updates-card")!;
    const sw = card.querySelector<HTMLButtonElement>("#auto-update-switch")!;
    expect(sw).not.toBeNull();
    expect(sw.getAttribute("role")).toBe("switch");
    expect(sw.getAttribute("aria-checked")).toBe("false");
    expect(card.textContent).toContain("auto-update");
    expect(card.textContent).toContain("install new versions without asking");
    expect(card.textContent).toContain("restarts into them");
    expect(sw.disabled).toBe(false);
    expect(settingsPosts(fetchMock)).toHaveLength(0);
  });

  it("flips on: ONE settings POST {autoUpdate:true}, disabled in flight, then a GET re-pull reads it back on", async () => {
    const fetchMock = stubServer({ "/api/update": { ...CURRENT, autoUpdate: false } });
    const base = fetchMock.getMockImplementation()!;
    let release!: () => void;
    const gate = new Promise<void>((r) => (release = r));
    let flipped = false;
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) => {
      if (path === "/api/update/settings" && init?.method === "POST") {
        await gate;
        flipped = true;
        return { status: 200, ok: true, statusText: "OK", json: async () => ({ autoUpdate: true }) };
      }
      if (path === "/api/update") return { status: 200, ok: true, statusText: "OK", json: async () => ({ ...CURRENT, autoUpdate: flipped }) };
      return base(path, init);
    });

    const { view } = await renderAuthed();
    const sw = view.container.querySelector<HTMLButtonElement>("#auto-update-switch")!;
    expect(sw.getAttribute("aria-checked")).toBe("false");
    expect(updateGets(fetchMock)).toHaveLength(1); // the boot pull

    fireEvent.click(sw);
    expect(sw.disabled).toBe(true); // the settings POST is still in flight
    expect(settingsPosts(fetchMock)).toHaveLength(1);
    expect(JSON.parse(String(settingsPosts(fetchMock)[0][1]!.body))).toEqual({ autoUpdate: true });

    release();
    await waitFor(() => expect(sw.getAttribute("aria-checked")).toBe("true"));
    expect(updateGets(fetchMock)).toHaveLength(2); // …and the post-flip re-pull (not the 10 s poll)
    expect(sw.disabled).toBe(false);
  });

  it("flips off: ONE settings POST {autoUpdate:false} and the re-pull reads it back off", async () => {
    const state = { auto: true };
    const fetchMock = stubServer({ "/api/update": { ...CURRENT, autoUpdate: true } });
    const base = fetchMock.getMockImplementation()!;
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) => {
      if (path === "/api/update/settings" && init?.method === "POST") {
        state.auto = (JSON.parse(String(init.body)) as { autoUpdate: boolean }).autoUpdate;
        return { status: 200, ok: true, statusText: "OK", json: async () => ({ autoUpdate: state.auto }) };
      }
      if (path === "/api/update") return { status: 200, ok: true, statusText: "OK", json: async () => ({ ...CURRENT, autoUpdate: state.auto }) };
      return base(path, init);
    });

    const { view } = await renderAuthed();
    const sw = view.container.querySelector<HTMLButtonElement>("#auto-update-switch")!;
    expect(sw.getAttribute("aria-checked")).toBe("true");
    fireEvent.click(sw);
    await waitFor(() => expect(sw.getAttribute("aria-checked")).toBe("false"));
    expect(settingsPosts(fetchMock)).toHaveLength(1);
    expect(JSON.parse(String(settingsPosts(fetchMock)[0][1]!.body))).toEqual({ autoUpdate: false });
    expect(sw.disabled).toBe(false);
  });

  it("a rejected settings POST toasts the server wording verbatim and leaves the switch where it was", async () => {
    const fetchMock = stubServer({ "/api/update": { ...CURRENT, autoUpdate: false } });
    const base = fetchMock.getMockImplementation()!;
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) => {
      if (path === "/api/update/settings" && init?.method === "POST")
        return { status: 400, ok: false, statusText: "Bad Request", json: async () => ({ error: "autoUpdate must be a boolean" }) };
      return base(path, init);
    });

    const { view } = await renderAuthed();
    const sw = view.container.querySelector<HTMLButtonElement>("#auto-update-switch")!;
    fireEvent.click(sw);
    await waitFor(() => expect(document.querySelector("#toasts")!.textContent).toContain("autoUpdate must be a boolean"));
    expect(sw.getAttribute("aria-checked")).toBe("false"); // no optimistic flip
    expect(sw.disabled).toBe(false); // re-enabled for a retry
  });

  it("a deploy pin disables the switch at the EFFECTIVE value and sends nothing", async () => {
    const fetchMock = stubServer({ "/api/update": { ...CURRENT, autoUpdate: true, autoUpdatePinned: true } });
    const { view } = await renderAuthed();
    const card = view.container.querySelector("#updates-card")!;
    const sw = card.querySelector<HTMLButtonElement>("#auto-update-switch")!;
    expect(sw.getAttribute("aria-checked")).toBe("true"); // what will actually happen — not the file value
    expect(sw.disabled).toBe(true);
    expect(card.textContent).toContain("--auto-update");
    expect(card.textContent).toContain("IDNET_AUTO_UPDATE");
    fireEvent.click(sw);
    await settle();
    expect(settingsPosts(fetchMock)).toHaveLength(0);
  });

  it("turning it on over a standing offer opens no dialog and leaves the offer visible", async () => {
    let flipped = false;
    const fetchMock = stubServer({ "/api/update": { ...OFFER, autoUpdate: false } });
    const base = fetchMock.getMockImplementation()!;
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) => {
      if (path === "/api/update/settings" && init?.method === "POST") {
        flipped = true;
        return { status: 200, ok: true, statusText: "OK", json: async () => ({ autoUpdate: true }) };
      }
      if (path === "/api/update") return { status: 200, ok: true, statusText: "OK", json: async () => ({ ...OFFER, autoUpdate: flipped }) };
      return base(path, init);
    });

    const { view } = await renderAuthed();
    fireEvent.click(view.container.querySelector("#auto-update-switch")!);
    await waitFor(() => expect(settingsPosts(fetchMock)).toHaveLength(1));
    await settle();
    expect(document.querySelector('[role="dialog"]')).toBeNull();
    expect(view.container.querySelector("#updates-card")!.textContent).toContain("Update available");
  });
});
