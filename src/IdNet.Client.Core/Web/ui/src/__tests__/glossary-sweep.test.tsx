// The glossary sweep (plan #74 AC4, re-pinned for plan one-routing-table #283): ONE canonical wording over the
// rendered pages, pinned through the real App + store against the fake server, on a capable host and on an Android
// one. Canonical: pickers/selects offer "this device (direct)" and "auto (first available)"; the row action reads
// "exit node" / "this device" / "block"; the add buttons read "+ app row" / "+ domain row" / "+ ip row"; the token
// gate's submit reads "Sign in". The retired forms — "this device (own internet)", "+ pattern", "Internet filter",
// "Local subnets", the gate submitting "Connect", the old "+ add rule" / "+ add app" section buttons — are asserted
// ABSENT; that pinning is the point (a re-introduced retired string fails this test).
// The kit TokenGate is shared with the server admin UI (src/IdNet.Server/Web/ui/src/App.tsx renders the same component),
// so the gate assertion below covers both SPAs' rendered gate; no server-ui test anchors the old wording (measured).
import { act, cleanup, render } from "@testing-library/react";
import { createElement } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import App from "../App";
import { TOKEN_KEY } from "../store";
import { renderAuthed, settle, stubServer } from "./fakeServer";

const PLATFORM = { name: "Linux", apps: true, localExit: true, appExitNodes: true };
const GATEWAYS = [
  { nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" },
  { nodeId: "gw2", name: "amsterdam", overlayIp: "10.0.0.12" },
];
const frame = (extra: Record<string, unknown> = {}) => ({
  state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: PLATFORM, gateways: GATEWAYS, activeGateway: "gw1", ...extra,
});
const ROUTING = {
  rules: [
    { id: "d1", kind: "ip", match: "192.168.1.0/24", action: "local", nodeId: null, enabled: true },
    { id: "r1", kind: "domain", match: "a\\.com", action: "gateway", nodeId: "gw1", enabled: true },
    { id: "r2", kind: "app", match: "firefox.desktop", action: "local", nodeId: null, enabled: true },
  ],
};
const APPS = { apps: [{ label: "Firefox", package: "firefox.desktop" }] };

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
  localStorage.clear();
});

const optionPairs = (sel: HTMLSelectElement) => [...sel.options].map((o) => [o.value, (o.textContent ?? "").trim()]);
const click = (root: HTMLElement, sel: string) => act(() => (root.querySelector(sel) as HTMLElement).click());
const buttonsWithText = (root: HTMLElement | Document, text: string) => [...root.querySelectorAll("button")].filter((b) => (b.textContent ?? "").trim() === text);

/** Every retired form, pinned out of everything rendered so far (modals included — hence document.body). */
function expectNoRetiredForms(c: HTMLElement) {
  const body = document.body.textContent ?? "";
  expect(body.includes("this device (own internet)"), 'retired "this device (own internet)"').toBe(false);
  expect(body.includes("+ pattern"), 'retired "+ pattern"').toBe(false);
  expect(buttonsWithText(c, "Connect").length, 'gate submit must not read "Connect"').toBe(0);
  expect(buttonsWithText(c, "+ new group").length, 'retired "+ new group" (plan static-exit-node-groups)').toBe(0);
  expect(buttonsWithText(c, "+ new app group").length, 'retired "+ new app group"').toBe(0);
  expect(body.includes("Routing mode"), 'retired "Routing mode" selector (full tunnel is the only mode)').toBe(false);
  expect(body.includes("Internet filter"), 'retired "Internet filter" card (plan one-routing-table #283)').toBe(false);
  expect(body.includes("Local subnets"), 'retired "Local subnets" card (plan one-routing-table #283)').toBe(false);
  // ("+ add rule" stays legitimate on the Firewall page — only the routing section's copy of it was retired,
  // and the Traffic sub-tab's add buttons are pinned to "+ <kind> row" wording by the case below.)
  expect(buttonsWithText(c, "+ add app").length, 'retired "+ add app" section button').toBe(0);
  expect(body.includes("Mesh only"), 'retired "Mesh only" mode copy').toBe(false);
  expect(/full[- ]tunnel/i.test(body), 'retired "full tunnel" mode wording (#165 — routing mode removal left no mode to name)').toBe(false);
  for (const th of c.querySelectorAll("table thead th")) expect((th.textContent ?? "").trim(), 'a table headed "gateway"').not.toBe("gateway");
}

