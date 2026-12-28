// The one ordered routing rule table (plan one-routing-table #283, labeled bands issue #368), driven through the real
// App + store against the fake server. Pinned here, straight off the spec's laws:
// - the table renders as labeled BANDS — one per contiguous section (the local run, each node's run, the block run) —
//   the Direct band is PINNED: every local row sits inside it, no other band does, and no band has an enable toggle of its own;
// - every band — the Direct one included — collapses/expands from its head chevron (user-directed extension of #368):
//   the pick is ephemeral per-band UI state — no request, no draft change, and two runs of one node keep two picks;
// - table order is match priority: the move pair swaps across band boundaries and CANNOT cross the Direct boundary in either direction;
// - the toolbar's Default select is part of the draft: dirty → ONE Save PUT (default present only when it moved, null for auto), discard reverts it;
// - the test box asks POST /api/routing/check for the DRAFT and answers in the server's 1-based "row #N" words, the
//   fall-through naming the Default in the picker's own words;
// - every row's action list offers gateway, local and block (issue #622: an ip row may name an exit node too);
// - the check's per-row error is advisory: the match input outlines with the server's message, save stays enabled.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { CHECK_DEBOUNCE_MS } from "../hooks/useRoutingCheck";
import { persistRoutingPuts, renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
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

async function openTable(overrides: Record<string, unknown> = {}, routingDoc: Record<string, unknown> = TABLE) {
  const fetchMock = stubServer({
    "/api/state": { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: PLATFORM, gateways: GATEWAYS },
    "/api/routing": routingDoc,
    ...overrides,
  });
  persistRoutingPuts(fetchMock, routingDoc);
  history.replaceState(null, "", "/#/routing");
  const { view } = await renderAuthed();
  await settle();
  return { c: view.container, fetchMock };
}

const rows = (c: HTMLElement) => [...c.querySelectorAll("#routing-table [id^='rule-row-']")];
const matches = (c: HTMLElement) => rows(c).map((r) => (r.querySelector(".rr-match") as HTMLInputElement).value);
const move = (row: Element, dir: "up" | "down") => [...row.querySelectorAll("button")].find((b) => b.getAttribute("title") === `move row ${dir}`) as HTMLButtonElement;
const putBodies = (fm: ReturnType<typeof stubServer>) => fm.mock.calls.filter(([p, init]) => p === "/api/routing" && init?.method === "PUT").map(([, init]) => JSON.parse(String(init!.body)));

describe("the pinned Direct band", () => {
  it("every local row lives inside it, no other band's row does; the band itself has no enable toggle", async () => {
    const { c } = await openTable();
    const direct = c.querySelector<HTMLElement>("#rules-direct")!;
    const inDirect = [...direct.querySelectorAll("[id^='rule-row-']")];
    expect(inDirect.length).toBe(2); // d1 + d2
    expect(inDirect.every((r) => (r.querySelector(".rr-action") as HTMLSelectElement).value === "local")).toBe(true);
    const outside = rows(c).filter((r) => !direct.contains(r));
    expect(outside.length).toBe(2);
    expect(outside.map((r) => (r.querySelector(".rr-action") as HTMLSelectElement).value)).toEqual(["block", "gateway"]);
    const head = direct.querySelector(".ui-rule-head")!;
    expect(head.querySelector('[role="switch"]')!.hasAttribute("disabled")).toBe(true); // pinned: the switch renders disabled — the rows themselves switch
    expect(c.querySelector("#rules-direct .er-gname")!.textContent).toBe("Direct");
  });

  it("a fresh ip row opens INSIDE the band, at its end; a fresh domain row opens in the unpicked band", async () => {
    const { c } = await openTable();
    act(() => (c.querySelector("#add-rule-ip") as HTMLButtonElement).click());
    const direct = c.querySelector("#rules-direct")!;
    expect(direct.querySelectorAll("[id^='rule-row-']")).toHaveLength(3);
    expect(matches(c)[2]).toBe(""); // the fresh row — at the END of the band, empty, waiting for its CIDR
    act(() => (c.querySelector("#add-rule-domain") as HTMLButtonElement).click());
    expect(rows(c)[matches(c).length - 1].querySelector(".ui-rule-member-actions")!.parentElement!.closest("#rules-direct")).toBeNull(); // a new domain row lands in its own band, not the Direct one
  });
});

describe("the labeled bands (issue #368)", () => {
  const bands = (c: HTMLElement) => [...c.querySelectorAll<HTMLElement>("#routing-table .ui-rule-group")];
  const bandNames = (c: HTMLElement) => bands(c).map((b) => b.querySelector(".er-gname")!.textContent);
  const bandMatches = (band: Element) => [...band.querySelectorAll("[id^='rule-row-']")].map((r) => (r.querySelector(".rr-match") as HTMLInputElement).value);

  it("one band per contiguous section — the local run, each node's run, the block run — each row under the band its action/node names", async () => {
    const { c } = await openTable({}, {
      rules: [
        { id: "d1", kind: "ip", match: "192.168.1.0/24", action: "local", nodeId: null, enabled: true },
        { id: "f1", kind: "domain", match: "a\\.com", action: "gateway", nodeId: "gw1", enabled: true },
        { id: "f2", kind: "domain", match: "b\\.com", action: "gateway", nodeId: "gw2", enabled: true },
        { id: "f3", kind: "app", match: "org.telegram.messenger", action: "gateway", nodeId: "gw2", enabled: true },
        { id: "x1", kind: "domain", match: "(?:^|\\.)doubleclick\\.net$", action: "block", nodeId: null, enabled: true },
      ],
    });
    expect(bandNames(c)).toEqual(["Direct", "frankfurt", "amsterdam", "Block"]);
    const bs = bands(c);
    expect(bandMatches(bs[0]!)).toEqual(["192.168.1.0/24"]);
    expect(bandMatches(bs[1]!)).toEqual(["a\\.com"]);
    expect(bandMatches(bs[2]!)).toEqual(["b\\.com", "org.telegram.messenger"]); // the node's contiguous run shares its band
    expect(bandMatches(bs[3]!)).toEqual(["(?:^|\\.)doubleclick\\.net$"]);
    // the meta lines say what each band does, in the table's own words
    expect([...c.querySelectorAll("#routing-table .ui-rule-meta")].map((m) => m.textContent)).toEqual([
      "applied to the destination before the tunnel",
      "through exit node",
      "through exit node",
      "traffic matching these rows is refused",
    ]);
  });

  it("a gateway row on an offline/unknown node renders under a band titled with the node's id, not a broken name", async () => {
    const { c } = await openTable(
      { "/api/state": { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: PLATFORM, gateways: [GATEWAYS[0]] } },
      { rules: [{ id: "o1", kind: "domain", match: "pkobp\\.pl", action: "gateway", nodeId: "3f7c1e8a9b2d4c6e", enabled: true }] },
    );
    expect(bandNames(c)).toEqual(["3f7c1e8a9b2d…"]); // gatewayLabel's 12-char short form — never the raw id, never a broken name
  });

  it("a fresh app/domain row (gateway, no node picked) renders under an “Exit node” band", async () => {
    const { c } = await openTable();
    act(() => (c.querySelector("#add-rule-domain") as HTMLButtonElement).click());
    const bs = bands(c);
    const last = bs[bs.length - 1]!;
    expect(last.querySelector(".er-gname")!.textContent).toBe("Exit node");
    expect(last.querySelector(".ui-rule-meta")!.textContent).toBe("no node picked yet — it chooses at connect");
    expect(bandMatches(last)).toEqual([""]); // the fresh row — empty match, waiting for its value
  });

  it("a node used in two separate runs renders two bands — rows are never merged or reordered", async () => {
    const { c } = await openTable({}, {
      rules: [
        { id: "f1", kind: "domain", match: "a\\.com", action: "gateway", nodeId: "gw1", enabled: true },
        { id: "x1", kind: "domain", match: "ads\\.example", action: "block", nodeId: null, enabled: true },
        { id: "f2", kind: "app", match: "org.telegram.messenger", action: "gateway", nodeId: "gw1", enabled: true },
      ],
    });
    expect(bandNames(c)).toEqual(["frankfurt", "Block", "frankfurt"]);
    const bs = bands(c);
    expect(bandMatches(bs[0]!)).toEqual(["a\\.com"]);
    expect(bandMatches(bs[2]!)).toEqual(["org.telegram.messenger"]);
    expect(matches(c)).toEqual(["a\\.com", "ads\\.example", "org.telegram.messenger"]); // the flat order stands — not a row moved
  });

  it("every band — the Direct one included — collapses and expands from its head chevron; the pick is ephemeral and per band", async () => {
    const { c, fetchMock } = await openTable({}, {
      rules: [
        { id: "d1", kind: "ip", match: "192.168.1.0/24", action: "local", nodeId: null, enabled: true },
        { id: "f1", kind: "domain", match: "a\\.com", action: "gateway", nodeId: "gw1", enabled: true },
        { id: "x1", kind: "domain", match: "ads\\.example", action: "block", nodeId: null, enabled: true },
        { id: "f2", kind: "app", match: "org.telegram.messenger", action: "gateway", nodeId: "gw1", enabled: true },
      ],
    });
    const bs = bands(c);
    const chev = (b: Element) => b.querySelector<HTMLElement>(".ui-rule-chev")!;
    expect(bandNames(c)).toEqual(["Direct", "frankfurt", "Block", "frankfurt"]); // gw1 in two runs → two bands
    for (const b of bs) {
      expect(b.classList.contains("open")).toBe(true); // every band starts expanded — Direct included
      expect(chev(b).getAttribute("aria-expanded")).toBe("true");
      expect(b.querySelector(".ui-rule-body")).not.toBeNull();
    }

    // the Direct band's chevron is a real toggle, not just a preset: collapse it and its row leaves with the body…
    fireEvent.click(chev(bs[0]!));
    expect(bs[0]!.classList.contains("open")).toBe(false);
    expect(chev(bs[0]!).getAttribute("aria-expanded")).toBe("false");
    expect(bs[0]!.querySelector(".ui-rule-body")).toBeNull();
    expect(matches(c)).toEqual(["a\\.com", "ads\\.example", "org.telegram.messenger"]); // …the local row gone…
    expect(bs[2]!.querySelector(".ui-rule-body")).not.toBeNull(); // …while the other bands stand open
    fireEvent.click(chev(bs[0]!)); // …and Direct expands back, its row and all
    expect(bs[0]!.classList.contains("open")).toBe(true);
    expect(matches(c)).toEqual(["192.168.1.0/24", "a\\.com", "ads\\.example", "org.telegram.messenger"]);

    fireEvent.click(chev(bs[2]!)); // collapse the Block band: its rows leave the DOM with the body…
    expect(bs[2]!.classList.contains("open")).toBe(false);
    expect(chev(bs[2]!).getAttribute("aria-expanded")).toBe("false");
    expect(bs[2]!.querySelector(".ui-rule-body")).toBeNull();
    expect(matches(c)).toEqual(["192.168.1.0/24", "a\\.com", "org.telegram.messenger"]);
    expect(bs[0]!.querySelector(".ui-rule-body")).not.toBeNull(); // …while the other bands stand open

    fireEvent.click(chev(bs[1]!)); // the FIRST frankfurt band collapses…
    expect(bs[3]!.classList.contains("open")).toBe(true); // …and the second run of the same node keeps its OWN state — open
    expect(bandMatches(bs[3]!)).toEqual(["org.telegram.messenger"]);

    fireEvent.click(chev(bs[2]!)); // …and the Block band expands back, rows and all
    expect(bs[2]!.classList.contains("open")).toBe(true);
    expect(matches(c)).toEqual(["192.168.1.0/24", "ads\\.example", "org.telegram.messenger"]); // …while the still-collapsed first frankfurt band keeps its row hidden — one band's pick never resurrects another's

    expect(putBodies(fetchMock)).toEqual([]); // the pick rides no request…
    expect((c.querySelector("#save-traffic-rules") as HTMLButtonElement).disabled).toBe(true); // …and never dirties the draft
  });

  it("a row in a middle band moves across band boundaries — only the whole-table ends and the Direct boundary are blocked", async () => {
    const { c } = await openTable({}, {
      rules: [
        { id: "d1", kind: "ip", match: "192.168.1.0/24", action: "local", nodeId: null, enabled: true },
        { id: "f1", kind: "domain", match: "a\\.com", action: "gateway", nodeId: "gw1", enabled: true },
        { id: "x1", kind: "domain", match: "ads\\.example", action: "block", nodeId: null, enabled: true },
        { id: "f2", kind: "app", match: "org\\.x", action: "gateway", nodeId: "gw2", enabled: true },
      ],
    });
    act(() => move(rows(c)[2], "down").click()); // the block row crosses down into the gw2 band
    expect(matches(c)).toEqual(["192.168.1.0/24", "a\\.com", "org\\.x", "ads\\.example"]);
    act(() => move(rows(c)[3], "up").click()); // …and back up across it again
    expect(matches(c)).toEqual(["192.168.1.0/24", "a\\.com", "ads\\.example", "org\\.x"]);
    expect(move(rows(c)[0], "down").disabled).toBe(true); // the Direct boundary: the band's last row cannot push down
    expect(move(rows(c)[1], "up").disabled).toBe(true); // …nor can the first flow row pull up into it
    expect(move(rows(c)[0], "up").disabled).toBe(true); // the whole-table ends are dead stops
    expect(move(rows(c)[3], "down").disabled).toBe(true);
  });
});

describe("table order is match priority — the move pair", () => {
  it("swaps across bands and cannot cross the Direct boundary in either direction", async () => {
    const { c } = await openTable();
    const before = matches(c);

    act(() => move(rows(c)[1], "down").click()); // the band's last row cannot push into the next band
    expect(matches(c)).toEqual(before);
    act(() => move(rows(c)[2], "up").click()); // …nor can the first flow row pull into the band
    expect(matches(c)).toEqual(before);

    act(() => move(rows(c)[3], "up").click()); // across the middle bands the swap is free
    expect(matches(c)).toEqual(["192.168.1.0/24", "local-media\\.", "a\\.com", "(?:^|\\.)doubleclick\\.net$"]);

    expect(move(rows(c)[0], "up").disabled).toBe(true); // the ends of the whole table are dead stops
    expect(move(rows(c)[3], "down").disabled).toBe(true);
  });

  it("a row flipped across the boundary re-places itself next to its new group", async () => {
    const { c } = await openTable();
    const f2 = rows(c)[3];
    fireEvent.change(f2.querySelector(".rr-action") as HTMLSelectElement, { target: { value: "local" } }); // gateway → local: the row becomes direct
    expect(matches(c).slice(0, 3)).toContain("a\\.com"); // …and lands at the END of the Direct band
    expect((rows(c)[2].querySelector(".rr-action") as HTMLSelectElement).value).toBe("local");
  });
});

describe("the toolbar Default select — folded into Save (plan one-routing-table #283, AC4)", () => {
  it("dirties the bar without a PUT; Save writes rows + default in ONE call; discard reverts; auto travels as null", async () => {
    const { c, fetchMock } = await openTable();
    const sel = () => c.querySelector("#routing-default-select") as HTMLSelectElement;
    const save = () => c.querySelector("#save-traffic-rules") as HTMLButtonElement;

    fireEvent.change(sel(), { target: { value: "block" } });
    await settle();
    expect(putBodies(fetchMock)).toEqual([]); // the pick rides no request of its own — it is a draft…
    expect(save().classList.contains("dirty")).toBe(true); // …and the bar says so
    expect(c.querySelector("#discard-traffic-rules")).not.toBeNull();

    fireEvent.click(save());
    await settle();
    const body = putBodies(fetchMock)[0]; // …and Save is ONE PUT: the rows plus the moved Default
    expect(Object.keys(body).sort()).toEqual(["default", "rules"]);
    expect(body.default).toBe("block");
    expect(sel().value).toBe("block"); // the re-read agrees — the snapshot moved with the server truth
    expect(c.querySelector("#discard-traffic-rules")).toBeNull();

    fireEvent.change(sel(), { target: { value: "gw2" } });
    await settle();
    fireEvent.click(c.querySelector("#discard-traffic-rules") as HTMLButtonElement);
    await settle();
    fireEvent.click(document.querySelector("#confirm-ok") as HTMLButtonElement); // the confirm dialog
    await settle();
    expect(sel().value).toBe("block"); // Discard reverts the select with the rows…
    expect(putBodies(fetchMock)).toHaveLength(1); // …locally — the revert writes nothing

    fireEvent.change(sel(), { target: { value: "" } });
    fireEvent.click(save());
    await settle();
    expect(putBodies(fetchMock)[1]).toMatchObject({ default: null }); // auto = the key written as null
  });

  it("an untouched Default never rides the save", async () => {
    const { c, fetchMock } = await openTable();
    fireEvent.change(c.querySelector("#routing-table .rr-match")!, { target: { value: "x\\.com" } }); // rows-only edit
    fireEvent.click(c.querySelector("#save-traffic-rules") as HTMLButtonElement);
    await settle();
    const body = putBodies(fetchMock)[0];
    expect("default" in body).toBe(false); // default is present only when the select moved
  });
});

describe("the test box (POST /api/routing/check over the draft)", () => {
  it("answers the winning row in 1-based words — and the Default's own words on a fall-through", async () => {
    const { c } = await openTable();
    fireEvent.change(c.querySelector("#test-domain")!, { target: { value: "x.a.com" } });
    await debounce();
    await settle();
    expect(c.querySelector("#test-result")!.textContent).toBe("row #4 → frankfurt"); // the domain row at index 3 wins — the block row above it does not match

    fireEvent.change(c.querySelector("#test-domain")!, { target: { value: "nomatch.example" } });
    await debounce();
    await settle();
    expect(c.querySelector("#test-result")!.textContent).toBe("no row → auto (first available)");

    // and it is the DRAFT that answers, not the saved table: move a row first, the verdict follows the order
    act(() => move(rows(c)[1], "down").click()); // no-op at the boundary — instead edit the draft: block a wider net
    fireEvent.change(rows(c)[2].querySelector(".rr-match")!, { target: { value: "doubleclick\\.net" } });
    fireEvent.change(c.querySelector("#test-domain")!, { target: { value: "ads.doubleclick.net" } });
    await debounce();
    await settle();
    expect(c.querySelector("#test-result")!.textContent).toBe("row #3 → blocked");
  });

  it("a check error outlines exactly the addressed row and names the law — save stays enabled", async () => {
    const { c } = await openTable({
      "/api/routing/check": { errors: [{ index: 1, message: "the match must not be empty" }], match: null },
    });
    await debounce();
    await settle();
    const row = rows(c)[1];
    expect(row.querySelector(".rr-match")!.classList.contains("input-error")).toBe(true);
    expect(row.querySelector(".rr-error")!.textContent).toBe("the match must not be empty");
    fireEvent.change(row.querySelector(".rr-match")!, { target: { value: "x" } }); // a real draft — and the check's complaint never blocks it
    expect((c.querySelector("#save-traffic-rules") as HTMLButtonElement).disabled).toBe(false); // advisory only
  });
});

describe("the action list a row may take", () => {
  it("an ip row offers gateway, local and block; picking a node renders the row in that node's band", async () => {
    const { c } = await openTable();
    act(() => (c.querySelector("#add-rule-ip") as HTMLButtonElement).click());
    const ipRow = rows(c)[2]; // the fresh ip row, appended at the band's end
    expect([...(ipRow.querySelector(".rr-action") as HTMLSelectElement).options].map((o) => o.value)).toEqual(["gateway", "local", "block"]); // issue #622: the gateway action is offered for ip rows too
    expect(ipRow.querySelector(".rr-node")).toBeNull(); // …and the node picker rides the gateway action
    act(() => fireEvent.change(ipRow.querySelector(".rr-action")!, { target: { value: "gateway" } }));
    const picked = rows(c).find((r) => (r.querySelector(".rr-match") as HTMLInputElement).value === "")!; // the action flip re-placed the row across the Direct boundary — find it again by its empty match
    expect(picked.querySelector(".rr-node")).not.toBeNull();
    act(() => fireEvent.change(picked.querySelector(".rr-node")!, { target: { value: "gw1" } }));
    const band = rows(c).find((r) => (r.querySelector(".rr-match") as HTMLInputElement).value === "")!.closest("[id^='rules-']")!;
    expect(band.querySelector(".er-gname")!.textContent).toBe("frankfurt"); // the row renders in the gw1 band, like a domain row's
    // an app/domain row keeps the same three options — no regression
    const domainRow = rows(c).find((r) => (r.querySelector(".rr-match") as HTMLInputElement).value === "a\\.com")!;
    expect([...(domainRow.querySelector(".rr-action") as HTMLSelectElement).options].map((o) => o.value)).toEqual(["gateway", "local", "block"]);
  });

  it("a gateway row on a host with no gateways still lists the offline node it carries", async () => {
    const { c } = await openTable({
      "/api/state": { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: PLATFORM, gateways: [GATEWAYS[0]] },
    });
    const gatewayRow = rows(c).find((r) => (r.querySelector(".rr-node") as HTMLSelectElement | null)?.value === "gw1")!;
    expect([...(gatewayRow.querySelector(".rr-node") as HTMLSelectElement).options].map((o) => o.textContent)).toContain("frankfurt");
  });
});
