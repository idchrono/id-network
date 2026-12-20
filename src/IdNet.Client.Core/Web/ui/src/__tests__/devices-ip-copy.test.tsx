// Plan #206: the Devices peer row copies its overlay IP by clicking the address itself (the CopyButton
// idiom of the Connection hero); the dedicated "ip"/"ssh"/"dns+ssh" copy buttons are gone, and #361 left the row
// action-free — a pure peer list, no block/unblock toggle. A peer without an address stays a plain em dash.
import { cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  delete (window.navigator as unknown as { clipboard?: unknown }).clipboard;
  vi.unstubAllGlobals();
});

const STATE = {
  state: "connected",
  status: "connected",
  appVersion: "1.0",
  peers: [
    { nodeId: "aa11", name: "laptop", overlayIp: "100.127.255.254", online: true },
    { nodeId: "bb22", name: "printer", online: true }, // no overlay ip — the plain "—" cell
  ],
};

async function openDevices() {
  stubServer({ "/api/state": STATE });
  const { view } = await renderAuthed();
  fireEvent.click(view.container.querySelector<HTMLElement>('[data-page="devices"]')!);
  await settle();
  return view;
}

function rowFor(view: { container: HTMLElement }, peerName: string): HTMLTableRowElement {
  return [...view.container.querySelectorAll<HTMLTableRowElement>("#peers tbody tr")].find((r) => r.textContent?.includes(peerName))!;
}

function ipCell(row: HTMLTableRowElement): HTMLTableCellElement {
  return row.querySelector('td[data-label="overlay ip"]')!;
}

describe("Devices peer row: click-to-copy overlay IP (plan #206)", () => {
  it("clicking the overlay IP copies the address and the label flips to copied", async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    Object.defineProperty(window.navigator, "clipboard", { value: { writeText }, configurable: true });
    const view = await openDevices();
    const cell = ipCell(rowFor(view, "laptop"));
    const btn = cell.querySelector("button")!;
    expect(btn.textContent).toBe("100.127.255.254");
    fireEvent.click(btn);
    expect(writeText).toHaveBeenCalledWith("100.127.255.254");
    await settle();
    expect(cell.textContent).toBe("copied");
  });

  it("the ip/ssh copy buttons are gone; the row carries no action at all (#361: a pure peer list)", async () => {
    const view = await openDevices();
    const row = rowFor(view, "laptop");
    for (const name of ["ip", "ssh", "dns+ssh"]) {
      expect(row.querySelector(`button[aria-label="${name}"]`), `no "${name}" copy button remains`).toBeNull();
      expect(row.textContent, `no "${name}" copy label remains`).not.toContain(name);
    }
    expect(row.querySelector("td.row-actions")).toBeNull(); // the block/unblock toggle left with the access rules
    expect(row.querySelector("button"), "the row's only button is the IP copy").toBe(row.querySelector('td[data-label="overlay ip"] button'));
  });

  it("a peer without an overlay IP renders a plain em dash, not a button", async () => {
    const view = await openDevices();
    const cell = ipCell(rowFor(view, "printer"));
    expect(cell.textContent).toBe("—");
    expect(cell.querySelector("button")).toBeNull();
  });
});