describe("glossary sweep (plan #74)", () => {
  it("the token gate's submit reads “Sign in” — never “Connect”", async () => {
    stubServer();
    localStorage.removeItem(TOKEN_KEY); // unauthenticated: App renders the gate
    const view = render(createElement(App));
    await settle();
    const gate = view.container.querySelector("#gate")!;
    expect(gate).not.toBeNull();
    expect(gate.querySelector('button[type="submit"]')!.textContent).toBe("Sign in");
    expect(buttonsWithText(gate as HTMLElement, "Connect")).toHaveLength(0);
  });

  it("tunnel routing: the pickers, mirrors, column header and add buttons render the canonical set", async () => {
    stubServer({ "/api/state": frame(), "/api/routing": ROUTING, "/api/apps": APPS });
    const { view } = await renderAuthed();
    const c = view.container;

    // Connection page: the Exit node picker in the connect bar — auto first, the nodes, this device last, in canonical words
    expect(optionPairs(c.querySelector<HTMLSelectElement>("#gateway-select")!)).toEqual([
      ["", "auto (first available)"],
      ["gw1", "frankfurt (10.0.0.11)"],
      ["gw2", "amsterdam (10.0.0.12)"],
      ["local", "this device (direct)"],
    ]);

    click(c, '[data-page="routing"]');
    await settle();

    // plan one-routing-table #283: the pinned Direct band names itself in plain words; the rows wear the canonical action words
    expect(c.querySelector("#rules-direct .er-gname")!.textContent).toBe("Direct");
    const gatewayRow = [...c.querySelectorAll("#routing-table .rr-action")].map((x) => x.closest(".rr-action")!.parentElement!).find(Boolean);
    expect(gatewayRow).toBeTruthy();
    const actionSelects = [...c.querySelectorAll<HTMLElement>(".rr-action")];
    expect(optionPairs(actionSelects[1] as unknown as HTMLSelectElement)).toEqual([
      ["gateway", "exit node"],
      ["local", "this device"],
      ["block", "block"],
    ]);
    // the gateway row names its node in the picker's words
    const nodeSelect = c.querySelector<HTMLElement>(".rr-node")!;
    expect(optionPairs(nodeSelect as unknown as HTMLSelectElement)).toContainEqual(["gw1", "frankfurt"]);

    // the toolbar Default select is the Connection picker's twin — auto first, the nodes, block, this device last
    expect(optionPairs(c.querySelector<HTMLSelectElement>("#routing-default-select")!)).toEqual([
      ["", "auto (first available)"],
      ["gw1", "frankfurt"],
      ["gw2", "amsterdam"],
      ["block", "block — refuse everything unmatched"],
      ["local", "this device (direct)"],
    ]);

    // three add buttons, one per row kind — no other create wording anywhere
    expect(buttonsWithText(c, "+ app row")).toHaveLength(1);
    expect(buttonsWithText(c, "+ domain row")).toHaveLength(1);
    expect(buttonsWithText(c, "+ ip row")).toHaveLength(1);
    expectNoRetiredForms(c);
  });

  it("an Android host: the table stays usable and still speaks the canonical words; no retired form anywhere", async () => {
    stubServer({ "/api/state": frame({ platform: { name: "Android", apps: true, localExit: false, appExitNodes: true } }), "/api/routing": ROUTING, "/api/apps": APPS });
    const { view } = await renderAuthed();
    const c = view.container;
    expectNoRetiredForms(c); // the Connection page on Android — nothing retired

    click(c, '[data-page="routing"]');
    await settle();
    // plan one-routing-table #283: Android keeps the editor live (its app rows steer the membership); only the
    // inert BANNER explains what the engine cannot apply there — nothing is disabled, every word stays canonical
    expect(c.querySelector("#rules-direct .er-gname")!.textContent).toBe("Direct");
    expect(buttonsWithText(c, "+ domain row")).toHaveLength(1);
    expect(buttonsWithText(c, "+ ip row")).toHaveLength(1);
    expect(c.querySelector<HTMLSelectElement>("#routing-default-select")!).not.toBeNull();
    expectNoRetiredForms(c);
  });
});
