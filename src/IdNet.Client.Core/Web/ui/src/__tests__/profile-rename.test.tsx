// Plan import-only-profiles (#20): a profile comes only from importing a server config. The Connection card offers "import config" and
// no "+ new profile"; the profile row's edit opens a rename dialog — name is its one input, the server (host, tcp/udp port) and the
// device identity (device name, client id) are read-only text, there is no PSK field — and save sends PUT /api/profiles/{id} with a
// body of exactly {"name": …}, never a POST.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const PROFILES = {
  profiles: [{ id: "p1", name: "home", host: "mesh.example.net", tcpPort: 7443, udpPort: 51820, pskHex: "ab".repeat(32), nodeKeyHex: "cd".repeat(32), clientId: "c-42", deviceName: "work-laptop" }],
  activeId: "p1",
};

async function openEdit() {
  const fetchMock = stubServer({ "/api/profiles": PROFILES });
  const { view } = await renderAuthed();
  act(() => view.container.querySelector<HTMLButtonElement>('#profiles button[aria-label="edit"]')!.click());
  const dlg = document.querySelector<HTMLElement>('[role="dialog"]')!;
  expect(dlg).not.toBeNull();
  return { fetchMock, view, dlg };
}

describe("import-only profiles in the web UI", () => {
  it("the Connection card offers import config and no '+ new profile' button", async () => {
    stubServer();
    const { view } = await renderAuthed();
    const page = view.container.querySelector("#page-connection")!;
    expect(page.querySelector("#import-cfg")?.textContent?.trim()).toBe("import config");
    expect(page.querySelector("#new-profile")).toBeNull();
    expect([...page.querySelectorAll("button")].filter((b) => /new profile/i.test(b.textContent || ""))).toEqual([]);
  });

  it("the edit dialog is a rename: one input (the name), the server and identity read-only, no PSK field", async () => {
    const { dlg } = await openEdit();
    expect(dlg.querySelector("h2")?.textContent).toBe("Edit profile");
    const controls = [...dlg.querySelectorAll<HTMLInputElement>("input, select, textarea")];
    expect(controls.map((c) => c.id)).toEqual(["f-name"]);
    expect(controls[0].value).toBe("home");
    expect(controls[0].labels?.[0]?.textContent).toBe("name");
    // host, ports, device name and client id are plain text, not form controls
    for (const [id, text] of [["f-host", "mesh.example.net"], ["f-tcp", "7443"], ["f-udp", "51820"], ["f-device", "work-laptop"], ["f-client", "c-42"]]) {
      const el = dlg.querySelector<HTMLElement>("#" + id)!;
      expect(el, id).not.toBeNull();
      expect(["INPUT", "SELECT", "TEXTAREA"]).not.toContain(el.tagName);
      expect(el.textContent).toBe(text);
    }
    expect(dlg.querySelector("#f-psk")).toBeNull();
    expect(dlg.textContent).not.toMatch(/psk/i);
    expect(dlg.textContent).not.toContain("ab".repeat(32)); // the stored key never reaches the dialog
  });

  it("save sends PUT /api/profiles/{id} with exactly {name} — no POST — and the table reads the new name back", async () => {
    const { fetchMock, view, dlg } = await openEdit();
    act(() => void fireEvent.change(dlg.querySelector("#f-name")!, { target: { value: "  office  " } }));
    await act(async () => dlg.querySelector<HTMLButtonElement>("#m-save")!.click());
    await settle();

    const writes = fetchMock.mock.calls.filter(([path, init]) => String(path).startsWith("/api/profiles") && init?.method && init.method !== "GET");
    expect(writes.map(([path, init]) => [path, init?.method])).toEqual([["/api/profiles/p1", "PUT"]]);
    expect(JSON.parse(String(writes[0][1]?.body))).toStrictEqual({ name: "office" });
    expect(document.querySelector('[role="dialog"]')).toBeNull();
    expect(view.container.querySelector("#profiles .prof-row .name")?.textContent).toBe("office");
  });

  it("a blank name keeps the dialog open with the endpoint's error", async () => {
    const { dlg } = await openEdit();
    act(() => void fireEvent.change(dlg.querySelector("#f-name")!, { target: { value: "   " } }));
    await act(async () => dlg.querySelector<HTMLButtonElement>("#m-save")!.click());
    await settle();
    expect(document.querySelector('[role="dialog"]')).not.toBeNull();
    expect(document.querySelector("#m-error")?.textContent).toBe("'name' is required");
  });
});
