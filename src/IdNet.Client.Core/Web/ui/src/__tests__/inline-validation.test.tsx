// Plan 72-state-to-action task 07: the two CIDR cards and the custom DoH URL validated what the server validates only
// after save (a 400 toast). Now the draft gates its own field — the first bad segment shows the server's exact refusal
// wording under it (aria-invalid + input-error, the ExitRulesEditor convention), and the save button stays disabled so no
// request that could 400 leaves the page. Driven through the real App: type, flag, fix, save — with the fetch mock
// proving no PUT went out while the draft was invalid. (Plan #74's new-rule-group modal cases retired with plan
// static-exit-node-groups: the sections are static, there is no name to refuse anymore.)
import { cleanup, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

type FetchMock = ReturnType<typeof stubServer>;
const input = (c: HTMLElement, id: string) => c.querySelector<HTMLInputElement>(`#${id}`)!;
const saveBtn = (c: HTMLElement, id: string) => c.querySelector<HTMLButtonElement>(`#${id}`)!;
const typeIn = (c: HTMLElement, id: string, v: string) => fireEvent.change(input(c, id), { target: { value: v } });
const routingPuts = (fm: FetchMock) =>
  fm.mock.calls.filter(([p, init]) => p === "/api/routing" && init?.method === "PUT").map(([, init]) => JSON.parse(String(init!.body)));

describe("local subnets CIDR draft", () => {
  it("flags a bad segment inline with the server's refusal, locks save until every segment parses — and never PUTs while invalid", async () => {
    const fetchMock = stubServer();
    history.replaceState(null, "", "/#/routing");
    const { view } = await renderAuthed();
    const c = view.container;

    typeIn(c, "local-subnets", "192.168.1.0/33"); // prefix over 32 — the server's LanCidr parse refusal
    const inp = input(c, "local-subnets");
    expect(inp.getAttribute("aria-invalid")).toBe("true");
    expect(inp.classList.contains("input-error")).toBe(true);
    expect(c.querySelector("#local-subnets-error")?.textContent).toBe("'192.168.1.0/33' is not a valid IPv4 CIDR — expected form 'a.b.c.d/prefix'");
    expect(saveBtn(c, "save-local-subnets").disabled).toBe(true);

    typeIn(c, "local-subnets", "192.168.1.0/24, 10.0.0"); // a bare IP is no CIDR either — the FIRST bad segment gets named
    expect(c.querySelector("#local-subnets-error")?.textContent).toContain("'10.0.0'");
    fireEvent.click(saveBtn(c, "save-local-subnets")); // the only save attempt so far happens while invalid
    expect(routingPuts(fetchMock)).toHaveLength(0); // …and no PUT /api/routing reached the wire

    typeIn(c, "local-subnets", ""); // clearing is legal — an empty draft never blocked a save before
    expect(saveBtn(c, "save-local-subnets").disabled).toBe(false);

    typeIn(c, "local-subnets", "192.168.1.0/24, 10.0.0.0/8");
    expect(c.querySelector("#local-subnets-error")).toBeNull();
    expect(saveBtn(c, "save-local-subnets").disabled).toBe(false);
    fireEvent.click(saveBtn(c, "save-local-subnets"));
    await waitFor(() => expect(routingPuts(fetchMock)).toHaveLength(1)); // exactly the one PUT the fix enabled
    expect(routingPuts(fetchMock)[0]).toEqual({ localSubnets: ["192.168.1.0/24", "10.0.0.0/8"] });
  });
});

describe("advertised LANs CIDR draft (exit-node frame)", () => {
  it("names a policy-broad segment under the field and locks save; a good CIDR saves through /api/routing", async () => {
    const fetchMock = stubServer({
      "/api/state": { state: "connected", status: "connected", peers: [], exitNode: true, meshOnly: false, appVersion: "1.0" },
    });
    history.replaceState(null, "", "/#/routing");
    const { view } = await renderAuthed();
    const c = view.container;
    expect(c.querySelector("#advertised-lans-card")?.classList.contains("hidden")).toBe(false); // exit-node frame: the card is on

    typeIn(c, "advertised-subnets", "192.168.50.7/16, 100.64.5.0/24"); // second segment sits in the mesh overlay block
    const inp = input(c, "advertised-subnets");
    expect(inp.getAttribute("aria-invalid")).toBe("true");
    expect(c.querySelector("#advertised-subnets-error")?.textContent).toBe(
      "'100.64.5.0/24': overlaps the mesh overlay space 100.64.0.0/10 — that range carries peer-to-peer traffic and cannot be advertised as a LAN",
    ); // canonical masked form, exactly as SetAdvertisedSubnets quotes it
    expect(saveBtn(c, "save-advertised-subnets").disabled).toBe(true);
    fireEvent.click(saveBtn(c, "save-advertised-subnets"));
    expect(routingPuts(fetchMock)).toHaveLength(0);

    typeIn(c, "advertised-subnets", "192.168.50.7/4"); // too broad — the LanCidr /8 policy refusal, canonical form
    expect(c.querySelector("#advertised-subnets-error")?.textContent).toBe(
      "'192.0.0.0/4': prefix /4 is too broad — advertised subnets must be at least /8",
    );

    typeIn(c, "advertised-subnets", "192.168.50.0/24");
    expect(c.querySelector("#advertised-subnets-error")).toBeNull();
    expect(saveBtn(c, "save-advertised-subnets").disabled).toBe(false);
    fireEvent.click(saveBtn(c, "save-advertised-subnets"));
    await waitFor(() => expect(routingPuts(fetchMock)).toHaveLength(1));
    expect(routingPuts(fetchMock)[0]).toEqual({ advertisedSubnets: ["192.168.50.0/24"] });
    await settle(); // the card's canonical re-read lands without breaking anything
  });
});

describe("custom forwarder entry draft (plan dns-forwarding #135)", () => {
  it("a non-https custom entry shows SetDns's 400 wording and blocks add AND save; an https URL clears it and joins the chain last", async () => {
    const fetchMock = stubServer({
      "/api/routing": { localSubnets: [], dnsMode: "dns-forwarding", dnsProviders: ["cloudflare"], exitNodes: { default: "", rules: [] } },
    });
    history.replaceState(null, "", "/#/connection"); // the DNS form sits on the Connection page (plan #124 collapsed the tabs)
    const { view } = await renderAuthed();
    const c = view.container;

    fireEvent.change(c.querySelector("#dns-mode")!, { target: { value: "dns-forwarding" } });
    fireEvent.change(c.querySelector("#dns-provider")!, { target: { value: "custom" } });
    const url = input(c, "dns-provider-url");
    expect(url.classList.contains("hidden")).toBe(false);

    fireEvent.change(url, { target: { value: "dns://x" } });
    expect(url.getAttribute("aria-invalid")).toBe("true");
    expect(url.classList.contains("input-error")).toBe(true);
    expect(c.querySelector("#dns-provider-url-error")?.textContent).toBe(
      "unknown DNS forwarder 'dns://x' — use cloudflare, google, adguard, an https URL or an IPv4 address (optionally with :port)",
    );
    expect(saveBtn(c, "save-dns").disabled).toBe(true);
    expect(saveBtn(c, "dns-provider-add").disabled).toBe(true); // the invalid entry cannot even join the list…
    fireEvent.click(saveBtn(c, "save-dns"));
    expect(routingPuts(fetchMock)).toHaveLength(0); // …and zero PUTs leave while any entry is invalid

    fireEvent.change(url, { target: { value: "" } }); // an empty custom field is simply "nothing to add"
    expect(c.querySelector("#dns-provider-url-error")).toBeNull();
    expect(saveBtn(c, "save-dns").disabled).toBe(false);

    fireEvent.change(url, { target: { value: "https://dns.example/dns-query" } });
    expect(c.querySelector("#dns-provider-url-error")).toBeNull();
    expect(url.getAttribute("aria-invalid")).toBeNull();
    expect(saveBtn(c, "dns-provider-add").disabled).toBe(false);
    fireEvent.click(saveBtn(c, "dns-provider-add")); // joins the chain as the LAST entry
    expect(c.textContent).toContain("https://dns.example/dns-query");
    expect(input(c, "dns-provider-url").value).toBe(""); // the add row resets for the next entry
    expect(saveBtn(c, "save-dns").disabled).toBe(false);
    fireEvent.click(saveBtn(c, "save-dns"));
    await waitFor(() => expect(routingPuts(fetchMock)).toHaveLength(1));
    expect(routingPuts(fetchMock)[0]).toEqual({ dnsMode: "dns-forwarding", dnsProviders: ["cloudflare", "https://dns.example/dns-query"] });
  });
});
