// Plan import-only-profiles (#20): a fresh install has no profile — nothing is seeded, GET /api/profiles answers an empty list with
// activeId omitted. The ConnectBar's #profile-select then holds only a placeholder option and #toggle cannot connect; the profile
// table gives way to #profiles-empty, whose "import config" button opens the same ImportModal as the card head's #import-cfg.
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
  it("#profile-select shows only the placeholder option", async () => {
    const { page } = await renderEmpty();
    const sel = page.querySelector<HTMLSelectElement>("#profile-select")!;
    expect([...sel.options].map((o) => [o.value, o.textContent])).toEqual([["", "no profile — import a config"]]);
    expect(sel.value).toBe("");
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
    expect([...page.querySelector<HTMLSelectElement>("#profile-select")!.options].map((o) => o.value)).toEqual(["p1"]);
    expect(page.querySelector("#profiles-empty")).toBeNull();
    expect(page.querySelector("#profiles .prof-row")).not.toBeNull();
    expect(page.querySelector<HTMLButtonElement>("#toggle")!.disabled).toBe(false);
  });
});
