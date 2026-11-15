// The Internet filter card (plan internet-filter #161) in jsdom against the real App wiring: the ONE entry editor with
// CLI-mirrored classification (a.b.c.d/p → the CIDR array, everything else a domain regex), the debounced dry run over
// the draft block (POST /api/routing/check carries internetFilter; its filterErrors land per ROW, keyed by uid), the
// whole-block save (ONE PUT of {mode,domains,cidrs} — present key replaces, the card never sends null), discard, and
// every disabled state with its reason: no connected session / exit node ("kept, not applied"), platform.filterDomains
// false (Android v1 domain lock — domain rows disabled, CIDR rows usable), and the engine's session-level inert note
// (stats dns.filterInertReason). The Connection hero line appears only for the saved mode "all" while connected.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

const PLATFORM_LINUX = { name: "Linux", localExit: true, apps: true, appExitNodes: true };
const STATE = { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: PLATFORM_LINUX, gateways: [{ nodeId: "gw-a", name: "exit-a" }] };
const ROUTING = {
  localSubnets: [],
  exitNodes: { default: "", rules: [], apps: [], domainOff: [], appOff: [] },
  internetFilter: { mode: "whitelist", domains: ["example\\.com"], cidrs: ["203.0.113.0/24"] },
};

let fetchMock: ReturnType<typeof stubServer>;

