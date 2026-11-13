// Characterization tests for the store reducer — they pin CURRENT behavior so later refactors have a safety net.
import { beforeEach, describe, expect, it } from "vitest";
import { initStore, reducer, routingSubFromHash, type Store } from "../store";
import type { AppAssignment, ExitRule, PeerInfo, StateFrame } from "../types";
import { isAnyRoutingDraftDirty, isTrafficDirty, wireRules } from "../utils";

// uid defaults to one derived from the pattern + gateway, so expectations can name a row's uid without knowing the minted value
const rule = (pattern: string, gateway: string, id = "", uid = "u-" + pattern + "@" + gateway): ExitRule => ({ uid, id, pattern, gateway });
const asg = (app: string, gateway: string, uid = "a-" + app): AppAssignment => ({ uid, app, gateway });
const gws = (ids: string[]): StateFrame => ({ state: "idle", status: "idle", peers: [], gateways: ids.map((nodeId) => ({ nodeId })) });

function store(patch: Partial<Store> = {}): Store {
  return { ...initStore(), ...patch };
}

beforeEach(() => localStorage.clear()); // initStore reads the saved token

describe("auth / shell", () => {
  it("auth-ok opens the shell on the CURRENT page and resets liveness + gate error", () => {
    const s = reducer(store({ gateError: "boom", page: "diagnostics", connLive: "down" }), { type: "auth-ok" });
    expect(s).toMatchObject({ authed: true, gateError: "", page: "diagnostics", connLive: "init" }); // a re-entry after a 401 keeps the tab
  });

  it("logout forgets the token but keeps the gate error text", () => {
    const s = reducer(store({ token: "t", authed: true, gateError: "old", connLive: "live" }), { type: "logout" });
    expect(s).toMatchObject({ token: null, authed: false, connLive: "init", gateError: "old" });
  });

  it("gate returns to the gate with a message and keeps the token", () => {
    const s = reducer(store({ token: "t", authed: true }), { type: "gate", message: "token rejected" });
    expect(s).toMatchObject({ token: "t", authed: false, gateError: "token rejected" });
  });
});

describe("exit-rules editor (static sections, plan static-exit-node-groups)", () => {
  const base = () =>
    store({
      st: gws(["gwA", "gwB"]),
      exitRules: [rule("a1.com", "gwA", "1"), rule("b1.com", "gwB", "2")],
    });

  it("add-rule writes the row with the section gateway at the END of its block, trimmed, fresh uid", () => {
    const s = reducer(base(), { type: "add-rule", gateway: "gwB", pattern: "  n.example " });
    expect(s.exitRules.map((r) => r.pattern)).toEqual(["a1.com", "b1.com", "n.example"]); // end of gwB's block — table order stays == match priority
    const row = s.exitRules[2];
    expect(row).toMatchObject({ id: "", pattern: "n.example", gateway: "gwB" }); // no server id until save
    expect(row.uid).toBeTruthy();
    expect(base().exitRules.map((r) => r.pattern)).toEqual(["a1.com", "b1.com"]); // input untouched — a new array was dispatched
  });

  it("add-rule on an empty middle section lands before any LATER section's rows", () => {
    const base2 = () => store({ st: gws(["gwA", "gwB", "local"]), exitRules: [rule("z.com", "local", "9")] });
    const s = reducer(base2(), { type: "add-rule", gateway: "gwB", pattern: "n.example" });
    expect(s.exitRules.map((r) => r.pattern)).toEqual(["n.example", "z.com"]); // canonical layout kept without a re-sort
    expect(reducer(base2(), { type: "add-rule", gateway: "local", pattern: "l.example" }).exitRules.map((r) => r.pattern)).toEqual(["z.com", "l.example"]);
  });

  it("add-rule with an empty gateway is a no-op — rules never follow the target (that bucket is apps-only)", () => {
    const b = base();
    expect(reducer(b, { type: "add-rule", gateway: "  ", pattern: "x" })).toBe(b); // state reference unchanged — no listeners fire either
  });

  it("two add-rule rows mint distinct uids in one session", () => {
    const s1 = reducer(base(), { type: "add-rule", gateway: "gwA", pattern: "x.com" });
    const s2 = reducer(s1, { type: "add-rule", gateway: "gwA", pattern: "y.com" });
    expect(s2.exitRules[2].uid).not.toBe(s2.exitRules[3].uid);
  });

  it("update-exit-rule patches pattern by uid (unknown uid: same state)", () => {
    const b = base();
    const s = reducer(b, { type: "update-exit-rule", uid: "u-b1.com@gwB", patch: { pattern: "mail\\.example" } });
    expect(s.exitRules[1].pattern).toBe("mail\\.example");
    expect(reducer(b, { type: "update-exit-rule", uid: "nope", patch: { pattern: "x" } }).exitRules.map((r) => r.pattern)).toEqual(b.exitRules.map((r) => r.pattern));
  });

  it("delete-exit-rule removes exactly the addressed row", () => {
    const s = reducer(base(), { type: "delete-exit-rule", uid: "u-a1.com@gwA" });
    expect(s.exitRules.map((r) => r.uid)).toEqual(["u-b1.com@gwB"]);
  });

  it("add-rules (the capture add) inserts each row at the end of its named gateway's block", () => {
    const s = reducer(base(), {
      type: "add-rules",
      rules: [rule("x.example", "local", "", "n1"), rule("y.example", "gwA", "", "n2")],
    });
    expect(s.exitRules.map((r) => r.uid)).toEqual(["u-a1.com@gwA", "n2", "u-b1.com@gwB", "n1"]);
  });
});

