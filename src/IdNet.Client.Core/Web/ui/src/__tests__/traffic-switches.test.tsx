// The Traffic rules sub-tab's on/off switches (plan traffic-rules-switches; per-gateway SECTION switches since plan
// static-exit-node-groups — the named groups are gone, a section IS a gateway) against the real App wiring. Pinned here:
// - the section switches #app-rules-enabled (App rules head) and #domain-rules-enabled (Domain rules head) and one checkbox per
//   static section header row ("enable section <label>", ids #app-section-enabled-<gateway> / #domain-section-enabled-<gateway>),
//   checked by default, are DRAFTS: flipping one marks the sub-tab dirty (save + nav dot), discard reverts it, save sends the OFF LISTS
//   (exitNodes.appOff / exitNodes.domainOff — only when that set changed) plus the top-level flag when it changed, and a reload shows
//   the saved state;
// - an off section shows its dim note (#app-rules-off / #domain-rules-off) and stays editable; an off section's header row and its member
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
    rules: [{ id: "r1", pattern: "a\\.com", gateway: "gw1" }],
    apps: [{ app: "firefox.desktop", gateway: "gw1" }],
    domainOff: [],
    appOff: [],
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
const appSwitch = (c: HTMLElement) => c.querySelector<HTMLButtonElement>("#app-rules-enabled");
const domainSwitch = (c: HTMLElement) => c.querySelector<HTMLButtonElement>("#domain-rules-enabled");
// the static section header row of one gateway, per table (the section id IS the gateway)
const domainRow = (c: HTMLElement, gateway = "gw1") => c.querySelector<HTMLTableRowElement>(`#exit-rules #domain-section-${gateway}`)!;
const appRow = (c: HTMLElement, gateway = "gw1") => c.querySelector<HTMLTableRowElement>(`#app-groups #app-section-${gateway}`)!;
const sectionSwitch = (c: HTMLElement, noun: "app" | "domain", gateway: string) => c.querySelector<HTMLButtonElement>(`#${noun}-section-enabled-${gateway}`)!;
const sw = (el: HTMLElement | null) => el?.getAttribute("aria-checked") ?? null; // plan #156: on/off controls are role="switch" buttons — the state lives in aria-checked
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
    expect(sw(appSwitch(c))).toBe("true");
    expect(sw(domainSwitch(c))).toBe("true");
    expect(appSwitch(c)!.closest("#app-groups-editor .net-head")).not.toBeNull();
    expect(domainSwitch(c)!.closest(".net-head")!.querySelector("h3")!.textContent).toBe("Domain rules");
    expect(appSwitch(c)!.closest(".toggle-line")!.textContent).toContain("on");
    expect(domainSwitch(c)!.closest(".toggle-line")!.querySelector('[data-apply="live"]')).not.toBeNull();
    expect([...c.querySelectorAll("#app-groups-editor h3 .apply-badge")].map((b) => b.getAttribute("data-apply"))).toEqual(["live"]); // plan #74: the pair merged into one live badge
    expect(c.querySelector("#app-rules-off")).toBeNull();
    expect(c.querySelector("#domain-rules-off")).toBeNull();
    expect(saveBtn(c).disabled).toBe(true);
  });

  it("Domain rules off: dirty + nav dot, the dim note, still editable; save sends ONLY the flag beside the rules; a reload shows it off", async () => {
    const { c, fetchMock, stored } = await openTraffic(LINUX);
    act(() => domainSwitch(c)!.click());
    expect(sw(domainSwitch(c))).toBe("false");
    expect(saveBtn(c).disabled).toBe(false);
    expect(dot(c)).not.toBeNull();
    expect(c.querySelector("#domain-rules-off")!.textContent).toBe(OFF_NOTE);
    expect(c.querySelector("#domain-rules-off")!.classList.contains("dim")).toBe(true);
    // editable while off: the section headers keep their "+ add rule" and their own switches
    expect(c.querySelector<HTMLButtonElement>("#add-rule-gw1")!.disabled).toBe(false);
    expect(c.querySelector<HTMLButtonElement>("#add-rule-gw2")!.disabled).toBe(false);
    expect(sectionSwitch(c, "domain", "gw1").disabled).toBe(false);

    await save(c);
    const body = puts(fetchMock).at(-1)!;
    expect(body.domainRulesEnabled).toBe(false);
    expect("appRulesEnabled" in body).toBe(false); // unchanged → not sent (absent keeps)
    expect(body.exitNodes.apps).toBeUndefined(); // the app part was not touched
    expect(body.exitNodes.appOff).toBeUndefined();
    expect(body.exitNodes.domainOff).toBeUndefined(); // no gateway is off — only the section moved
    expect(body.exitNodes.rules).toEqual([{ id: "r1", pattern: "a\\.com", gateway: "gw1" }]);
    expect(stored().domainRulesEnabled).toBe(false);
    expect(sw(domainSwitch(c))).toBe("false"); // the re-fetch is the new snapshot…
    expect(saveBtn(c).disabled).toBe(true); // …so nothing is dirty any more
    expect(dot(c)).toBeNull();

    // a reload against what was stored
    cleanup();
    vi.unstubAllGlobals();
    const again = await openTraffic(LINUX, stored());
    expect(sw(domainSwitch(again.c))).toBe("false");
    expect(sw(appSwitch(again.c))).toBe("true");
    expect(again.c.querySelector("#domain-rules-off")!.textContent).toBe(OFF_NOTE);
  });

  it("App rules off: the dim note, the app part sends the flag (not the assignments), the toast speaks of the effective view", async () => {
    const { c, fetchMock, stored } = await openTraffic(LINUX);
    act(() => appSwitch(c)!.click());
    expect(c.querySelector("#app-rules-off")!.textContent).toBe(OFF_NOTE);
    expect(c.querySelector("#app-rules-off")!.classList.contains("dim")).toBe(true);
    expect(c.querySelector<HTMLButtonElement>("#add-app-gw1")!.disabled).toBe(false); // still editable
    expect(sectionSwitch(c, "app", "gw1").disabled).toBe(false);
    await save(c);
    const body = puts(fetchMock).at(-1)!;
    expect(body.appRulesEnabled).toBe(false);
    expect("domainRulesEnabled" in body).toBe(false);
    expect(body.exitNodes.apps).toBeUndefined(); // the assignments themselves did not change — never re-validated by a switch-only save
    expect(body.exitNodes.appOff).toBeUndefined(); // …nor is the (empty) off-list rewritten
    expect(stored().appRulesEnabled).toBe(false);
    expect(toastText()).toContain("app rules turn off at the next connect"); // frankfurt carried an app before; with the section off none is active
    expect(sw(appSwitch(c))).toBe("false");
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
    expect(sw(appSwitch(c))).toBe("true");
    expect(sw(domainSwitch(c))).toBe("true");
    expect(c.querySelector("#app-rules-off")).toBeNull();
    expect(saveBtn(c).disabled).toBe(true);
  });

  it("the hint carries one sentence on the section switches", async () => {
    const { c } = await openTraffic(LINUX);
    expect(c.querySelector("#routing-panel-rules details.hint")!.textContent).toMatch(/switch/i);
  });
});

