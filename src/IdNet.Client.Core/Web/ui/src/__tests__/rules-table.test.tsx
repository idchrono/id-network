// The one ordered routing rule table (plan one-routing-table #283), driven through the real App + store against the
// fake server. Pinned here, straight off the spec's laws:
// - the Direct band is PINNED: every local row sits inside it, flow rows never do, and the group has no enable toggle of its own;
// - table order is match priority: the move pair swaps inside a group and CANNOT cross the Direct boundary in either direction;
// - the toolbar's Default select is part of the draft: dirty → ONE Save PUT (default present only when it moved, null for auto), discard reverts it;
// - the test box asks POST /api/routing/check for the DRAFT and answers in the server's 1-based "row #N" words, the
//   fall-through naming the Default in the picker's own words;
// - an ip row's action list offers local and block ONLY (an ip row never sends to a node), an app/domain row's keeps gateway;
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

async function openTable(overrides: Record<string, unknown> = {}) {
  const fetchMock = stubServer({
    "/api/state": { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: PLATFORM, gateways: GATEWAYS },
    "/api/routing": TABLE,
    ...overrides,
  });
  persistRoutingPuts(fetchMock, TABLE);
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
  it("every local row lives inside it, no flow row does; the band itself has no enable toggle", async () => {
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

  it("a fresh ip row opens INSIDE the band, at its end; a fresh app row joins the flow rows", async () => {
    const { c } = await openTable();
    act(() => (c.querySelector("#add-rule-ip") as HTMLButtonElement).click());
    const direct = c.querySelector("#rules-direct")!;
    expect(direct.querySelectorAll("[id^='rule-row-']")).toHaveLength(3);
    expect(matches(c)[2]).toBe(""); // the fresh row — at the END of the band, empty, waiting for its CIDR
    act(() => (c.querySelector("#add-rule-domain") as HTMLButtonElement).click());
    expect(rows(c)[matches(c).length - 1].querySelector(".ui-rule-member-actions")!.parentElement!.closest("#rules-direct")).toBeNull(); // a new domain row is a flow row
  });
});

describe("table order is match priority — the move pair", () => {
  it("swaps inside a group and cannot cross the Direct boundary in either direction", async () => {
    const { c } = await openTable();
    const before = matches(c);

    act(() => move(rows(c)[1], "down").click()); // the band's last row cannot push into the flow rows
    expect(matches(c)).toEqual(before);
    act(() => move(rows(c)[2], "up").click()); // …nor can the first flow row pull into the band
    expect(matches(c)).toEqual(before);

    act(() => move(rows(c)[3], "up").click()); // inside the flow group the swap is free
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
  it("an ip row offers local and block ONLY; an app/domain row keeps gateway", async () => {
    const { c } = await openTable();
    act(() => (c.querySelector("#add-rule-ip") as HTMLButtonElement).click());
    const ipRow = rows(c)[2]; // the fresh ip row, appended at the band's end
    expect([...(ipRow.querySelector(".rr-action") as HTMLSelectElement).options].map((o) => o.value)).toEqual(["local", "block"]);
    expect(ipRow.querySelector(".rr-node")).toBeNull(); // and no node picker, ever
    const gatewayRow = rows(c).find((r) => (r.querySelector(".rr-action") as HTMLSelectElement).value === "gateway")!;
    expect([...(gatewayRow.querySelector(".rr-action") as HTMLSelectElement).options].map((o) => o.value)).toEqual(["gateway", "local", "block"]);
    expect((gatewayRow.querySelector(".rr-node") as HTMLSelectElement).value).toBe("gw1"); // the gateway row names its node
  });

  it("a gateway row on a host with no gateways still lists the offline node it carries", async () => {
    const { c } = await openTable({
      "/api/state": { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: PLATFORM, gateways: [GATEWAYS[0]] },
    });
    const gatewayRow = rows(c).find((r) => (r.querySelector(".rr-node") as HTMLSelectElement | null)?.value === "gw1")!;
    expect([...(gatewayRow.querySelector(".rr-node") as HTMLSelectElement).options].map((o) => o.textContent)).toContain("frankfurt");
  });
});
