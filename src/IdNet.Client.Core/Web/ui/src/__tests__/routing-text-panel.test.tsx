// The Traffic rules TEXT MODE (issue #366) through the real App + store against the fake server — the spec's
// acceptance criteria, pinned end to end:
// - the toggle both ways, the pick persisted per browser (default table), the table editor's controls stepping aside;
// - entering text on a saved table seeds the box with serializeRoutingTable(draft) — and does NOT dirty the draft;
// - typing a table in text mode compiles into the draft (node name → id, "- " → disabled) and the table shows it;
// - per-line errors under the box in the spec's wording; Save disabled and the table toggle blocked while they stand;
// - the last-good draft survives a bad edit; the dry run's per-row errors land on their text lines;
// - edit → byte-revert converges: the reverted text survives, the dirty bar goes quiet and the snapshot ids carry back (R2-F1);
// - the persisted pick's refusals: an unrepresentable saved draft lands in the table with the named reason when the
//   fetch lands it (the re-sync gate) — never as a standing parse error in the box (R3-F3);
// - Save is the UNCHANGED PUT (rows in order, `default` present only when it moved) + toast + re-fetch;
// - Discard re-serializes the text from the saved snapshot;
// - a Connection-page Default pick re-syncs UNTOUCHED text; edited text is never overwritten and its Default rides Save.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { CHECK_DEBOUNCE_MS } from "../hooks/useRoutingCheck";
import { RULES_MODE_KEY } from "../pages/routing/TrafficRulesPanel";
import { serializeRoutingTable } from "../pages/routing/routingText";
import type { Rule } from "../types";
import { persistRoutingPuts, renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
  localStorage.clear();
  history.replaceState(null, "", "/");
});

