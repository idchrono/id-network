// Plan #144: Updates is an inline panel — no modal, no source form, no separate window.
// Plan #183: the panel is always visible — a state line + check in every state, apply only while an offer stands.
// Issue #183 adds the desktop-only auto-update switch: one settings POST + a snapshot re-pull after every flip, the
// deploy pin rendering it disabled (autoUpdatePinned), and nothing rendered inside the Android WebView shell.
// Spec #237 S1 splits the desktop apply into TWO steps: an offer alone shows Download only (#download-update, POST
// /api/update/download — fetch + verify); the snapshot's staged:true swaps it for Install (#run-update, POST
// /api/update/run — install-only) with a "vX downloaded (N) — install to apply and restart" line. Android keeps the
// single Install (native-mode.test.tsx).
import { cleanup, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
});

const VERSION = "2026.10.26-9f8e7d";
const STAGED_BYTES = 47_312_896; // fmtBytes → "45.1 MB" — what the staged copy line names
const OFFER = { state: "update-available", version: VERSION, latestVersion: VERSION, source: "https://github.com/idchrono/id-network/releases/latest/download/", autoUpdate: false, staged: false, downloading: false };
const STAGED = { ...OFFER, staged: true, stagedBytes: STAGED_BYTES };
const CURRENT = { state: "up-to-date", version: VERSION, latestVersion: VERSION, autoUpdate: false, staged: false, downloading: false };
const ERROR = { state: "error", version: VERSION, latestVersion: VERSION, error: "download failed: sha256 mismatch on 2026.10.26-9f8e7d", autoUpdate: false, staged: false, downloading: false };

type Calls = [string, RequestInit | undefined][];
const callsOf = (fetchMock: ReturnType<typeof stubServer>) => fetchMock.mock.calls as unknown as Calls;
const settingsPosts = (fetchMock: ReturnType<typeof stubServer>) => callsOf(fetchMock).filter(([p, init]) => p === "/api/update/settings" && init?.method === "POST");
const downloadPosts = (fetchMock: ReturnType<typeof stubServer>) => callsOf(fetchMock).filter(([p, init]) => p === "/api/update/download" && init?.method === "POST");
const runPosts = (fetchMock: ReturnType<typeof stubServer>) => callsOf(fetchMock).filter(([p, init]) => p === "/api/update/run" && init?.method === "POST");
const updateGets = (fetchMock: ReturnType<typeof stubServer>) => callsOf(fetchMock).filter(([p]) => p === "/api/update");

const deferred = () => {
  let resolve!: () => void;
  const promise = new Promise<void>((r) => (resolve = r));
  return { promise, resolve };
};

