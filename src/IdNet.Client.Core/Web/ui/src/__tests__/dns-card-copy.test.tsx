// Plan #102 dedupe (AC3): the DNS tab carries ONE label for its single select — the Field label twin is gone and the
// explanatory sentence lives once, in the card's subtitle (subtitle XOR field label). The select keeps an accessible
// name (aria-label) for the hash-a11y sweep; the DoH provider Field keeps its own label — a different control.
import { act, cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
  localStorage.clear();
});

describe("DNS card labels (plan #102)", () => {
  it("one label for #dns-mode: no visible Field label, accessible name kept, the sentence once", async () => {
    stubServer();
    const { view } = await renderAuthed();
    act(() => view.container.querySelector<HTMLButtonElement>('[data-page="dns"]')!.click());
    await settle();
    const card = view.container.querySelector<HTMLElement>("#dns-card")!;
    expect(card.querySelector('label[for="dns-mode"]')).toBeNull(); // the visible twin is gone
    const mode = card.querySelector<HTMLSelectElement>("#dns-mode")!;
    expect(mode.getAttribute("aria-label")).toBe("DNS for foreign names"); // AT still names the control
    // the explanatory sentence appears exactly once on the card
    expect(card.textContent!.match(/foreign name/g)).toHaveLength(1);
    // and the merged subtitle states it (the retired "Where foreign-name lookups go" is gone)
    expect(card.textContent).toContain("DNS for foreign names while connected");
    expect(card.textContent).not.toContain("Where foreign-name lookups go");
  });
});