beforeEach(() => {
  fetchMock = stubServer({ "/api/state": STATE, "/api/routing": ROUTING });
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

async function openRouting() {
  const { view, es } = await renderAuthed();
  act(() => (view.container.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
  await settle();
  return { c: view.container, es };
}

const wait = (ms: number) => act(async () => void (await new Promise((r) => setTimeout(r, ms))));
const checkCalls = () =>
  fetchMock.mock.calls.filter(([path]) => path === "/api/routing/check").map(([, init]) => JSON.parse(String(init!.body)));
const puts = () =>
  fetchMock.mock.calls.filter(([path, init]) => path === "/api/routing" && init?.method === "PUT").map(([, init]) => JSON.parse(String(init!.body)));
const type = (el: Element, value: string) => fireEvent.change(el, { target: { value } });

describe("internet filter card", () => {
  it("renders the mode, the ONE classified list, the refused counter and the strip tile", async () => {
    const { c, es } = await openRouting();
    const mode = c.querySelector<HTMLSelectElement>("#filter-mode")!;
    expect(mode.value).toBe("whitelist");
    // one list, domains first then CIDRs, each row badged by its own classification
    const rows = () => [...c.querySelectorAll<HTMLInputElement>("#internet-filter .ordered-list-row input")];
    expect(rows().map((i) => i.value)).toEqual(["example\\.com", "203.0.113.0/24"]);
    const badges = [...c.querySelectorAll("#internet-filter .ordered-list-row .badge")].map((b) => b.textContent);
    expect(badges).toEqual(["domain", "CIDR"]);
    act(() => es.emit("stats", { rxBps: 0, txBps: 0, cumulative: { drops: { refusedFilter: 42 } } }));
    await settle();
    expect(c.querySelector("#filter-refused")!.textContent).toBe("refused 42");
    expect(c.textContent).toContain("WhiteList"); // the policy strip tile speaks the spec voice
  });

  it("classifies an added entry like the CLI and sends the classified draft to the dry run", async () => {
    fetchMock = stubServer({ "/api/state": STATE, "/api/routing": ROUTING, "/api/routing/check": { errors: [], filterErrors: [] } });
    const { c } = await openRouting();
    type(c.querySelector("#filter-entry")!, "999.1.1.1/33");
    act(() => (c.querySelector("#filter-entry-add") as HTMLButtonElement).click());
    expect([...c.querySelectorAll<HTMLInputElement>("#internet-filter .ordered-list-row input")].map((i) => i.value)).toEqual(["example\\.com", "203.0.113.0/24", "999.1.1.1/33"]);
    await wait(400); // the 300 ms debounce elapses, the check fires with the reclassified block
    const body = checkCalls().at(-1)!;
    expect(body.internetFilter).toEqual({ mode: "whitelist", domains: ["example\\.com"], cidrs: ["203.0.113.0/24", "999.1.1.1/33"] });
  });

  it("shows the dry run's per-entry error on its row and blocks the save while it stands", async () => {
    fetchMock = stubServer({
      "/api/state": STATE,
      "/api/routing": ROUTING,
      "/api/routing/check": { errors: [], filterErrors: [{ field: "cidrs", index: 1, message: "cidr #2: '999.1.1.1/33' is not a valid IPv4 CIDR — expected form 'a.b.c.d/prefix'" }] },
    });
    const { c } = await openRouting();
    type(c.querySelector("#filter-entry")!, "999.1.1.1/33");
    act(() => (c.querySelector("#filter-entry-add") as HTMLButtonElement).click());
    await wait(400);
    const row = [...c.querySelectorAll(".ordered-list-row")].at(-1)!;
    expect(row.querySelector(".er-error")!.textContent).toBe("cidr #2: '999.1.1.1/33' is not a valid IPv4 CIDR — expected form 'a.b.c.d/prefix'");
    expect(row.querySelector("input")!.getAttribute("aria-invalid")).toBe("true");
    const save = c.querySelector<HTMLButtonElement>("#save-internet-filter")!;
    expect(save.disabled).toBe(true);
    expect(save.title).toBe("fix the marked entries first");
    // remove the bad row: the draft matches the saved block again — no dirty save is offered either way
    act(() => (row.querySelector("button.danger") as HTMLButtonElement).click());
    await wait(400);
    expect(c.querySelector(".er-error")).toBeNull();
  });

  it("saves one whole-block PUT (mode, domains, cidrs) — and discard re-syncs from the store", async () => {
    fetchMock = stubServer({ "/api/state": STATE, "/api/routing": ROUTING, "/api/routing/check": { errors: [], filterErrors: [] } });
    const { c } = await openRouting();
    type(c.querySelector("#filter-entry")!, "news\\.example\\.net");
    act(() => (c.querySelector("#filter-entry-add") as HTMLButtonElement).click());
    type(c.querySelector("#filter-mode")!, "blacklist");
    const save = c.querySelector<HTMLButtonElement>("#save-internet-filter")!;
    expect(save.disabled).toBe(false);
    act(() => save.click());
    await settle();
    const body = puts().at(-1)!;
    expect(Object.keys(body)).toEqual(["internetFilter"]); // the card's own one-key PUT — nothing else moves
    expect(body.internetFilter).toEqual({ mode: "blacklist", domains: ["example\\.com", "news\\.example\\.net"], cidrs: ["203.0.113.0/24"] });
  });

  it("discard returns the draft to the stored block", async () => {
    const { c } = await openRouting();
    type(c.querySelector("#filter-entry")!, "temp\\.dev");
    act(() => (c.querySelector("#filter-entry-add") as HTMLButtonElement).click());
    expect(c.querySelectorAll(".ordered-list-row").length).toBe(3);
    act(() => (c.querySelector("#discard-internet-filter") as HTMLButtonElement).click());
    expect([...c.querySelectorAll<HTMLInputElement>("#internet-filter .ordered-list-row input")].map((i) => i.value)).toEqual(["example\\.com", "203.0.113.0/24"]);
  });

  it("locks every control with a reason while no tunnel session judges", async () => {
    fetchMock = stubServer({ "/api/state": { state: "idle", status: "idle", peers: [], appVersion: "1.0", platform: PLATFORM_LINUX }, "/api/routing": ROUTING });
    const { c } = await openRouting();
    expect(c.querySelector("#filter-inactive")!.textContent).toContain("arms with a tunnel session");
    expect(c.querySelector("#filter-inactive")!.textContent).not.toContain("full-tunnel");
    expect(c.querySelector("#filter-inactive")!.textContent).toContain("kept, not applied");
    expect((c.querySelector("#filter-mode") as HTMLSelectElement).disabled).toBe(true);
    expect((c.querySelector("#filter-entry") as HTMLInputElement).disabled).toBe(true);
    // an inert card has no row actions at all (the editor renders no buttons) and the row inputs are locked
    expect(c.querySelector("#internet-filter .ordered-list-actions button")).toBeNull();
    expect(([...c.querySelectorAll<HTMLInputElement>("#internet-filter .ordered-list-row input")][0]).disabled).toBe(true);
  });

  it("locks the domain side on a platform without DNS-name visibility — CIDR rows stay editable", async () => {
    const ANDROID = { ...STATE, platform: { name: "Android", localExit: false, apps: true, appExitNodes: true, filterDomains: false, filterDomainsReason: "the VpnService tunnel does not observe DNS answers, so domain rules cannot match on Android yet — IP/CIDR entries enforce today" } };
    stubServer({ "/api/state": ANDROID, "/api/routing": ROUTING });
    const { c } = await openRouting();
    const note = c.querySelector("#filter-domains-locked")!;
    expect(note.textContent).toContain("domain filtering is not available on Android");
    expect(note.textContent).toContain("IP/CIDR entries enforce today");
    const inputs = [...c.querySelectorAll<HTMLInputElement>("#internet-filter .ordered-list-row input")];
    expect(inputs[0].disabled).toBe(true); // the domain row
    expect(inputs[1].disabled).toBe(false); // …the CIDR row stays usable
  });

  it("quotes the engine's session-level inert reason next to the list", async () => {
    const { c, es } = await openRouting();
    act(() => es.emit("stats", { rxBps: 0, txBps: 0, dns: { mode: "doh", filterInertReason: "DNS mode 'system' — this machine's lookups are not forwarded or observed" } }));
    await settle();
    expect(c.querySelector("#filter-domains-inert")!.textContent).toContain("domain rules inert — DNS mode 'system'");
  });

  it("hero line: saved mode All says “internet blocked — LAN only”, any other mode says nothing", async () => {
    stubServer({ "/api/state": STATE, "/api/routing": { ...ROUTING, internetFilter: { mode: "all", domains: [], cidrs: [] } } });
    const { view } = await renderAuthed(); // starts on the connection page
    expect(view.container.querySelector("#hero-facts")!.textContent).toBe("internet blocked — LAN only");
  });

  it("hero line stays silent for whitelist / off", async () => {
    const { view } = await renderAuthed();
    expect(view.container.querySelector("#hero-facts")).toBeNull();
  });
});