describe("exit-rules reorder (section edges block the move)", () => {
  const base = () =>
    store({
      st: gws(["gwA", "gwB"]),
      exitRules: [rule("a1", "gwA", "1"), rule("a2", "gwA", "2"), rule("b1", "gwB", "3")],
    });

  it("move-exit-rule swaps rows inside one section", () => {
    const s = reducer(base(), { type: "move-exit-rule", uid: "u-a2@gwA", dir: -1 });
    expect(s.exitRules.map((r) => r.uid)).toEqual(["u-a2@gwA", "u-a1@gwA", "u-b1@gwB"]);
  });

  it("a move at a section edge is a no-op — a rule never hops into its neighbour's section", () => {
    expect(reducer(base(), { type: "move-exit-rule", uid: "u-a2@gwA", dir: 1 }).exitRules.map((r) => r.uid)).toEqual(["u-a1@gwA", "u-a2@gwA", "u-b1@gwB"]);
    expect(reducer(base(), { type: "move-exit-rule", uid: "u-b1@gwB", dir: -1 }).exitRules.map((r) => r.uid)).toEqual(["u-a1@gwA", "u-a2@gwA", "u-b1@gwB"]);
  });

  it("a move at the ends of the list is a no-op", () => {
    const b = base();
    expect(reducer(b, { type: "move-exit-rule", uid: "u-a1@gwA", dir: -1 })).toBe(b);
    expect(reducer(b, { type: "move-exit-rule", uid: "u-b1@gwB", dir: 1 })).toBe(b);
  });

  it("saving after a move writes the displayed order", () => {
    const s = reducer(base(), { type: "move-exit-rule", uid: "u-a2@gwA", dir: -1 });
    expect(wireRules(s.exitRules).map((r) => r.pattern)).toEqual(["a2", "a1", "b1"]);
  });
});