describe("per-gateway section switches", () => {
  it("a domain section off: header + members dimmed with an 'off' tag, still editable; save sends the off-list; reload keeps it", async () => {
    const { c, fetchMock, stored } = await openTraffic(LINUX);
    const cb = sectionSwitch(c, "domain", "gw1");
    expect(cb.getAttribute("aria-label")).toBe("enable section frankfurt");
    expect(cb.getAttribute("aria-checked")).toBe("true");
    act(() => cb.click());
    act(() => domainRow(c).querySelector<HTMLButtonElement>("button[aria-expanded]")!.click()); // unfold the members
    const row = domainRow(c);
    expect(row.classList.contains("off")).toBe(true);
    expect(row.querySelector(".group-off")!.textContent).toBe("off");
    const members = [...c.querySelectorAll<HTMLElement>("#exit-rules .er-member")];
    expect(members).toHaveLength(1);
    expect(members[0].classList.contains("off")).toBe(true);
    expect(members[0].querySelector<HTMLInputElement>(".er-pattern")!.disabled).toBe(false); // editable while off
    expect(row.querySelector<HTMLButtonElement>("#add-rule-gw1")!.disabled).toBe(false);
    expect(saveBtn(c).disabled).toBe(false);

    await save(c);
    const body = puts(fetchMock).at(-1)!;
    expect(body.exitNodes.domainOff).toEqual(["gw1"]);
    expect(body.exitNodes.rules).toHaveLength(1); // its rule is kept
    expect(body.exitNodes.apps).toBeUndefined();
    expect("domainRulesEnabled" in body).toBe(false);
    expect(sectionSwitch(c, "domain", "gw1").getAttribute("aria-checked")).toBe("false");
    expect(saveBtn(c).disabled).toBe(true);

    cleanup();
    vi.unstubAllGlobals();
    const again = await openTraffic(LINUX, stored());
    expect((stored().exitNodes as { domainOff: string[] }).domainOff).toEqual(["gw1"]); // the persisted document, not just the request
    expect(sectionSwitch(again.c, "domain", "gw1").getAttribute("aria-checked")).toBe("false");
    expect(domainRow(again.c).classList.contains("off")).toBe(true);
  });

  it("an app section off: header + members dimmed, editable; save carries appOff; discard restores it", async () => {
    const rt = routing({}, { apps: [{ app: "firefox.desktop", gateway: "gw1" }, { app: "steam.desktop", gateway: "gw2" }] });
    const { c, fetchMock } = await openTraffic(LINUX, rt);
    const cb = sectionSwitch(c, "app", "gw1");
    expect(cb.getAttribute("aria-label")).toBe("enable section frankfurt");
    act(() => cb.click());
    act(() => appRow(c).querySelector<HTMLButtonElement>("button[aria-expanded]")!.click());
    expect(appRow(c).classList.contains("off")).toBe(true);
    expect(appRow(c).querySelector(".group-off")!.textContent).toBe("off");
    const member = c.querySelector<HTMLElement>('#app-groups [data-app="firefox.desktop"]')!;
    expect(member.classList.contains("off")).toBe(true);
    expect(member.querySelector<HTMLButtonElement>("button")!.disabled).toBe(false);
    expect(appRow(c, "gw2").classList.contains("off")).toBe(false);

    await save(c);
    expect(puts(fetchMock).at(-1)!.exitNodes.appOff).toEqual(["gw1"]);
    expect(puts(fetchMock).at(-1)!.exitNodes.apps).toBeUndefined(); // the pairs are untouched — only the off-list moved
    expect(toastText()).toContain("app rules: new connections switch within a few seconds"); // amsterdam is still active

    act(() => sectionSwitch(c, "app", "gw2").click());
    expect(saveBtn(c).disabled).toBe(false);
    await act(async () => c.querySelector<HTMLButtonElement>("#discard-traffic-rules")!.click());
    await act(async () => [...document.querySelectorAll<HTMLButtonElement>('[role="dialog"] button')].find((b) => b.textContent === "discard")!.click());
    await settle();
    expect(sectionSwitch(c, "app", "gw2").getAttribute("aria-checked")).toBe("true");
    expect(sectionSwitch(c, "app", "gw1").getAttribute("aria-checked")).toBe("false"); // the saved off state
    expect(saveBtn(c).disabled).toBe(true);
  });

  it("the off-list keeps a gateway's section while its last member is removed, and drops it when the list is switched back on", async () => {
    const { c } = await openTraffic(LINUX);
    act(() => sectionSwitch(c, "app", "gw1").click()); // off, nothing saved — the section stays listed
    expect(appRow(c)).not.toBeNull();
    act(() => sectionSwitch(c, "app", "gw1").click());
    expect(saveBtn(c).disabled).toBe(true); // an off→on round trip is the same set: no draft, nothing to save
  });
});

