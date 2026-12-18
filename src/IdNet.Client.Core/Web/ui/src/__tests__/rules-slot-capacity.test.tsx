// spec #370 — the slot ceiling's two moments, pinned at the panel: the draft-time ADVISORY BAND (capacityVerdict over
// the draft against the host's appExitNodeSlots — shows when the draft crosses the ceiling, never gates Save, absent
// on hosts without the mechanism, present in text mode too) and the RUNTIME overflow (the state frame's
// appSlotOverflow — the kernel-worded banner + a marker on exactly the app rows that name a slotless node).
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { RULES_MODE_KEY } from "../pages/routing/TrafficRulesPanel";
import { persistRoutingPuts, renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
  localStorage.clear();
});

const PLATFORM = { name: "Linux", apps: true, localExit: true, appExitNodes: true, appExitNodeSlots: 15 };
const GATEWAYS = [
  { nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" },
  { nodeId: "gw2", name: "amsterdam", overlayIp: "10.0.0.12" },
];
const frame = (extra: Record<string, unknown> = {}) => ({
  state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: PLATFORM, gateways: GATEWAYS, activeGateway: "gw1", ...extra,
});

// n enabled app→gateway rows, one per distinct node id — the draft the band counts (the law's own shape). The ids are
// all-hex like real mesh node ids, so the text-mode round trip resolves them too (the grammar takes names or hex).
const appRows = (n: number) =>
  Array.from({ length: n }, (_, i) => ({ id: "s" + (i + 1), kind: "app", match: `org.example.app${String(i + 1).padStart(2, "0")}`, action: "gateway", nodeId: (i + 1).toString(16).padStart(4, "0"), enabled: true }));

async function openTable(routingDoc: Record<string, unknown>, stateExtra: Record<string, unknown> = {}, opts: { mode?: string } = {}) {
  const fetchMock = stubServer({ "/api/state": frame(stateExtra), "/api/routing": routingDoc });
  persistRoutingPuts(fetchMock, routingDoc);
  if (opts.mode) localStorage.setItem(RULES_MODE_KEY, opts.mode); // the persisted pick — read at the panel's mount (after stubServer's clear)
  history.replaceState(null, "", "/#/routing");
  const { view, es } = await renderAuthed();
  await settle();
  return { c: view.container, es, fetchMock };
}

const rows = (c: HTMLElement) => [...c.querySelectorAll("#routing-table [id^='rule-row-']")];
const band = (c: HTMLElement) => c.querySelector("#rules-capacity");
const banner = (c: HTMLElement) => c.querySelector("#rules-slot-overflow");
const putBodies = (fm: ReturnType<typeof stubServer>) => fm.mock.calls.filter(([p, init]) => p === "/api/routing" && init?.method === "PUT").map(([, init]) => JSON.parse(String(init!.body)));

describe("the draft-time advisory band (spec #370)", () => {
  it("16 distinct app→gateway nodes on a 15-slot host: the band names the count and the ceiling — and Save stays enabled", async () => {
    const { c, fetchMock } = await openTable({ rules: appRows(16) });
    expect(band(c)!.textContent).toBe("16 exit nodes — this host gives 15 of them their own port slot; the rest follow the domain rules and the Connection target");
    // the band warns, it never gates (AC6): dirty the draft and the save goes through with the whole 16-node table
    fireEvent.change(rows(c)[0]!.querySelector(".rr-match")!, { target: { value: "org.example.appX" } });
    await settle();
    const save = c.querySelector("#save-traffic-rules") as HTMLButtonElement;
    expect(save.disabled).toBe(false);
    act(() => save.click());
    await settle();
    const puts = putBodies(fetchMock);
    expect(puts).toHaveLength(1);
    expect(puts[0]!.rules).toHaveLength(16);
  });

  it("15 distinct nodes stay within the ceiling — no band", async () => {
    const { c } = await openTable({ rules: appRows(15) });
    expect(band(c)).toBeNull();
  });

  it("a host without the slot mechanism (appExitNodeSlots null/absent) never shows the band, however big the draft", async () => {
    // AC5: Android/Windows/macOS and cgroup v1 answer null — the band stays away regardless of the draft
    const { c } = await openTable({ rules: appRows(20) }, { platform: { name: "Android", apps: true, appExitNodes: true } });
    expect(band(c)).toBeNull();
  });

  it("the band shows in text mode too — panel-level, both modes", async () => {
    const { c } = await openTable({ rules: appRows(16) }, {}, { mode: "text" });
    expect(c.querySelector("#rules-text")).not.toBeNull(); // text mode actually rendered
    expect(band(c)!.textContent).toContain("16 exit nodes — this host gives 15 of them their own port slot");
  });
});

describe("the runtime overflow banner + row markers (spec #370)", () => {
  const OVERFLOW_ROWS = [
    { id: "a1", kind: "app", match: "org.example.app01", action: "gateway", nodeId: "gw1", enabled: true },
    { id: "a2", kind: "app", match: "org.example.app02", action: "gateway", nodeId: "gw3", enabled: true },
    { id: "a3", kind: "app", match: "org.example.app03", action: "gateway", nodeId: "gw4", enabled: true },
    { id: "d1", kind: "domain", match: "a\\.com", action: "gateway", nodeId: "gw3", enabled: true }, // a DOMAIN row naming a slotless node — no marker (only app rows lose slots)
  ];

  it("the banner equals the kernel's own warning, and the marker rides exactly the app rows that name a slotless node", async () => {
    const { c } = await openTable({ rules: OVERFLOW_ROWS }, { appSlotOverflow: ["gw3", "gw4"] });
    expect(banner(c)!.textContent).toBe("app groups use more than 15 exit nodes (routing.json edited by hand?) — gw3, gw4 get no port slot this session: their apps follow the domain rules and the Connection page target");
    const marked = rows(c).filter((r) => r.querySelector(".rr-slotless"));
    expect(marked.map((r) => (r.querySelector(".rr-match") as HTMLInputElement).value)).toEqual(["org.example.app02", "org.example.app03"]);
    // the marker carries the banner's own explanation
    expect(marked[0]!.querySelector(".rr-slotless")!.getAttribute("title")).toBe("no port slot this session — their apps follow the domain rules and the Connection page target");
  });

  it("an empty appSlotOverflow shows no banner — the connected, within-ceiling posture", async () => {
    const { c } = await openTable({ rules: OVERFLOW_ROWS }, { appSlotOverflow: [] });
    expect(banner(c)).toBeNull();
  });

  it("an absent appSlotOverflow (the field never landed) shows no banner", async () => {
    const { c } = await openTable({ rules: OVERFLOW_ROWS });
    expect(banner(c)).toBeNull();
  });

  it("the banner lands when a LIVE frame carries the slotless nodes — the runtime moment, no reload", async () => {
    const { c, es } = await openTable({ rules: appRows(3) });
    expect(banner(c)).toBeNull();
    act(() => es.emit("state", frame({ appSlotOverflow: ["0002", "0003"] })));
    await settle();
    expect(banner(c)!.textContent).toContain("0002, 0003 get no port slot this session");
    const marked = rows(c).filter((r) => r.querySelector(".rr-slotless"));
    expect(marked).toHaveLength(2);
  });
});
