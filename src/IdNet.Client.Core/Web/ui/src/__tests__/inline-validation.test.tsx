// Plan 72-state-to-action task 07: the two CIDR cards and the custom DoH URL validated what the server validates only
// after save (a 400 toast). Now the draft gates its own field — the first bad segment shows the server's exact refusal
// wording under it (aria-invalid + input-error, the ExitRulesEditor convention), and the save button stays disabled so no
// request that could 400 leaves the page. Driven through the real App: type, flag, fix, save — with the fetch mock
// proving no PUT went out while the draft was invalid. Plan #74 added the new-rule-group modal here too: its name refusals
// land under the name field (not below the buttons), and its hint no longer claims the capture list is "below".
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

describe("custom DoH URL draft", () => {
  it("mode custom + a non-https URL shows SetDns's 400 wording under the field and disables save; an https URL clears it; empty defers to the server", async () => {
    const fetchMock = stubServer({
      "/api/routing": { localSubnets: [], dnsMode: "direct-doh", dohProvider: "cloudflare", exitNodes: { default: "", rules: [] } },
    });
    history.replaceState(null, "", "/#/dns");
    const { view } = await renderAuthed();
    const c = view.container;

    fireEvent.change(c.querySelector("#dns-mode")!, { target: { value: "direct-doh" } });
    fireEvent.change(c.querySelector("#dns-provider")!, { target: { value: "custom" } });
    const url = input(c, "dns-provider-url");
    expect(url.classList.contains("hidden")).toBe(false);

    fireEvent.change(url, { target: { value: "dns://x" } });
    expect(url.getAttribute("aria-invalid")).toBe("true");
    expect(url.classList.contains("input-error")).toBe(true);
    expect(c.querySelector("#dns-provider-url-error")?.textContent).toBe(
      "unknown DoH provider 'dns://x' — use cloudflare, google, adguard or an https URL",
    );
    expect(saveBtn(c, "save-dns").disabled).toBe(true);
    fireEvent.click(saveBtn(c, "save-dns"));
    expect(routingPuts(fetchMock)).toHaveLength(0);

    fireEvent.change(url, { target: { value: "" } }); // an empty custom URL stays server-authority (resets to the default preset)
    expect(c.querySelector("#dns-provider-url-error")).toBeNull();
    expect(saveBtn(c, "save-dns").disabled).toBe(false);

    fireEvent.change(url, { target: { value: "https://dns.example/dns-query" } });
    expect(c.querySelector("#dns-provider-url-error")).toBeNull();
    expect(url.getAttribute("aria-invalid")).toBeNull();
    expect(saveBtn(c, "save-dns").disabled).toBe(false);
    fireEvent.click(saveBtn(c, "save-dns"));
    await waitFor(() => expect(routingPuts(fetchMock)).toHaveLength(1));
    expect(routingPuts(fetchMock)[0]).toEqual({ dnsMode: "direct-doh", dohProvider: "https://dns.example/dns-query" });
  });
});

// Plan #74 (misc UI): the new-rule-group modal rejected the name INSIDE the .btns row, below the buttons. #ng-error now
// sits under the name input it rejects — same id, same wording, driven through the real App like every case here.
describe("new rule group modal name", () => {
  it("empty and duplicate names show the refusal directly under the name input (not in the .btns row); the hint no longer says Capture is “below”; a fresh name creates", async () => {
    stubServer({
      "/api/routing": { localSubnets: [], routeMode: "full", exitNodes: { default: "", groups: [{ name: "G", gateway: "gw1" }], rules: [] } },
    });
    history.replaceState(null, "", "/#/routing");
    const { view } = await renderAuthed();
    const c = view.container;
    fireEvent.click(c.querySelector("#new-group")!);
    const dlg = document.querySelector('[role="dialog"]')!;

    fireEvent.click(dlg.querySelector("#ng-save")!); // empty name
    const err = dlg.querySelector("#ng-error")!;
    expect(err.textContent).toBe("give the group a name");
    expect(err.closest(".btns")).toBeNull(); // no longer the buttons' row…
    expect(err.previousElementSibling).toBe(dlg.querySelector("#ng-name")); // …now the line right under the name input

    fireEvent.change(dlg.querySelector("#ng-name")!, { target: { value: " g " } });
    fireEvent.click(dlg.querySelector("#ng-save")!);
    expect(dlg.querySelector("#ng-error")!.textContent).toBe("a group named “g” already exists"); // case-insensitive, trimmed — like the server's check
    expect(document.querySelector('[role="dialog"]')).not.toBeNull(); // the modal stays open until the name is accepted

    // the stale hint fix: the capture list is a sibling sub-tab now, so "below" is gone — the canonical "+ add rule" pointer stays
    const hint = dlg.querySelector("p.dim.hint")!;
    expect(hint.textContent).not.toMatch(/below/i);
    expect(hint.textContent).toContain("Capture sub-tab");
    expect(hint.textContent).toContain("“+ add rule” on its row");

    fireEvent.change(dlg.querySelector("#ng-name")!, { target: { value: "Fresh" } });
    fireEvent.click(dlg.querySelector("#ng-save")!);
    expect(document.querySelector('[role="dialog"]')).toBeNull();
    expect([...c.querySelectorAll<HTMLInputElement>("#exit-rules tr.er-group .er-gname")].map((i) => i.value)).toEqual(["G", "Fresh"]); // appended as a draft
  });
});
