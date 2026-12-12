// Spec #345: the Local network card on the Traffic page (#352 moved it off the retired DNS page) — a focused editor
// over the `ip → local` rows of the one rules table. The save PUTs the WHOLE table (the card's rows leading, every
// other row verbatim), re-reads the server truth, and while connected raises reconnect-pending "subnets"; the draft
// rides the Traffic nav's dirty dot.
import { cleanup, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { persistRoutingPuts, renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
});

// The stored table: one LAN row leading, then a domain row and a disabled app row — a save keeps the non-ip rows verbatim.
const RULES = [
  { id: "l1", kind: "ip", match: "192.168.1.0/24", action: "local", nodeId: null, enabled: true },
  { id: "d1", kind: "domain", match: "mail\\.", action: "gateway", nodeId: "gw1", enabled: true },
  { id: "a1", kind: "app", match: "org.mozilla.firefox", action: "gateway", nodeId: "gw1", enabled: false },
];
const ROUTING = { rules: RULES, observeDns: false }; // #352: the dnsMode/dnsProviders keys are gone from the contract

// The Traffic page renders its table against the host's platform + gateway advertisement (rules-table.test.tsx's fixtures) —
// the external-writer test below drives that page's real save.
const PLATFORM = { name: "Linux", apps: true, localExit: true, appExitNodes: true };
const GATEWAYS = [
  { nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" },
  { nodeId: "gw2", name: "amsterdam", overlayIp: "10.0.0.12" },
];

async function openTraffic() {
  const { view } = await renderAuthed();
  fireEvent.click(view.container.querySelector('[data-page="routing"]')!);
  return view.container;
}

const card = (c: ParentNode) => c.querySelector("#local-network-card")!;
const rows = (c: ParentNode) => [...card(c).querySelectorAll(".ordered-list-row .mono")].map((e) => e.textContent);
const putBody = (fetchMock: ReturnType<typeof stubServer>) =>
  JSON.parse(String(fetchMock.mock.calls.find(([p, init]) => p === "/api/routing" && init?.method === "PUT")![1]!.body));

describe("Local network card (spec #345)", () => {
  it("lists the stored ip → local rows and never the other rows", async () => {
    stubServer({ "/api/routing": ROUTING });
    const c = await openTraffic();
    expect(rows(c)).toEqual(["192.168.1.0/24"]);
    expect(card(c).textContent).not.toContain("mail\\.");
    expect(card(c).textContent).not.toContain("firefox");
  });

  it("adds and removes CIDRs on the draft; empty and duplicate adds are refused", async () => {
    stubServer({ "/api/routing": ROUTING });
    const c = await openTraffic();
    const input = c.querySelector<HTMLInputElement>("#local-network-cidr")!;
    const add = c.querySelector<HTMLButtonElement>("#local-network-add")!;
    expect(add.disabled).toBe(true); // empty
    fireEvent.change(input, { target: { value: "192.168.1.0/24" } });
    expect(add.disabled).toBe(true); // a duplicate of the stored row
    fireEvent.change(input, { target: { value: " 10.20.0.0/16 " } });
    expect(add.disabled).toBe(false);
    fireEvent.click(add);
    expect(rows(c)).toEqual(["192.168.1.0/24", "10.20.0.0/16"]); // trimmed on add
    const remove = [...card(c).querySelectorAll<HTMLButtonElement>('button[aria-label="remove"]')];
    fireEvent.click(remove[1]);
    expect(rows(c)).toEqual(["192.168.1.0/24"]);
  });

  it("save PUTs the whole table — the card's rows leading, the others verbatim — and re-syncs to the server truth", async () => {
    const fetchMock = stubServer({ "/api/routing": ROUTING });
    persistRoutingPuts(fetchMock, ROUTING);
    const c = await openTraffic();
    fireEvent.change(c.querySelector("#local-network-cidr")!, { target: { value: "10.20.0.0/16" } });
    fireEvent.click(c.querySelector("#local-network-add")!);
    fireEvent.click(c.querySelector("#save-local-networks")!);
    await waitFor(() => expect(fetchMock.mock.calls.some(([p, init]) => p === "/api/routing" && init?.method === "PUT")).toBe(true));
    expect(putBody(fetchMock)).toEqual({
      rules: [
        { id: "l1", kind: "ip", match: "192.168.1.0/24", action: "local", nodeId: null, enabled: true }, // the stored row keeps its id
        { id: "", kind: "ip", match: "10.20.0.0/16", action: "local", nodeId: null, enabled: true }, // the new row rides with "" — the store mints
        { id: "d1", kind: "domain", match: "mail\\.", action: "gateway", nodeId: "gw1", enabled: true }, // every non-ip row verbatim…
        { id: "a1", kind: "app", match: "org.mozilla.firefox", action: "gateway", nodeId: "gw1", enabled: false },
      ],
    });
    // the re-fetch after the save lands the minted id: the draft re-syncs clean and the save goes disabled
    await waitFor(() => expect((c.querySelector("#save-local-networks") as HTMLButtonElement).disabled).toBe(true));
    expect(rows(c)).toEqual(["192.168.1.0/24", "10.20.0.0/16"]);
  });

  it("save preserves a stored row's enabled flag — an untouched disabled ip → local row stays disabled, a newly added row rides enabled: true", async () => {
    const doc = {
      rules: [
        { id: "l1", kind: "ip", match: "192.168.1.0/24", action: "local", nodeId: null, enabled: false }, // the user disabled this one on the Traffic page
        { id: "l2", kind: "ip", match: "10.20.0.0/16", action: "local", nodeId: null, enabled: true },
        { id: "d1", kind: "domain", match: "mail\\.", action: "gateway", nodeId: "gw1", enabled: true },
      ],
      observeDns: false,
    };
    const fetchMock = stubServer({ "/api/routing": doc });
    persistRoutingPuts(fetchMock, doc);
    const c = await openTraffic();
    expect(rows(c)).toEqual(["192.168.1.0/24", "10.20.0.0/16"]); // a disabled row stays listed — hiding it would let the merge silently drop it
    fireEvent.change(c.querySelector("#local-network-cidr")!, { target: { value: "172.16.0.0/16" } });
    fireEvent.click(c.querySelector("#local-network-add")!);
    fireEvent.click(c.querySelector("#save-local-networks")!);
    await waitFor(() => expect(fetchMock.mock.calls.some(([p, init]) => p === "/api/routing" && init?.method === "PUT")).toBe(true));
    expect(putBody(fetchMock)).toEqual({
      rules: [
        { id: "l1", kind: "ip", match: "192.168.1.0/24", action: "local", nodeId: null, enabled: false }, // the untouched stored row keeps its disabled flag
        { id: "l2", kind: "ip", match: "10.20.0.0/16", action: "local", nodeId: null, enabled: true },
        { id: "", kind: "ip", match: "172.16.0.0/16", action: "local", nodeId: null, enabled: true }, // the new row rides enabled: true
        { id: "d1", kind: "domain", match: "mail\\.", action: "gateway", nodeId: "gw1", enabled: true }, // every non-ip row verbatim
      ],
    });
  });

  it("save while connected toasts, raises the banner's \"local subnets\" reason and the nav dot lit the dirty draft", async () => {
    const fetchMock = stubServer({ "/api/routing": ROUTING });
    persistRoutingPuts(fetchMock, ROUTING);
    const c = await openTraffic(); // the default /api/state frame is connected
    fireEvent.change(c.querySelector("#local-network-cidr")!, { target: { value: "10.20.0.0/16" } });
    fireEvent.click(c.querySelector("#local-network-add")!);
    await waitFor(() => expect(c.querySelector('[data-page="routing"] .dirty-dot')).not.toBeNull()); // the dirty draft lights the Traffic nav dot (#352: the card lives here now)
    fireEvent.click(c.querySelector("#save-local-networks")!);
    await waitFor(() => expect(c.querySelector(".toast-msg")?.textContent).toBe("local networks saved — applied at the next connect"));
    await waitFor(() => expect(c.querySelector("#reconnect-banner")?.textContent).toContain("local subnets")); // reconnect-pending "subnets" while connected
  });

  it("a refused save toasts the server's reason and keeps the draft as typed", async () => {
    const fetchMock = stubServer({ "/api/routing": ROUTING });
    const passthrough = fetchMock.getMockImplementation()!;
    fetchMock.mockImplementation(async (path: string, init?: RequestInit) =>
      path === "/api/routing" && init?.method === "PUT"
        ? { status: 400, ok: false, statusText: "Bad Request", json: async () => ({ error: "row 2: not a valid IPv4 CIDR" }) }
        : passthrough(path, init),
    );
    const c = await openTraffic();
    fireEvent.change(c.querySelector("#local-network-cidr")!, { target: { value: "not-a-cidr" } });
    fireEvent.click(c.querySelector("#local-network-add")!);
    fireEvent.click(c.querySelector("#save-local-networks")!);
    await waitFor(() => expect(c.querySelector(".toast.err .toast-msg")?.textContent).toBe("row 2: not a valid IPv4 CIDR"));
    expect(rows(c)).toEqual(["192.168.1.0/24", "not-a-cidr"]); // nothing was written — the draft stays
    expect((c.querySelector("#save-local-networks") as HTMLButtonElement).disabled).toBe(false);
  });

  it("an external writer's save lands the card's draft with the NEW server truth — the rules table's save re-syncs it clean", async () => {
    const fetchMock = stubServer({
      "/api/state": { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: PLATFORM, gateways: GATEWAYS },
      "/api/routing": ROUTING,
    });
    persistRoutingPuts(fetchMock, ROUTING);
    const { view } = await renderAuthed();
    const c = view.container;
    fireEvent.click(c.querySelector('[data-page="routing"]')!);
    // dirty the card's draft with an unsaved CIDR — the card-local edit an external save must drop
    fireEvent.change(c.querySelector("#local-network-cidr")!, { target: { value: "10.20.0.0/16" } });
    fireEvent.click(c.querySelector("#local-network-add")!);
    expect(rows(c)).toEqual(["192.168.1.0/24", "10.20.0.0/16"]);
    // the external writer: the rules table ABOVE the card edits the SAME table and saves — PUT + re-fetch, the
    // routingRev bump re-syncs every card-local draft (both writers live on this one page now, #352)
    const match = c.querySelector<HTMLInputElement>("#routing-table .rr-match")!;
    expect(match.value).toBe("192.168.1.0/24"); // the stored leading row
    fireEvent.change(match, { target: { value: "192.168.5.0/24" } });
    fireEvent.click(c.querySelector("#save-traffic-rules") as HTMLButtonElement);
    await settle();
    // the card lists the NEW server truth — the externally edited row is present, the card's own draft edit is gone
    await waitFor(() => expect(rows(c)).toEqual(["192.168.5.0/24"]));
    expect((c.querySelector("#save-local-networks") as HTMLButtonElement).disabled).toBe(true); // re-synced clean — the draft dropped
  });
});