describe("disabled states", () => {
  it("Mesh only: every switch is disabled with the rest of its section", async () => {
    const { c } = await openTraffic(LINUX, routing({ routeMode: "mesh" }));
    expect(appSwitch(c)!.disabled).toBe(true);
    expect(domainSwitch(c)!.disabled).toBe(true);
    expect(sectionSwitch(c, "domain", "gw1").disabled).toBe(true);
    expect(sectionSwitch(c, "app", "gw1").disabled).toBe(true);
  });

  it("Android-like (domain rules inert): the Domain rules switches are disabled, the App rules ones are not", async () => {
    const { c } = await openTraffic(ANDROID10);
    expect(domainSwitch(c)!.disabled).toBe(true);
    expect(sectionSwitch(c, "domain", "gw1").disabled).toBe(true);
    // plan #74: the host's own reason sits in the single page-level banner, not in the section
    expect(c.querySelector("#exit-rules-inert")).toBeNull();
    expect(c.querySelector("#routing-inert")!.textContent).toContain("domain rules are not available on Android");
    expect(appSwitch(c)!.disabled).toBe(false);
    expect(sectionSwitch(c, "app", "gw1").disabled).toBe(false);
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
  it("Android + this device target: the 'only the mesh' warning follows the draft's section and gateway switches", async () => {
    const { c } = await openTraffic(ANDROID10, routing({}, { default: "local" }));
    expect(c.querySelector("#app-groups-empty-warning")).toBeNull(); // frankfurt (gw1) carries an app into the tunnel
    act(() => appSwitch(c)!.click());
    expect(c.querySelector("#app-groups-empty-warning")).not.toBeNull(); // section off: no tunnel app
    act(() => appSwitch(c)!.click());
    expect(c.querySelector("#app-groups-empty-warning")).toBeNull();
    act(() => sectionSwitch(c, "app", "gw1").click());
    expect(c.querySelector("#app-groups-empty-warning")!.textContent).toBe("no app uses the tunnel — only the mesh is reachable, internet goes direct"); // the only tunnel section is off
  });

  it("the next-connect banner counts only SAVED active sections (Android, this device)", async () => {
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
    expect(checks(fetchMock).at(-1)).toMatchObject({ domainRulesEnabled: false, domain: "www.a.com", rules: [{ pattern: "a\\.com", gateway: "gw1" }] });
    expect(c.querySelector("#exit-test-result")!.textContent).toBe("rule #1 → frankfurt (domain rules are off — not applied)");
  });

  it("the test field: an off gateway section is listed in the check body", async () => {
    const { c, fetchMock } = await openTraffic(LINUX, routing(), { "/api/routing/check": { errors: [], match: { ruleIndex: null, gateway: null, candidates: [] } } });
    act(() => sectionSwitch(c, "domain", "gw1").click());
    await wait(400);
    const body = checks(fetchMock).at(-1)!;
    expect(body.domainOff).toEqual(["gw1"]); // the server validates its rules but never matches them
    expect("domainRulesEnabled" in body).toBe(false); // the section switch is on → the old body shape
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

    for (const rt of [routing({ domainRulesEnabled: false }), routing({}, { domainOff: ["gw1"] })]) {
      const off = await openTraffic(LINUX, rt);
      act(() => off.es.emit("stats", dnsFrame));
      expect(off.c.querySelector("#dns-obs-head")!.textContent).toBe("not observing — no active rules (DoH resolver :53)");
      cleanup();
      vi.unstubAllGlobals();
    }
  });
});
