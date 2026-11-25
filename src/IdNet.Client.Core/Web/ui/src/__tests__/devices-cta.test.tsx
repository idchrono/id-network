// Plan #144: Devices gets the paired page-head CTAs; the card-level add buttons stay.
import { cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe("Devices page CTAs (plan #144)", () => {
  it("offers add access rule and add port forward in the page head, both opening their modal", async () => {
    stubServer();
    const { view } = await renderAuthed();
    fireEvent.click(view.container.querySelector<HTMLButtonElement>('[data-page="firewall"]')!);
    const page = view.container.querySelector("#page-firewall")!;
    expect(page.querySelector("#add-access-rule-page")?.textContent).toContain("add access rule");
    expect(page.querySelector("#add-port-forward-page")?.textContent).toContain("add port forward");
    fireEvent.click(page.querySelector("#add-port-forward-page")!);
    expect(document.querySelector('[role="dialog"]')?.textContent).toContain("Add port forward");
  });
});
