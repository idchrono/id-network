// The glossary sweep (plan #74 AC4): ONE canonical wording over the rendered pages, pinned through the real App + store
// against the fake server, on a capable host and on one without per-destination routing. Canonical: pickers/selects offer
// "this device (direct)" and "auto (first available)"; the Domain rules column reads "exit node"; every group/rule add
// button reads "+ add rule"; the token gate's submit reads "Sign in". The retired forms — "this device (own internet)",
// "+ pattern", a table headed "gateway", the gate submitting "Connect", the retired "+ new group" / "+ new app group"
// buttons (plan static-exit-node-groups made the sections static) — are asserted ABSENT; that pinning is the point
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
  state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: PLATFORM, gateways: GATEWAYS, activeGateway: "gw1", ...extra,
});
const ROUTING = {
  localSubnets: [],
  exitNodes: {
    default: "",
    rules: [{ id: "r1", pattern: "a\\.com", gateway: "gw1" }],
    apps: [{ app: "firefox.desktop", gateway: "local" }],
    domainOff: [],
    appOff: [],
  },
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

    // the Domain rules table is headed "exit node", and its mirror cell keeps the matching data-label (responsive convention b)
    expect(c.querySelector("#exit-rules thead")).toBeNull(); // plan #146: rule groups are cards, not a table
    click(c, "#domain-section-gw1 button[aria-expanded]"); // unfold the section — the mirror cell renders
    const mirror = c.querySelector("#exit-rules .er-gw-mirror")!;
    expect(mirror.getAttribute("data-label")).toBe("exit node");
    expect(mirror.textContent).toBe("via frankfurt");

    // plan static-exit-node-groups: the static sections ARE the vocabulary — one header per exit node in canonical words
    expect(c.querySelector("#domain-section-gw1 .er-gname")!.textContent).toBe("frankfurt");
    expect(c.querySelector("#domain-section-local .er-gname")!.textContent).toBe("this device (direct)");
    expect(c.querySelector("#app-section-local .er-gname")!.textContent).toBe("this device (direct)"); // the stored app sits there

    // the read-only unmatched-traffic mirror speaks the picker's words
    expect(c.querySelector<HTMLInputElement>("#exit-default")!.value).toBe("auto (first available)");

    // "+ add rule" is the only add wording, one per static section — and "+ add app" likewise (no create buttons anywhere)
    expect(buttonsWithText(c.querySelector("#exit-rules")! as HTMLElement, "+ add rule")).toHaveLength(3); // gw1, gw2, local
    expect(buttonsWithText(c.querySelector("#app-groups")! as HTMLElement, "+ add app")).toHaveLength(3);
    expectNoRetiredForms(c);

});

  it("a host without per-destination routing: the inert controls still speak the canonical words; no retired form anywhere", async () => {
    stubServer({ "/api/state": frame({ platform: { name: "Android", apps: true, localExit: false, appExitNodes: true } }), "/api/routing": ROUTING, "/api/apps": APPS });
    const { view } = await renderAuthed();
    const c = view.container;
    expectNoRetiredForms(c); // the Connection page on Android — nothing retired

    click(c, '[data-page="routing"]');
    await settle();
    click(c, "#domain-section-gw1 button[aria-expanded]"); // folding stays live…
    expect(c.querySelector<HTMLInputElement>("#domain-section-enabled-gw1")!.disabled).toBe(true); // …the switch and the add buttons are inert —
    expect((c.querySelector("#add-rule-local") as HTMLButtonElement).disabled).toBe(true); // yet every label still speaks the canonical words
    expect(c.querySelector("#domain-section-local .er-gname")!.textContent).toBe("this device (direct)");
    expect(c.querySelector("#exit-rules thead")).toBeNull(); // plan #146: rule groups are cards, not a table
    expectNoRetiredForms(c);
  });
});
