// The rule editor's dry-run validation (plan 72-state-to-action task 06, re-shaped by plan static-exit-node-groups): there is no
// add-rule MODAL anymore — "+ add rule" mints an empty draft row in the picked section and the debounced POST /api/routing/check
// validates the WHOLE working set with the exact .NET regex options the save path uses. The endpoint's message lands under the
// row it belongs to (.er-error + input-error), keyed by uid so an in-flight answer never shifts onto a neighbour row. Validation
// is advisory: nothing here ever PUTs /api/routing — the Save bar stays the only writer.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

// One advertised node with one member — the anchor row the "no extra row" checks count against.
const ROUTING = {
  localSubnets: [],
  routeMode: "full",
  exitNodes: {
    default: "",
    rules: [{ id: "r1", pattern: "a\\.com", gateway: "gw1" }],
    apps: [],
    domainOff: [],
    appOff: [],
  },
};
const STATE = { state: "idle" as const, status: "idle", peers: [], gateways: [{ nodeId: "gw1", name: "frankfurt" }] };

let fetchMock: ReturnType<typeof stubServer>;

beforeEach(() => {
  fetchMock = stubServer({ "/api/state": STATE as unknown as Record<string, unknown>, "/api/routing": ROUTING });
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const wait = (ms: number) => act(async () => void (await new Promise((r) => setTimeout(r, ms))));

// The production path: sign in, open Routing, press "+ add rule" in the frankfurt section. posts() lists the dry-run bodies.
async function openEditor() {
  const { view } = await renderAuthed();
  act(() => (view.container.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
  await settle();
  act(() => (view.container.querySelector("#add-rule-gw1") as HTMLButtonElement).click()); // the empty draft row lands unfolded at the block's end
  const c = view.container;
  const patterns = () => [...c.querySelectorAll<HTMLInputElement>("#exit-rules .er-pattern")];
  const posts = () =>
    fetchMock.mock.calls
      .filter(([p, i]) => p === "/api/routing/check" && i?.method === "POST")
      .map(([, i]) => JSON.parse(String(i!.body)) as { rules: unknown[] });
  const puts = () => fetchMock.mock.calls.filter(([p, i]) => p === "/api/routing" && i?.method === "PUT");
  return { c, patterns, posts, puts };
}

describe("rule editor: dry-run validation of a new draft row", () => {
  it("an unbalanced regex is refused by the /api/routing/check dry run: the endpoint's message under THAT row, no PUT", async () => {
    fetchMock = stubServer({
      "/api/state": STATE as unknown as Record<string, unknown>,
      "/api/routing": ROUTING,
      "/api/routing/check": { errors: [{ index: 1, message: "bad regex: ( unclosed" }] },
    });
    const { patterns, posts, puts } = await openEditor();

    fireEvent.change(patterns()[1], { target: { value: "example(" } });
    await wait(400); // the debounce, then the endpoint's answer

    const body = posts().at(-1)!;
    expect(body.rules).toEqual([
      { pattern: "a\\.com", gateway: "gw1" },
      { pattern: "example(", gateway: "gw1" },
    ]); // the WHOLE working set in table order — the server answers by index…
    const errs = [...document.querySelectorAll("#exit-rules .er-error")].map((e) => e.textContent);
    expect(errs).toEqual(["bad regex: ( unclosed"]); // …the client maps index 1 onto the uid of exactly the row typed into
    expect(patterns()[1].classList.contains("input-error")).toBe(true);
    expect(patterns()[0].classList.contains("input-error")).toBe(false); // the anchor row is innocent
    expect(puts()).toHaveLength(0); // validation is advisory — the modal-less editor never PUTs on its own
  });

  it("a message keyed to a row that vanished mid-flight never shifts onto its neighbour", async () => {
    // The stub always blames index 1; delete that row after the answer landed and the message must disappear with it,
    // not jump onto the remaining row (the uid key, not the index, owns the message).
    fetchMock = stubServer({
      "/api/state": STATE as unknown as Record<string, unknown>,
      "/api/routing": ROUTING,
      "/api/routing/check": { errors: [{ index: 1, message: "bad regex: ( unclosed" }] },
    });
    const { patterns } = await openEditor();
    fireEvent.change(patterns()[1], { target: { value: "example(" } });
    await wait(400);
    expect(document.querySelectorAll("#exit-rules .er-error")).toHaveLength(1);
    act(() => (patterns()[1].closest(".er-member")!.querySelector('button[title="delete this rule"]') as HTMLButtonElement).click()); // delete the errored row
    await wait(400);
    expect(document.querySelectorAll("#exit-rules .er-error")).toHaveLength(0);
  });

  it("a clean answer clears an earlier message; the fresh row offers the multi-pattern example as its placeholder", async () => {
    const { patterns } = await openEditor();
    expect(patterns()[1].placeholder).toContain("example\\.ru|mail\\."); // one field, whole patterns ORed with |
    fireEvent.change(patterns()[1], { target: { value: "z\\.example" } });
    await wait(400); // default stub answers {} — no errors for anything
    expect(document.querySelectorAll("#exit-rules .er-error")).toHaveLength(0);
  });
});
