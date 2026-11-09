// The exit-rules editor in jsdom against the real App wiring (plan exit-rules-mandatory-groups-collapse): group blocks are
// FOLDED by default — member rows appear only while their header's chevron says open, and a file-borne rule naming no group
// (a hand edit) never renders at all. Rows are keyed by the client-only uid, so deleting a middle row leaves the remaining rows' DOM (node
// identity, focus, values) in place; "+ add rule" is now a modal that requires an existing group + pattern; the capture
// target picker offers groups only and toasts instead of appending when there are none yet. The uid never reaches the server.
// Plan traffic-rules-app-groups: the editor is the Traffic rules sub-tab's "Domain rules" section — save / discard live on that
// sub-tab's ONE bar (#save-traffic-rules, enabled only while something is dirty and the mode is not Mesh only).
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

// one group with three members (one lowercase ref — matched case-insensitively like everywhere else; the per-row gateway
// picks are stale ON PURPOSE: a member's effective exit-node is its GROUP's) plus a hand-edited row naming no group that must never render.
const ROUTING = {
  localSubnets: [],
  routeMode: "full", // plan full-tunnel-app-domain-rules: the editor acts in Full tunnel
  exitNodes: {
    default: "",
    groups: [{ name: "G", gateway: "gw1" }],
    rules: [
      { id: "r1", pattern: "a\\.com", gateway: "staleA", group: "G" },
      { id: "r2", pattern: "b\\.com", gateway: "gwB", group: "g" }, // lowercase ref, matched case-insensitively like everywhere else
      { id: "r3", pattern: "c\\.com", gateway: "staleC", group: "G" },
      { id: "u1", pattern: "gone\\.", gateway: "gwU", group: "Gone" }, // a dangling ref from a hand edit — dropped on load, so never rendered nor saved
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
  // the header's chevron is the ONLY aria-expanded control in the table — one per group block, folded (false) by default
  const toggles = () => [...view.container.querySelectorAll<HTMLButtonElement>('#exit-rules tr.er-group button[aria-expanded]')];
  return { view, patterns, deletes, toggles };
}

describe("exit-rules editor", () => {
  // plan full-tunnel-app-domain-rules: the rules apply in Full tunnel — so the editor is live there and inert (with the mesh-only hint) in Mesh only
  it.each([
    ["full", false],
    ["mesh", true],
  ] as const)("%s: the editor's controls are disabled = %s", async (mode, off) => {
    fetchMock = stubServer({ "/api/routing": { ...ROUTING, routeMode: mode } });
    const { view, patterns, toggles } = await openRouting();
    const c = view.container;
    for (const id of ["#new-group", "#add-rule"]) expect(c.querySelector<HTMLButtonElement>(id)!.disabled).toBe(off);
    expect(c.querySelector<HTMLButtonElement>("#save-traffic-rules")!.disabled).toBe(true); // clean: nothing to save in either mode
    act(() => toggles()[0].click()); // folding stays available either way
    expect(patterns().every((i) => i.disabled === off)).toBe(true);
    expect(c.querySelector<HTMLInputElement>("#exit-rules .er-gname")!.disabled).toBe(off);
    // plan #74: the hint left the section — the one page-level #routing-inert banner carries it now
    expect(c.querySelector("#exit-rules-inert")).toBeNull();
    expect(c.querySelector("#routing-inert")?.textContent ?? null).toBe(off ? "mesh only — internet, DNS and exit routing are untouched" : null);
  });

  // plan traffic-rules-switches: the read-only unmatched-traffic mirror left this section for the top of the sub-tab (above App rules) —
  // nothing between the Domain rules head and the end of the panel holds it any more
  it("the unmatched-traffic mirror (#exit-default) is not part of the Domain rules section", async () => {
    const { view } = await openRouting();
    const c = view.container;
    const head = [...c.querySelectorAll("#routing-panel-rules h3")].find((h) => h.textContent === "Domain rules")!.closest(".net-head")!;
    const after: Element[] = [];
    for (let el = head.nextElementSibling; el; el = el.nextElementSibling) after.push(el);
    expect(after.some((el) => el.matches('#exit-default, label[for="exit-default"]') || el.querySelector("#exit-default"))).toBe(false);
    expect(c.querySelectorAll("#exit-default")).toHaveLength(1); // still there — once, above the sections
  });

  it("save / discard live on the Traffic rules bar: enabled by an edit, never in Mesh only; discard stays available there", async () => {
    const { view, patterns, toggles } = await openRouting();
    const c = view.container;
    const save = () => c.querySelector<HTMLButtonElement>("#save-traffic-rules")!;
    expect(save().closest("#traffic-rules-bar")).not.toBeNull(); // the sub-tab's bar, not the Domain rules head
    expect(c.querySelector("#exit-rules")!.closest("#routing-panel-rules")!.querySelector("#traffic-rules-bar")).not.toBeNull();
    expect(c.querySelector("#discard-traffic-rules")).toBeNull(); // nothing to discard yet
    act(() => toggles()[0].click());
    fireEvent.change(patterns()[0], { target: { value: "z\\.com" } });
    expect(save().disabled).toBe(false);
    expect(save().classList.contains("dirty")).toBe(true);
    expect(c.querySelector("#discard-traffic-rules")).not.toBeNull();

    // the unsaved edit survives a switch to Mesh only on the Connection page — it can no longer be saved there, only discarded
    act(() => (c.querySelector('[data-page="connection"]') as HTMLButtonElement).click());
    fireEvent.change(c.querySelector("#route-mode")!, { target: { value: "mesh" } });
    await settle();
    act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    expect(save().disabled).toBe(true);
    expect(c.querySelector<HTMLButtonElement>("#discard-traffic-rules")!.disabled).toBe(false);
  });

  it("member rows are hidden by default; the header chevron unfolds them and folds them again", async () => {
    const { view, patterns, toggles } = await openRouting();
    expect(toggles()).toHaveLength(1); // one group block…
    expect(patterns()).toHaveLength(0); // …folded: no member rows — the dangling-ref row never renders either way
    expect(view.container.querySelector("#exit-rules-empty")).toBeNull(); // grouped rules DO exist, so the empty hint stays away

    const toggle = toggles()[0];
    expect(toggle.getAttribute("aria-label")).toBe("expand group G");
    act(() => toggle.click());

    expect(patterns().map((i) => i.value)).toEqual(["a\\.com", "b\\.com", "c\\.com"]); // the members appear under their header, in block order…
    const mirrors = [...view.container.querySelectorAll("#exit-rules .er-gw-mirror")];
    expect(mirrors.map((m) => m.textContent)).toEqual(["via gw1…", "via gw1…", "via gw1…"]); // …each mirroring the GROUP's gateway, not its stale per-row pick

    act(() => toggles()[0].click()); // fold again — same button, state flipped
    expect(toggles()[0].getAttribute("aria-label")).toBe("expand group G"); // folded: it offers expanding once more
    expect(patterns()).toHaveLength(0);
  });

  it("deleting a middle row keeps the remaining inputs, their values and focus", async () => {
    const { patterns, deletes, toggles } = await openRouting();
    act(() => toggles()[0].click()); // unfold first — member rows (and their delete buttons) don't exist while folded

    expect(patterns().map((i) => i.value)).toEqual(["a\\.com", "b\\.com", "c\\.com"]);
    const [first, , last] = patterns();
    last.focus();

    act(() => deletes()[1].click());

    expect(patterns().map((i) => i.value)).toEqual(["a\\.com", "c\\.com"]);
    expect(patterns()[0]).toBe(first); // same DOM nodes — index keys would have re-used the deleted row's input for "c"
    expect(patterns()[1]).toBe(last);
    expect(document.activeElement).toBe(last); // focus stays on the row the user was in
  });

  it("save sends the wire shape only — no client uid, dangling-ref rows dropped", async () => {
    const { view, deletes, toggles } = await openRouting();
    act(() => toggles()[0].click());
    act(() => deletes()[1].click()); // drop "b" from the middle of G's block…
    fetchMock.mockClear();

    await act(async () => (view.container.querySelector("#save-traffic-rules") as HTMLButtonElement).click());
    await settle();

    const put = fetchMock.mock.calls.find(([path, init]) => path === "/api/routing" && init?.method === "PUT");
    expect(put).toBeDefined();
    const raw = String(put![1]!.body);
    expect(raw).not.toContain("uid"); // the client-only row key never leaves…
    // …and what does leave is exactly the grouped rows in displayed order: members carry their GROUP's gateway (stale per-row picks gone), and the dangling-ref line is gone — membership is mandatory, so the server would reject it
    // plan route-mode-selector: no master switch and no `default` (absent = kept) — the target is the Connection picker's to write
    expect(JSON.parse(raw)).toEqual({
      exitNodes: {
        groups: [{ name: "G", gateway: "gw1" }],
        rules: [
          { id: "r1", pattern: "a\\.com", gateway: "gw1", group: "G" },
          { id: "r3", pattern: "c\\.com", gateway: "gw1", group: "G" }, // the lowercase-ref member normalizes to G's spelling on the wire too
        ],
      },
    });
  });
});

const wait = (ms: number) => act(async () => void (await new Promise((r) => setTimeout(r, ms))));
const checkCalls = () =>
  fetchMock.mock.calls.filter(([path]) => path === "/api/routing/check").map(([, init]) => JSON.parse(String(init!.body)));

describe("exit-rules editor: reorder + dry-run check", () => {
  it("↑/↓ reorder member rows inside their block (edges disabled); save writes the displayed order", async () => {
    const { view, patterns, toggles } = await openRouting();
    act(() => toggles()[0].click()); // unfold — the move buttons live on the member rows

    const up = [...view.container.querySelectorAll<HTMLButtonElement>('#exit-rules button[aria-label="move rule up"]')];
    const down = [...view.container.querySelectorAll<HTMLButtonElement>('#exit-rules button[aria-label="move rule down"]')];
    expect(up).toHaveLength(3); // the dangling-ref row carries no buttons at all — it isn't rendered

    expect(up[0].disabled).toBe(true); // first of G's block…
    expect(down[2].disabled).toBe(true); // …and last: ↑/↓ never cross a block edge (the reducer no-ops there too)

    act(() => down[0].click()); // a ↓ — the table (and its match priority) reorders…
    expect(patterns().map((i) => i.value)).toEqual(["b\\.com", "a\\.com", "c\\.com"]);
    expect(view.container.querySelector("#save-traffic-rules")!.classList.contains("dirty")).toBe(true);

    fetchMock.mockClear();
    await act(async () => (view.container.querySelector("#save-traffic-rules") as HTMLButtonElement).click());
    await settle();
    const put = fetchMock.mock.calls.find(([path, init]) => path === "/api/routing" && init?.method === "PUT");
    // …and the save writes exactly that order — grouped members only (the dangling-ref row is gone), each with G's gateway
    expect(JSON.parse(String(put![1]!.body)).exitNodes.rules.map((r: { pattern: string; group: string }) => [r.pattern, r.group])).toEqual([
      ["b\\.com", "G"],
      ["a\\.com", "G"],
      ["c\\.com", "G"],
    ]);
  });

  it("outlines the rows the server rejects ~300 ms after an edit, and save stays enabled", async () => {
    fetchMock = stubServer({
      "/api/routing": { localSubnets: [], routeMode: "full", exitNodes: { default: "", groups: [{ name: "G", gateway: "gw2" }], rules: [
        { id: "r1", pattern: "a\\.com", gateway: "stale-gw", group: "G" }, // the row's own pick is stale on purpose — G's gateway wins on the wire
        { id: "r2", pattern: "b\\.com", gateway: "gw9", group: "g" },      // lowercase ref, matched case-insensitively like everywhere else
      ] } },
      "/api/routing/check": { errors: [{ index: 1, message: "bad regex: ( unclosed" }] },
    });
    const { view, patterns, toggles } = await openRouting();
    act(() => toggles()[0].click()); // unfold — the pattern inputs don't exist while folded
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
    // both rows are G members, so the sent list carries GROUP's gateway for each (the stale per-row picks never reach it) — and index 1 below maps onto exactly this second row
    // plan full-tunnel-app-domain-rules: an unset ExitNodes.Default is auto — the dry run carries no default at all (the engine's auto-pick)
    // plan traffic-rules-switches: each rule names its group (the server skips switched-off groups); all groups on → no groups list, no section key
    expect(calls[0]).toEqual({ rules: [{ pattern: "a\\.com", gateway: "gw2", group: "G" }, { pattern: "b(", gateway: "gw2", group: "G" }] });
    const bad = patterns()[1];
    expect(bad.classList.contains("input-error")).toBe(true);
    expect(bad.title).toBe("bad regex: ( unclosed");
    expect(bad.closest("td")!.querySelector(".er-error")!.textContent).toBe("bad regex: ( unclosed");
    expect(patterns()[0].classList.contains("input-error")).toBe(false);
    expect((view.container.querySelector("#save-traffic-rules") as HTMLButtonElement).disabled).toBe(false);
  });

  it("the test-domain field shows the matching rule and the candidates", async () => {
    // re-stub BEFORE renderAuthed — openRouting() signs in against this table (same pattern as the check-outline test above)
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

    expect(checkCalls().at(-1)!.domain).toBe("www.b.com"); // the sent rules are G's three members in block order (the dangling-ref row gone), so index 1 is "b"…
    expect(view.container.querySelector("#exit-test-result")!.textContent).toBe("rule #2 (group G) → gw2…"); // …and its group rides along now that every rendered rule belongs to one
    expect(view.container.querySelector("#exit-test-candidates")!.textContent).toBe("candidates: gw2…, gw1…");
  });
});

describe("+ add rule modal", () => {
  it("is disabled with a hint while there are no groups yet (the table renders nothing but the empty hint)", async () => {
    fetchMock = stubServer({ "/api/routing": { localSubnets: [], routeMode: "full", exitNodes: { default: "", rules: [] } } }); // no groups key at all
    const { view, patterns } = await openRouting();

    expect(view.container.querySelectorAll("#exit-rules tbody tr")).toHaveLength(0); // no rows…
    expect(patterns()).toHaveLength(0); // …and there are no group headers either — nothing to fold or expand
    expect(view.container.querySelector("#exit-rules-empty")!.textContent).toContain("no rules");

    const btn = view.container.querySelector("#add-rule") as HTMLButtonElement;
    expect(btn.disabled).toBe(true); // nowhere for a rule could be born yet…
    expect(btn.title).toBe("create a group first"); // …so the button says so instead of opening an empty modal
  });

  it("requires a picked group AND a pattern, then appends into that group with inherited gateway and unfolds it", async () => {
    fetchMock = stubServer({ "/api/routing": { localSubnets: [], routeMode: "full", exitNodes: { default: "", groups: [{ name: "G", gateway: "gw1" }, { name: "H", gateway: "gw2" }], rules: [
      { id: "r1", pattern: "a\\.com", gateway: "staleA", group: "G" }, // G has a member; H is empty — the pick must decide where the new row lands
    ] } } });
    const { view, patterns } = await openRouting();

    act(() => (view.container.querySelector("#add-rule") as HTMLButtonElement).click()); // enabled now that groups exist
    const dlg = () => document.querySelector('[role="dialog"]')!;
    expect(dlg()).not.toBeNull();

    act(() => (dlg().querySelector("#arr-create") as HTMLButtonElement).click()); // nothing picked, nothing typed…
    expect((dlg().querySelector("#arr-error")!.textContent ?? "")).toContain("pick the group for this rule"); // …and it refuses — every rule belongs to a group

    const hUid = [...dlg().querySelectorAll<HTMLOptionElement>("#arr-group option")].find((o) => o.textContent === "H")!.value;
    fireEvent.change(dlg().querySelector("#arr-group")!, { target: { value: hUid } }); // pick H (by uid — the option's identity, not its label)…
    act(() => (dlg().querySelector("#arr-create") as HTMLButtonElement).click());
    expect((dlg().querySelector("#arr-error")!.textContent ?? "")).toContain("give the rule a pattern"); // …but still refuses without a pattern

    fireEvent.change(dlg().querySelector("#arr-pattern")!, { target: { value: "h\\.com" } });
    act(() => (dlg().querySelector("#arr-create") as HTMLButtonElement).click());
    await settle(); // plan #72 task 06: the add is dry-run gated — the dialog closes only after /api/routing/check answers

    expect(document.querySelector('[role="dialog"]')).toBeNull(); // closed…
    const toggles = [...view.container.querySelectorAll<HTMLButtonElement>('#exit-rules tr.er-group button[aria-expanded]')];
    expect(toggles.map((t) => t.getAttribute("aria-label"))).toEqual(["expand group G", "collapse group H"]); // …and it unfolded the picked block — and ONLY that one (G stays folded, state is per-block local React)

    const rows = patterns();
    expect(rows.length).toBe(1); // only the fresh row is visible anywhere in the table…
    expect(rows[0].value).toBe("h\\.com"); // …with exactly what was typed (trimmed by the store)…
    expect(rows[0]!.closest("tr")!.querySelector(".er-gw-mirror")!.textContent).toBe("via gw2…"); // …inheriting H's gateway — no separate picker on purpose
    expect(view.container.querySelector("#save-traffic-rules")!.classList.contains("dirty")).toBe(true); // nothing persisted yet, though: save is highlighted until it lands
  });
});

describe("capture target picker", () => {
  it("offers existing groups only and auto-picks the first one (no '(no group)', no separate gateway)", async () => {
    const { view } = await openRouting(); // ROUTING: G + a dangling-ref row — only G may appear as a pickable target

    act(() => (view.container.querySelector('[data-routing-sub="capture"]') as HTMLButtonElement).click()); // the picker lives in this sub-tab's panel…
    await settle(); // …and its fallback effect settles with it

    const sel = view.container.querySelector<HTMLSelectElement>("#capture-group")!;
    expect([...sel.options].map((o) => o.value)).toEqual(["G"]); // existing groups only — the "(no group)" option is gone…
    expect(sel.value).toBe("G"); // …and nothing picked reads as the first group, like an old uncontrolled select's default display

    expect(view.container.querySelector("#capture-gateway")).toBeNull(); // a group implies its own gateway — there is no picker for one any more…
    expect((view.container.querySelector("#capture-target-note") as HTMLElement).textContent).toContain("gw1"); // …the picked group's exit-node shows in the note instead
  });

  it("zero groups: no target select at all — a 'create a group in Domain rules →' control replaces it, add stays disabled (plan #74)", async () => {
    fetchMock = stubServer({ "/api/routing": { localSubnets: [], routeMode: "full", exitNodes: { default: "", rules: [] } }, "/api/domains": { domains: [
      { domain: "x.example.com", count: 3, firstSeenUtc: "2026-01-01T00:00:00Z", lastSeenUtc: "2026-01-01T00:00:01Z", suggestedPattern: "(?:^|\\.)x\\.example\\.com$", domainGroup: "example.com", groupSuggestedPattern: "(?:^|\\.)example\\.com$" },
    ] } }); // a captured family is available to select — what is missing is the GROUP, and now the UI says so up front
    const { view } = await openRouting();

    act(() => (view.container.querySelector('[data-routing-sub="capture"]') as HTMLButtonElement).click());
    await settle();
    expect(view.container.querySelectorAll("#capture-table .cap-check")).toHaveLength(1); // sanity: the family row rendered…
    expect(view.container.querySelector("#capture-group")).toBeNull(); // …but with zero groups there is NO empty select any more…
    expect(view.container.querySelector("#capture-target-note")).toBeNull(); // …and no gateway note either

    const link = view.container.querySelector("#capture-create-group") as HTMLButtonElement;
    expect(link.textContent).toContain("create a group in Domain rules →"); // the control is the UI's word — App's "create a group first" toast guard stays only for the stale-pick case

    act(() => (view.container.querySelectorAll<HTMLInputElement>(".cap-gcheck")[0] as HTMLInputElement).click()); // select the family…
    expect((view.container.querySelector("#capture-add") as HTMLButtonElement).disabled).toBe(true); // …and "add selected" is disabled — nothing to add to, so the toast is unreachable

    act(() => link.click()); // the control rides the store's own sub-tab path, exactly like the NavBar
    await settle();
    expect((view.container.querySelector('[data-routing-sub="rules"]') as HTMLButtonElement).getAttribute("aria-selected")).toBe("true"); // Traffic rules is the active sub-tab…
    expect(view.container.querySelector("#routing-panel-rules")!.className).not.toContain("hidden"); // …its panel visible…
    expect(view.container.querySelector("#routing-panel-capture")!.className).toContain("hidden"); // …and Capture's hidden

    const puts = fetchMock.mock.calls.filter(([path, init]) => path === "/api/routing" && (init?.method ?? "GET") !== "GET");
    expect(puts).toHaveLength(0); // …nothing was appended or saved anywhere — the selection is kept for when a group exists
    expect(view.container.querySelectorAll("#exit-rules tbody tr")).toHaveLength(0); // …and the rule editor is still empty
  });
});

// #106 — phone-class widths wrap the group band and the bare "→" used to be left floating at the end of the name line
// (audit: routing-rules at 360 px). The separator and the gateway picker are ONE unit now, so they wrap together and
// the arrow leads the picker line; this is the structural proof of that unit.
describe("group band arrow + picker unit (#106)", () => {
  it("the → sits with the gateway picker in one wrapper that is a direct child of the band", async () => {
    const { view } = await openRouting();
    const band = view.container.querySelector("#exit-rules tr.er-group .er-group-cell");
    if (!band) throw new Error("no group header band rendered");
    const wrap = band.querySelector(":scope > .er-ggateway");
    if (!wrap) throw new Error("the band renders no arrow+picker wrapper");
    expect(wrap.querySelector(".dim")?.textContent).toBe("→"); // the separator lives inside the unit…
    expect(wrap.querySelector("select.er-ggw")).not.toBeNull(); // …together with the group's gateway picker
    expect([...band.querySelectorAll(":scope > .dim")]).toHaveLength(0); // no free-floating separator is left in the band
  });
});
