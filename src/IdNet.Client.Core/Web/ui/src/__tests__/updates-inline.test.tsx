// Plan #144: Updates is a conditional inline panel — no modal, no source form, no separate window.
import { cleanup, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
});

const OFFER = { state: "update-available", version: "2026.10.26-9f8e7d", latestVersion: "2026.10.26-9f8e7d", source: "https://updates.example", sourceInsecure: false };

describe("Connection updates panel (plan #144)", () => {
  it("shows the offer with one inline Install while an update exists", async () => {
    stubServer({ "/api/update": OFFER });
    const { view } = await renderAuthed();
    const page = view.container.querySelector("#page-connection")!;
    expect(page.querySelector("#updates-card")).not.toBeNull();
    expect(page.textContent).toContain("Update available");
    expect(page.textContent).toContain("v2026.10.26-9f8e7d");
    expect(page.querySelectorAll("#updates-card #run-update")).toHaveLength(1);
    expect(page.querySelector("#updates-card #run-update")!.textContent).toBe("Install");
    expect(document.querySelector('[role="dialog"]')).toBeNull();
  });

  it("hides the panel when no offer exists", async () => {
    stubServer({ "/api/update": { state: "up-to-date", version: "2026.10.26-9f8e7d", latestVersion: "2026.10.26-9f8e7d" } });
    const { view } = await renderAuthed();
    expect(view.container.querySelector("#updates-card")).toBeNull();
  });

  it("Install posts /api/update/run once", async () => {
    const fetchMock = stubServer({ "/api/update": OFFER });
    const { view } = await renderAuthed();
    fireEvent.click(view.container.querySelector("#run-update")!);
    await waitFor(() => expect(fetchMock.mock.calls.some(([p, init]) => p === "/api/update/run" && init?.method === "POST")).toBe(true));
  });
});
