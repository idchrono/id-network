// Plan #156: the add-access-rule modal's "all nodes" line is the kit ui/Switch, not a checkbox —
// toggling it disables the peer-id input, and saving with it on POSTs the ALL NODES "*" sentinel.
import { cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

async function openRuleModal() {
  const fetchMock = stubServer();
  const { view } = await renderAuthed();
  fireEvent.click(view.container.querySelector<HTMLButtonElement>('[data-page="firewall"]')!);
  fireEvent.click(view.container.querySelector("#add-access-rule-page")!);
  const d = document.querySelector('[role="dialog"]')!;
  await settle();
  return { d, fetchMock };
}

describe("add-access-rule modal: all-nodes switch (plan #156)", () => {
  it("renders the all-nodes line as a role=switch; toggling it disables the peer id input and back", async () => {
    const { d } = await openRuleModal();
    const sw = d.querySelector<HTMLElement>("#ar-all-nodes")!;
    expect(sw.tagName).toBe("BUTTON");
    expect(sw.getAttribute("role")).toBe("switch");
    expect(sw.getAttribute("aria-checked")).toBe("false");
    expect((d.querySelector("#ar-node") as HTMLInputElement).disabled).toBe(false);
    fireEvent.click(sw);
    expect(sw.getAttribute("aria-checked")).toBe("true");
    expect((d.querySelector("#ar-node") as HTMLInputElement).disabled).toBe(true);
    fireEvent.click(sw);
    expect(sw.getAttribute("aria-checked")).toBe("false");
    expect((d.querySelector("#ar-node") as HTMLInputElement).disabled).toBe(false);
  });

  it("saving with the switch on puts the ALL NODES sentinel into the created rule", async () => {
    const { d, fetchMock } = await openRuleModal();
    fireEvent.click(d.querySelector<HTMLElement>("#ar-all-nodes")!);
    fireEvent.click(d.querySelector("#ar-save")!);
    await settle();
    const post = fetchMock.mock.calls.find(([p, init]) => p === "/api/access-rules" && init?.method === "POST");
    expect(post).toBeTruthy();
    expect(JSON.parse(String(post![1]!.body))).toMatchObject({ nodeId: "*", action: "block", ports: null }) // empty ports = the wildcard rule (parsePortSpecs("") → null);
  });

  it("both tunnel-traffic notes read without the retired mode name (issue #165)", async () => {
    const { d } = await openRuleModal();
    expect(d.textContent).toContain("only; traffic leaving through the tunnel is unaffected.");
    expect(document.body.textContent).toContain("Rules apply only to traffic addressed to a mesh node (traffic leaving through the tunnel is unaffected).");
  });
});