describe("Connection updates panel (plans #144, #183; spec #237 S1 two-step)", () => {
  it("shows the offer with Download only — no Install before a download, check beside it", async () => {
    stubServer({ "/api/update": OFFER });
    const { view } = await renderAuthed();
    const page = view.container.querySelector("#page-connection")!;
    expect(page.querySelector("#updates-card")).not.toBeNull();
    expect(page.textContent).toContain("Update available");
    expect(page.textContent).toContain(`v${VERSION}`);
    expect(page.querySelectorAll("#updates-card #download-update")).toHaveLength(1);
    expect(page.querySelector("#updates-card #download-update")!.textContent).toBe("Download");
    expect(page.querySelector("#updates-card #run-update")).toBeNull(); // #237 S1: Install never appears before something is downloaded
    expect(page.textContent).toContain("Published on GitHub Releases; verified before restarting."); // the un-staged copy line
    expect(page.textContent).toContain("download and install new versions without asking"); // the auto sentence names both halves now
    expect(page.querySelectorAll("#updates-card #check-update")).toHaveLength(1);
    expect(document.querySelector('[role="dialog"]')).toBeNull();
  });

  it("a staged offer swaps to Install with the 'downloaded — install to apply and restart' line", async () => {
    stubServer({ "/api/update": STAGED });
    const { view } = await renderAuthed();
    const card = view.container.querySelector("#updates-card")!;
    expect(card.querySelector("#run-update")?.textContent).toBe("Install");
    expect(card.querySelector("#download-update")).toBeNull(); // the fetched half is done — Download is gone
    expect(card.textContent).toContain(`v${VERSION} downloaded (45.1 MB) — install to apply and restart`);
  });

  it("with no offer the panel stays visible, saying 'Up to date' with only check", async () => {
    stubServer({ "/api/update": CURRENT });
    const { view } = await renderAuthed();
    const card = view.container.querySelector("#updates-card")!;
    expect(card.textContent).toContain("Up to date");
    expect(card.textContent).not.toContain("Update available");
    expect(card.querySelectorAll("#check-update")).toHaveLength(1);
    expect(card.querySelector("#run-update")).toBeNull();
    expect(card.querySelector("#download-update")).toBeNull();
  });

  it("on an error state the panel shows the server wording verbatim with check, no apply buttons", async () => {
    stubServer({ "/api/update": ERROR });
    const { view } = await renderAuthed();
    const card = view.container.querySelector("#updates-card")!;
    expect(card.textContent).toContain(ERROR.error);
    expect(card.querySelectorAll("#check-update")).toHaveLength(1);
    expect(card.querySelector("#run-update")).toBeNull();
    expect(card.querySelector("#download-update")).toBeNull();
  });

  it("before the first snapshot arrives the panel waits quietly with check disabled", async () => {
    stubServer({ "/api/update": new Promise(() => {}) }); // a never-answering GET — the panel's snapshot stays null
    const { view } = await renderAuthed();
    const card = view.container.querySelector("#updates-card")!;
    expect(card.querySelector("#check-update")!.hasAttribute("disabled")).toBe(true);
    expect(card.querySelector("#run-update")).toBeNull();
    expect(card.querySelector("#download-update")).toBeNull();
    expect(card.textContent).not.toContain("Update available");
    expect(card.textContent).not.toContain("Up to date");
  });

  it("check press posts /api/update/check and answers the card from the reply", async () => {
    const fetchMock = stubServer({ "/api/update": CURRENT, "/api/update/check": OFFER });
    const { view } = await renderAuthed();
    const card = view.container.querySelector("#updates-card")!;
    expect(card.textContent).toContain("Up to date");

    fireEvent.click(card.querySelector("#check-update")!);
    await waitFor(() => expect(callsOf(fetchMock).some(([p, init]) => p === "/api/update/check" && init?.method === "POST")).toBe(true));
    await settle();
    expect(card.textContent).toContain("Update available"); // the check reply IS the snapshot (plan #28) — re-rendered through the same funnel
    expect(card.querySelector("#run-update")).toBeNull();
    expect(card.querySelector("#download-update")).not.toBeNull(); // and the two-step offer lands on its fetch half
  });

  it("a check reply carrying an offer flips the panel to Download", async () => {
    const fetchMock = stubServer({ "/api/update": CURRENT, "/api/update/check": OFFER });
    const { view } = await renderAuthed();
    expect(view.container.querySelector("#updates-card")!.textContent).toContain("Up to date");

    fireEvent.click(view.container.querySelector("#check-update")!);
    await waitFor(() => expect(view.container.querySelector("#updates-card")!.textContent).toContain("Update available")); // the check reply re-renders the card…
    await settle();
    const card = view.container.querySelector("#updates-card")!;
    expect(card.querySelector("#run-update")).toBeNull();
    expect(card.querySelector("#download-update")).not.toBeNull(); // #237 S1: an offer alone offers the fetch, not the install
    expect(updateGets(fetchMock).length).toBeGreaterThan(0); // the panel keeps its 10 s poll alongside the check funnel — GET rows stay the store mirror
  });

  it("Download posts /api/update/download once, reads downloading…, and the staged reply swaps in Install", async () => {
    const fetchMock = stubServer({ "/api/update": OFFER });
    const base = fetchMock.getMockImplementation()!;
    const gate = deferred();
    let done = false;
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) => {
      if (path === "/api/update/download" && init?.method === "POST") {
        await gate.promise; // hold the fetch so the busy state is observable
        done = true;
        return { status: 200, ok: true, statusText: "OK", json: async () => STAGED }; // the reply IS the staged snapshot
      }
      if (path === "/api/update") {
        const snap = done ? STAGED : OFFER; // the poll reads the same truth the press produced
        return { status: 200, ok: true, statusText: "OK", json: async () => snap };
      }
      return base(path, init);
    });

    const { view } = await renderAuthed();
    const card = () => view.container.querySelector("#updates-card")!;
    expect(card().querySelector("#download-update")?.textContent).toBe("Download");

    fireEvent.click(card().querySelector("#download-update")!);
    await waitFor(() => expect(downloadPosts(fetchMock)).toHaveLength(1));
    expect(card().querySelector("#download-update")!.textContent).toBe("downloading…"); // in flight: the busy label
    expect(card().querySelector("#download-update")!.hasAttribute("disabled")).toBe(true); // …and it stays one-press
    expect(card().querySelector("#check-update")!.hasAttribute("disabled")).toBe(true); // the check button stays disabled too, like the old Install press

    gate.resolve();
    await settle();
    expect(card().querySelector("#download-update")).toBeNull(); // the snapshot flipped staged → the panel flipped to the install half…
    expect(card().querySelector("#run-update")?.textContent).toBe("Install");
    expect(card().textContent).toContain("install to apply and restart");
    expect(downloadPosts(fetchMock)).toHaveLength(1); // exactly one fetch press
    expect(runPosts(fetchMock)).toHaveLength(0); // …and no install ran on the way
  });

  it("Install posts /api/update/run once and never touches /api/update/download", async () => {
    const fetchMock = stubServer({ "/api/update": STAGED });
    const { view } = await renderAuthed();
    fireEvent.click(view.container.querySelector("#run-update")!);
    await settle();
    expect(document.querySelector('[role="dialog"]')).toBeNull(); // applying stays inline — the restart copy rides the store, not a modal
    expect(runPosts(fetchMock)).toHaveLength(1); // exactly one POST /api/update/run (the install-only half, #237 S1)…
    expect(downloadPosts(fetchMock)).toHaveLength(0); // …the fetch half already happened on the Download press, not here
  });

  it("an error from run toasts the server wording inline and the card re-reads the snapshot", async () => {
    const fetchMock = stubServer({ "/api/update": STAGED });
    const base = fetchMock.getMockImplementation()!;
    let runDone = false;
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) => {
      if (path === "/api/update/run" && init?.method === "POST") {
        runDone = true;
        return { status: 409, ok: false, statusText: "Conflict", json: async () => ({ error: "the downloaded update is gone — download it again" }) };
      }
      if (path === "/api/update") {
        const snap = runDone ? OFFER : STAGED; // the press was made from the staged card; the re-read shows the offer un-staged again
        return { status: 200, ok: true, statusText: "OK", json: async () => snap };
      }
      return base(path, init);
    });

    const { view } = await renderAuthed();
    const card = view.container.querySelector("#updates-card")!;
    expect(card.querySelector("#run-update")).not.toBeNull(); // staged → Install stands

    fireEvent.click(card.querySelector("#run-update")!);
    await waitFor(() => expect(runPosts(fetchMock).length).toBeGreaterThan(0));
    await settle();
    expect(document.body.textContent).toContain("the downloaded update is gone — download it again"); // the server wording verbatim (toast), no modal
    expect(card.querySelector("#run-update")).toBeNull(); // the re-read snapshot (staged gone) offers the fetch half again
    expect(card.querySelector("#download-update")).not.toBeNull();
  });

  it("check stays disabled while the Download press is in flight", async () => {
    const fetchMock = stubServer({ "/api/update": OFFER });
    const base = fetchMock.getMockImplementation()!;
    const gate = deferred();
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) => {
      if (path === "/api/update/download" && init?.method === "POST") {
        await gate.promise;
        return { status: 200, ok: true, statusText: "OK", json: async () => STAGED };
      }
      return base(path, init);
    });
    const { view } = await renderAuthed();
    const card = view.container.querySelector("#updates-card")!;

    fireEvent.click(card.querySelector("#download-update")!);
    await waitFor(() => expect(downloadPosts(fetchMock).length).toBeGreaterThan(0));
    expect(card.querySelector("#check-update")!.hasAttribute("disabled")).toBe(true); // the check button stays disabled until the press answers

    gate.resolve();
    await settle();
    expect(card.querySelector("#check-update")!.hasAttribute("disabled")).toBe(false);
  });

  it("switch position speaks the re-pulled snapshot, not the optimistic click", async () => {
    const fetchMock = stubServer({ "/api/update": OFFER });
    const base = fetchMock.getMockImplementation()!;
    let pinned = false;
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) => {
      if (path === "/api/update/settings" && init?.method === "POST") {
        pinned = true;
        return { status: 200, ok: true, statusText: "OK", json: async () => ({ autoUpdate: true }) }; // the FILE value — the POST's documented answer
      }
      if (path === "/api/update") {
        // the flip got a 200, yet the re-pull says the EFFECTIVE value is still off — a deploy pin appeared over the file
        const snap = pinned ? { ...OFFER, autoUpdate: false, autoUpdatePinned: true } : OFFER;
        return { status: 200, ok: true, statusText: "OK", json: async () => snap };
      }
      return base(path, init);
    });
    const { view } = await renderAuthed();
    const card = view.container.querySelector("#updates-card")!;
    const sw = card.querySelector("#auto-update-switch") as HTMLButtonElement;

    fireEvent.click(sw);
    await waitFor(() => expect(settingsPosts(fetchMock)).toHaveLength(1)); // POST fired with the new value…
    await settle();
    const after = card.querySelector("#auto-update-switch") as HTMLButtonElement;
    expect(after.getAttribute("aria-checked")).toBe("false"); // …and the switch position follows the SNAPSHOT, not the press — honest rendering (AC8)
    expect(after.hasAttribute("disabled")).toBe(true); // the reply carried the pin → the switch is read-only
    expect(card.textContent).toContain("--auto-update / IDNET_AUTO_UPDATE"); // the pin sentence names the exact settings
  });

  it("a deploy pin renders the switch disabled with the exact setting names", async () => {
    stubServer({ "/api/update": { ...OFFER, autoUpdate: true, autoUpdatePinned: true } });
    const { view } = await renderAuthed();
    const card = view.container.querySelector("#updates-card")!;
    const sw = card.querySelector("#auto-update-switch") as HTMLButtonElement;
    expect(sw.hasAttribute("disabled")).toBe(true);
    expect(sw.getAttribute("aria-checked")).toBe("true"); // the EFFECTIVE value shows even while pinned
    expect(card.textContent).toContain("--auto-update / IDNET_AUTO_UPDATE");
    expect(card.textContent).toContain("install new versions without asking"); // the auto line keeps its promise sentence
  });

  it("toggling the switch keeps the offer visible and never opens a modal", async () => {
    const fetchMock = stubServer({ "/api/update": OFFER });
    const base = fetchMock.getMockImplementation()!;
    let flipped = false;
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
