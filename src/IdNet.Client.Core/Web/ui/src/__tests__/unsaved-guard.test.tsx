// Plan #74 (honest unsaved guard): the Local subnets / Advertised LANs / DNS cards keep CARD-LOCAL text drafts a reload
// silently loses — so their "draft differs from the stored truth" comparison rides in the store (draftDirty) and drives
// the same unsaved-changes dot and the ONE beforeunload registration (UnsavedDot). Driven through the real App wiring,
// the real cards and a stateful /api/routing (persistRoutingPuts): typing in a card raises the dot on the tab owning it
// (Traffic for the subnets/LANs inputs, Connection for the DNS form — plan #124 folded the DNS card onto Connection), a cancelable beforeunload is prevented while any
// draft stands, and both a save (the store lands the typed value) and a re-sync (routingRev bump — the shell re-entry
// refetches profiles) clear it. The traffic-rules drafts keep their existing behaviour, exact aria-label included.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { persistRoutingPuts, renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const ROUTING = {
  localSubnets: ["192.168.1.0/24"],
  advertisedSubnets: ["10.10.0.0/16"],
  dnsMode: "system",
  dnsProviders: ["cloudflare"],
  routeMode: "full",
  exitNodes: { default: "", rules: [{ id: "r1", pattern: "a\\.com", gateway: "gw1" }], apps: [], domainOff: [], appOff: [] },
};
const STATE = { state: "connected", status: "connected", peers: [], appVersion: "1.0", exitNode: true, routeMode: "full" }; // an exit-node device — the Advertised LANs card's normal home

const routingDot = (c: HTMLElement) => c.querySelector('[data-page="routing"] .dirty-dot');
const dnsDot = (c: HTMLElement) => c.querySelector('[data-page="connection"] .dirty-dot'); // the DNS card lives on Connection now (plan #124)
// The observable the browser keys the leave-prompt off: our handler calls preventDefault on the cancelable event.
const beforeunloadBlocked = () => {
  const e = new Event("beforeunload", { cancelable: true });
  window.dispatchEvent(e);
  return e.defaultPrevented;
};

/** Signs in on the canned routing doc with a stateful /api/routing (PUT stores, the next GET reads back). */
async function openApp(hash?: string) {
  const fetchMock = stubServer({ "/api/routing": ROUTING, "/api/state": STATE });
  const getDoc = persistRoutingPuts(fetchMock, ROUTING);
  if (hash) history.replaceState(null, "", "/" + hash);
  const { view } = await renderAuthed();
  return { c: view.container, fetchMock, getDoc };
}

describe("unsaved guard over the card-local drafts (plan #74)", () => {
  it("Local subnets draft: the Routing dot names it and beforeunload fires; the save clears both", async () => {
    const { c, getDoc } = await openApp("#/routing");
    const input = c.querySelector("#local-subnets") as HTMLInputElement;
    expect(routingDot(c)).toBeNull(); // sanity: the stored truth is clean
    expect(beforeunloadBlocked()).toBe(false);

    fireEvent.change(input, { target: { value: "192.168.1.0/24, 10.7.0.0/16" } });
    expect(routingDot(c)?.getAttribute("aria-label")).toBe("unsaved local subnets");
    expect(dnsDot(c)).toBeNull();
    expect(beforeunloadBlocked()).toBe(true); // a reload would silently lose the typed list

    await act(async () => (c.querySelector("#save-local-subnets") as HTMLButtonElement).click());
    await settle();
    expect(routingDot(c)).toBeNull();
    expect(beforeunloadBlocked()).toBe(false);
    expect(getDoc().localSubnets).toEqual(["192.168.1.0/24", "10.7.0.0/16"]); // the real PUT round trip stored it
  });

  it("Advertised LANs draft: the Routing dot names it and beforeunload fires; the save clears both", async () => {
    const { c, getDoc } = await openApp("#/routing");
    const input = c.querySelector("#advertised-subnets") as HTMLInputElement;
    fireEvent.change(input, { target: { value: "10.10.0.0/16, 192.168.50.0/24" } });
    expect(routingDot(c)?.getAttribute("aria-label")).toBe("unsaved advertised LANs");
    expect(beforeunloadBlocked()).toBe(true);

    await act(async () => (c.querySelector("#save-advertised-subnets") as HTMLButtonElement).click());
    await settle();
    expect(routingDot(c)).toBeNull();
    expect(beforeunloadBlocked()).toBe(false);
    expect(getDoc().advertisedSubnets).toEqual(["10.10.0.0/16", "192.168.50.0/24"]);
  });

  it("DNS draft: the dot rides on the Connection item (not Traffic), beforeunload fires; the save clears both", async () => {
    const { c, fetchMock, getDoc } = await openApp(); // the DNS card is on the default page since plan #124 — no tab to open
    const mode = c.querySelector("#dns-mode") as HTMLSelectElement;
    expect(dnsDot(c)).toBeNull();

    fireEvent.change(mode, { target: { value: "dns-forwarding" } });
    expect(dnsDot(c)?.getAttribute("aria-label")).toBe("unsaved DNS settings");
    expect(routingDot(c)).toBeNull(); // the routing dot stays away — its own slices are clean
    expect(beforeunloadBlocked()).toBe(true);

    await act(async () => (c.querySelector("#save-dns") as HTMLButtonElement).click());
    await settle();
    expect(dnsDot(c)).toBeNull();
    expect(beforeunloadBlocked()).toBe(false);
    expect(getDoc().dnsMode).toBe("dns-forwarding");
    const put = fetchMock.mock.calls.find(([p, init]) => p === "/api/routing" && init?.method === "PUT");
    expect(JSON.parse(String(put![1]!.body))).toEqual({ dnsMode: "dns-forwarding", dnsProviders: ["cloudflare"] });
  });

  it("re-sync clears an unsaved draft: the shell re-entry bumps routingRev, the dot and the guard go away", async () => {
    const { c } = await openApp("#/routing");
    fireEvent.change(c.querySelector("#local-subnets") as HTMLInputElement, { target: { value: "10.7.0.0/16" } });
    expect(routingDot(c)).not.toBeNull();
    expect(beforeunloadBlocked()).toBe(true);

    act(() => window.dispatchEvent(new CustomEvent("idnet-shell-message", { detail: { refreshProfiles: true } }))); // the deep-link import path: refetch profiles → routingRev bumps
    await settle();
    expect(routingDot(c)).toBeNull();
    expect(beforeunloadBlocked()).toBe(false);
    expect((c.querySelector("#local-subnets") as HTMLInputElement).value).toBe("192.168.1.0/24"); // the draft re-synced to the stored truth
  });

  it("traffic-rules drafts still trigger the guard with their existing label", async () => {
    const { c } = await openApp("#/routing");
    act(() => (c.querySelector("#domain-section-gw1 button[aria-expanded]") as HTMLButtonElement).click()); // unfold the gw1 section — member rows are folded by default
    fireEvent.change(c.querySelector("#exit-rules .er-pattern") as HTMLInputElement, { target: { value: "b\\.com" } });
    expect(routingDot(c)?.getAttribute("aria-label")).toBe("unsaved traffic rules"); // the label pinned by the traffic-rules suite
    expect(dnsDot(c)).toBeNull();
    expect(beforeunloadBlocked()).toBe(true);
  });
});
