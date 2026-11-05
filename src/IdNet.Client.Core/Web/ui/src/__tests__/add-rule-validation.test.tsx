// The add-rule modal's submit gate (plan 72-state-to-action task 06): a candidate pattern is dry-run through
// POST /api/routing/check BEFORE it becomes a draft row — the server's own verdict (exactly the .NET regex options the
// save path uses) surfaces on the #arr-error line and the modal stays open for the fix. A pattern equal to an existing
// draft rule's is refused client-side as a duplicate, with its own message. A clean candidate adds exactly as before:
// the row lands at the picked group's block end, the block unfolds, the modal closes. Nothing here ever PUTs /api/routing.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

// one group G with one member — the pattern the duplicate case re-submits, and the anchor for the "no row added" checks.
const ROUTING = {
  localSubnets: [],
  routeMode: "full",
  exitNodes: {
    default: "",
    groups: [{ name: "G", gateway: "gw1" }],
    rules: [{ id: "r1", pattern: "a\\.com", gateway: "gw1", group: "G" }],
  },
};

let fetchMock: ReturnType<typeof stubServer>;

beforeEach(() => {
  fetchMock = stubServer({ "/api/routing": ROUTING });
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

// The production path: sign in, open Routing, press "+ add rule". posts() lists every dry-run body sent so far (the
// editor's own debounced checks ride the same route — tests pick the modal's out by its one-candidate shape),
// puts() lists every PUT /api/routing, of which there must never be one.
async function openModal() {
  const { view } = await renderAuthed();
  act(() => (view.container.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
  await settle();
  act(() => (view.container.querySelector("#add-rule") as HTMLButtonElement).click());
  const dlg = () => document.querySelector('[role="dialog"]')!;
  expect(dlg()).not.toBeNull();
  const patterns = () => [...view.container.querySelectorAll<HTMLInputElement>("#exit-rules .er-pattern")];
  const toggles = () => [...view.container.querySelectorAll<HTMLButtonElement>("#exit-rules tr.er-group button[aria-expanded]")];
  const posts = () =>
    fetchMock.mock.calls
      .filter(([p, i]) => p === "/api/routing/check" && i?.method === "POST")
      .map(([, i]) => JSON.parse(String(i!.body)) as { rules: { pattern: string }[] });
  const puts = () => fetchMock.mock.calls.filter(([p, i]) => p === "/api/routing" && i?.method === "PUT");
  return { view, dlg, patterns, toggles, posts, puts };
}

// pick group G (by uid, like the editor's own test) and type the candidate pattern
function fill(dlg: Element, pattern: string) {
  const uid = [...dlg.querySelectorAll<HTMLOptionElement>("#arr-group option")].find((o) => o.textContent === "G")!.value;
  fireEvent.change(dlg.querySelector("#arr-group")!, { target: { value: uid } });
  fireEvent.change(dlg.querySelector("#arr-pattern")!, { target: { value: pattern } });
}

describe("add-rule modal: dry-run validation before add", () => {
  it("an unbalanced regex is refused by the /api/routing/check dry run: the endpoint's message under the field, modal open, no row, no PUT", async () => {
    fetchMock = stubServer({ "/api/routing": ROUTING, "/api/routing/check": { errors: [{ index: 0, message: "bad regex: ( unclosed" }] } });
    const { dlg, patterns, toggles, posts, puts } = await openModal();

    fill(dlg(), "example(");
    act(() => (dlg().querySelector("#arr-create") as HTMLButtonElement).click());
    await settle(); // the dry run's answer lands

    const candidate = posts().filter((b) => b.rules.length === 1 && b.rules[0].pattern === "example(");
    expect(candidate).toHaveLength(1); // the submit fired exactly this dry run — a one-rule body, so its index 0 IS the candidate
    expect(candidate[0]).toEqual({ rules: [{ pattern: "example(", gateway: "gw1", group: "G" }] }); // …in the check body's shape, carrying the picked group's gateway
    expect(dlg().querySelector("#arr-error")!.textContent).toBe("bad regex: ( unclosed"); // the message shown is the endpoint's answer to that POST
    expect(dlg()).not.toBeNull(); // the modal stays open for the fix

    act(() => toggles()[0].click()); // unfold G — no draft row was minted by the refused submit
    expect(patterns().map((i) => i.value)).toEqual(["a\\.com"]);
    expect(puts()).toHaveLength(0); // and no save round-trip either — the modal never PUTs /api/routing
  });

  it("a pattern an existing draft rule already carries is refused as a duplicate, with its own message and no added row", async () => {
    // default stub: /api/routing/check answers {} — no errors for ANYTHING — so this message can only be the client-side duplicate check
    const { dlg, patterns, toggles } = await openModal();

    fill(dlg(), "a\\.com");
    act(() => (dlg().querySelector("#arr-create") as HTMLButtonElement).click());

    expect(dlg().querySelector("#arr-error")!.textContent).toBe("a rule with this pattern already exists");
    expect(dlg()).not.toBeNull();
    act(() => toggles()[0].click());
    expect(patterns().map((i) => i.value)).toEqual(["a\\.com"]); // still just the original member
  });

  it("a valid unique pattern adds exactly as today: row at the group's block end, block unfolded, modal closed, still no PUT", async () => {
    const { view, dlg, patterns, toggles, puts } = await openModal();

    fill(dlg(), "z\\.example");
    act(() => (dlg().querySelector("#arr-create") as HTMLButtonElement).click());
    await settle(); // the clean verdict lands and the add dispatches

    expect(document.querySelector('[role="dialog"]')).toBeNull(); // closed…
    expect(toggles().map((t) => t.getAttribute("aria-label"))).toEqual(["collapse group G"]); // …the picked block unfolded…
    expect(patterns().map((i) => i.value)).toEqual(["a\\.com", "z\\.example"]); // …with the fresh row at the block's end…
    expect(view.container.querySelector("#save-traffic-rules")!.classList.contains("dirty")).toBe(true); // …draft only — save still highlights
    expect(puts()).toHaveLength(0);
  });

  it("the pattern field offers the anchored example as its placeholder", async () => {
    const { dlg } = await openModal();
    expect(dlg().querySelector<HTMLInputElement>("#arr-pattern")!.placeholder).toContain("(?:^|\\.)example\\.com$");
  });
});
