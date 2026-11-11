// Plan #102 dedupe (AC3): the DNS card carries ONE label for its single select — the Field label twin is gone and the
// explanatory sentence lives once, in the card's subtitle (subtitle XOR field label). The select keeps an accessible
// name (aria-label) for the hash-a11y sweep; the DoH provider Field keeps its own label — a different control.
// Plan #124: the card lives on the Connection page, so no tab click is needed to reach it.
import { cleanup, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
  localStorage.clear();
});

describe("DNS card labels (plan #102)", () => {
  it("one label for #dns-mode: no visible Field label, accessible name kept, the sentence once", async () => {
    stubServer();
    const { view } = await renderAuthed();
    const card = view.container.querySelector<HTMLElement>("#dns-card")!;
    expect(card.querySelector('label[for="dns-mode"]')).toBeNull(); // the visible twin is gone
    const mode = card.querySelector<HTMLSelectElement>("#dns-mode")!;
    expect(mode.getAttribute("aria-label")).toBe("DNS for foreign names"); // AT still names the control
    // the explanatory sentence appears exactly once on the card
    expect(card.textContent!.match(/foreign name/g)).toHaveLength(1);
    // and the merged subtitle states it (the retired "Where foreign-name lookups go" is gone)
    expect(card.textContent).toContain("DNS for foreign names while connected");
    expect(card.textContent).not.toContain("Where foreign-name lookups go");
  });
});

// plan dns-doh-failover-cache: the provider control is an ORDERED multi-select — rows in list order with add/remove/↑/↓
// affordances, and the save PUTs exactly the visible order.
describe("DNS mode selector (plan dns-forwarding #135)", () => {
  it("offers exactly the two surviving modes, new names and copy — no direct-doh anywhere", async () => {
    stubServer({ "/api/routing": { localSubnets: [], dnsMode: "dns-forwarding", dnsProviders: ["cloudflare"], exitNodes: { default: "", rules: [] } } });
    const { view } = await renderAuthed();
    const card = view.container.querySelector<HTMLElement>("#dns-card")!;
    const mode = card.querySelector<HTMLSelectElement>("#dns-mode")!;
    expect([...mode.querySelectorAll("option")].map((o) => o.value)).toEqual(["system", "dns-forwarding"]); // the retired name is gone from the picker
    expect(mode.value).toBe("dns-forwarding"); // the stored choice lands selected
    expect(mode.querySelector('option[value="dns-forwarding"]')!.textContent).toContain("Forward DNS through this device's resolver \u2014 list below"); // #135 option copy
    expect(card.textContent).toContain("DNS forwarders"); // the list title renamed with the mode
    expect(card.textContent).not.toContain("DoH, direct");
  });
});

