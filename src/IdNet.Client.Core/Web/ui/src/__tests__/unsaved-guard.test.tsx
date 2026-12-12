// Plan #74 (honest unsaved guard), re-pinned for plan one-routing-table #283 and #352: the rules table keeps a
// WORKING-SET draft a reload silently loses (isTrafficDirty compares it to the saved snapshot), the Local network card
// keeps its CARD-LOCAL text draft (store.draftDirty) — both drive the same unsaved-changes dot on Traffic and the ONE
// beforeunload registration (UnsavedDot). Driven through the real App wiring and a stateful /api/routing
// (persistRoutingPuts): a row edit raises the dot ("unsaved traffic rules"), the card's CIDR draft raises it
// ("unsaved local networks"), a cancelable beforeunload is prevented while any draft stands, and both a save and a
// re-sync (routingRev bump — the shell re-entry refetches profiles) clear it. The exact dot aria-labels are pinned.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { persistRoutingPuts, renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const ROUTING = {
  rules: [{ id: "r1", kind: "domain", match: "a\\.com", action: "gateway", nodeId: "gw1", enabled: true }],
}; // #352: the dnsMode/dnsProviders keys are gone from the contract
const STATE = { state: "connected", status: "connected", peers: [], appVersion: "1.0", exitNode: false }; // a connected session — plan #181: exitNode is the PROCESS ROLE now, and the role disables the Traffic page this test drives, so the consumer shape is asserted here

const routingDot = (c: HTMLElement) => c.querySelector('[data-page="routing"] .dirty-dot');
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
    expect(beforeunloadBlocked()).toBe(true); // a reload would silently lose the draft table

    await act(async () => (c.querySelector("#discard-traffic-rules") as HTMLButtonElement).click());
    expect(document.querySelector("#confirm-message")?.textContent).toContain("Every row"); // the kit confirm speaks of the whole table
    await act(async () => (document.querySelector("#confirm-ok") as HTMLButtonElement).click());
    expect(routingDot(c)).toBeNull();
    expect(beforeunloadBlocked()).toBe(false);
    expect((c.querySelector("#routing-table .rr-match") as HTMLInputElement).value).toBe("a\\.com"); // the snapshot restored
  });

  it("Local network card draft: the dot reads 'unsaved local networks' while the table stays clean, beforeunload fires; the save clears both", async () => {
    const { c, fetchMock, getDoc } = await openApp("#/routing");
    expect(routingDot(c)).toBeNull();

    fireEvent.change(c.querySelector("#local-network-cidr") as HTMLInputElement, { target: { value: "10.20.0.0/16" } });
    fireEvent.click(c.querySelector("#local-network-add") as HTMLButtonElement);
    expect(routingDot(c)?.getAttribute("aria-label")).toBe("unsaved local networks"); // the card's draft lights the Traffic dot (#352: the card lives here)
    expect(beforeunloadBlocked()).toBe(true);

    await act(async () => (c.querySelector("#save-local-networks") as HTMLButtonElement).click());
    await settle();
    expect(routingDot(c)).toBeNull();
    expect(beforeunloadBlocked()).toBe(false);
    const put = fetchMock.mock.calls.find(([p, init]) => p === "/api/routing" && init?.method === "PUT");
    expect(JSON.parse(String(put![1]!.body))).toEqual({
      rules: [
        { id: "", kind: "ip", match: "10.20.0.0/16", action: "local", nodeId: null, enabled: true }, // the card's rows lead (the ordering law)
        { id: "r1", kind: "domain", match: "a\\.com", action: "gateway", nodeId: "gw1", enabled: true }, // the stored row verbatim
      ],
    });
    expect(getDoc().rules).toHaveLength(2); // the stateful store read the same body back
  });

  it("both drafts standing: the dot names BOTH ('unsaved traffic rules and local networks')", async () => {
    const { c } = await openApp("#/routing");
    fireEvent.change(c.querySelector("#routing-table .rr-match") as HTMLInputElement, { target: { value: "b\\.com" } });
    fireEvent.change(c.querySelector("#local-network-cidr") as HTMLInputElement, { target: { value: "10.20.0.0/16" } });
    fireEvent.click(c.querySelector("#local-network-add") as HTMLButtonElement);
    expect(routingDot(c)?.getAttribute("aria-label")).toBe("unsaved traffic rules and local networks"); // the review #352 finding: a rules-only label under-reported the card's draft
    expect(beforeunloadBlocked()).toBe(true);
  });

  it("re-sync clears an unsaved draft: the shell re-entry bumps routingRev, the card's draft re-syncs and the guard goes away", async () => {
    const { c } = await openApp("#/routing"); // the Local network card's CARD-LOCAL text draft is what a routingRev bump re-syncs (the rules table keeps its working set — its Save bar owns that)
    fireEvent.change(c.querySelector("#local-network-cidr") as HTMLInputElement, { target: { value: "10.20.0.0/16" } });
    fireEvent.click(c.querySelector("#local-network-add") as HTMLButtonElement);
    expect(routingDot(c)).not.toBeNull();
    expect(beforeunloadBlocked()).toBe(true);

    act(() => window.dispatchEvent(new CustomEvent("idnet-shell-message", { detail: { refreshProfiles: true } }))); // the deep-link import path: refetch profiles → routingRev bumps
    await settle();
    expect(routingDot(c)).toBeNull();
    expect(beforeunloadBlocked()).toBe(false);
    expect(c.querySelectorAll("#local-network-card .ordered-list-row")).toHaveLength(0); // the draft re-synced to the stored truth — the typed CIDR is gone
  });
});
