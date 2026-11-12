// The exit-rules editor in jsdom against the real App wiring (plan exit-rules-mandatory-groups-collapse; the named groups
// are GONE since plan static-exit-node-groups): the table renders one STATIC header row per exit node — the advertised
// gateways in advertisement order, then "this device (direct)", then the offline tail any stored rule or the domainOff list
// still names (sorted by id, dimmed, badged "offline"). Sections are FOLDED by default — member rows appear only while
// their header's chevron says open — and the fold state is keyed on the GATEWAY id, so a save (re-fetch, fresh uids) never
// silently folds the table. Rows are keyed by the client-only uid, so deleting a middle row leaves the remaining rows' DOM
// (node identity, focus, values) in place; "+ add rule" on a header is ONE click — the row inherits that section's gateway,
// lands at its block's end and unfolds the block in the same click (the modal is gone). ↑/↓ swap only within a section and
// are disabled at its edges; a gateway's own switch moves it between domainOff and the on set (its rules stay, dimmed).
// The uid never reaches the server.
// Plan traffic-rules-app-groups: the editor is the Traffic rules sub-tab's "Domain rules" section — save / discard live on that
// sub-tab's ONE bar (#save-traffic-rules, enabled only while something is dirty and the mode is not Mesh only).
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

// Two advertised gateways (st.gateways fixes the section order) plus a rule naming "zz9", a node not advertised right
// now — its section is the offline tail: after "local", dimmed, badged, but kept fully editable.
const STATE = {
  state: "connected",
  status: "connected",
  peers: [],
  appVersion: "1.0",
  routeMode: "full",
  gateways: [{ nodeId: "gw-a", name: "exit-a" }, { nodeId: "gw-b", name: "exit-b" }],
};
const ROUTING = {
  localSubnets: [],
  routeMode: "full", // plan full-tunnel-app-domain-rules: the editor acts in Full tunnel
  exitNodes: {
    default: "",
    rules: [
      { id: "r1", pattern: "a\\.com", gateway: "gw-a" },
      { id: "r2", pattern: "b\\.com", gateway: "gw-a" },
      { id: "r3", pattern: "c\\.com", gateway: "gw-a" },
      { id: "r9", pattern: "x\\.io", gateway: "zz9" }, // a stored rule of a node offline right now — kept, dimmed
    ],
    apps: [],
    domainOff: [],
    appOff: [],
  },
};

let fetchMock: ReturnType<typeof stubServer>;

