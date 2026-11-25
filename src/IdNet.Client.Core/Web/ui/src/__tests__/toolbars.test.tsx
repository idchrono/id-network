// plan #125 C3 (task 09), re-pinned for plan one-routing-table #283: the client toolbar rows — peer bar, the rule
// test box — are kit
// .grid-toolbar wrappers: the stretching control carries .gt-fill on the single 1fr track and every fixed control
// is its own max-content cell, so nothing slides when the fill input's VALUE changes (the C3 drift class). The
// contract is the markup: wrapper class + fill class + direct-cell order, checked before and after a long value.
import { cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

const STATE = { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: { name: "Linux", apps: true, localExit: true }, gateways: [{ nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" }] };
const ROUTING = { rules: [{ id: "r1", kind: "domain", match: "a\\.com", action: "gateway", nodeId: "gw1", enabled: true }] };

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

  it("the rule test box: the inputs fill the row and the result line is an auto cell", async () => {
    const c = await boot("/#/routing");
    const input = c.querySelector<HTMLInputElement>("#test-domain");
    expect(input).not.toBeNull();
    const bar = input!.closest(".grid-toolbar")!;
    expect(bar.classList.contains("er-test")).toBe(true);
    expect(input!.classList.contains("gt-fill")).toBe(true);
    const before = shape(bar);
    fireEvent.change(input!, { target: { value: "www.youtube.com" } });
    expect(shape(bar)).toEqual(before);
  });
});