describe("app rules editor (flat assignments, plan static-exit-node-groups)", () => {
  const base = () =>
    store({
      st: gws(["gwA", "gwB"]),
      apps: [asg("firefox.desktop", "gwA", "u1"), asg("term", "local", "u2")],
    });

  it("add-app lands at the end of its section block; an empty id is a no-op", () => {
    const s = reducer(base(), { type: "add-app", gateway: "local", app: " vlc.desktop " });
    expect(s.apps.map((a) => [a.app, a.gateway])).toEqual([["firefox.desktop", "gwA"], ["term", "local"], ["vlc.desktop", "local"]]);
    const b = base();
    expect(reducer(b, { type: "add-app", gateway: "gwA", app: "   " })).toBe(b);
  });

  it("an app already assigned to ANY section never joins a second one", () => {
    const s = reducer(base(), { type: "add-app", gateway: "gwB", app: "firefox.desktop" });
    expect(s.apps.map((a) => a.uid)).toEqual(["u1", "u2"]); // reference-equal rows — state changed but the row set did not
    expect(s.apps).toHaveLength(2);
  });

  it("add-app on an empty middle section respects the canonical section order", () => {
    const s = reducer(store({ st: gws(["gwA", "gwB", "local"]), apps: [asg("term", "local", "u2")] }), { type: "add-app", gateway: "gwB", app: "mpv" });
    expect(s.apps.map((a) => a.gateway)).toEqual(["gwB", "local"]);
  });

  it("remove-app takes the (gateway, app) pair out; a wrong gateway or a missing app is a no-op", () => {
    const b = base();
    expect(reducer(b, { type: "remove-app", gateway: "gwA", app: "firefox.desktop" }).apps.map((a) => a.uid)).toEqual(["u2"]);
    expect(reducer(b, { type: "remove-app", gateway: "gwB", app: "firefox.desktop" })).toBe(b);
    expect(reducer(b, { type: "remove-app", gateway: "gwA", app: "nope" })).toBe(b);
  });
});

describe("routing-settings + discard (the working set and the snapshot)", () => {
  const settings = {
    localSubnets: [],
    advertisedSubnets: [],
    observeDns: false,
    dnsMode: "system",
    dnsProviders: ["cloudflare"],
    transport: "udp" as const,
    exitDefault: "gwA",
    exitRules: [rule("a", "gwA", "1", "r1")],
    apps: [asg("firefox", "gwA", "x1")],
    domainOff: ["gwB"],
    appOff: [""],
    appRulesEnabled: false,
    domainRulesEnabled: true,
  };

  it("plan system-dns #167: routing-settings maps systemDns as server truth; the default is not-detected, an absent key keeps the stored view", () => {
    expect(store().systemDns).toEqual([]); // fresh store: nothing detected yet
    const withKey = reducer(store(), { type: "routing-settings", settings: { ...settings, systemDns: [{ address: "192.168.1.1", source: "Wi-Fi" }] } });
    expect(withKey.systemDns).toEqual([{ address: "192.168.1.1", source: "Wi-Fi" }]);
    const without = reducer(withKey, { type: "routing-settings", settings });
    expect(without.systemDns).toEqual([{ address: "192.168.1.1", source: "Wi-Fi" }]); // hand-built snapshot without the key — the internetFilter's keep convention
  });

  it("routing-settings fills the working set AND the snapshot; discard restores everything with fresh uids", () => {
    const s = reducer(store(), { type: "routing-settings", settings });
    expect(s.exitSaved).toMatchObject({ rules: s.exitRules, apps: s.apps, domainOff: ["gwB"], appOff: [""], appRulesEnabled: false, domainRulesEnabled: true });
    expect(isTrafficDirty(s)).toBe(false);    const edited = reducer(s, { type: "add-rule", gateway: "gwA", pattern: "b.example" });
    expect(isTrafficDirty(edited)).toBe(true);
    const d = reducer(edited, { type: "discard-exit-edits" });
    expect(d.exitRules.map((r) => r.pattern)).toEqual(["a"]);
    expect(d.apps.map((a) => a.app)).toEqual(["firefox"]);
    expect(d.domainOff).toEqual(["gwB"]);
    expect(d.appOff).toEqual([""]);
    expect(d.appRulesEnabled).toBe(false); // plan traffic-rules-switches: the section switches go back too
    expect(d.exitRules[0].uid).not.toBe("r1"); // fresh uids — no row of the dropped working set keeps its DOM
    expect(isTrafficDirty(d)).toBe(false);
  });

  it("add-rules-saved re-keys the idless draft rows by pattern + gateway and moves the snapshot", () => {
    const s0 = reducer(store(), { type: "routing-settings", settings: { ...settings, exitRules: [rule("a", "gwA", "1", "r0")], apps: [], domainOff: [], appOff: [] } });
    const draft = reducer(s0, { type: "add-rule", gateway: "gwA", pattern: "b.example" });
    const savedRules = [rule("a", "gwA", "1", "srv1"), rule("b.example", "gwA", "7", "srv2")];
    const s = reducer(draft, {
      type: "add-rules-saved",
      exitSaved: { ...s0.exitSaved, rules: savedRules },
    });
    expect(s.exitRules.find((r) => r.pattern === "b.example")!.id).toBe("7"); // the id the server minted rides onto the draft row
    expect(isTrafficDirty(s)).toBe(false);
  });
});

