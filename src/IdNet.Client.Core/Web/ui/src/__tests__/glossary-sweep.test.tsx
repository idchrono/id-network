// The glossary sweep (plan #74 AC4): ONE canonical wording over the rendered pages, pinned through the real App + store
// against the fake server, in both the Full-tunnel and the Mesh-only frame. Canonical: pickers/selects offer
// "this device (direct)" and "auto (first available)"; the Domain rules column reads "exit node"; every group/rule add
// button reads "+ add rule"; the token gate's submit reads "Sign in". The retired forms — "this device (own internet)",
// "+ pattern", a table headed "gateway", the gate submitting "Connect" — are asserted ABSENT; that pinning is the point
// (the utils.ts constants are their only remaining spelling, and re-introducing a retired string here fails this test).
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
  state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: PLATFORM, gateways: GATEWAYS, routeMode: "full", activeGateway: "gw1", ...extra,
});
const ROUTING = {
  localSubnets: [],
  routeMode: "full",
  exitNodes: {
    default: "",
    groups: [{ name: "G", gateway: "gw1" }],
    rules: [{ id: "r1", pattern: "a\\.com", gateway: "gw1", group: "G" }],
    appGroups: [{ name: "Browsers", gateway: "local", apps: ["firefox.desktop"] }],
  },
};
const APPS = { apps: [{ label: "Firefox", package: "firefox.desktop" }] };

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
  localStorage.clear();
});

const texts = (els: NodeListOf<Element>) => [...els].map((el) => (el.textContent ?? "").trim());
const optionPairs = (sel: HTMLSelectElement) => [...sel.options].map((o) => [o.value, (o.textContent ?? "").trim()]);
const click = (root: HTMLElement, sel: string) => act(() => (root.querySelector(sel) as HTMLElement).click());
const buttonsWithText = (root: HTMLElement | Document, text: string) => [...root.querySelectorAll("button")].filter((b) => (b.textContent ?? "").trim() === text);

/** Every retired form, pinned out of everything rendered so far (modals included — hence document.body). */
function expectNoRetiredForms(c: HTMLElement) {
  const body = document.body.textContent ?? "";
  expect(body.includes("this device (own internet)"), 'retired "this device (own internet)"').toBe(false);
  expect(body.includes("+ pattern"), 'retired "+ pattern"').toBe(false);
  expect(buttonsWithText(c, "Connect").length, 'gate submit must not read "Connect"').toBe(0);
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

  it("full tunnel: the pickers, mirrors, column header and add buttons render the canonical set", async () => {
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

    // the Domain rules table is headed "exit node", and its mirror cell keeps the matching data-label (responsive convention b)
    expect(texts(c.querySelectorAll("#exit-rules thead th"))).toEqual(["pattern (regex, case-insensitive)", "exit node", ""]);
    click(c, "#exit-rules tr.er-group button[aria-expanded]"); // unfold G — the header select, the mirror cell and the row's add button render
    const mirror = c.querySelector("#exit-rules .er-gw-mirror")!;
    expect(mirror.getAttribute("data-label")).toBe("exit node");
    expect(mirror.textContent).toBe("via frankfurt");

    // the group-header select names its column and offers the canonical options
    const gSel = c.querySelector<HTMLSelectElement>('#exit-rules tr.er-group select[aria-label="exit node for group G"]')!;
    expect(gSel).not.toBeNull();
    expect(optionPairs(gSel)).toContainEqual(["local", "this device (direct)"]);

    // the app-group gateway picker is the same set (its group lives on "this device")
    const agSel = c.querySelector<HTMLSelectElement>('#app-groups tr[data-app-group="Browsers"] select')!;
    expect(optionPairs(agSel)).toContainEqual(["local", "this device (direct)"]);

    // the read-only unmatched-traffic mirror speaks the picker's words
    expect(c.querySelector<HTMLInputElement>("#exit-default")!.value).toBe("auto (first available)");

    // "+ add rule" is the only add wording: the head button AND the group row's button, nothing else
    expect(c.querySelector("#add-rule")!.textContent!.trim()).toBe("+ add rule");
    expect(buttonsWithText(c.querySelector("#exit-rules")! as HTMLElement, "+ add rule")).toHaveLength(1); // the group row's own
    expect(c.querySelector("#new-group")!.textContent!.trim()).toBe("+ new group");

    // the new-group modal points at the canonical button and the canonical column word
    click(c, "#new-group");
    const dlg = document.querySelector('[role="dialog"]')!;
    expect(dlg.textContent).toContain("exit node for the whole group");
    expect(dlg.textContent).toContain("“+ add rule” on its row");
    act(() => (dlg.querySelector("#ng-cancel") as HTMLButtonElement).click());
    await settle();

    expectNoRetiredForms(c);
  });

  it("mesh only: controls are disabled but still speak the canonical words; no retired form anywhere", async () => {
    stubServer({ "/api/state": frame({ routeMode: "mesh", meshOnly: true }), "/api/routing": { ...ROUTING, routeMode: "mesh" }, "/api/apps": APPS });
    const { view } = await renderAuthed();
    const c = view.container;
    expectNoRetiredForms(c); // the Connection page under mesh only — the picker's place is the dim hint, nothing retired

    click(c, '[data-page="routing"]');
    await settle();
    click(c, "#exit-rules tr.er-group button[aria-expanded]");
    const gSel = c.querySelector<HTMLSelectElement>("#exit-rules tr.er-group select")!;
    expect(gSel.disabled).toBe(true); // inert — but the options keep the canonical labels
    expect(optionPairs(gSel)).toContainEqual(["local", "this device (direct)"]);
    expect(texts(c.querySelectorAll("#exit-rules thead th"))).toEqual(["pattern (regex, case-insensitive)", "exit node", ""]);
    expectNoRetiredForms(c);
  });
});
