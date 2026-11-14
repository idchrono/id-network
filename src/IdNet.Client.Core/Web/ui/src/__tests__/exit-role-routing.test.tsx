// Plan exit-node-role honesty (#181), task 06: under the exit ROLE the whole Traffic page is informational — one disabled
// fieldset (#routing-role-gate) contains EVERY interactive control of both sub-tabs plus the filter and subnets cards, and the
// banner names --exit-node, the restart-to-leave path and (when exitNat.ok is false) the recorded NAT reason. With the role
// off the page renders exactly as before: no banner, gate not disabled. Harness = traffic-switches.test.tsx's fakes.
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
const routing = () => ({
  localSubnets: ["192.168.1.0/24"],
  exitNodes: { default: "", rules: [{ id: "r1", pattern: "a\\.com", gateway: "gw1" }], apps: [], domainOff: [], appOff: [] },
});

async function openTraffic(stateExtra: Record<string, unknown> = {}) {
  const fetchMock = stubServer({
    "/api/state": { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: LINUX, gateways: GATEWAYS, ...stateExtra },
    "/api/routing": routing(),
    "/api/apps": { apps: [] },
  });
  persistRoutingPuts(fetchMock, routing());
  const { view } = await renderAuthed();
  const c = view.container;
  act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
  await settle();
  return c;
}

const controls = (c: HTMLElement) =>
  [...c.querySelectorAll<HTMLElement>("#page-routing button, #page-routing input, #page-routing select, #page-routing textarea")];

describe("Traffic page under the exit role", () => {
  it("role ON — banner renders and every control sits behind the disabled gate", async () => {
    const c = await openTraffic({ exitNode: true, exitNat: { ok: true } });

    const notice = c.querySelector("#page-routing .inline-notice.warn");
    expect(notice).not.toBeNull();
    expect(notice!.textContent).toContain("--exit-node");
    expect(notice!.textContent).toContain("WITHOUT --exit-node");

    const gate = c.querySelector("#routing-role-gate") as HTMLElement;
    expect(gate.tagName).toBe("FIELDSET");
    expect(gate.hasAttribute("disabled")).toBe(true);

    const all = controls(c);
    expect(all.length).toBeGreaterThan(10); // both sub-tabs mounted: sub-tabs, switches, filter card, subnets — not an empty assertion
    expect(all.some((el) => el.id === "subtab-rules")).toBe(true);
    expect(all.some((el) => el.id === "subtab-dns")).toBe(true);
    expect(all.some((el) => el.id === "save-internet-filter")).toBe(true);
    expect(all.some((el) => el.id === "filter-mode")).toBe(true);
    for (const el of all) expect(gate.contains(el)).toBe(true); // nothing interactive escaped the gate
  });

  it("NAT degradation rides the banner with the recorded reason", async () => {
    const c = await openTraffic({ exitNode: true, exitNat: { ok: false, reason: "iptables -t nat -A POSTROUTING -g IDNET failed: Permission denied" } });
    const notice = c.querySelector("#page-routing .inline-notice.warn")!;
    expect(notice.textContent).toContain("exit-NAT setup FAILED — iptables -t nat -A POSTROUTING -g IDNET failed: Permission denied");
  });

  it("role OFF — no banner, gate not disabled, page as today", async () => {
    const c = await openTraffic({ exitNode: false });
    expect(c.querySelector("#page-routing .inline-notice.warn")).toBeNull();
    const gate = c.querySelector("#routing-role-gate") as HTMLFieldSetElement;
    expect(gate.hasAttribute("disabled")).toBe(false);
    // and the page still works: a rules switch flips on click (no gate interference)
    const sw = c.querySelector<HTMLButtonElement>("#app-rules-enabled")!;
    expect(gate.contains(sw)).toBe(true);
    await act(async () => void sw.click());
    expect(sw.getAttribute("aria-checked")).toBe("false");
  });
});
