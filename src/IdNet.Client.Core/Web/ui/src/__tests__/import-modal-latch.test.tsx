// Plan #71 task 03 (silent state traps): the import dialog is the ONE place a one-time join link is
// spent — POST /api/import-link burns it — so a double click while the request is in flight must send
// nothing, and a stray backdrop click / Escape while the link is only half-pasted must not discard it.
// Driven through the real entry point: rendered App → #import-cfg opens the ImportModal; the in-flight
// POST is a fetch left pending by the test, exactly as it hangs against a real server.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const JOIN_LINK = "http://10.0.2.20:8787/join/0f2c9a4e1b";
const IMPORTED = { id: "p2", name: "office", host: "10.0.2.20", tcpPort: 51820, udpPort: 51820 };

const backdrop = () => document.getElementById("modal");
const linkInput = () => document.getElementById("i-link") as HTMLInputElement;

async function openImport(view: { container: HTMLElement }) {
  act(() => (view.container.querySelector<HTMLButtonElement>('[data-page="profiles"]') as HTMLButtonElement).click());
  act(() => (view.container.querySelector<HTMLButtonElement>("#import-cfg") as HTMLButtonElement).click());
  expect(document.querySelector('[role="dialog"]')?.textContent).toContain("Import device");
}

describe("Import modal: import latch + dismissal gate", () => {
  it("a second click while POST /api/import-link is in flight sends nothing; resolving closes the dialog", async () => {
    const fetchMock = stubServer();
    // hold the burn-the-link POST open, like a server still fetching the join config
    let resolveImport!: (value: unknown) => void;
    const gate = new Promise((resolve) => {
      resolveImport = resolve;
    });
    const passthrough = fetchMock.getMockImplementation()!;
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) => {
      if (path === "/api/import-link" && init?.method === "POST") {
        await gate;
        return { status: 200, ok: true, statusText: "OK", json: async () => ({ profile: IMPORTED }) };
      }
      return passthrough(path, init);
    });
    const imports = () => fetchMock.mock.calls.filter(([p, init]) => p === "/api/import-link" && init?.method === "POST");

    const { view } = await renderAuthed();
    await openImport(view);
    fireEvent.change(linkInput(), { target: { value: JOIN_LINK } });
    const okBtn = document.getElementById("i-ok") as HTMLButtonElement;
    const cancelBtn = document.getElementById("i-cancel") as HTMLButtonElement;
    expect(okBtn.textContent).toBe("import");

    act(() => okBtn.click());
    expect(imports()).toHaveLength(1);
    expect(JSON.parse(String(imports()[0][1]?.body))).toEqual({ url: JOIN_LINK });
    expect(okBtn.disabled).toBe(true);
    expect(okBtn.textContent).toBe("importing…");
    expect(cancelBtn.disabled).toBe(true);

    act(() => okBtn.click()); // the stray double click — the link is single-use, this is the bug
    expect(imports()).toHaveLength(1);

    await act(async () => resolveImport(undefined));
    await settle();
    expect(imports()).toHaveLength(1);
    expect(backdrop()).toBeNull(); // success settles: the dialog is gone
  });

  it("Escape and backdrop never discard a typed link; an empty dialog still closes", async () => {
    stubServer();
    const { view } = await renderAuthed();
    await openImport(view);

    // empty dialog: the default dismissal is preserved …
    fireEvent.keyDown(document.activeElement!, { key: "Escape" });
    expect(backdrop()).toBeNull();

    // … but a dialog holding a pasted one-time link survives Escape and a backdrop click on the card's own backdrop
    await openImport(view);
    fireEvent.change(linkInput(), { target: { value: JOIN_LINK } });
    fireEvent.keyDown(document.activeElement!, { key: "Escape" });
    expect(backdrop()).not.toBeNull();
    fireEvent.click(backdrop()!);
    expect(linkInput().value).toBe(JOIN_LINK);

    // emptying the field gives the default behaviour back
    fireEvent.change(linkInput(), { target: { value: "" } });
    fireEvent.click(backdrop()!);
    expect(backdrop()).toBeNull();
  });
});
