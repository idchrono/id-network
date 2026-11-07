// Plan #72 task 08: deleting an access rule asks a confirmation that NAMES the rule — the peer (or the ALL NODES badge
// wording), the action and the ports — like the port-forward delete names its listen port. Driven through the real App
// shell against fakeServer with a canned /api/access-rules: one peer rule with ports (the /api/state peer "peer-a" =
// aa11) and one all-nodes wildcard; the #confirm-message text is asserted, then confirming DELETEs the right rule id.
import { act, cleanup } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

const ACCESS_RULES = {
  rules: [
    { id: "r-peer", nodeId: "aa11", action: "block", ports: [{ start: 22, end: 22 }, { start: 80, end: 90 }] },
    { id: "r-all", nodeId: "*", action: "allow", ports: [] }, // wildcard = all ports, every mesh peer
  ],
};

let fetchMock: ReturnType<typeof stubServer>;

beforeEach(() => {
  fetchMock = stubServer({ "/api/access-rules": ACCESS_RULES });
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

async function openFirewall() {
  const { view } = await renderAuthed();
  act(() => (view.container.querySelector('[data-page="firewall"]') as HTMLButtonElement).click());
  await settle();
  const deletes = () => [...view.container.querySelectorAll<HTMLButtonElement>("#access-rules tbody .row-actions button.danger")];
  const sentDeletes = () => fetchMock.mock.calls.filter(([, init]) => init?.method === "DELETE").map(([path]) => path);
  return { deletes, sentDeletes };
}

const message = () => document.querySelector("#confirm-message")!.textContent;

describe("access-rule delete confirmation", () => {
  it("names the peer, the action and the ports; confirming DELETEs that rule", async () => {
    const { deletes, sentDeletes } = await openFirewall();

    act(() => deletes()[0].click());
    expect(message()).toBe("delete the block rule for peer-a (22, 80-90)?");

    await act(async () => (document.querySelector("#confirm-ok") as HTMLButtonElement).click());
    await settle();
    expect(sentDeletes()).toEqual(["/api/access-rules/r-peer"]);
  });

  it("words the all-nodes wildcard with the ALL NODES label and the all-ports case", async () => {
    const { deletes, sentDeletes } = await openFirewall();

    act(() => deletes()[1].click());
    expect(message()).toBe("delete the allow rule for ALL NODES (all)?");

    await act(async () => (document.querySelector("#confirm-ok") as HTMLButtonElement).click());
    await settle();
    expect(sentDeletes()).toEqual(["/api/access-rules/r-all"]);
  });

  it("the node cell of an unnamed peer shows ONE truncated hex — no doubled prefix (plan #92 dedupe)", async () => {
    const HEX64 = "ab12cd34" + "ef56ab74".repeat(7); // a real 64-char public-key-hex node id
    stubServer({ "/api/access-rules": { rules: [{ id: "r-hex", nodeId: HEX64, action: "block", ports: [] }, { id: "r-peer", nodeId: "aa11", action: "allow", ports: [] }] } });
    const { view } = await renderAuthed();
    act(() => (view.container.querySelector('[data-page="firewall"]') as HTMLButtonElement).click());
    await settle();
    const cells = [...view.container.querySelectorAll("#access-rules tbody tr td:first-child")].map((td) => td.textContent);
    expect(cells[0]).toBe(HEX64.slice(0, 12) + "…"); // unnamed: the 12-char short form once — the dim hex8 suffix stays with a name
    expect(cells[1]).toBe("peer-a aa11"); // named: the disambiguating dim id suffix rides on
  });
});