const PLATFORM = { name: "Linux", apps: true, localExit: true, appExitNodes: true };
const GATEWAYS = [
  { nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" },
  { nodeId: "gw2", name: "amsterdam", overlayIp: "10.0.0.12" },
];
const TABLE = {
  rules: [
    { id: "d1", kind: "ip", match: "192.168.1.0/24", action: "local", nodeId: null, enabled: true },
    { id: "d2", kind: "domain", match: "local-media\\.", action: "local", nodeId: null, enabled: true },
    { id: "f1", kind: "domain", match: "(?:^|\\.)doubleclick\\.net$", action: "block", nodeId: null, enabled: true },
    { id: "f2", kind: "domain", match: "a\\.com", action: "gateway", nodeId: "gw1", enabled: true },
  ],
};

const debounce = () => act(async () => void (await new Promise((r) => setTimeout(r, CHECK_DEBOUNCE_MS + 100))));

async function open(routingDoc: Record<string, unknown> = TABLE, opts: { mode?: string; check?: unknown } = {}) {
  const fetchMock = stubServer({
    "/api/state": { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: PLATFORM, gateways: GATEWAYS },
    "/api/routing": routingDoc,
    ...(opts.check !== undefined ? { "/api/routing/check": opts.check } : {}),
  });
  persistRoutingPuts(fetchMock, routingDoc);
  if (opts.mode) localStorage.setItem(RULES_MODE_KEY, opts.mode); // the persisted pick — read at the panel's mount
  history.replaceState(null, "", "/#/routing");
  const { view } = await renderAuthed();
  await settle();
  return { c: view.container, fetchMock };
}

const box = (c: HTMLElement) => c.querySelector("#rules-text") as HTMLTextAreaElement;
const modeBtn = (c: HTMLElement, value: "table" | "text") => c.querySelector(`#rules-mode [data-value="${value}"]`) as HTMLButtonElement;
const editText = (c: HTMLElement, text: string) => act(() => void fireEvent.change(box(c), { target: { value: text } }));
const toMode = (c: HTMLElement, value: "table" | "text") => act(() => modeBtn(c, value).click());
const dot = (c: HTMLElement) => c.querySelector('[data-page="routing"] .dirty-dot');
const saveBtn = (c: HTMLElement) => c.querySelector("#save-traffic-rules") as HTMLButtonElement;
const errorLines = (c: HTMLElement) => [...c.querySelectorAll("#rules-text-errors li")].map((li) => li.textContent ?? "");
const gateReasons = (c: HTMLElement) => [...c.querySelectorAll("#rules-text-gate li")].map((li) => li.textContent ?? "");
const putBodies = (fm: ReturnType<typeof stubServer>) => fm.mock.calls.filter(([p, init]) => p === "/api/routing" && init?.method === "PUT").map(([, init]) => JSON.parse(String(init!.body)));
// the draft the fixture renders, as the grammar sees it (uids are client-side; serialize ignores them)
const fixtureText = () => serializeRoutingTable(TABLE.rules.map((r, i) => ({ ...r, uid: "u" + i }) as Rule), "", GATEWAYS);

describe("the table|text toggle", () => {
  it("text on a saved table seeds the box with serializeRoutingTable(draft) — sections in table order, the Default's word — and does NOT dirty the draft", async () => {
    const { c } = await open();
    toMode(c, "text");
    expect(box(c).value).toBe(fixtureText());
    expect(box(c).value).toContain("default auto\n");
    expect(box(c).value.indexOf("this device")).toBeLessThan(box(c).value.indexOf("block\n")); // the table's own order
    expect(box(c).value.indexOf("block\n")).toBeLessThan(box(c).value.indexOf("node frankfurt\n"));
    expect(dot(c)).toBeNull(); // entering the mode is a view change — the draft is untouched, the bar stays quiet
    expect(saveBtn(c).disabled).toBe(true);
    // the table editor's controls step aside in text mode; the toggle leads in both
    expect(c.querySelector("#add-rule-app")).toBeNull();
    expect(c.querySelector("#routing-default-select")).toBeNull();
    expect(c.querySelector("#routing-table")).toBeNull();
    expect(localStorage.getItem(RULES_MODE_KEY)).toBe("text"); // the pick persists per browser
  });

  it("text back to table restores the row editor; the pick persists both ways", async () => {
    const { c } = await open();
    toMode(c, "text");
    toMode(c, "table");
    expect(c.querySelector("#routing-table")).not.toBeNull();
    expect(box(c)).toBeNull();
    expect(c.querySelectorAll("#routing-table [id^='rule-row-']")).toHaveLength(4);
    expect(c.querySelector("#add-rule-app")).not.toBeNull();
    expect(localStorage.getItem(RULES_MODE_KEY)).toBe("table");
  });

  it("a persisted text pick opens the panel in text mode — seeded at mount, re-synced when the routing fetch lands", async () => {
    const { c } = await open(TABLE, { mode: "text" });
    expect(box(c)).not.toBeNull(); // text mode from the first frame — no click needed
    expect(box(c).value).toBe(fixtureText()); // the mount seed was re-serialized once the fetch landed
    expect(dot(c)).toBeNull();
  });
});

describe("the table→text gate (issue #366 F2)", () => {
  it("an empty-match row (a fresh '+ app row') blocks the switch — the panel stays in the table and names the row", async () => {
    const { c } = await open({ rules: [{ id: "a1", kind: "app", match: "", action: "gateway", nodeId: null, enabled: true }] });
    toMode(c, "text"); // click the text toggle — the draft does not round-trip, so the switch is refused
    expect(box(c)).toBeNull(); // stayed in the table — no text box
    expect(c.querySelector("#routing-table")).not.toBeNull(); // the table editor is still showing
    expect(localStorage.getItem(RULES_MODE_KEY)).not.toBe("text"); // the persisted pick did not move to text
    expect(gateReasons(c)).toEqual(["row 1: the match must not be empty"]); // the reason names the offending row
  });

  it("a domain regex that does not compile blocks the switch and names the row", async () => {
    const { c } = await open({ rules: [{ id: "d1", kind: "domain", match: "(unclosed", action: "block", nodeId: null, enabled: true }] });
    toMode(c, "text");
    expect(box(c)).toBeNull();
    const reasons = gateReasons(c);
    expect(reasons).toHaveLength(1);
    expect(reasons[0]).toContain("row 1");
    expect(reasons[0]).toContain("bad regex '(unclosed'");
  });

  it("a non-CIDR ip match blocks the switch and names the row", async () => {
    const { c } = await open({ rules: [{ id: "i1", kind: "ip", match: "10.0.0.1", action: "local", nodeId: null, enabled: true }] });
    toMode(c, "text");
    expect(box(c)).toBeNull();
    const reasons = gateReasons(c);
    expect(reasons).toHaveLength(1);
    expect(reasons[0]).toContain("row 1");
    expect(reasons[0]).toContain("'10.0.0.1' is not a valid IPv4 CIDR");
  });

  it("a gateway row on a non-hex node the list does not know blocks the switch and names the row", async () => {
    const { c } = await open({ rules: [{ id: "g1", kind: "app", match: "org.x", action: "gateway", nodeId: "zzz", enabled: true }] });
    toMode(c, "text");
    expect(box(c)).toBeNull();
    const reasons = gateReasons(c);
    // the grammar reports TWO problems for this draft — the unknown "node zzz" header AND the row it orphans —
    // and textGateReasons maps both back to the one offending row, so every reason names row 1
    expect(reasons.length).toBeGreaterThan(0);
    expect(reasons.every((r) => r.startsWith("row 1:"))).toBe(true);
    expect(reasons.some((r) => r.includes('unknown node "zzz"'))).toBe(true); // the unknown node is named
  });

  it("a draft that round-trips switches to text normally — the gate never blocks a representable table", async () => {
    const { c } = await open(); // the TABLE fixture round-trips through the grammar
    toMode(c, "text");
    expect(box(c)).not.toBeNull(); // the switch went through
    expect(c.querySelector("#rules-text-gate")).toBeNull(); // no gate reason
    expect(localStorage.getItem(RULES_MODE_KEY)).toBe("text");
  });

  it("fixing the offending row clears the gate — the reason lifts with the draft and the next switch goes through", async () => {
    const { c } = await open({ rules: [{ id: "a1", kind: "app", match: "", action: "gateway", nodeId: null, enabled: true }] });
    toMode(c, "text"); // refused — the reason stands over the table
    expect(gateReasons(c)).toHaveLength(1);
    act(() => {
      fireEvent.change(c.querySelector("#routing-table .rr-match") as HTMLInputElement, { target: { value: "org.example.app" } });
    });
    expect(c.querySelector("#rules-text-gate")).toBeNull(); // the draft moved — the stale reason cleared
    toMode(c, "text"); // the draft round-trips now — the switch goes through
    expect(box(c)).not.toBeNull();
  });
});

describe("the persisted pick's refusals (issue #366 R3-F3)", () => {
  // The app boots on Connection and the routing fetch lands at entry — the panel (mounted hidden from boot, the
  // store still empty) seeds its text from the empty draft; when the fetch lands the SAVED draft, the untouched-text
  // re-sync is about to write its serialization, and the gate round-trips it FIRST: an unrepresentable draft (an
  // out-of-band write left a row the grammar rejects) falls back to the TABLE with the named reason instead of
  // opening the box with a standing parse error, Save disabled and the table toggle blocked.
  async function openRoutingWithSaved(routingDoc: Record<string, unknown>) {
    const fetchMock = stubServer({
      "/api/state": { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: PLATFORM, gateways: GATEWAYS },
      "/api/routing": routingDoc,
    });
    persistRoutingPuts(fetchMock, routingDoc);
    localStorage.setItem(RULES_MODE_KEY, "text"); // the persisted pick — read at the panel's mount
    const { view } = await renderAuthed(); // boots on connection; the routing fetch lands with the doc above
    const c = view.container;
    act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    return { c, fetchMock };
  }

  it("a persisted text pick with a draft the grammar cannot represent lands in the TABLE with the gate's reason — no standing parse error", async () => {
    const { c } = await openRoutingWithSaved({ rules: [{ id: "a1", kind: "app", match: "", action: "gateway", nodeId: null, enabled: true }] });
    expect(box(c)).toBeNull(); // refused into the table — the textarea never shows the bad serialization
    expect(c.querySelector("#routing-table")).not.toBeNull(); // the table editor is showing, its controls free
    expect(gateReasons(c)).toEqual(["row 1: the match must not be empty"]); // the gate names the offending row
    expect(localStorage.getItem(RULES_MODE_KEY)).toBe("text"); // the pick survives the refusal — fix the row and text opens
    expect(dot(c)).toBeNull(); // the draft is the server truth — nothing dirty
  });

  it("the same flow with a representable draft opens in text mode, seeded from the saved table — the gate never blocks a table that round-trips", async () => {
    const { c } = await openRoutingWithSaved(TABLE);
    expect(box(c)).not.toBeNull(); // text mode — no refusal
    expect(box(c).value).toBe(fixtureText()); // seeded from the SAVED draft (the re-sync wrote it once, untouched)
    expect(c.querySelector("#rules-text-gate")).toBeNull(); // no gate reason
    expect(dot(c)).toBeNull();
  });

  it("fixing the refused row in the table lifts the reason and the text toggle opens — the refusal discipline is the switch discipline", async () => {
    const { c } = await openRoutingWithSaved({ rules: [{ id: "a1", kind: "app", match: "", action: "gateway", nodeId: null, enabled: true }] });
    expect(gateReasons(c)).toHaveLength(1);
    act(() => {
      fireEvent.change(c.querySelector("#routing-table .rr-match") as HTMLInputElement, { target: { value: "org.example.app" } });
    });
    expect(c.querySelector("#rules-text-gate")).toBeNull(); // the draft moved — the reason lifted with it
    toMode(c, "text"); // the draft round-trips now — the pick's mode opens
    expect(box(c)).not.toBeNull();
    expect(box(c).value).toContain("org.example.app");
  });
});

describe("editing in text mode", () => {
  it("an empty table typed as text compiles into the draft — the node name resolves, and the table shows the row", async () => {
    const { c } = await open({ rules: [] });
    toMode(c, "text");
    editText(c, "node frankfurt\n  app org.telegram.messenger\n");
    expect(errorLines(c)).toEqual([]);
    expect(dot(c)).not.toBeNull(); // the compile dirtied the working set — Save lights up
    toMode(c, "table");
    const row = c.querySelector("#routing-table [id^='rule-row-']")!;
    expect(row).not.toBeNull();
    expect((row.querySelector(".rr-kind") as HTMLSelectElement).value).toBe("app");
    expect((row.querySelector(".rr-match") as HTMLInputElement).value).toBe("org.telegram.messenger");
    expect((row.querySelector(".rr-action") as HTMLSelectElement).value).toBe("gateway");
    expect((row.querySelector(".rr-node") as HTMLSelectElement).value).toBe("gw1"); // the name resolved from the gateway list
  });

  it("a `- ` row under `this device` lands disabled — the table's off row", async () => {
    const { c } = await open({ rules: [] });
    toMode(c, "text");
    editText(c, "this device\n  - app org.mozilla.firefox\n");
    toMode(c, "table");
    const row = c.querySelector("#rules-direct [id^='rule-row-']")!;
    expect(row.classList.contains("off")).toBe(true);
    expect(row.textContent).toContain("off"); // the off badge
    expect((row.querySelector('[role="switch"]') as HTMLButtonElement).getAttribute("aria-checked")).toBe("false");
    expect((row.querySelector(".rr-action") as HTMLSelectElement).value).toBe("local");
  });

  it("an ip row under a node section: the row parses and rides the node — the table shows it with the gateway action and its node picker", async () => {
    const { c } = await open({ rules: [] });
    toMode(c, "text");
    editText(c, "node frankfurt\n  ip 10.0.0.0/8\n");
    expect(errorLines(c)).toEqual([]); // issue #622: the old line error is gone — the grammar accepts the row
    expect(dot(c)).not.toBeNull(); // the compile dirtied the working set — Save lights up
    toMode(c, "table");
    const row = c.querySelector("#routing-table [id^='rule-row-']")!;
    expect(row).not.toBeNull();
    expect((row.querySelector(".rr-kind") as HTMLSelectElement).value).toBe("ip");
    expect((row.querySelector(".rr-match") as HTMLInputElement).value).toBe("10.0.0.0/8");
    expect((row.querySelector(".rr-action") as HTMLSelectElement).value).toBe("gateway");
    expect((row.querySelector(".rr-node") as HTMLSelectElement).value).toBe("gw1"); // the name resolved from the gateway list
  });

  it("a `this device` section after a `node` section: the order-law error, Save disabled", async () => {
    const { c } = await open({ rules: [] });
    toMode(c, "text");
    editText(c, "node frankfurt\n  app org.x\nthis device\n  ip 10.0.0.0/8\n");
    expect(errorLines(c)).toContain('line 3: a "this device" row must come before every flow row — the OS carves local routes before the tunnel, so this row would never win');
    expect(saveBtn(c).disabled).toBe(true);
  });

  it("a bad edit keeps the last-good draft — fix the text and the table shows the last good compile, not the broken one", async () => {
    const { c } = await open();
    toMode(c, "text");
    // a valid edit first: the flow row's match moves to b\.com — the draft compiles, the bar lights up
    editText(c, fixtureText().replace("a\\.com", "b\\.com"));
    expect(dot(c)).not.toBeNull();
    // then a broken edit: the error stands, the draft must NOT move with the box
    editText(c, fixtureText().replace("a\\.com", "b\\.com") + "node nowhere\n");
    expect(errorLines(c)).toEqual([`line ${fixtureText().split("\n").length}: unknown node "nowhere" — use a name from the exit-node list or the node's id`]);
    expect(saveBtn(c).disabled).toBe(true);
    // fix the text (drop the bad line) and back to the table: the draft is the LAST GOOD compile — b\.com, never "nowhere"
    editText(c, fixtureText().replace("a\\.com", "b\\.com"));
    toMode(c, "table");
    const matches = [...c.querySelectorAll("#routing-table .rr-match")].map((i) => (i as HTMLInputElement).value);
    expect(matches).toContain("b\\.com");
    expect(matches).not.toContain("a\\.com");
  });

  it("edit → byte-revert to the seed text converges — the reverted text survives, the dirty bar goes quiet, and the rows regain the snapshot's ids (issue #366 R2-F1)", async () => {
    const { c, fetchMock } = await open();
    toMode(c, "text");
    const seed = fixtureText();
    expect(box(c).value).toBe(seed); // the untouched anchor — the text the panel last serialized
    // a valid edit compiles into the draft and lights the bar
    const edited = seed.replace("a\\.com", "b\\.com");
    editText(c, edited);
    expect(box(c).value).toBe(edited);
    expect(dot(c)).not.toBeNull();
    // byte-revert: the box returns to the seed text while the draft still holds the edited compile — the compile
    // effect dispatches the revert and the untouched-text re-sync must NOT overwrite it with the PRE-dispatch
    // draft's serialization (R2-F1: against the stale closure draft the two effects traded serializations forever).
    // Let the effect chain settle over a few frames, then assert convergence.
    editText(c, seed);
    await act(async () => void (await new Promise((r) => setTimeout(r, 0))));
    expect(box(c).value).toBe(seed); // the reverted text SURVIVES — nothing re-serialized over it
    expect(errorLines(c)).toEqual([]);
    expect(dot(c)).toBeNull(); // the bar goes quiet — sameRules compares ids, so quiet means the snapshot ids are back
    expect(saveBtn(c).disabled).toBe(true);
    // the carry-over is the mechanism behind the quiet bar — and it is observable: the debounced dry run sends the
    // draft's wireRules (ids included), so the check body's ids ARE the draft's ids — the snapshot's, not fresh "".
    await debounce();
    const checks = fetchMock.mock.calls.filter(([p]) => p === "/api/routing/check").map(([, init]) => JSON.parse(String(init!.body)) as { rules: { id: string }[] });
    expect(checks.length).toBeGreaterThan(0);
    expect(checks[checks.length - 1]!.rules.map((r) => r.id)).toEqual(["d1", "d2", "f1", "f2"]);
  });

  it("the dry run's per-row errors land on their TEXT lines through the parse that produced the draft", async () => {
    const { c } = await open({ rules: [] }, { check: { errors: [{ index: 1, message: "a gateway row needs a node — pick one in the table or the text" }], match: null } });
    toMode(c, "text");
    editText(c, "this device\n  ip 10.0.0.0/8\nnode frankfurt\n  app org.x\n");
    await debounce(); // the check rides the compiled draft — its error keys on the row's uid
    expect(errorLines(c)).toEqual(["line 4: a gateway row needs a node — pick one in the table or the text"]);
  });
});

describe("save, discard and the Default from text", () => {
  it("valid text → Save is the UNCHANGED PUT (rows in order, no `default` while auto) + toast + re-fetch", async () => {
    const { c, fetchMock } = await open();
    toMode(c, "text");
    editText(c, "default auto\n\nthis device\n  ip 192.168.1.0/24\n\nnode amsterdam\n  domain b\\.com\n");
    expect(errorLines(c)).toEqual([]);
    await act(async () => (saveBtn(c).click(), await new Promise((r) => setTimeout(r, 0))));
    await settle();
    const puts = putBodies(fetchMock);
    expect(puts).toHaveLength(1);
    expect(puts[0]).toEqual({
      rules: [
        // the ip row's content equals the saved d1 row — the text-mode compile carried d1's id back (issue #366 F1),
        // so the PUT updates that row instead of minting a fresh one; the b\.com row is genuinely new and stays id-less
        { id: "d1", kind: "ip", match: "192.168.1.0/24", action: "local", nodeId: null, enabled: true },
        { id: "", kind: "domain", match: "b\\.com", action: "gateway", nodeId: "gw2", enabled: true },
      ],
      // no `default` key — the text's Default is auto, the snapshot's is auto: nothing moved
    });
    expect(c.querySelector("#toasts")?.textContent).toContain("routing table saved");
    expect(dot(c)).toBeNull(); // the re-fetch made the draft the server truth again
    toMode(c, "table");
    const matches = [...c.querySelectorAll("#routing-table .rr-match")].map((i) => (i as HTMLInputElement).value);
    expect(matches).toEqual(["192.168.1.0/24", "b\\.com"]); // the rows keep their matches — re-fetched with minted ids
  });

  it("the text's Default rides the Save when it moved — `default` present, exactly like the table's Default select", async () => {
    const { c, fetchMock } = await open();
    toMode(c, "text");
    editText(c, fixtureText().replace("default auto", "default block"));
    expect(dot(c)).not.toBeNull(); // the Default line moved — the bar lights up
    await act(async () => (saveBtn(c).click(), await new Promise((r) => setTimeout(r, 0))));
    await settle();
    const puts = putBodies(fetchMock);
    expect(puts[0]!.default).toBe("block");
    expect(puts[0]!.rules).toHaveLength(4); // the rows ride along unchanged
  });

  it("Discard in text mode re-serializes the box from the saved snapshot and restores the draft", async () => {
    const { c } = await open();
    toMode(c, "text");
    editText(c, fixtureText().replace("a\\.com", "c\\.com")); // a valid edit — the draft moves, the bar lights up
    expect(dot(c)).not.toBeNull();
    await act(async () => (c.querySelector("#discard-traffic-rules") as HTMLButtonElement).click());
    expect(document.querySelector("#confirm-message")?.textContent).toContain("Every row");
    await act(async () => (document.querySelector("#confirm-ok") as HTMLButtonElement).click());
    expect(box(c).value).toBe(fixtureText()); // the box shows the SAVED table again — a\.com and all
    expect(dot(c)).toBeNull();
    toMode(c, "table");
    const matches = [...c.querySelectorAll("#routing-table .rr-match")].map((i) => (i as HTMLInputElement).value);
    expect(matches).toContain("a\\.com"); // the draft is the snapshot
  });

  it("a Connection-page Default pick re-syncs UNTOUCHED text — and never touches edited text", async () => {
    const { c } = await open();
    toMode(c, "text");
    // untouched text: the pick on the Connection page re-serializes the box (the Default's word changes)
    act(() => (c.querySelector('[data-page="connection"]') as HTMLButtonElement).click());
    await act(async () => {
      fireEvent.change(c.querySelector("#gateway-select") as HTMLSelectElement, { target: { value: "gw2" } });
    });
    await settle();
    act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    expect(box(c).value).toContain("default amsterdam\n"); // re-synced to the new Default
    expect(dot(c)).toBeNull(); // the pick was persisted NOW — no drift for the table's bar

    // edited text: the same pick must NOT overwrite the box — the user's text stands, the bar stays dirty
    editText(c, fixtureText().replace("default auto", "default block").replace("a\\.com", "d\\.com"));
    act(() => (c.querySelector('[data-page="connection"]') as HTMLButtonElement).click());
    await act(async () => {
      fireEvent.change(c.querySelector("#gateway-select") as HTMLSelectElement, { target: { value: "gw1" } });
    });
    await settle();
    act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    expect(box(c).value).toContain("default block"); // the edited text survives the pick
    expect(box(c).value).toContain("d\\.com");
    expect(dot(c)).not.toBeNull(); // the edit's drift stands
  });
});
