// The Traffic rules sub-tab's on/off switches (plan traffic-rules-switches) against the real App wiring. Pinned here:
// - the section switches #app-rules-enabled (App rules head) and #domain-rules-enabled (Domain rules head) and one checkbox per group
//   header row ("enable group <name>"), checked by default, are DRAFTS: flipping one marks the sub-tab dirty (save + nav dot), discard
//   reverts it, save sends it in the ONE PUT (a section flag only when it changed, a group's enabled:false through the wire builders),
//   and a reload shows the saved state;
// - an off section shows its dim note (#app-rules-off / #domain-rules-off) and stays editable; an off group's header row and its member
//   rows get the `off` class (dimmed) and the header an "off" tag — still editable;
// - disabled together with the section in Mesh only; the Domain rules switches also where domain rules are inert (Android-like:
//   localExit false); no App rules switches without platform.apps;
// - the effective view: the post-save toast, the Android "only the mesh" warning (from the draft), the DNS-observation rule count (from
//   the SAVED rules) and the test field's "domain rules are off" suffix.
import { act, cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { persistRoutingPuts, renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

const GATEWAYS = [
  { nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" },
  { nodeId: "gw2", name: "amsterdam", overlayIp: "10.0.0.12" },
];
const LINUX = { name: "Linux", apps: true, localExit: true, appExitNodes: true };
const ANDROID10 = { name: "Android", apps: true, localExit: false, localExitReason: "VpnService routes are fixed at connect", appExitNodes: true };
const WINDOWS = { name: "Windows", localExit: true };
const INVENTORY = [
  { label: "Firefox", package: "firefox.desktop" },
  { label: "Steam", package: "steam.desktop" },
];
const routing = (extra: Record<string, unknown> = {}, exitNodes: Record<string, unknown> = {}) => ({
  localSubnets: [],
  routeMode: "full",
  exitNodes: {
    default: "",
    groups: [{ name: "G", gateway: "gw1" }],
    rules: [{ id: "r1", pattern: "a\\.com", gateway: "gw1", group: "G" }],
    appGroups: [{ name: "Browsers", gateway: "gw1", apps: ["firefox.desktop"] }],
    ...exitNodes,
  },
  ...extra,
});
const state = (platform: unknown) => ({ state: "connected", status: "connected", peers: [], appVersion: "1.0", platform, gateways: GATEWAYS, routeMode: "full" });

type FetchMock = ReturnType<typeof stubServer>;

async function openTraffic(platform: unknown, rt: Record<string, unknown> = routing(), extra: Record<string, unknown> = {}) {
  const fetchMock = stubServer({ "/api/state": state(platform), "/api/routing": rt, "/api/apps": { apps: INVENTORY }, ...extra });
  const stored = persistRoutingPuts(fetchMock, rt);
  const { view, es } = await renderAuthed();
  const c = view.container;
  act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
  await settle();
  return { c, fetchMock, stored, es };
}

const puts = (fm: FetchMock) => fm.mock.calls.filter(([p, init]) => p === "/api/routing" && init?.method === "PUT").map(([, init]) => JSON.parse(String(init!.body)));
const checks = (fm: FetchMock) => fm.mock.calls.filter(([p]) => p === "/api/routing/check").map(([, init]) => JSON.parse(String(init!.body)));
const appSwitch = (c: HTMLElement) => c.querySelector<HTMLInputElement>("#app-rules-enabled");
const domainSwitch = (c: HTMLElement) => c.querySelector<HTMLInputElement>("#domain-rules-enabled");
const domainRow = (c: HTMLElement, name = "G") => [...c.querySelectorAll<HTMLTableRowElement>("#exit-rules tr.er-group")].find((tr) => tr.querySelector<HTMLInputElement>(".er-gname")!.value === name)!;
const appRow = (c: HTMLElement, name = "Browsers") => c.querySelector<HTMLTableRowElement>(`#app-groups tr[data-app-group="${name}"]`)!;
const groupSwitch = (row: HTMLElement) => row.querySelector<HTMLInputElement>('input[type="checkbox"]')!;
const saveBtn = (c: HTMLElement) => c.querySelector<HTMLButtonElement>("#save-traffic-rules")!;
const dot = (c: HTMLElement) => c.querySelector('[data-page="routing"] .dirty-dot');
const toastText = () => [...document.querySelectorAll(".toast")].map((t) => t.textContent).join(" | ");
const wait = (ms: number) => act(async () => void (await new Promise((r) => setTimeout(r, ms))));
const OFF_NOTE = "off — kept, not applied; switch on and save to apply";

async function save(c: HTMLElement) {
  await act(async () => saveBtn(c).click());
  await settle();
}

describe("section switches", () => {
  it("both exist in their section heads, checked by default, labelled 'on' — with the App rules apply badge kept", async () => {
    const { c } = await openTraffic(LINUX);
    expect(appSwitch(c)!.checked).toBe(true);
    expect(domainSwitch(c)!.checked).toBe(true);
    expect(appSwitch(c)!.closest("#app-groups-editor .net-head")).not.toBeNull();
    expect(domainSwitch(c)!.closest(".net-head")!.querySelector("h3")!.textContent).toBe("Domain rules");
    expect(appSwitch(c)!.closest("label.toggle-line")!.textContent).toContain("on");
    expect(domainSwitch(c)!.closest("label.toggle-line")!.querySelector('[data-apply="live"]')).not.toBeNull();
    expect([...c.querySelectorAll("#app-groups-editor h3 .apply-badge")].map((b) => b.getAttribute("data-apply"))).toEqual(["live"]); // plan #74: the pair merged into one live badge
    expect(c.querySelector("#app-rules-off")).toBeNull();
    expect(c.querySelector("#domain-rules-off")).toBeNull();
    expect(saveBtn(c).disabled).toBe(true);
  });

  it("Domain rules off: dirty + nav dot, the dim note, still editable; save sends ONLY the flag beside the rules; a reload shows it off", async () => {
    const { c, fetchMock, stored } = await openTraffic(LINUX);
    act(() => domainSwitch(c)!.click());
    expect(domainSwitch(c)!.checked).toBe(false);
    expect(saveBtn(c).disabled).toBe(false);
    expect(dot(c)).not.toBeNull();
    expect(c.querySelector("#domain-rules-off")!.textContent).toBe(OFF_NOTE);
    expect(c.querySelector("#domain-rules-off")!.classList.contains("dim")).toBe(true);
    // editable while off: the head buttons, the group header and its members
    expect(c.querySelector<HTMLButtonElement>("#new-group")!.disabled).toBe(false);
    expect(c.querySelector<HTMLButtonElement>("#add-rule")!.disabled).toBe(false);
    expect(domainRow(c).querySelector<HTMLInputElement>(".er-gname")!.disabled).toBe(false);

    await save(c);
    const body = puts(fetchMock).at(-1)!;
    expect(body.domainRulesEnabled).toBe(false);
    expect("appRulesEnabled" in body).toBe(false); // unchanged → not sent (absent keeps)
    expect(body.exitNodes.appGroups).toBeUndefined(); // the app part was not touched
    expect(body.exitNodes.groups).toEqual([{ name: "G", gateway: "gw1" }]);
    expect(stored().domainRulesEnabled).toBe(false);
    expect(domainSwitch(c)!.checked).toBe(false); // the re-fetch is the new snapshot…
    expect(saveBtn(c).disabled).toBe(true); // …so nothing is dirty any more
    expect(dot(c)).toBeNull();

    // a reload against what was stored
    cleanup();
    vi.unstubAllGlobals();
    const again = await openTraffic(LINUX, stored());
    expect(domainSwitch(again.c)!.checked).toBe(false);
    expect(appSwitch(again.c)!.checked).toBe(true);
    expect(again.c.querySelector("#domain-rules-off")!.textContent).toBe(OFF_NOTE);
  });

  it("App rules off: the dim note, the app part sends the flag (not the untouched groups), the toast speaks of the effective view", async () => {
    const { c, fetchMock, stored } = await openTraffic(LINUX);
    act(() => appSwitch(c)!.click());
    expect(c.querySelector("#app-rules-off")!.textContent).toBe(OFF_NOTE);
    expect(c.querySelector<HTMLButtonElement>("#new-app-group")!.disabled).toBe(false); // still editable
    expect(c.querySelector<HTMLButtonElement>("#add-app")!.disabled).toBe(false);
    await save(c);
    const body = puts(fetchMock).at(-1)!;
    expect(body.appRulesEnabled).toBe(false);
    expect("domainRulesEnabled" in body).toBe(false);
    expect(body.exitNodes.appGroups).toBeUndefined(); // the groups themselves did not change — never re-validated by a switch-only save
    expect(stored().appRulesEnabled).toBe(false);
    expect(toastText()).toContain("app rules turn off at the next connect"); // Browsers had an app before; with the section off none is active
    expect(appSwitch(c)!.checked).toBe(false);
  });

  it("discard restores both section switches", async () => {
    const { c } = await openTraffic(LINUX);
    act(() => appSwitch(c)!.click());
    act(() => domainSwitch(c)!.click());
    await act(async () => c.querySelector<HTMLButtonElement>("#discard-traffic-rules")!.click());
    const dialog = document.querySelector('[role="dialog"]')!;
    expect(dialog.textContent).toMatch(/switch/); // the confirm mentions the switches
    await act(async () => [...dialog.querySelectorAll("button")].find((b) => b.textContent === "discard")!.click());
    await settle();
    expect(appSwitch(c)!.checked).toBe(true);
    expect(domainSwitch(c)!.checked).toBe(true);
    expect(c.querySelector("#app-rules-off")).toBeNull();
    expect(saveBtn(c).disabled).toBe(true);
  });

  it("the hint carries one sentence on the section and group switches", async () => {
    const { c } = await openTraffic(LINUX);
    expect(c.querySelector("#routing-panel-rules details.hint")!.textContent).toMatch(/switch/i);
  });
});

describe("group switches", () => {
  it("a domain group off: header + members dimmed with an 'off' tag, still editable; save sends enabled:false; reload keeps it", async () => {
    const { c, fetchMock, stored } = await openTraffic(LINUX);
    const cb = groupSwitch(domainRow(c));
    expect(cb.getAttribute("aria-label")).toBe("enable group G");
    expect(cb.checked).toBe(true);
    expect(cb.id).not.toBe("");
    act(() => cb.click());
    act(() => domainRow(c).querySelector<HTMLButtonElement>("button[aria-expanded]")!.click()); // unfold the members
    const row = domainRow(c);
    expect(row.classList.contains("off")).toBe(true);
    expect(row.querySelector(".group-off")!.textContent).toBe("off");
    const members = [...c.querySelectorAll<HTMLTableRowElement>("#exit-rules tbody tr:not(.er-group)")];
    expect(members).toHaveLength(1);
    expect(members[0].classList.contains("off")).toBe(true);
    expect(members[0].querySelector<HTMLInputElement>(".er-pattern")!.disabled).toBe(false); // editable while off
    expect(row.querySelector<HTMLSelectElement>("select")!.disabled).toBe(false);
    expect(saveBtn(c).disabled).toBe(false);

    await save(c);
    const body = puts(fetchMock).at(-1)!;
    expect(body.exitNodes.groups).toEqual([{ name: "G", gateway: "gw1", enabled: false }]);
    expect(body.exitNodes.rules).toHaveLength(1); // its rule is kept
    expect("domainRulesEnabled" in body).toBe(false);
    expect(groupSwitch(domainRow(c)).checked).toBe(false);
    expect(saveBtn(c).disabled).toBe(true);

    cleanup();
    vi.unstubAllGlobals();
    const again = await openTraffic(LINUX, stored());
    expect(groupSwitch(domainRow(again.c)).checked).toBe(false);
    expect(domainRow(again.c).classList.contains("off")).toBe(true);
  });

  it("an app group off: header + members dimmed, editable; save carries appGroups with enabled:false; discard restores it", async () => {
    const rt = routing({}, { appGroups: [{ name: "Browsers", gateway: "gw1", apps: ["firefox.desktop"] }, { name: "Games", gateway: "gw2", apps: ["steam.desktop"] }] });
    const { c, fetchMock } = await openTraffic(LINUX, rt);
    const cb = groupSwitch(appRow(c));
    expect(cb.getAttribute("aria-label")).toBe("enable group Browsers");
    act(() => cb.click());
    act(() => appRow(c).querySelector<HTMLButtonElement>("button[aria-expanded]")!.click());
    expect(appRow(c).classList.contains("off")).toBe(true);
    expect(appRow(c).querySelector(".group-off")!.textContent).toBe("off");
    expect(c.querySelector('#app-groups tr[data-app="firefox.desktop"]')!.classList.contains("off")).toBe(true);
    expect(c.querySelector<HTMLButtonElement>('#app-groups tr[data-app="firefox.desktop"] button')!.disabled).toBe(false);
    expect(appRow(c, "Games").classList.contains("off")).toBe(false);

    await save(c);
    expect(puts(fetchMock).at(-1)!.exitNodes.appGroups).toEqual([
      { name: "Browsers", gateway: "gw1", apps: ["firefox.desktop"], enabled: false },
      { name: "Games", gateway: "gw2", apps: ["steam.desktop"] },
    ]);
    expect(toastText()).toContain("app rules: new connections switch within a few seconds"); // Games is still active

    act(() => groupSwitch(appRow(c, "Games")).click());
    expect(saveBtn(c).disabled).toBe(false);
    await act(async () => c.querySelector<HTMLButtonElement>("#discard-traffic-rules")!.click());
    await act(async () => [...document.querySelectorAll<HTMLButtonElement>('[role="dialog"] button')].find((b) => b.textContent === "discard")!.click());
    await settle();
    expect(groupSwitch(appRow(c, "Games")).checked).toBe(true);
    expect(groupSwitch(appRow(c)).checked).toBe(false); // the saved off state
    expect(saveBtn(c).disabled).toBe(true);
  });
});

describe("disabled states", () => {
  it("Mesh only: every switch is disabled with the rest of its section", async () => {
    const { c } = await openTraffic(LINUX, routing({ routeMode: "mesh" }));
    expect(appSwitch(c)!.disabled).toBe(true);
    expect(domainSwitch(c)!.disabled).toBe(true);
    expect(groupSwitch(domainRow(c)).disabled).toBe(true);
    expect(groupSwitch(appRow(c)).disabled).toBe(true);
  });

  it("Android-like (domain rules inert): the Domain rules switches are disabled, the App rules ones are not", async () => {
    const { c } = await openTraffic(ANDROID10);
    expect(domainSwitch(c)!.disabled).toBe(true);
    expect(groupSwitch(domainRow(c)).disabled).toBe(true);
    // plan #74: the host's own reason sits in the single page-level banner, not in the section
    expect(c.querySelector("#exit-rules-inert")).toBeNull();
    expect(c.querySelector("#routing-inert")!.textContent).toContain("domain rules are not available on Android");
    expect(appSwitch(c)!.disabled).toBe(false);
    expect(groupSwitch(appRow(c)).disabled).toBe(false);
  });

  it("no platform.apps: the App rules section shows its unavailable line and no switches; Domain rules keeps its own", async () => {
    const { c } = await openTraffic(WINDOWS);
    expect(c.querySelector("#app-groups-unavailable")).not.toBeNull();
    expect(appSwitch(c)).toBeNull();
    expect(c.querySelector('#app-groups-editor input[type="checkbox"]')).toBeNull();
    expect(domainSwitch(c)!.disabled).toBe(false);
  });
});

describe("the effective view", () => {
  it("Android + this device target: the 'only the mesh' warning follows the draft's section and group switches", async () => {
    const { c } = await openTraffic(ANDROID10, routing({}, { default: "local" }));
    expect(c.querySelector("#app-groups-empty-warning")).toBeNull(); // Browsers (gw1) carries an app into the tunnel
    act(() => appSwitch(c)!.click());
    expect(c.querySelector("#app-groups-empty-warning")).not.toBeNull(); // section off: no tunnel app
    act(() => appSwitch(c)!.click());
    expect(c.querySelector("#app-groups-empty-warning")).toBeNull();
    act(() => groupSwitch(appRow(c)).click());
    expect(c.querySelector("#app-groups-empty-warning")).not.toBeNull(); // the only tunnel group is off
  });

  it("the next-connect banner counts only SAVED active app groups (Android, this device)", async () => {
    // saved: App rules off — the next connect has no tunnel app, so it runs mesh while the live session is full → the mode reason shows
    const { c } = await openTraffic(ANDROID10, routing({ appRulesEnabled: false }, { default: "local" }));
    expect(c.querySelector("#reconnect-banner")?.textContent).toContain("(routing mode)");
    act(() => appSwitch(c)!.click()); // switching it back on in the DRAFT changes nothing for the next connect…
    expect(c.querySelector("#reconnect-banner")?.textContent).toContain("(routing mode)");
    await save(c); // …until it is saved
    expect(c.querySelector("#reconnect-banner")).toBeNull();
  });

  it("the test field: an off draft section sends domainRulesEnabled:false and the result says the rules are off", async () => {
    const { c, fetchMock } = await openTraffic(LINUX, routing(), { "/api/routing/check": { errors: [], match: { ruleIndex: 0, gateway: "gw1", candidates: [] } } });
    act(() => domainSwitch(c)!.click());
    act(() => {
      const input = c.querySelector("#exit-test-domain") as HTMLInputElement;
      const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!;
      set.call(input, "www.a.com");
      input.dispatchEvent(new Event("input", { bubbles: true }));
    });
    await wait(400);
    expect(checks(fetchMock).at(-1)).toMatchObject({ domainRulesEnabled: false, domain: "www.a.com", rules: [{ pattern: "a\\.com", gateway: "gw1", group: "G" }] });
    expect(c.querySelector("#exit-test-result")!.textContent).toBe("rule #1 (group G) → frankfurt (domain rules are off — not applied)");
  });

  it("the test field: an off group is listed in the check body", async () => {
    const { c, fetchMock } = await openTraffic(LINUX, routing(), { "/api/routing/check": { errors: [], match: { ruleIndex: null, gateway: null, candidates: [] } } });
    act(() => groupSwitch(domainRow(c)).click());
    await wait(400);
    expect(checks(fetchMock).at(-1)!.groups).toEqual([{ name: "G", enabled: false }]);
  });

  it("DNS observation counts only the effectively applied SAVED rules", async () => {
    const dnsFrame = { rxBps: 0, txBps: 0, dns: { mode: "doh", port: 53, redirectInstalled: true, forwardedQueries: 3 } };
    const on = await openTraffic(LINUX);
    act(() => on.es.emit("stats", dnsFrame));
    expect(on.c.querySelector("#dns-obs-head")!.textContent).toMatch(/^observing/);
    act(() => domainSwitch(on.c)!.click()); // a DRAFT switch changes nothing until saved
    expect(on.c.querySelector("#dns-obs-head")!.textContent).toMatch(/^observing/);
    cleanup();
    vi.unstubAllGlobals();

    for (const rt of [routing({ domainRulesEnabled: false }), routing({}, { groups: [{ name: "G", gateway: "gw1", enabled: false }] })]) {
      const off = await openTraffic(LINUX, rt);
      act(() => off.es.emit("stats", dnsFrame));
      expect(off.c.querySelector("#dns-obs-head")!.textContent).toBe("not observing — no active rules (DoH resolver :53)");
      cleanup();
      vi.unstubAllGlobals();
    }
  });
});