describe("traffic rules switches (plan traffic-rules-switches + static-exit-node-groups)", () => {
  const fetched = () =>
    reducer(store(), {
      type: "routing-settings",
      settings: {
        localSubnets: [], advertisedSubnets: [], observeDns: false, dnsMode: "system", dnsProviders: ["cloudflare"], transport: "udp" as const,
        exitDefault: "", exitRules: [], apps: [], domainOff: [], appOff: [], appRulesEnabled: true, domainRulesEnabled: true,
      },
    });

  it("set-app-rules-enabled / set-domain-rules-enabled flip the draft only — dirty until discard restores the snapshot", () => {
    const s = reducer(reducer(fetched(), { type: "set-app-rules-enabled", on: false }), { type: "set-domain-rules-enabled", on: false });
    expect(s.appRulesEnabled).toBe(false);
    expect(s.domainRulesEnabled).toBe(false);
    expect(isTrafficDirty(s)).toBe(true);
    expect(isTrafficDirty(reducer(s, { type: "discard-exit-edits" }))).toBe(false);
  });

  it("set-domain-off / set-app-off add and remove gateway ids — the empty follow-target id is meaningful for apps", () => {
    let s = reducer(fetched(), { type: "set-domain-off", gateway: "gwA", on: false });
    expect(s.domainOff).toEqual(["gwA"]);
    s = reducer(s, { type: "set-domain-off", gateway: "gwA", on: true });
    expect(s.domainOff).toEqual([]);
    s = reducer(s, { type: "set-app-off", gateway: "", on: false });
    expect(s.appOff).toEqual([""]);
    s = reducer(s, { type: "set-app-off", gateway: "local", on: false });
    expect(s.appOff).toEqual(["", "local"]);
    s = reducer(s, { type: "set-app-off", gateway: "", on: true });
    expect(s.appOff).toEqual(["local"]);
  });

  it("a switch that does not change the lists is SILENT — the state reference is returned untouched", () => {
    const b = fetched();
    expect(reducer(b, { type: "set-domain-off", gateway: "gwA", on: true })).toBe(b); // already on
    const off = reducer(b, { type: "set-domain-off", gateway: "gwA", on: false });
    expect(reducer(off, { type: "set-domain-off", gateway: "gwA", on: false })).toBe(off); // already off
  });

  it("an off-listed gateway stays editable: its rules and apps are kept, the off-list only drives the view", () => {
    let s = reducer(fetched(), { type: "routing-settings", settings: { localSubnets: [], advertisedSubnets: [], observeDns: false, dnsMode: "system", dnsProviders: ["cloudflare"], transport: "udp" as const, exitDefault: "", exitRules: [rule("a", "gwA", "1", "r1")], apps: [asg("firefox", "gwA", "x1")], domainOff: ["gwA"], appOff: [], appRulesEnabled: true, domainRulesEnabled: true } });
    s = reducer(s, { type: "add-rule", gateway: "gwA", pattern: "b" });
    s = reducer(s, { type: "add-app", gateway: "gwA", app: "mpv" });
    expect(s.exitRules.map((r) => r.pattern)).toEqual(["a", "b"]); // the off section still takes edits
    expect(s.apps.map((a) => a.app)).toEqual(["firefox", "mpv"]);
    expect(s.domainOff).toEqual(["gwA"]); // and it stays off through them
  });
});

