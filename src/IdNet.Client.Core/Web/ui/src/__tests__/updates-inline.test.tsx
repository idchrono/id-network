// Plan #144: Updates is an inline panel — no modal, no source form, no separate window.
// Plan #183: the panel is always visible — a state line + check in every state, Install only while an offer stands.
import { cleanup, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
});

const OFFER = { state: "update-available", version: "2026.10.26-9f8e7d", latestVersion: "2026.10.26-9f8e7d", source: "https://updates.example", sourceInsecure: false };
const CURRENT = { state: "up-to-date", version: "2026.10.26-9f8e7d", latestVersion: "2026.10.26-9f8e7d" };
const ERROR = { state: "error", version: "2026.10.26-9f8e7d", latestVersion: "2026.10.26-9f8e7d", error: "download failed: sha256 mismatch on 2026.10.26-9f8e7d" };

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
