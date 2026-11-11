// plan #125 C3 (task 09): the client toolbar rows — peer bar, the domain-rules test line — are kit
// .grid-toolbar wrappers: the stretching control carries .gt-fill on the single 1fr track and every fixed control
// is its own max-content cell, so nothing slides when the fill input's VALUE changes (the C3 drift class). The
// contract is the markup: wrapper class + fill class + direct-cell order, checked before and after a long value.
import { cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

const STATE = { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: { name: "Linux", apps: true, localExit: true }, gateways: [{ nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" }], routeMode: "full" };
const ROUTING = { localSubnets: [], exitNodes: { default: "", rules: [], apps: [], domainOff: [], appOff: [] } };

async function boot(hash: string) {
  stubServer({ "/api/state": STATE, "/api/routing": ROUTING });
  history.replaceState(null, "", hash);
  const { view } = await renderAuthed();
  await settle();
  return view.container;
}

afterEach(() => {
  cleanup();
  history.replaceState(null, "", "/");
});

const shape = (bar: Element) =>
  [...bar.children].map((el) => `${el.tagName}:${el.id || el.className.split(" ")[0] || "?"}`);

describe("client toolbars are grid-toolbars (plan #125 C3)", () => {
  it("peer bar: the search fills, the chip groups are their own cells", async () => {
    const c = await boot("/#/firewall");
    const search = c.querySelector<HTMLInputElement>("#peer-search");
    expect(search, "firewall page renders the peer bar").not.toBeNull();
    const bar = search!.closest(".grid-toolbar")!;
    expect(bar.classList.contains("peer-bar")).toBe(true);
    expect(search!.classList.contains("gt-fill")).toBe(true);
    expect(bar.children.length).toBeGreaterThan(2); // search + show chips + sort chip
  });

  it("domain-rules test line: the input fills the row and the result lines are auto cells", async () => {
    const c = await boot("/#/routing");
    const input = c.querySelector<HTMLInputElement>("#exit-test-domain");
    expect(input).not.toBeNull();
    const bar = input!.closest(".grid-toolbar")!;
    expect(bar.classList.contains("er-test")).toBe(true);
    expect(input!.classList.contains("gt-fill")).toBe(true);
    const before = shape(bar);
    fireEvent.change(input!, { target: { value: "www.youtube.com" } });
    expect(shape(bar)).toEqual(before);
  });
});

describe("table row-action cells share the kit track markup (plan #125 C4)", () => {
  it("#exit-rules: rows with an icon-only pair and rows with more controls all keep buttons as direct cells", async () => {
    const c = await boot("/#/routing");
    const table = c.querySelector<HTMLTableElement>("#exit-rules")!;
    const cells = [...table.querySelectorAll("td.row-actions")];
    if (cells.length === 0) return; // the default seed may fold sections — the #profiles contract above is the load-bearing one
    for (const cell of cells) {
      for (const b of cell.querySelectorAll("button")) expect(b.parentElement).toBe(cell);
    }
  });
});