describe("page + sub-tab routing (plan traffic-rules-app-groups; plan #124 adds the Diagnostics sub-tab)", () => {
  it("the retired #/routing/apps lands on Traffic rules; a page switch keeps the picked sub", () => {
    expect(routingSubFromHash("#/routing/apps")).toBe("rules");
    expect(routingSubFromHash("#/routing/capture")).toBe("rules"); // plan #144: the retired Capture sub-tab falls back
    const s = reducer(store({ page: "connection", routingSub: "dns" }), { type: "page", page: "routing" });
    expect(s).toMatchObject({ page: "routing", routingSub: "dns" });
  });

  it("the page action carries diagSub; an omitted sub keeps the last pick — nav away and back reopens the same panel", () => {
    let s = reducer(store(), { type: "page", page: "diagnostics", diagSub: "logs" }); // hashchange passes the parsed sub explicitly…
    expect(s).toMatchObject({ page: "diagnostics", diagSub: "logs" });
    s = reducer(s, { type: "page", page: "connection" }); // …a nav click omits it…
    expect(s).toMatchObject({ page: "connection", diagSub: "logs" }); // …and the pick survives the detour…
    s = reducer(s, { type: "page", page: "diagnostics" });
    expect(s.diagSub).toBe("logs"); // …so returning lands back on Logs, not on the bare checks default
  });

  it("the hashchange echo of our own write stays silent — equal page + subs return the same state", () => {
    const s0 = store({ page: "diagnostics", diagSub: "stats" });
    expect(reducer(s0, { type: "page", page: "diagnostics", diagSub: "stats", routingSub: s0.routingSub })).toBe(s0); // no rewrite loop
    const s1 = store({ page: "routing", routingSub: "dns" });
    expect(reducer(s1, { type: "page", page: "routing", routingSub: "dns", diagSub: "checks" })).toBe(s1); // same rule for the routing sub
  });

  it("initStore seeds page + diagSub from the hash — sub forms and the retired bookmarks (plan #124)", () => {
    try {
      history.replaceState(null, "", "/#/diagnostics/stats");
      expect(initStore()).toMatchObject({ page: "diagnostics", diagSub: "stats" });
      history.replaceState(null, "", "/#/statistics"); // the retired tab lands on its panel…
      expect(initStore()).toMatchObject({ page: "diagnostics", diagSub: "stats" });
      history.replaceState(null, "", "/#/logs?q=err"); // …with the console's committed search (the "?…" tail stays in the hash)
      expect(initStore()).toMatchObject({ page: "diagnostics", diagSub: "logs" });
      history.replaceState(null, "", "/#/dns"); // plan #144: DNS is its own page now
      expect(initStore()).toMatchObject({ page: "dns", diagSub: "checks" });
    } finally {
      history.replaceState(null, "", "/"); // other cases in this file read the hash through initStore too
    }
  });
});

describe("stats frame", () => {
  const session = { uptimeSec: 1, rxBytes: 0, txBytes: 0, rxPackets: 0, txPackets: 0 };

  it("stores each frame whole — a carried ping passes through untouched, with or without a session", () => {
    const ping = { lastMs: 42, avgMs: 45, jitterMs: 3, atUtc: "2026-10-16T12:00:00Z" };
    const live = reducer(store(), { type: "stats", stats: { rxBps: 10, txBps: 20, session, ping } });
    expect(live.stats?.ping).toBe(ping); // the frame is stored as-is — the reducer never rebuilds it
    const idle = reducer(live, { type: "stats", stats: { rxBps: 0, txBps: 0, ping } }); // the session left…
    expect(idle.stats?.ping).toBe(ping); // …but the last ping still rides the idle frame; the badge hides via the selector
  });
});

