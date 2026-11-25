// Plan refuse-app-block-on-linux (#285), task 02: GET /api/routing carries the host's block gate reason (`appBlockReason`)
// and the rules editor never offers what the save would 400 — an app row's `block` option is DISABLED with the reason as
// its hint, while ip rows (destination-only refusals need no app identity) keep it enabled. With the reason absent the
// editor behaves exactly as before.
import { act, cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { persistRoutingPuts, renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const LINUX = { name: "Linux", apps: true, localExit: true, appExitNodes: true };
const GATEWAYS = [{ nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" }];
const REASON = "the kernel split carries no per-flow identity, so an app “block” row cannot be enforced here";
const rules = [
  { id: "i1", kind: "ip", match: "9.9.9.9/32", action: "block", nodeId: null, enabled: true },
  { id: "a1", kind: "app", match: "org.firefox", action: "gateway", nodeId: "gw1", enabled: true },
];

async function openTraffic(appBlockReason: string | null) {
  const body = { rules, appBlockReason }; // the routing body as this host's GET answers it — persistRoutingPuts serves GETs from its own copy, so it carries the gate too
  const fetchMock = stubServer({
    "/api/state": { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: LINUX, gateways: GATEWAYS },
    "/api/routing": body,
    "/api/apps": { apps: [] },
  });
  persistRoutingPuts(fetchMock, body);
  const { view } = await renderAuthed();
  const c = view.container;
  act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
  await settle();
  return c;
}

// Row order on the page is the table order: the ip row first, the app row second — the editors read the same order.
const actionSelects = (c: HTMLElement) => [...c.querySelectorAll<HTMLSelectElement>('#page-routing [aria-label="row action"]')];
const optionOf = (sel: HTMLSelectElement, value: string) => sel.querySelector(`option[value="${value}"]`) as HTMLOptionElement;

describe("app → block gate in the row editor (plan #285)", () => {
  it("reason set — the app row's block option is disabled with the reason as hint; the ip row's stays enabled", async () => {
    const c = await openTraffic(REASON);
    expect(actionSelects(c)).toHaveLength(2);
    const [ipSel, appSel] = actionSelects(c);

    const appBlock = optionOf(appSel, "block");
    expect(appBlock).not.toBeNull(); // visible, not hidden — the refusal explains itself where the pick lives
    expect(appBlock.disabled).toBe(true);
    expect(appBlock.title).toBe(REASON);

    const ipBlock = optionOf(ipSel, "block");
    expect(ipBlock.disabled).toBe(false); // AC1/#285 in the editor: destination-only refusals are unaffected
    expect(ipSel.value).toBe("block"); // the stored ip block row still renders selected (a gated host never hides stored truth)
  });

  it("reason absent — the app row offers block like every other host", async () => {
    const c = await openTraffic(null);
    const [, appSel] = actionSelects(c);
    const appBlock = optionOf(appSel, "block");
    expect(appBlock.disabled).toBe(false);
    expect(appBlock.title).toBe("");
  });
});
