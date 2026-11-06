// Characterization tests for the store reducer — they pin CURRENT behavior so later refactors have a safety net.
import { beforeEach, describe, expect, it } from "vitest";
import { initStore, reducer, routingSubFromHash, type Store } from "../store";
import type { AppGroupDraft, ExitGroup, ExitRule, PeerInfo, StateFrame } from "../types";
import { canonicalizeExitRules, isAnyRoutingDraftDirty, isAppGroupsDirty, isTrafficDirty, wireExitNodes } from "../utils";

// uid defaults to one derived from the pattern, so expectations can name a row's uid without knowing the minted value
const rule = (pattern: string, gateway: string, group: string | null = null, id = "", uid = "u-" + pattern): ExitRule => ({ uid, id, pattern, gateway, group });
const grp = (uid: string, name: string, gateway: string): ExitGroup => ({ uid, name, gateway });
const ag = (uid: string, name: string, gateway: string, apps: string[] = []): AppGroupDraft => ({ uid, name, gateway, apps });

function store(patch: Partial<Store> = {}): Store {
  return { ...initStore(), ...patch };
}

beforeEach(() => localStorage.clear()); // initStore reads the saved token

describe("auth / shell", () => {
  it("auth-ok opens the shell on the CURRENT page and resets liveness + gate error", () => {
    const s = reducer(store({ gateError: "boom", page: "logs", connLive: "down" }), { type: "auth-ok" });
    expect(s).toMatchObject({ authed: true, gateError: "", page: "logs", connLive: "init" }); // a re-entry after a 401 keeps the tab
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

describe("exit-rules editor", () => {
  it("add-rule-in-group appends into the target block with inherited gateway and a fresh uid", () => {
    const base = store({
      exitGroups: [grp("g1", "A", "gwA"), grp("g2", "B", "gwB")],
      exitRules: [rule("a1.com", "", "A"), rule("b1.com", "", "B")],
    });
    const s = reducer(base, { type: "add-rule-in-group", groupUid: "g2", pattern: "  n.example " });
    expect(s.exitRules.map((r) => r.pattern)).toEqual(["a1.com", "b1.com", "n.example"]); // end of B's block — table order stays == match priority
    const row = s.exitRules[2];
    expect(row).toMatchObject({ id: "", pattern: "n.example", gateway: "gwB", group: "B" }); // inherits the group's pick; no server id until save
    expect(row.uid).toBeTruthy();
    expect(base.exitRules.map((r) => r.pattern)).toEqual(["a1.com", "b1.com"]); // input untouched — a new array was dispatched
  });

  it("add-rule-in-group into an empty group lands before later groups", () => {
    const base = store({
      exitGroups: [grp("g1", "A", "gwA"), grp("g2", "B", "gwB")],
      exitRules: [rule("b1.com", "", "B")], // A has no members yet — its block is empty before B's
    });
    const s = reducer(base, { type: "add-rule-in-group", groupUid: "g1", pattern: "n.example" });
    expect(s.exitRules.map((r) => r.pattern)).toEqual(["n.example", "b1.com"]); // appendRulesToGroups keeps the canonical layout without a re-sort
  });

  it("add-rule-in-group for an unknown group uid is a no-op — every rule belongs to a group", () => {
    const base = store({ exitGroups: [grp("g1", "A", "gwA")], exitRules: [rule("a1.com", "", "A")] });
    expect(reducer(base, { type: "add-rule-in-group", groupUid: "nope", pattern: "x.example" })).toBe(base); // state reference unchanged — no listeners fire either
  });

  it("two add-rule-in-group rows mint distinct uids in one session", () => {
    const base = store({ exitGroups: [grp("g1", "A", "gwA")] });
    const s = reducer(reducer(base, { type: "add-rule-in-group", groupUid: "g1", pattern: "a.example" }), { type: "add-rule-in-group", groupUid: "g1", pattern: "b.example" });
    expect(s.exitRules.map((r) => r.pattern)).toEqual(["a.example", "b.example"]); // contiguous inside A's block
    expect(s.exitRules[0].uid).not.toBe(s.exitRules[1].uid);
  });

  it("update-exit-rule patches only the addressed row", () => {
    const base = store({ exitRules: [rule("a.com", "gw1"), rule("b.com", "gw2")] });
    const s = reducer(base, { type: "update-exit-rule", uid: "u-b.com", patch: { pattern: "c.com" } });
    expect(s.exitRules).toEqual([rule("a.com", "gw1"), rule("c.com", "gw2", null, "", "u-b.com")]);
    expect(base.exitRules[1].pattern).toBe("b.com"); // input untouched
  });

  it("delete-exit-rule removes the addressed row", () => {
    const base = store({ exitRules: [rule("a.com", "gw1"), rule("b.com", "gw2"), rule("c.com", "gw3")] });
    expect(reducer(base, { type: "delete-exit-rule", uid: "u-b.com" }).exitRules.map((r) => r.pattern)).toEqual(["a.com", "c.com"]);
  });

  it("deleting a middle row leaves the other rows' uids and values intact", () => {
    const base = store({
      exitRules: [rule("a.com", "gw1", null, "id-a", "ua"), rule("b.com", "gw2", null, "", "ub"), rule("c.com", "gw3", null, "id-c", "uc")],
    });
    const s = reducer(base, { type: "delete-exit-rule", uid: "ub" });
    expect(s.exitRules).toEqual([rule("a.com", "gw1", null, "id-a", "ua"), rule("c.com", "gw3", null, "id-c", "uc")]);
    // the survivors still answer to their own uid: an edit after the delete lands on the row it was meant for
    const edited = reducer(s, { type: "update-exit-rule", uid: "uc", patch: { pattern: "c2.com" } });
    expect(edited.exitRules.map((r) => r.pattern)).toEqual(["a.com", "c2.com"]);
  });

  it("add-group appends an empty group", () => {
    const s = reducer(store({ exitGroups: [grp("g1", "A", "gw1")] }), { type: "add-group", uid: "g2", name: "B", gateway: "gw2" });
    expect(s.exitGroups).toEqual([grp("g1", "A", "gw1"), grp("g2", "B", "gw2")]);
    expect(s.exitRules).toEqual([]);
  });

  it("rename-group renames and carries members along, matched case-insensitively", () => {
    const base = store({
      exitGroups: [grp("g1", "Video", "gw1"), grp("g2", "Other", "gw2")],
      exitRules: [rule("a.com", "gw1", "video"), rule("b.com", "gw1", "VIDEO"), rule("c.com", "gw2", "Other"), rule("d.com", "gw3")],
    });
    const s = reducer(base, { type: "rename-group", uid: "g1", to: "Streams" });
    expect(s.exitGroups.map((g) => g.name)).toEqual(["Streams", "Other"]);
    expect(s.exitRules.map((r) => r.group)).toEqual(["Streams", "Streams", "Other", null]);
  });

  it("rename-group of an unknown uid is a no-op", () => {
    const base = store({ exitGroups: [grp("g1", "A", "gw1")] });
    expect(reducer(base, { type: "rename-group", uid: "nope", to: "B" })).toBe(base);
  });

  it("set-group-gateway changes only that group's gateway", () => {
    const base = store({ exitGroups: [grp("g1", "A", "gw1"), grp("g2", "B", "gw2")] });
    const s = reducer(base, { type: "set-group-gateway", uid: "g2", gateway: "gw9" });
    expect(s.exitGroups).toEqual([grp("g1", "A", "gw1"), grp("g2", "B", "gw9")]);
  });

  it("delete-group removes the group AND all of its member rows — nothing is demoted (matched case-insensitively)", () => {
    const base = store({
      exitGroups: [grp("g1", "A", "gwA"), grp("g2", "B", "gwB")],
      exitRules: [rule("a1.com", "", "A"), rule("a2.com", "", "a"), rule("b1.com", "", "B"), rule("b2.com", "", "B")], // a2 refs the group lowercase — still its member
    });
    const s = reducer(base, { type: "delete-group", uid: "g1" });
    expect(s.exitGroups).toEqual([grp("g2", "B", "gwB")]);
    // B's block stays put — only the deleted group's members are gone; rule() derives the
    // uid from the pattern, so toEqual also proves every survivor kept its row identity (no re-canonicalization rebuild)
    expect(s.exitRules).toEqual([rule("b1.com", "", "B"), rule("b2.com", "", "B")]);
  });

  it("delete-group of an unknown uid is a no-op", () => {
    const base = store({ exitGroups: [grp("g1", "A", "gw1")] });
    expect(reducer(base, { type: "delete-group", uid: "nope" })).toBe(base);
  });

  it("add-rules inserts each rule at the end of its group's block", () => {
    const base = store({
      exitGroups: [grp("g1", "A", "gwA"), grp("g2", "B", "gwB")],
      exitRules: [rule("a1.com", "gwA", "A"), rule("b1.com", "gwB", "B")],
    });
    const s = reducer(base, { type: "add-rules", rules: [rule("a2.com", "gwA", "a"), rule("u2.com", "gwU")] }); // u2 names no group — not added
    expect(s.exitRules.map((r) => r.pattern)).toEqual(["a1.com", "a2.com", "b1.com"]);
  });
});

describe("exit-rules reorder", () => {
  const groups = [grp("g1", "A", "gwA"), grp("g2", "B", "gwB")];
  const rules = [rule("a1", "", "A"), rule("a2", "", "A"), rule("b1", "", "B"), rule("b2", "", "B")];
  const base = () => store({ exitGroups: groups, exitRules: rules, exitSaved: { groups, rules, appGroups: [] } });
  const order = (s: Store) => s.exitRules.map((r) => r.pattern);

  it("move-exit-rule swaps with its neighbour inside a group block", () => {
    const s = reducer(base(), { type: "move-exit-rule", uid: "u-a2", dir: -1 });
    expect(order(s)).toEqual(["a2", "a1", "b1", "b2"]);
    expect(s.exitRules[0]).toBe(rules[1]); // rows move, they are not rebuilt — uid and every field travel along
    expect(isTrafficDirty(s)).toBe(true); // a move is an unsaved edit
  });

  it("move-exit-rule swaps inside the last block", () => {
    expect(order(reducer(base(), { type: "move-exit-rule", uid: "u-b1", dir: 1 }))).toEqual(["a1", "a2", "b2", "b1"]);
  });

  it("move-exit-rule is a no-op at a block edge and at the ends of the list", () => {
    const b = base();
    expect(reducer(b, { type: "move-exit-rule", uid: "u-a2", dir: 1 })).toBe(b); // last of A — B's block is not its neighbour
    expect(reducer(b, { type: "move-exit-rule", uid: "u-b1", dir: -1 })).toBe(b); // first of B
    expect(reducer(b, { type: "move-exit-rule", uid: "u-a1", dir: -1 })).toBe(b); // the very top
    expect(reducer(b, { type: "move-exit-rule", uid: "u-b2", dir: 1 })).toBe(b); // the very bottom
    expect(reducer(b, { type: "move-exit-rule", uid: "nope", dir: 1 })).toBe(b);
  });

  it("move-group moves the whole member block and keeps the layout canonical", () => {
    const s = reducer(base(), { type: "move-group", uid: "g2", dir: -1 });
    expect(s.exitGroups.map((g) => g.name)).toEqual(["B", "A"]);
    expect(s.exitGroups.map((g) => g.uid)).toEqual(["g2", "g1"]);
    expect(order(s)).toEqual(["b1", "b2", "a1", "a2"]); // members contiguous after their header
    expect(canonicalizeExitRules(s.exitRules, s.exitGroups).rules.map((r) => r.pattern)).toEqual(order(s)); // already canonical
    expect(s.exitRules.map((r) => r.uid)).toEqual(["u-b1", "u-b2", "u-a1", "u-a2"]);
    expect(isTrafficDirty(s)).toBe(true);
    // …and back again restores the saved order (not dirty)
    expect(isTrafficDirty(reducer(s, { type: "move-group", uid: "g2", dir: 1 }))).toBe(false);
  });

  it("move-group is a no-op at the edges", () => {
    const b = base();
    expect(reducer(b, { type: "move-group", uid: "g1", dir: -1 })).toBe(b);
    expect(reducer(b, { type: "move-group", uid: "g2", dir: 1 })).toBe(b);
    expect(reducer(b, { type: "move-group", uid: "nope", dir: 1 })).toBe(b);
  });

  it("saving after moves sends the rules in displayed order", () => {
    let s = reducer(base(), { type: "move-group", uid: "g2", dir: -1 });
    s = reducer(s, { type: "move-exit-rule", uid: "u-a2", dir: -1 });
    s = reducer(s, { type: "move-exit-rule", uid: "u-b2", dir: -1 });
    // the save PUT body is built by wireExitNodes over the store order — the same order the table renders top to bottom
    const wire = wireExitNodes(s.exitRules, s.exitGroups);
    expect(wire.groups).toEqual([{ name: "B", gateway: "gwB" }, { name: "A", gateway: "gwA" }]);
    expect(wire.rules.map((r) => [r.pattern, r.gateway, r.group])).toEqual([
      ["b2", "gwB", "B"],
      ["b1", "gwB", "B"],
      ["a2", "gwA", "A"],
      ["a1", "gwA", "A"],
    ]);
  });
});

// plan traffic-rules-app-groups: the app part of the Traffic rules working set — drafts until the one Save, one membership per app
describe("app groups editor", () => {
  const saved = [ag("a1", "Browsers", "gw1", ["firefox.desktop", "chromium.desktop"]), ag("a2", "Local", "local", ["steam.desktop"])];
  const base = () => store({ appGroups: saved, exitSaved: { groups: [], rules: [], appGroups: saved } });

  it("add-app-group appends an EMPTY group with the given gateway — a draft, the snapshot untouched", () => {
    const s = reducer(base(), { type: "add-app-group", uid: "a3", name: "Work", gateway: "" });
    expect(s.appGroups).toEqual([...saved, ag("a3", "Work", "")]);
    expect(s.exitSaved.appGroups).toBe(saved);
    expect(isTrafficDirty(s)).toBe(true);
    expect(isAppGroupsDirty(s)).toBe(true);
  });

  it("rename-app-group and set-app-group-gateway touch only the addressed group; an unknown uid is a no-op", () => {
    const b = base();
    const renamed = reducer(b, { type: "rename-app-group", uid: "a1", to: "Web" });
    expect(renamed.appGroups.map((g) => g.name)).toEqual(["Web", "Local"]);
    expect(renamed.appGroups[1]).toBe(saved[1]); // the other group keeps its identity
    const regw = reducer(b, { type: "set-app-group-gateway", uid: "a2", gateway: "gw2" });
    expect(regw.appGroups.map((g) => g.gateway)).toEqual(["gw1", "gw2"]);
    expect(reducer(b, { type: "rename-app-group", uid: "nope", to: "X" })).toBe(b);
    expect(reducer(b, { type: "set-app-group-gateway", uid: "nope", gateway: "gw9" })).toBe(b);
  });

  it("delete-app-group removes the group AND its apps (they are in no group any more); unknown uid is a no-op", () => {
    const b = base();
    const s = reducer(b, { type: "delete-app-group", uid: "a1" });
    expect(s.appGroups).toEqual([saved[1]]);
    expect(s.appGroups.flatMap((g) => g.apps)).toEqual(["steam.desktop"]);
    expect(reducer(b, { type: "delete-app-group", uid: "nope" })).toBe(b);
  });

  it("add-app puts an app into the addressed group — never a second membership, never into a missing group", () => {
    const b = base();
    const s = reducer(b, { type: "add-app", groupUid: "a2", app: " vlc.desktop " });
    expect(s.appGroups[1].apps).toEqual(["steam.desktop", "vlc.desktop"]); // trimmed, appended
    expect(s.appGroups[0]).toBe(saved[0]);
    expect(reducer(b, { type: "add-app", groupUid: "a2", app: "firefox.desktop" })).toBe(b); // already in Browsers — one group per app
    expect(reducer(b, { type: "add-app", groupUid: "a1", app: "firefox.desktop" })).toBe(b); // …or twice in the same one
    expect(reducer(b, { type: "add-app", groupUid: "nope", app: "vlc.desktop" })).toBe(b);
    expect(reducer(b, { type: "add-app", groupUid: "a1", app: "  " })).toBe(b);
  });

  it("remove-app takes the app out of its group only; a missing app or group is a no-op", () => {
    const b = base();
    const s = reducer(b, { type: "remove-app", groupUid: "a1", app: "firefox.desktop" });
    expect(s.appGroups[0].apps).toEqual(["chromium.desktop"]);
    expect(saved[0].apps).toEqual(["firefox.desktop", "chromium.desktop"]); // input untouched — a new array was dispatched
    expect(reducer(b, { type: "remove-app", groupUid: "a2", app: "firefox.desktop" })).toBe(b); // not in THAT group
    expect(reducer(b, { type: "remove-app", groupUid: "nope", app: "firefox.desktop" })).toBe(b);
  });

  it("routing-settings fills the working set AND the snapshot; discard-exit-edits restores app groups with domain groups and rules", () => {
    const fetched = reducer(store(), {
      type: "routing-settings",
      settings: { ...store(), exitGroups: [grp("g1", "G", "gw1")], exitRules: [rule("a.com", "gw1", "G")], appGroups: saved },
    });
    expect(fetched.appGroups).toBe(saved);
    expect(fetched.exitSaved).toEqual({ groups: [grp("g1", "G", "gw1")], rules: [rule("a.com", "gw1", "G")], appGroups: saved, appRulesEnabled: true, domainRulesEnabled: true });
    expect(isTrafficDirty(fetched)).toBe(false);

    let s = reducer(fetched, { type: "remove-app", groupUid: "a1", app: "firefox.desktop" });
    s = reducer(s, { type: "add-app-group", uid: "a3", name: "Work", gateway: "gw2" });
    s = reducer(s, { type: "delete-exit-rule", uid: "u-a.com" });
    s = reducer(s, { type: "rename-group", uid: "g1", to: "H" });
    expect(isTrafficDirty(s)).toBe(true);
    const back = reducer(s, { type: "discard-exit-edits" });
    expect(isTrafficDirty(back)).toBe(false);
    expect(back.appGroups.map(({ name, gateway, apps }) => ({ name, gateway, apps }))).toEqual(saved.map(({ name, gateway, apps }) => ({ name, gateway, apps })));
    expect(back.appGroups.map((g) => g.uid)).not.toEqual(saved.map((g) => g.uid)); // fresh uids — no row of the dropped draft keeps its DOM
    expect(back.exitGroups.map((g) => g.name)).toEqual(["G"]);
    expect(back.exitRules.map((r) => r.pattern)).toEqual(["a.com"]);
  });
});

// Plan traffic-rules-switches: the section switches (App rules / Domain rules) and the per-group switches are drafts like every other
// Traffic rules edit — the working set flips, the snapshot (exitSaved) keeps the server truth, discard restores both kinds.
describe("traffic rules switches (plan traffic-rules-switches)", () => {
  const fetchedWith = (patch: Partial<Store>) =>
    reducer(store(), { type: "routing-settings", settings: { ...store(), exitGroups: [grp("g1", "G", "gw1")], exitRules: [rule("a.com", "gw1", "G")], appGroups: [ag("a1", "Browsers", "gw1", ["firefox.desktop"])], ...patch } });

  it("both section switches default to on; routing-settings snapshots whatever the server said", () => {
    expect(initStore()).toMatchObject({ appRulesEnabled: true, domainRulesEnabled: true });
    const off = fetchedWith({ appRulesEnabled: false, domainRulesEnabled: false });
    expect(off).toMatchObject({ appRulesEnabled: false, domainRulesEnabled: false });
    expect(off.exitSaved).toMatchObject({ appRulesEnabled: false, domainRulesEnabled: false });
    expect(isTrafficDirty(off)).toBe(false);
  });

  it("set-app-rules-enabled / set-domain-rules-enabled flip the draft only — dirty until discard restores the snapshot", () => {
    const s0 = fetchedWith({});
    const a = reducer(s0, { type: "set-app-rules-enabled", on: false });
    expect(a.appRulesEnabled).toBe(false);
    expect(a.exitSaved.appRulesEnabled).toBe(true);
    expect(isTrafficDirty(a)).toBe(true);
    expect(isAppGroupsDirty(a)).toBe(true); // the app part counts the section switch
    const dom = reducer(s0, { type: "set-domain-rules-enabled", on: false });
    expect(dom.domainRulesEnabled).toBe(false);
    expect(isTrafficDirty(dom)).toBe(true);
    expect(isAppGroupsDirty(dom)).toBe(false); // a domain switch never drags the app groups into the save
    const back = reducer(reducer(a, { type: "set-domain-rules-enabled", on: false }), { type: "discard-exit-edits" });
    expect(back).toMatchObject({ appRulesEnabled: true, domainRulesEnabled: true });
    expect(isTrafficDirty(back)).toBe(false);
  });

  it("set-group-enabled / set-app-group-enabled switch one group by uid (unknown uid = no-op); discard restores them", () => {
    const s0 = fetchedWith({});
    const g = reducer(s0, { type: "set-group-enabled", uid: "g1", on: false });
    expect(g.exitGroups[0].enabled).toBe(false);
    expect(isTrafficDirty(g)).toBe(true);
    expect(isAppGroupsDirty(g)).toBe(false);
    const a = reducer(s0, { type: "set-app-group-enabled", uid: "a1", on: false });
    expect(a.appGroups[0].enabled).toBe(false);
    expect(a.appGroups[0].apps).toEqual(["firefox.desktop"]); // its apps stay members
    expect(isAppGroupsDirty(a)).toBe(true);
    expect(reducer(s0, { type: "set-group-enabled", uid: "nope", on: false })).toBe(s0);
    expect(reducer(s0, { type: "set-app-group-enabled", uid: "nope", on: false })).toBe(s0);
    const on = reducer(g, { type: "set-group-enabled", uid: "g1", on: true }); // back on = clean again (absent and true mean the same)
    expect(isTrafficDirty(on)).toBe(false);
    const back = reducer(reducer(g, { type: "set-app-group-enabled", uid: "a1", on: false }), { type: "discard-exit-edits" });
    expect(back.exitGroups[0].enabled).not.toBe(false);
    expect(back.appGroups[0].enabled).not.toBe(false);
    expect(isTrafficDirty(back)).toBe(false);
  });

  it("a switched-off group stays editable: rename, gateway and membership edits keep it off", () => {
    let s = reducer(fetchedWith({}), { type: "set-group-enabled", uid: "g1", on: false });
    s = reducer(s, { type: "rename-group", uid: "g1", to: "H" });
    s = reducer(s, { type: "set-group-gateway", uid: "g1", gateway: "gw2" });
    s = reducer(s, { type: "add-rule-in-group", groupUid: "g1", pattern: "b.com" });
    expect(s.exitGroups[0]).toMatchObject({ name: "H", gateway: "gw2", enabled: false });
    expect(s.exitRules.map((r) => r.group)).toEqual(["H", "H"]);
    let a = reducer(fetchedWith({}), { type: "set-app-group-enabled", uid: "a1", on: false });
    a = reducer(a, { type: "add-app", groupUid: "a1", app: "vlc.desktop" });
    a = reducer(a, { type: "rename-app-group", uid: "a1", to: "Web" });
    expect(a.appGroups[0]).toMatchObject({ name: "Web", enabled: false, apps: ["firefox.desktop", "vlc.desktop"] });
  });
});

describe("routing sub-tabs (plan traffic-rules-app-groups)", () => {
  it("the retired #/routing/apps lands on Traffic rules; a page switch keeps the picked sub", () => {
    expect(routingSubFromHash("#/routing/apps")).toBe("rules");
    const s = reducer(store({ page: "connection", routingSub: "capture" }), { type: "page", page: "routing" });
    expect(s).toMatchObject({ page: "routing", routingSub: "capture" });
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