// Plan android-notification-tap-shows-disconnected task 03: every producer of /api/state stamps a capture-time seq; the
// reducer drops an incoming state-frame whose seq is LOWER than the applied one, so a slow GET that snapshotted the Engine
// before a transition can no longer resolve after — and clobber — the fresher live SSE/bridge frame it raced with at page boot.
describe("state-frame staleness guard", () => {
  const frame = (state: StateFrame["state"], stateSeq?: number): StateFrame => ({ state, status: state, peers: [], ...(stateSeq === undefined ? {} : { stateSeq }) });

  it("a lower-seq frame never overwrites a higher one — returns the SAME store reference (no re-render either)", () => {
    const s1 = reducer(store(), { type: "state-frame", st: frame("connecting", 7) });
    expect(s1.st.state).toBe("connecting");
    const s2 = reducer(s1, { type: "state-frame", st: frame("connected", 9) }); // newer capture wins
    expect(s2.st).toMatchObject({ state: "connected", stateSeq: 9 });
    // the exact bug: the bridge pushed connected (:09.200), then the pre-transition GET resolved (:09.189 snapshot)
    expect(reducer(s2, { type: "state-frame", st: frame("connecting", 8) })).toBe(s2);
  });

  it("the first stamped frame is always accepted — the initial store carries no seq", () => {
    expect(reducer(store(), { type: "state-frame", st: frame("connected", 3) }).st.state).toBe("connected"); // no applied seq → accepted
  });

  it("equal seq is last-write-wins", () => {
    const s1 = reducer(store(), { type: "state-frame", st: frame("connecting", 6) });
    expect(reducer(s1, { type: "state-frame", st: frame("connected", 6) }).st.state).toBe("connected"); // same capture — not stale
  });

  it("the peers merge preserves stateSeq so the guard stays armed across presence pushes", () => {
    const peer: PeerInfo = { nodeId: "aa".repeat(16), name: "box", overlayIp: "100.64.0.2", online: true };
    const s1 = reducer(store(), { type: "state-frame", st: frame("connected", 12) });
    const merged = reducer(s1, { type: "peers", peers: [peer] });
    expect(merged.st.stateSeq).toBe(12); // the merge spreads st — the stamp survives
    expect(reducer(merged, { type: "state-frame", st: frame("connecting", 11) })).toBe(merged);
  });

  it("a dropped stale frame cannot spend the reconnect banner either (guard runs before the connected transition)", () => {
    const base = store({ st: frame("connected", 4), pendingReconnect: ["dns"] });
    const s = reducer(base, { type: "state-frame", st: frame("connecting", 3) });
    expect(s).toBe(base); // whole action is a no-op — banner reasons untouched
  });
});

describe("captured-domain selection", () => {
  it("capture-toggle checks and unchecks a family key", () => {
    const on = reducer(store(), { type: "capture-toggle", familyKey: "example.com", on: true });
    expect(on.captureGroupSelected).toEqual({ "example.com": true });
    expect(on.captureSelected).toEqual({});
    const off = reducer(on, { type: "capture-toggle", familyKey: "example.com", on: false });
    expect(off.captureGroupSelected).toEqual({});
  });

  it("capture-toggle checks and unchecks a member domain", () => {
    const on = reducer(store(), { type: "capture-toggle", domain: "a.example.com", on: true });
    expect(on.captureSelected).toEqual({ "a.example.com": true });
    expect(on.captureGroupSelected).toEqual({});
    const off = reducer(on, { type: "capture-toggle", domain: "a.example.com", on: false });
    expect(off.captureSelected).toEqual({});
  });

  it("capture-toggle with neither domain nor family key changes nothing", () => {
    const base = store({ captureSelected: { "x.com": true } });
    expect(reducer(base, { type: "capture-toggle", on: true }).captureSelected).toEqual({ "x.com": true });
  });

  it("capture-set-families sets or clears the given keys only", () => {
    const base = store({ captureGroupSelected: { "keep.com": true } });
    const on = reducer(base, { type: "capture-set-families", keys: ["a.com", "b.com"], on: true });
    expect(on.captureGroupSelected).toEqual({ "keep.com": true, "a.com": true, "b.com": true });
    const off = reducer(on, { type: "capture-set-families", keys: ["a.com"], on: false });
    expect(off.captureGroupSelected).toEqual({ "keep.com": true, "b.com": true });
  });

  it("capture-uncheck removes the given members and families", () => {
    const base = store({
      captureSelected: { "a.x.com": true, "b.x.com": true },
      captureGroupSelected: { "x.com": true, "y.com": true },
    });
    const s = reducer(base, { type: "capture-uncheck", domains: ["a.x.com"], familyKeys: ["y.com"] });
    expect(s.captureSelected).toEqual({ "b.x.com": true });
    expect(s.captureGroupSelected).toEqual({ "x.com": true });
  });

  it("capture-clear empties the registry and both selections", () => {
    const base = store({
      capturedDomains: [{ domain: "a.x.com", count: 1, firstSeenUtc: "", lastSeenUtc: "", suggestedPattern: "a.x.com", domainGroup: "x.com", groupSuggestedPattern: "x.com" }],
      captureSelected: { "a.x.com": true },
      captureGroupSelected: { "x.com": true },
    });
    const s = reducer(base, { type: "capture-clear" });
    expect(s).toMatchObject({ capturedDomains: [], captureSelected: {}, captureGroupSelected: {} });
  });
});

