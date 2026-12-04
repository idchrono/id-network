// Plan #74 (honest unsaved guard), re-pinned for plan one-routing-table #283: the rules table keeps a WORKING-SET
// draft a reload silently loses (isTrafficDirty compares it to the saved snapshot), the DNS card keeps its CARD-LOCAL
// text draft (store.draftDirty) — both drive the same unsaved-changes dots and the ONE beforeunload registration
// (UnsavedDot). Driven through the real App wiring and a stateful /api/routing (persistRoutingPuts): a row edit raises
// the dot on Traffic ("unsaved traffic rules"), the DNS form raises it on the DNS page, a cancelable beforeunload is
// prevented while any draft stands, and both a save and a re-sync (routingRev bump — the shell re-entry refetches
// profiles) clear it. The exact dot aria-labels are pinned.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { persistRoutingPuts, renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const ROUTING = {
  dnsMode: "system",
  dnsProviders: ["cloudflare"],
  rules: [{ id: "r1", kind: "domain", match: "a\\.com", action: "gateway", nodeId: "gw1", enabled: true }],
};
const STATE = { state: "connected", status: "connected", peers: [], appVersion: "1.0", exitNode: false }; // a connected session — plan #181: exitNode is the PROCESS ROLE now, and the role disables the Traffic page this test drives, so the consumer shape is asserted here

const routingDot = (c: HTMLElement) => c.querySelector('[data-page="routing"] .dirty-dot');
const dnsDot = (c: HTMLElement) => c.querySelector('[data-page="dns"] .dirty-dot'); // plan #144: the DNS form is its own page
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
  it("rules-table draft: the Traffic dot reads 'unsaved traffic rules' and beforeunload fires; discard clears both", async () => {
    const { c } = await openApp("#/routing");
    const input = c.querySelector("#routing-table .rr-match") as HTMLInputElement;
    expect(routingDot(c)).toBeNull(); // sanity: the working set equals the snapshot
    expect(beforeunloadBlocked()).toBe(false);

    fireEvent.change(input, { target: { value: "b\\.com" } });
    expect(routingDot(c)?.getAttribute("aria-label")).toBe("unsaved traffic rules"); // the label pinned since the traffic-rules suite
    expect(dnsDot(c)).toBeNull();
    expect(beforeunloadBlocked()).toBe(true); // a reload would silently lose the draft table

    await act(async () => (c.querySelector("#discard-traffic-rules") as HTMLButtonElement).click());
    expect(document.querySelector("#confirm-message")?.textContent).toContain("Every row"); // the kit confirm speaks of the whole table
    await act(async () => (document.querySelector("#confirm-ok") as HTMLButtonElement).click());
    expect(routingDot(c)).toBeNull();
    expect(beforeunloadBlocked()).toBe(false);
    expect((c.querySelector("#routing-table .rr-match") as HTMLInputElement).value).toBe("a\\.com"); // the snapshot restored
  });

  it("DNS draft: the dot rides on the Connection item (not Traffic), beforeunload fires; the save clears both", async () => {
    const { c, fetchMock, getDoc } = await openApp("#/dns");
    const mode = c.querySelector("#dns-mode") as HTMLSelectElement;
    expect(dnsDot(c)).toBeNull();

    fireEvent.change(mode, { target: { value: "dns-forwarding" } });
    expect(dnsDot(c)?.getAttribute("aria-label")).toBe("unsaved DNS or local network settings");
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
    const { c } = await openApp("#/dns"); // the DNS card's CARD-LOCAL text draft is what a routingRev bump re-syncs (the rules table keeps its working set — its Save bar owns that)
    fireEvent.change(c.querySelector("#dns-mode") as HTMLSelectElement, { target: { value: "dns-forwarding" } });
    expect(dnsDot(c)).not.toBeNull();
    expect(beforeunloadBlocked()).toBe(true);

    act(() => window.dispatchEvent(new CustomEvent("idnet-shell-message", { detail: { refreshProfiles: true } }))); // the deep-link import path: refetch profiles → routingRev bumps
    await settle();
    expect(dnsDot(c)).toBeNull();
    expect(beforeunloadBlocked()).toBe(false);
    expect((c.querySelector("#dns-mode") as HTMLSelectElement).value).toBe("system"); // the draft re-synced to the stored truth
  });
});