describe("DNS provider chain (plan dns-doh-failover-cache)", () => {
  it("renders the chain in order, reorders/removes rows, and saves the visible order", async () => {
    const fetchMock = stubServer({
      "/api/routing": { localSubnets: [], dnsMode: "dns-forwarding", dnsProviders: ["google", "https://mine.example/dns-query", "cloudflare"], exitNodes: { default: "", rules: [] } },
    });
    history.replaceState(null, "", "/#/connection");
    const { view } = await renderAuthed();
    const c = view.container;
    const card = c.querySelector<HTMLElement>("#dns-card")!;

    const rowsText = () => [...card.querySelectorAll<HTMLElement>(".dns-provider-row")].map((r) => r.querySelector(".mono")!.textContent!);
    expect(rowsText()).toEqual(["google", "https://mine.example/dns-query", "cloudflare"]); // the stored order, rendered
    expect(card.querySelector("#dns-provider")).toBeTruthy(); // the add-row picker
    const addBtn = () => card.querySelector<HTMLButtonElement>("#dns-provider-add")!;
    expect(addBtn().disabled).toBe(true); // the picker's default candidate (cloudflare) is already in the chain — no duplicates

    // reorder: the SECOND row up — and the first row's own up button is disabled (edge of the chain)
    const ups = [...card.querySelectorAll<HTMLButtonElement>('.dns-provider-row button[aria-label="move provider up"]')];
    expect(ups[0].disabled).toBe(true);
    fireEvent.click(ups[1]);
    expect(rowsText()).toEqual(["https://mine.example/dns-query", "google", "cloudflare"]);

    // remove: the LAST row leaves the chain — and that frees its name for the add row again
    const dels = [...card.querySelectorAll<HTMLButtonElement>('.dns-provider-row button[aria-label="remove provider"]')];
    fireEvent.click(dels[2]);
    expect(rowsText()).toEqual(["https://mine.example/dns-query", "google"]);
    expect(addBtn().disabled).toBe(false); // cloudflare is out of the chain now — adding it is legal

    fireEvent.click(card.querySelector<HTMLButtonElement>("#save-dns")!);
    await waitFor(() =>
      expect(fetchMock.mock.calls.some(([p, init]) => p === "/api/routing" && init?.method === "PUT")).toBe(true));
    const put = fetchMock.mock.calls.find(([p, init]) => p === "/api/routing" && init?.method === "PUT");
    expect(JSON.parse(String(put![1]!.body))).toEqual({ dnsMode: "dns-forwarding", dnsProviders: ["https://mine.example/dns-query", "google"] });
  });

  it("appends a fresh preset last, in order — the save PUTs the appended chain", async () => {
    const fetchMock = stubServer({
      "/api/routing": { localSubnets: [], dnsMode: "dns-forwarding", dnsProviders: ["cloudflare"], exitNodes: { default: "", rules: [] } },
    });
    history.replaceState(null, "", "/#/connection");
    const { view } = await renderAuthed();
    const c = view.container;
    const card = c.querySelector<HTMLElement>("#dns-card")!;

    fireEvent.change(card.querySelector<HTMLSelectElement>("#dns-provider")!, { target: { value: "adguard" } });
    expect(card.querySelector<HTMLButtonElement>("#dns-provider-add")!.disabled).toBe(false);
    fireEvent.click(card.querySelector<HTMLButtonElement>("#dns-provider-add")!);
    const rows = [...card.querySelectorAll<HTMLElement>(".dns-provider-row")].map((r) => r.querySelector(".mono")!.textContent!);
    expect(rows).toEqual(["cloudflare", "adguard"]); // appended LAST — the chain keeps the user's order

    fireEvent.change(card.querySelector<HTMLSelectElement>("#dns-provider")!, { target: { value: "adguard" } });
    expect(card.querySelector<HTMLButtonElement>("#dns-provider-add")!.disabled).toBe(true); // twice in the chain is never legal

    fireEvent.click(card.querySelector<HTMLButtonElement>("#save-dns")!);
    await waitFor(() =>
      expect(fetchMock.mock.calls.some(([p, init]) => p === "/api/routing" && init?.method === "PUT")).toBe(true));
    const put = fetchMock.mock.calls.find(([p, init]) => p === "/api/routing" && init?.method === "PUT");
    expect(JSON.parse(String(put![1]!.body))).toEqual({ dnsMode: "dns-forwarding", dnsProviders: ["cloudflare", "adguard"] });
  });
});

describe("mixed forwarder list (plan dns-forwarding #135)", () => {
  it("shows a DoH/DNS transport chip per saved row and adds a plain IPv4:port entry through the custom field", async () => {
    const fetchMock = stubServer({
      "/api/routing": { localSubnets: [], dnsMode: "dns-forwarding", dnsProviders: ["cloudflare", "192.168.1.1:5300"], exitNodes: { default: "", rules: [] } },
    });
    history.replaceState(null, "", "/#/connection");
    const { view } = await renderAuthed();
    const card = view.container.querySelector<HTMLElement>("#dns-card")!;
    const chips = () => [...card.querySelectorAll<HTMLElement>(".dns-provider-row .dns-entry-chip")].map((x) => x.textContent);
    expect(chips()).toEqual(["DoH", "DNS"]); // presets/URLs ride DoH, the numeric entry rides plain DNS
    expect(chips()[1]).toBe("DNS");

    // the add row is a free entry field now — IPv4[:port] validates and joins the chain
    fireEvent.change(card.querySelector<HTMLSelectElement>("#dns-provider")!, { target: { value: "custom" } });
    const entry = card.querySelector<HTMLInputElement>("#dns-provider-url")!;
    fireEvent.change(entry, { target: { value: "192.168.1.53:53" } });
    expect(card.querySelector("#dns-provider-url-error")).toBeNull();
    expect(card.querySelector<HTMLButtonElement>("#dns-provider-add")!.disabled).toBe(false);
    fireEvent.click(card.querySelector<HTMLButtonElement>("#dns-provider-add")!);
    expect(chips()).toEqual(["DoH", "DNS", "DNS"]);

    fireEvent.click(card.querySelector<HTMLButtonElement>("#save-dns")!);
    await waitFor(() =>
      expect(fetchMock.mock.calls.some(([p, init]) => p === "/api/routing" && init?.method === "PUT")).toBe(true));
    const put = fetchMock.mock.calls.find(([p, init]) => p === "/api/routing" && init?.method === "PUT");
    expect(JSON.parse(String(put![1]!.body))).toEqual({ dnsMode: "dns-forwarding", dnsProviders: ["cloudflare", "192.168.1.1:5300", "192.168.1.53:53"] }); // the mixed order leaves verbatim
  });
});
