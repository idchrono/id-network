// Plan #144: the DNS form moved off Connection onto #/dns; the machine-wide save contract is unchanged.
import { cleanup, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
});

const ROUTING = { localSubnets: [], dnsMode: "dns-forwarding", dnsProviders: ["google", "https://mine.example/dns-query", "cloudflare"], exitNodes: { default: "", rules: [] } };

describe("DNS page (plan #144)", () => {
  it("the nav opens #/dns and renders the chain in order", async () => {
    stubServer({ "/api/routing": ROUTING });
    const { view } = await renderAuthed();
    fireEvent.click(view.container.querySelector<HTMLButtonElement>('[data-page="dns"]')!);
    const page = view.container.querySelector("#page-dns")!;
    expect(page.classList.contains("hidden")).toBe(false);
    expect(page.querySelector("h2")?.textContent).toBe("DNS");
    expect([...page.querySelectorAll(".ordered-list-row .mono")].map((e) => e.textContent)).toEqual(["google", "https://mine.example/dns-query", "cloudflare"]);
    expect(page.querySelector<HTMLSelectElement>("#dns-mode")!.value).toBe("dns-forwarding");
  });

  it("reorder/remove/discard update the draft; save PUTs the visible order", async () => {
    const fetchMock = stubServer({ "/api/routing": ROUTING });
    const { view } = await renderAuthed();
    fireEvent.click(view.container.querySelector<HTMLButtonElement>('[data-page="dns"]')!);
    const page = view.container.querySelector("#page-dns")!;
    const rows = () => [...page.querySelectorAll(".ordered-list-row .mono")].map((e) => e.textContent);
    const ups = [...page.querySelectorAll<HTMLButtonElement>('.ordered-list-row button[aria-label="move up"]')];
    fireEvent.click(ups[1]);
    expect(rows()).toEqual(["https://mine.example/dns-query", "google", "cloudflare"]);
    const remove = [...page.querySelectorAll<HTMLButtonElement>('.ordered-list-row button[aria-label="remove"]')];
    fireEvent.click(remove[2]);
    expect(rows()).toEqual(["https://mine.example/dns-query", "google"]);
    fireEvent.click([...page.querySelectorAll("button")].find((b) => b.textContent === "discard")!);
    expect(rows()).toEqual(["google", "https://mine.example/dns-query", "cloudflare"]);
    fireEvent.click(page.querySelector<HTMLButtonElement>("#save-dns")!);
    await waitFor(() => expect(fetchMock.mock.calls.some(([p, init]) => p === "/api/routing" && init?.method === "PUT")).toBe(true));
    const put = fetchMock.mock.calls.find(([p, init]) => p === "/api/routing" && init?.method === "PUT")!;
    expect(JSON.parse(String(put[1]!.body))).toEqual({ dnsMode: "dns-forwarding", dnsProviders: ["google", "https://mine.example/dns-query", "cloudflare"] });
  });

  it("system mode hides the forwarder chain", async () => {
    stubServer({ "/api/routing": { ...ROUTING, dnsMode: "system", dnsProviders: [] } });
    const { view } = await renderAuthed();
    fireEvent.click(view.container.querySelector<HTMLButtonElement>('[data-page="dns"]')!);
    const page = view.container.querySelector("#page-dns")!;
    expect(page.querySelector(".dns-page-chain")).toBeNull();
    fireEvent.change(page.querySelector("#dns-mode")!, { target: { value: "dns-forwarding" } });
    expect(page.querySelector(".dns-page-chain")).not.toBeNull();
  });
});
