// The exit-rules editor in jsdom against the real App wiring: rows are keyed by the client-only uid, so deleting a middle
// row leaves the remaining rows' DOM (node identity, focus, values) in place — and the uid never reaches the server.
import { act, cleanup } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

const ROUTING = {
  localSubnets: [],
  exitRulesEnabled: true,
  exitNodes: {
    default: "",
    groups: [],
    rules: [
      { id: "r1", pattern: "a\\.com", gateway: "gw1", group: null },
      { id: "r2", pattern: "b\\.com", gateway: "gw2", group: null },
      { id: "r3", pattern: "c\\.com", gateway: "gw3", group: null },
    ],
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

async function openRouting() {
  const { view } = await renderAuthed();
  act(() => (view.container.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
  await settle();
  const patterns = () => [...view.container.querySelectorAll<HTMLInputElement>("#exit-rules .er-pattern")];
  const deletes = () => [...view.container.querySelectorAll<HTMLButtonElement>("#exit-rules tbody .row-actions button.danger")];
  return { view, patterns, deletes };
}

describe("exit-rules editor", () => {
  it("deleting a middle row keeps the remaining inputs, their values and focus", async () => {
    const { patterns, deletes } = await openRouting();
    expect(patterns().map((i) => i.value)).toEqual(["a\\.com", "b\\.com", "c\\.com"]);
    const [first, , last] = patterns();
    last.focus();

    act(() => deletes()[1].click());

    expect(patterns().map((i) => i.value)).toEqual(["a\\.com", "c\\.com"]);
    expect(patterns()[0]).toBe(first); // same DOM nodes — index keys would have re-used the deleted row's input for "c"
    expect(patterns()[1]).toBe(last);
    expect(document.activeElement).toBe(last); // focus stays on the row the user was in
  });

  it("save sends the wire shape only — no client uid in the PUT body", async () => {
    const { view, deletes } = await openRouting();
    act(() => deletes()[1].click());
    fetchMock.mockClear();

    await act(async () => (view.container.querySelector("#save-exit-nodes") as HTMLButtonElement).click());
    await settle();

    const put = fetchMock.mock.calls.find(([path, init]) => path === "/api/routing" && init?.method === "PUT");
    expect(put).toBeDefined();
    const raw = String(put![1]!.body);
    expect(raw).not.toContain("uid");
    expect(JSON.parse(raw)).toEqual({
      exitRulesEnabled: true,
      exitNodes: {
        default: null,
        groups: [],
        rules: [
          { id: "r1", pattern: "a\\.com", gateway: "gw1", group: null },
          { id: "r3", pattern: "c\\.com", gateway: "gw3", group: null },
        ],
      },
    });
  });
});

const wait = (ms: number) => act(async () => void (await new Promise((r) => setTimeout(r, ms))));
const checkCalls = () =>
  fetchMock.mock.calls.filter(([path]) => path === "/api/routing/check").map(([, init]) => JSON.parse(String(init!.body)));

describe("exit-rules editor: reorder + dry-run check", () => {
  it("↑/↓ reorder the ungrouped rows (edges disabled) and the save sends the displayed order", async () => {
    const { view, patterns } = await openRouting();
    const up = () => [...view.container.querySelectorAll<HTMLButtonElement>('#exit-rules button[aria-label="move rule up"]')];
    const down = () => [...view.container.querySelectorAll<HTMLButtonElement>('#exit-rules button[aria-label="move rule down"]')];
    expect(up()[0].disabled).toBe(true);
    expect(down()[2].disabled).toBe(true);

    act(() => down()[0].click()); // a ↓
    expect(patterns().map((i) => i.value)).toEqual(["b\\.com", "a\\.com", "c\\.com"]);
    expect(view.container.querySelector("#save-exit-nodes")!.classList.contains("dirty")).toBe(true);

    fetchMock.mockClear();
    await act(async () => (view.container.querySelector("#save-exit-nodes") as HTMLButtonElement).click());
    await settle();
    const put = fetchMock.mock.calls.find(([path, init]) => path === "/api/routing" && init?.method === "PUT");
    expect(JSON.parse(String(put![1]!.body)).exitNodes.rules.map((r: { id: string }) => r.id)).toEqual(["r2", "r1", "r3"]);
  });

  it("outlines the rows the server rejects ~300 ms after an edit, and save stays enabled", async () => {
    fetchMock = stubServer({ "/api/routing": ROUTING, "/api/routing/check": { errors: [{ index: 1, message: "bad regex: ( unclosed" }] } });
    const { view, patterns } = await openRouting();
    fetchMock.mockClear();
    act(() => {
      const input = patterns()[1];
      const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!;
      set.call(input, "b(");
      input.dispatchEvent(new Event("input", { bubbles: true }));
    });
    expect(checkCalls()).toEqual([]); // debounced — nothing sent yet
    await wait(400);

    const calls = checkCalls();
    expect(calls).toHaveLength(1);
    expect(calls[0]).toEqual({ rules: [{ pattern: "a\\.com", gateway: "gw1" }, { pattern: "b(", gateway: "gw2" }, { pattern: "c\\.com", gateway: "gw3" }] });
    const bad = patterns()[1];
    expect(bad.classList.contains("input-error")).toBe(true);
    expect(bad.title).toBe("bad regex: ( unclosed");
    expect(bad.closest("td")!.querySelector(".er-error")!.textContent).toBe("bad regex: ( unclosed");
    expect(patterns()[0].classList.contains("input-error")).toBe(false);
    expect((view.container.querySelector("#save-exit-nodes") as HTMLButtonElement).disabled).toBe(false);
  });

  it("the test-domain field shows the matching rule and the candidates", async () => {
    fetchMock = stubServer({
      "/api/routing": ROUTING,
      "/api/routing/check": { errors: [], match: { ruleIndex: 1, gateway: "gw2", candidates: ["gw2", "gw1"] } },
    });
    const { view } = await openRouting();
    act(() => {
      const input = view.container.querySelector("#exit-test-domain") as HTMLInputElement;
      const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!;
      set.call(input, "www.b.com");
      input.dispatchEvent(new Event("input", { bubbles: true }));
    });
    await wait(400);

    expect(checkCalls().at(-1)!.domain).toBe("www.b.com");
    expect(view.container.querySelector("#exit-test-result")!.textContent).toBe("rule #2 → gw2…");
    expect(view.container.querySelector("#exit-test-candidates")!.textContent).toBe("candidates: gw2…, gw1…");
  });
});
