// Plan #74 (honest unsaved guard), re-pinned for plan one-routing-table #283 and #358: the rules table keeps a
// WORKING-SET draft a reload silently loses (isTrafficDirty compares it to the saved snapshot) — it is the ONE draft
// the guard tracks now (#358 retired the Local network card whose card-local draft used to ride here too) — and it
// drives the unsaved-changes dot on Traffic and the ONE beforeunload registration (UnsavedDot). Driven through the
// real App wiring and a stateful /api/routing (persistRoutingPuts): a row edit raises the dot ("unsaved traffic
// rules"), a cancelable beforeunload is prevented while the draft stands, and a discard clears it. The exact dot
// aria-label is pinned.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { persistRoutingPuts, renderAuthed, stubServer } from "./fakeServer";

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

describe("unsaved guard over the rules-table draft (plan #74)", () => {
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
});