beforeEach(() => {
  fetchMock = stubServer({ "/api/state": STATE, "/api/routing": ROUTING });
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

async function openRouting() {
  const { view } = await renderAuthed();
  act(() => (view.container.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
  await settle();
  const c = view.container;
  const patterns = () => [...c.querySelectorAll<HTMLInputElement>("#exit-rules .er-pattern")];
  const deletes = () => [...c.querySelectorAll<HTMLButtonElement>("#exit-rules .er-member button.danger")];
  // one static header row per section; its fold chevron is the only aria-expanded control — folded (false) by default
  const headers = () => [...c.querySelectorAll("#exit-rules .er-group")];
  const section = (gateway: string) => c.querySelector(`#domain-section-${gateway}`)!;
  const toggle = (gateway: string) => section(gateway).querySelector<HTMLButtonElement>("button[aria-expanded]")!;
  const addBtn = (gateway: string) => c.querySelector<HTMLButtonElement>(`#add-rule-${gateway}`)!;
  const sw = (gateway: string) => c.querySelector<HTMLButtonElement>(`#domain-section-enabled-${gateway}`)!;
  const save = () => c.querySelector<HTMLButtonElement>("#save-traffic-rules")!;
  return { view, c, patterns, deletes, headers, section, toggle, addBtn, sw, save };
}

const wait = (ms: number) => act(async () => void (await new Promise((r) => setTimeout(r, ms))));
const checkCalls = () =>
  fetchMock.mock.calls.filter(([path]) => path === "/api/routing/check").map(([, init]) => JSON.parse(String(init!.body)));
const puts = () =>
  fetchMock.mock.calls
    .filter(([path, init]) => path === "/api/routing" && init?.method === "PUT")
    .map(([, init]) => JSON.parse(String(init!.body)));

describe("exit-rules editor", () => {
  // plan full-tunnel-app-domain-rules: the rules apply in Full tunnel — so the editor is live there and inert (with the mesh-only hint) in Mesh only
  it.each([
    ["full", false],
    ["mesh", true],
  ] as const)("%s: the editor's controls are disabled = %s", async (mode, off) => {
    fetchMock = stubServer({ "/api/state": STATE, "/api/routing": { ...ROUTING, routeMode: mode } });
    const { c, patterns, toggle, addBtn, deletes, sw, save } = await openRouting();
    expect(c.querySelector("#new-group")).toBeNull(); // the group entity is gone — nothing to create…
    expect(c.querySelector("#add-rule")).toBeNull(); // …no global add either: every "+ add rule" belongs to a section
    expect(addBtn("gw-a").disabled).toBe(off);
    expect(sw("gw-a").disabled).toBe(off); // the gateway's own section switch
    expect((c.querySelector("#domain-rules-enabled") as HTMLButtonElement).disabled).toBe(off);
    expect(save().disabled).toBe(true); // clean: nothing to save in either mode
    act(() => toggle("gw-a").click()); // folding stays available either way
    expect(patterns()).toHaveLength(3); // the members render (disabled or not) once unfolded
    expect(patterns().every((i) => i.disabled === off)).toBe(true);
    expect(deletes().every((b) => b.disabled === off)).toBe(true);
    // plan #74: the hint left the section — the one page-level #routing-inert banner carries it now
    expect(c.querySelector("#exit-rules-inert")).toBeNull();
    expect(c.querySelector("#routing-inert")?.textContent ?? null).toBe(off ? "mesh only — internet, DNS and exit routing are untouched" : null);
  });

  // plan static-exit-node-groups: the section list is DERIVED — advertised gateways in st.gateways order, then "this device",
  // then the offline tail (sorted, dimmed, badged). Sections are folded by default; the empty hint appears only with NO rules at all.
  it("renders one static section per exit node — advertised order, then local, then the dim offline tail — all folded", async () => {
    const { c, patterns, section, toggle, headers } = await openRouting();
    expect(headers().map((h) => h.getAttribute("data-section"))).toEqual(["gw-a", "gw-b", "local", "zz9"]);
    expect(headers().map((h) => h.querySelector(".er-gname")!.textContent)).toEqual(["exit-a", "exit-b", "this device (direct)", "zz9…"]);
    expect(section("zz9").classList.contains("dim")).toBe(true); // an offline node's header dims…
    expect(section("zz9").textContent).toContain("offline"); // …and says so
    expect(section("gw-a").classList.contains("dim")).toBe(false); // an advertised one doesn't
    expect(section("gw-a").textContent).toContain("3 rules"); // the member count the header carries
    expect(section("gw-b").textContent).toContain("0 rules"); // an empty section still exists — it is the exit node itself

    // folded by default: the header offers expanding, no member rows exist, yet the empty hint stays away (rules DO exist)
    expect(patterns()).toHaveLength(0);
    expect(headers().every((h) => h.querySelector<HTMLButtonElement>("button[aria-expanded]")!.getAttribute("aria-expanded") === "false")).toBe(true);
    expect(toggle("gw-a").getAttribute("aria-label")).toBe("expand section exit-a");
    expect(c.querySelector("#exit-rules-empty")).toBeNull();

    act(() => toggle("gw-a").click()); // unfold — the members appear under their header, in block order…
    expect(patterns().map((i) => i.value)).toEqual(["a\\.com", "b\\.com", "c\\.com"]);
    const mirrors = [...c.querySelectorAll("#exit-rules .er-gw-mirror")];
    expect(mirrors.map((m) => m.textContent)).toEqual(["via exit-a", "via exit-a", "via exit-a"]); // …each mirroring the SECTION's own gateway
    expect(toggle("gw-a").getAttribute("aria-label")).toBe("collapse section exit-a");

    act(() => toggle("gw-a").click()); // fold again — same button, state flipped
    expect(patterns()).toHaveLength(0);
    expect(toggle("gw-a").getAttribute("aria-label")).toBe("expand section exit-a");
  });

  it("the empty hint appears only when NO rule exists at all — the sections themselves always render", async () => {
    fetchMock = stubServer({ "/api/state": STATE, "/api/routing": { ...ROUTING, exitNodes: { default: "", rules: [], apps: [], domainOff: [], appOff: [] } } });
    const { c, headers, addBtn } = await openRouting();
    expect(headers().map((h) => h.getAttribute("data-section"))).toEqual(["gw-a", "gw-b", "local"]); // no rule names zz9 any more — no tail
    expect(c.querySelector("#exit-rules-empty")!.textContent).toContain("no rules");
    expect(addBtn("gw-b").disabled).toBe(false); // nowhere to create first: “+ add rule” on a section works from zero
  });

  // The fold state is local React keyed on the GATEWAY ID (not the row uids), so the save's re-fetch — fresh uids for every
  // row — never silently folds a block the user was working in.
  it("a save (re-fetch, fresh uids) keeps every section's fold state", async () => {
    const { patterns, toggle, save } = await openRouting();
    act(() => toggle("gw-a").click());
    fireEvent.change(patterns()[0], { target: { value: "a2\\.com" } });
    await act(async () => save().click());
    await settle();
    expect(toggle("gw-a").getAttribute("aria-expanded")).toBe("true"); // still unfolded…
    expect(patterns().map((i) => i.value)).toEqual(["a\\.com", "b\\.com", "c\\.com"]); // …on the re-fetched server truth (the fake keeps its canned doc)
    expect(toggle("gw-b").getAttribute("aria-expanded")).toBe("false"); // untouched sections stay folded
  });

  // plan traffic-rules-switches: the read-only unmatched-traffic mirror left this section for the top of the sub-tab (above App rules) —
  // nothing between the Domain rules head and the end of the panel holds it any more
  it("the unmatched-traffic mirror (#exit-default) is not part of the Domain rules section", async () => {
    const { c } = await openRouting();
    const head = [...c.querySelectorAll("#routing-panel-rules h3")].find((h) => h.textContent === "Domain rules")!.closest(".net-head")!;
    const after: Element[] = [];
    for (let el = head.nextElementSibling; el; el = el.nextElementSibling) after.push(el);
    expect(after.some((el) => el.matches('#exit-default, label[for="exit-default"]') || el.querySelector("#exit-default"))).toBe(false);
    expect(c.querySelectorAll("#exit-default")).toHaveLength(1); // still there — once, above the sections
  });

  it("save / discard live on the Traffic rules bar: enabled by an edit, never in Mesh only; discard stays available there", async () => {
    const { c, patterns, toggle, save } = await openRouting();
    expect(save().closest("#traffic-rules-bar")).not.toBeNull(); // the sub-tab's bar, not the Domain rules head
    expect(c.querySelector("#exit-rules")!.closest("#routing-panel-rules")!.querySelector("#traffic-rules-bar")).not.toBeNull();
    expect(c.querySelector("#discard-traffic-rules")).toBeNull(); // nothing to discard yet
    act(() => toggle("gw-a").click());
    fireEvent.change(patterns()[0], { target: { value: "z\\.com" } });
    expect(save().disabled).toBe(false);
    expect(save().classList.contains("dirty")).toBe(true);
    expect(c.querySelector("#discard-traffic-rules")).not.toBeNull();

    // the unsaved edit survives a switch to Mesh only on the Connection page — it can no longer be saved there, only discarded
    act(() => (c.querySelector('[data-page="connection"]') as HTMLButtonElement).click());
    fireEvent.click(c.querySelector<HTMLButtonElement>('#route-mode [data-value="mesh"]')!);
    await settle();
    act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    expect(save().disabled).toBe(true);
    expect(c.querySelector<HTMLButtonElement>("#discard-traffic-rules")!.disabled).toBe(false);
  });

  it("deleting a middle row keeps the remaining inputs, their values and focus", async () => {
    const { patterns, deletes, toggle } = await openRouting();
    act(() => toggle("gw-a").click()); // unfold first — member rows (and their delete buttons) don't exist while folded

    expect(patterns().map((i) => i.value)).toEqual(["a\\.com", "b\\.com", "c\\.com"]);
    const [first, , last] = patterns();
    last.focus();

    act(() => deletes()[1].click());

    expect(patterns().map((i) => i.value)).toEqual(["a\\.com", "c\\.com"]);
    expect(patterns()[0]).toBe(first); // same DOM nodes — index keys would have re-used the deleted row's input for "c"
    expect(patterns()[1]).toBe(last);
    expect(document.activeElement).toBe(last); // focus stays on the row the user was in
  });

  // "+ add rule" is one click on a section header (the modal is gone): the row inherits that section's gateway, lands at its
  // block's END (before any LATER section's first row, so table order stays == match priority) and unfolds the block.
  it("+ add rule appends into the right section: end of its block, the section's gateway, unfolded — draft only", async () => {
    const { patterns, toggle, addBtn, save } = await openRouting();
    act(() => addBtn("gw-b").click());
    expect(toggle("gw-b").getAttribute("aria-expanded")).toBe("true"); // the click unfolded gw-b…
    expect(toggle("gw-a").getAttribute("aria-expanded")).toBe("false"); // …and ONLY that one
    const rows = patterns();
    expect(rows).toHaveLength(1); // only the fresh row renders anywhere — an empty pattern, its gateway inherited
    expect(rows[0].closest(".er-member")!.querySelector(".er-gw-mirror")!.textContent).toBe("via exit-b");
    fireEvent.change(rows[0], { target: { value: "n\\.net" } });
    expect(save().classList.contains("dirty")).toBe(true); // nothing persisted yet, though: save is highlighted until it lands

    act(() => {
      toggle("gw-a").click();
      toggle("zz9").click();
    }); // unfold the neighbours to pin the position down
    expect(patterns().map((i) => i.value)).toEqual(["a\\.com", "b\\.com", "c\\.com", "n\\.net", "x\\.io"]); // end of gw-b's block, BEFORE the offline tail's first row
  });

  it("↑/↓ swap only inside a section (edges disabled); save writes the displayed order", async () => {
    const { c, patterns, toggle, save } = await openRouting();
    act(() => {
      toggle("gw-a").click();
      toggle("zz9").click(); // four rows, two sections — the edges are section edges, not table edges
    });

    const up = [...c.querySelectorAll<HTMLButtonElement>('#exit-rules button[aria-label="move rule up"]')];
    const down = [...c.querySelectorAll<HTMLButtonElement>('#exit-rules button[aria-label="move rule down"]')];
    expect(up).toHaveLength(4);
    expect(up[0].disabled).toBe(true); // first of gw-a's block…
    expect(down[2].disabled).toBe(true); // …and last of it: ↑/↓ never cross a block edge (the reducer no-ops there too)…
    expect(up[3].disabled).toBe(true); // the zz9 block is one row — both its arrows are disabled…
    expect(down[3].disabled).toBe(true); // …although another section's row sits right below it in the table
    expect(down[0].disabled).toBe(false);

    act(() => down[0].click()); // a ↓ — the table (and its match priority) reorders…
    expect(patterns().map((i) => i.value)).toEqual(["b\\.com", "a\\.com", "c\\.com", "x\\.io"]);
    expect(save().classList.contains("dirty")).toBe(true);

    fetchMock.mockClear();
    await act(async () => save().click());
    await settle();
    // …and the save writes exactly that order — each row with the gateway it shows, client uids stripped (plan static-exit-node-groups:
    // no `group`, no `default`, no master switch — the target is the Connection picker's to write)
    const body = puts()[0];
    expect(body.exitNodes.rules).toEqual([
      { id: "r2", pattern: "b\\.com", gateway: "gw-a" },
      { id: "r1", pattern: "a\\.com", gateway: "gw-a" },
      { id: "r3", pattern: "c\\.com", gateway: "gw-a" },
      { id: "r9", pattern: "x\\.io", gateway: "zz9" },
    ]);
    expect(String(JSON.stringify(body))).not.toContain("uid");
  });

  // plan static-exit-node-groups: the header's checkbox moves the gateway between domainOff and the on set. Its rules stay
  // stored, visible and editable — dimmed with the header — and the save sends the off-list alongside them. The flip is
  // checked BEFORE the save because the canned GET's re-fetch re-syncs the draft to the original doc.
  it("switching a section off dims its block (kept, editable); on again clears it; the save sends domainOff", async () => {
    const { c, patterns, section, toggle, sw, save } = await openRouting();
    act(() => toggle("gw-a").click());
    expect(sw("gw-a").getAttribute("aria-checked")).toBe("true");

    fireEvent.click(sw("gw-a")); // off
    expect(sw("gw-a").getAttribute("aria-checked")).toBe("false");
    expect(section("gw-a").classList.contains("off")).toBe(true); // the header dims with its badge…
    expect(section("gw-a").textContent).toContain("off");
    expect([...c.querySelectorAll("#exit-rules .er-member")].filter((r) => r.classList.contains("off") && !r.classList.contains("er-group"))).toHaveLength(3); // …and so do its three member rows
    expect(patterns().every((i) => !i.disabled)).toBe(true); // kept, editable — only NOT applied

    fireEvent.click(sw("gw-a")); // switch back on — the entry leaves the list…
    expect(sw("gw-a").getAttribute("aria-checked")).toBe("true");
    expect(section("gw-a").classList.contains("off")).toBe(false);
    fireEvent.click(sw("gw-a")); // …and off again, this time for the save

    fetchMock.mockClear();
    await act(async () => save().click());
    await settle();
    // NOTE: the canned GET answers the ORIGINAL doc, so the save's re-fetch re-syncs the draft (switch back on);
    // a fake that read its PUT back would keep it off — the point here is the slot the PUT carried.
    const body = puts()[0];
    expect(body.exitNodes.domainOff).toEqual(["gw-a"]); // the off-list rides along, naming only the switched-off gateway…
    expect(body.exitNodes.rules).toHaveLength(4); // …and the rules themselves are sent untouched (kept, not deleted)
  });
});

describe("exit-rules editor: dry-run check", () => {
  it("the check body is every row in table order with its own gateway; the test field names the winning rule", async () => {
    fetchMock = stubServer({
      "/api/state": STATE,
      "/api/routing": ROUTING,
      "/api/routing/check": { errors: [], match: { ruleIndex: 1, gateway: "gw-a", candidates: ["gw-a", "gw-b"] } },
    });
    const { c } = await openRouting();

    act(() => {
      const input = c.querySelector("#exit-test-domain") as HTMLInputElement;
      const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!;
      set.call(input, "www.b.com");
      input.dispatchEvent(new Event("input", { bubbles: true }));
    });
    await wait(400);

    const body = checkCalls().at(-1)!;
    expect(body.domain).toBe("www.b.com"); // every row is sent in table order (folded ones too), each naming its own section's gateway
    expect(body.rules).toEqual([
      { pattern: "a\\.com", gateway: "gw-a" },
      { pattern: "b\\.com", gateway: "gw-a" },
      { pattern: "c\\.com", gateway: "gw-a" },
      { pattern: "x\\.io", gateway: "zz9" },
    ]);
    expect("default" in body).toBe(false); // plan full-tunnel-app-domain-rules: an unset ExitNodes.Default is auto — no default key at all
    expect("domainOff" in body).toBe(false); // all sections on → no off-list in the body
    // the verdict row: 1-based rule #N and the winner's label (candidates stay raw ids → shortened forms)
    expect(c.querySelector("#exit-test-result")!.textContent).toBe("rule #2 → exit-a");
    expect(c.querySelector("#exit-test-candidates")!.textContent).toBe("candidates: exit-a, exit-b");
  });

  it("no match falls back to the picked target: default <label>, else the engine's auto-pick", async () => {
    fetchMock = stubServer({
      "/api/state": STATE,
      "/api/routing": { ...ROUTING, exitNodes: { ...ROUTING.exitNodes, default: "gw-b" } }, // the Connection page picked a target
      "/api/routing/check": { errors: [], match: { ruleIndex: null, gateway: null, candidates: [] } },
    });
    const { c } = await openRouting();
    act(() => {
      const input = c.querySelector("#exit-test-domain") as HTMLInputElement;
      const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!;
      set.call(input, "www.nope.io");
      input.dispatchEvent(new Event("input", { bubbles: true }));
    });
    await wait(400);
    expect(checkCalls().at(-1)!.default).toBe("gw-b"); // the dry run carries the picked target…
    expect(c.querySelector("#exit-test-result")!.textContent).toBe("no rule → default exit-b"); // …and so does the row
    expect(c.querySelector("#exit-test-candidates")).toBeNull();
  });

  // plan traffic-rules-switches + static-exit-node-groups: while the draft's Domain rules switch is off the body carries
  // domainRulesEnabled:false plus the off-listed gateways — the server answers rulesOff and the verdict says "not applied".
  it("the dry run follows the draft: domainOff + domainRulesEnabled:false ride along, and the verdict says not applied", async () => {
    fetchMock = stubServer({
      "/api/state": STATE,
      "/api/routing": ROUTING,
      "/api/routing/check": { errors: [], match: { ruleIndex: null, gateway: null, candidates: [] } },
    });
    const { c } = await openRouting();
    act(() => {
      const input = c.querySelector("#exit-test-domain") as HTMLInputElement;
      const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!;
      set.call(input, "a.com");
      input.dispatchEvent(new Event("input", { bubbles: true }));
    });
    await wait(400);
    expect(c.querySelector("#exit-test-result")!.textContent).toBe("no rule → auto (first available)");

    fireEvent.click(c.querySelector("#domain-rules-enabled")!); // the whole section switched off (a draft)
    fireEvent.click(c.querySelector("#domain-section-enabled-gw-a")!); // plus one gateway
    await wait(400);
    const body = checkCalls().at(-1)!;
    expect(body.domainRulesEnabled).toBe(false);
    expect(body.domainOff).toEqual(["gw-a"]); // the off gateway's rules still ride along for validation…
    expect(body.rules).toHaveLength(4); // …they are simply never matched
    expect(c.querySelector("#exit-test-result")!.textContent).toBe("no rule → auto (first available) (domain rules are off — not applied)");
    expect(c.querySelector("#domain-rules-off")).not.toBeNull(); // and the section says so
  });
});