describe("update-changed (plan update-push-on-publish)", () => {
  it("bumps the monotonic updateRev counter — UpdatesCard refetches /api/update on it", () => {
    const base = store({ updateRev: 7 });
    expect(reducer(base, { type: "update-changed" }).updateRev).toBe(8); // an SSE "update" frame → the card's fetch effect re-runs…
    expect(reducer(reducer(base, { type: "update-changed" }), { type: "update-changed" }).updateRev).toBe(9); // …every frame counts (routingRev precedent)
  });

  it("starts at zero and touches nothing else", () => {
    const s = reducer(store(), { type: "update-changed" });
    expect(s.updateRev).toBe(1);
    expect({ ...s, updateRev: 0 }).toEqual({ ...store(), updateRev: 0 }); // the bump is the ONLY field that moves — no unrelated slice resets
  });
});

describe("draft-dirty registry (plan #74 — the honest unsaved guard)", () => {
  it("flags one card's draft without touching the others; clearing it is per key", () => {
    const on = reducer(store(), { type: "draft-dirty", key: "localSubnets", dirty: true });
    expect(on.draftDirty).toEqual({ localSubnets: true, advertisedLans: false, dns: false });
    const dns = reducer(on, { type: "draft-dirty", key: "dns", dirty: true });
    expect(dns.draftDirty).toEqual({ localSubnets: true, advertisedLans: false, dns: true }); // the keys are independent — each card owns one
    expect(reducer(dns, { type: "draft-dirty", key: "localSubnets", dirty: false }).draftDirty).toEqual({ localSubnets: false, advertisedLans: false, dns: true });
  });

  it("the identical answer is silent — the reducer returns the SAME state, no listeners wake on every keystroke", () => {
    const base = store();
    expect(reducer(base, { type: "draft-dirty", key: "dns", dirty: false })).toBe(base);
    const on = reducer(base, { type: "draft-dirty", key: "dns", dirty: true });
    expect(reducer(on, { type: "draft-dirty", key: "dns", dirty: true })).toBe(on);
  });

  it("isAnyRoutingDraftDirty = traffic rules OR any card draft — each source flips it alone, all clean clears it", () => {
    expect(isAnyRoutingDraftDirty(store())).toBe(false);
    const dirtyTraffic = store({ exitRules: [rule("a.com", "gw1")] }); // no snapshot → differs from the empty saved one
    expect(isTrafficDirty(dirtyTraffic)).toBe(true);
    expect(isAnyRoutingDraftDirty(dirtyTraffic)).toBe(true);
    for (const key of ["localSubnets", "advertisedLans", "dns"] as const) {
      expect(isAnyRoutingDraftDirty(reducer(store(), { type: "draft-dirty", key, dirty: true }))).toBe(true); // traffic rules clean, only this card's draft dirty
      expect(isTrafficDirty(reducer(store(), { type: "draft-dirty", key, dirty: true }))).toBe(false); // …and the traffic predicate alone stays blind to it
    }
    expect(isAnyRoutingDraftDirty(reducer(store({ exitRules: [rule("a.com", "gw1")] }), { type: "draft-dirty", key: "dns", dirty: true }))).toBe(true);
  });
});
