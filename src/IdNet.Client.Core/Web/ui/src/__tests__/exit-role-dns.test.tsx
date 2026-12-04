// Plan exit-node-role honesty (#181), task 07: under the exit ROLE the DNS page is whole-page informational (disabled
// #dns-role-gate fieldset around header actions + card, banner naming --exit-node — the session forces system DNS), and the
// Connection page's DnsSummary reports the FORCED system mode even when routing.json stores dns-forwarding. Role off: both
// render exactly as before. Harness = traffic-switches/unsaved-guard fakes.
import { cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const ROUTING = {
  localSubnets: [],
  // spec #345: one stored `ip → local` row — the DNS page's Local network card renders it instead of its
  // empty-table warn line, so this file's ".inline-notice.warn is null" assertions keep meaning "no ROLE banner".
  rules: [{ id: "l1", kind: "ip", match: "192.168.1.0/24", action: "local", nodeId: null, enabled: true }],
  dnsMode: "dns-forwarding", // stored truth under test: a forwarding chain the role cannot run
  dnsProviders: ["cloudflare", "google"],
  exitNodes: { default: "", rules: [], apps: [], domainOff: [], appOff: [] },
};

async function open(hash: string | undefined, stateExtra: Record<string, unknown> = {}) {
  stubServer({ "/api/routing": ROUTING, "/api/state": { state: "connected", status: "connected", peers: [], appVersion: "1.0", ...stateExtra } });
  if (hash) history.replaceState(null, "", "/" + hash);
  const { view } = await renderAuthed();
  return view.container;
}

describe("DNS surfaces under the exit role", () => {
  it("DNS page role ON — banner + every control behind the disabled gate", async () => {
    const c = await open("#/dns", { exitNode: true });
    const notice = c.querySelector("#page-dns .inline-notice.warn");
    expect(notice).not.toBeNull();
    expect(notice!.textContent).toContain("--exit-node");

    const gate = c.querySelector("#dns-role-gate") as HTMLElement;
    expect(gate.tagName).toBe("FIELDSET");
    expect(gate.hasAttribute("disabled")).toBe(true);
    for (const id of ["#dns-mode", "#save-dns"]) expect(gate.contains(c.querySelector(id)!)).toBe(true);
    const all = [...c.querySelectorAll<HTMLElement>("#page-dns button, #page-dns input, #page-dns select, #page-dns textarea")];
    expect(all.length).toBeGreaterThan(2);
    for (const el of all) expect(gate.contains(el)).toBe(true);
  });

  it("DnsSummary role ON — reports the forced system mode despite the stored chain", async () => {
    const c = await open(undefined, { exitNode: true });
    const card = c.querySelector("#dns-summary")!;
    expect(card.textContent).toContain("System resolver — no forwarding");
    expect(card.textContent).toContain("the exit role forces system DNS");
    expect(card.querySelector(".forwarders")).toBeNull(); // the stored cloudflare→google chain is NOT shown as live
  });

  it("role OFF — both render as today (no gate, no banner, stored chain live)", async () => {
    const dns = await open("#/dns", { exitNode: false });
    expect(dns.querySelector("#page-dns .inline-notice.warn")).toBeNull();
    expect((dns.querySelector("#dns-role-gate") as HTMLFieldSetElement).hasAttribute("disabled")).toBe(false);

    cleanup();
    const c = await open(undefined, { exitNode: false });
    const card = c.querySelector("#dns-summary")!;
    expect(card.textContent).toContain("Forward through this device's resolver");
    expect(card.querySelector(".forwarders")).not.toBeNull(); // stored chain displayed as today
    expect(card.textContent).not.toContain("exit role");
  });
});
