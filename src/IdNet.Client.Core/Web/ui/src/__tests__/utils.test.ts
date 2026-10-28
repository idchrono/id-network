// Characterization tests for the pure helpers — they pin CURRENT behavior so later refactors have a safety net.
import { describe, expect, it } from "vitest";
import { LOGCONSOLE_SHARED } from "@shared/logconsole/version";
import { initStore, type Store } from "../store";
import type { AccessRule, AppGroupDraft, CapturedDomain, ExitGroup, ExitRule } from "../types";
import {
  ALL_NODES,
  dnsModeLineView,
  effectiveLogLevel,
  isIncidentLine,
  appendRulesToGroups,
  appGatewayOptionIds,
  canonicalizeExitRules,
  capturedFamilies,
  defaultAppGateway,
  fmtBytes,
  fmtDur,
  groupRefResolves,
  activeAppGroups,
  appliedRuleCount,
  isAppGroupsDirty,
  isTrafficDirty,
  nextConnectRouteMode,
  parsePortSpecs,
  peerDefaultAction,
  reconnectReasons,
  trafficSavedMessage,
  tunnelApps,
  visibleFamilies,
  checkResultLine,
  compareFamilies,
  compareMembers,
  isRuled,
  routingCheckBody,
  rulePatternSet,
  sortVisibleFamilies,
  wireAppGroups,
  wireExitNodes,
} from "../utils";

const rule = (pattern: string, group: string | null = null): ExitRule => ({ uid: "u-" + pattern, id: "", pattern, gateway: "gw", group });
const grp = (name: string): ExitGroup => ({ uid: "u-" + name, name, gateway: "gw-" + name });
const acc = (nodeId: string, action: "allow" | "block", ports?: { start: number; end: number }[]): AccessRule => ({ id: nodeId + action, nodeId, action, ports });
const cd = (domain: string, domainGroup: string): CapturedDomain => ({
  domain, count: 1, firstSeenUtc: "", lastSeenUtc: "", suggestedPattern: domain, domainGroup, groupSuggestedPattern: "*." + domainGroup,
});

describe("canonicalizeExitRules", () => {
  it("orders group blocks by group order, ungrouped last, and nulls dangling refs", () => {
    const groups = [grp("A"), grp("B")];
    const rules = [rule("b1", "B"), rule("a1", "A"), rule("u1"), rule("a2", "a"), rule("z1", "Z"), { uid: "u-u2", id: "", pattern: "u2", gateway: "gw" }];
    const out = canonicalizeExitRules(rules, groups);
    expect(out.rules.map((r) => r.pattern)).toEqual(["a1", "a2", "b1", "u1", "z1", "u2"]);
    expect(out.rules.map((r) => r.group)).toEqual(["A", "a", "B", null, null, null]);
    expect(out.groups).toEqual(groups);
    expect(out.groups[0]).not.toBe(groups[0]); // copies
    expect(rules[4].group).toBe("Z"); // input untouched
  });
});

describe("appendRulesToGroups", () => {
  const groups = [grp("A"), grp("B")];

  it("inserts at the end of the target group's block (case-insensitive)", () => {
    const out = appendRulesToGroups([rule("a1", "A"), rule("b1", "B"), rule("u1")], groups, [rule("a2", "a")]);
    expect(out.map((r) => r.pattern)).toEqual(["a1", "a2", "b1", "u1"]);
  });

  it("inserts into a memberless group before the ungrouped section", () => {
    const out = appendRulesToGroups([rule("a1", "A"), rule("u1")], groups, [rule("b1", "B")]);
    expect(out.map((r) => r.pattern)).toEqual(["a1", "b1", "u1"]);
  });

  it("appends ungrouped and unknown-group rules at the very end", () => {
    const existing = [rule("a1", "A"), rule("u1")];
    const out = appendRulesToGroups(existing, groups, [rule("u2"), rule("x1", "X")]);
    expect(out.map((r) => r.pattern)).toEqual(["a1", "u1", "u2", "x1"]);
    expect(existing).toHaveLength(2); // returns a new array
  });
});

describe("peerDefaultAction", () => {
  it("allows when no rule applies", () => {
    expect(peerDefaultAction([], "n1")).toBe("allow");
    expect(peerDefaultAction([acc("n2", "block")], "n1")).toBe("allow");
  });

  it("blocks on an exact-node block rule, matched case-insensitively", () => {
    expect(peerDefaultAction([acc("ABC", "block")], "abc")).toBe("block");
  });

  it("applies the all-nodes rule to every peer, trim-tolerant", () => {
    expect(peerDefaultAction([acc(ALL_NODES, "block")], "n1")).toBe("block");
    expect(peerDefaultAction([acc(" * ", "block")], "n1")).toBe("block");
  });

  it("lets an exact-node rule outrank the all-nodes rule regardless of action", () => {
    expect(peerDefaultAction([acc("*", "block"), acc("n1", "allow")], "n1")).toBe("allow");
    expect(peerDefaultAction([acc("n1", "allow"), acc("*", "block")], "n1")).toBe("allow");
    expect(peerDefaultAction([acc("*", "allow"), acc("n1", "block")], "n1")).toBe("block");
    expect(peerDefaultAction([acc("*", "block"), acc("n1", "allow")], "n2")).toBe("block");
  });

  it("lets block win ties at equal scope", () => {
    expect(peerDefaultAction([acc("n1", "allow"), acc("n1", "block")], "n1")).toBe("block");
    expect(peerDefaultAction([acc("n1", "block"), acc("n1", "allow")], "n1")).toBe("block");
    expect(peerDefaultAction([acc("*", "allow"), acc("*", "block")], "n1")).toBe("block");
  });

  it("ignores port-range rules", () => {
    expect(peerDefaultAction([acc("n1", "block", [{ start: 22, end: 22 }])], "n1")).toBe("allow");
    expect(peerDefaultAction([acc("*", "block", [{ start: 22, end: 22 }])], "n1")).toBe("allow");
    expect(peerDefaultAction([acc("n1", "block", [])], "n1")).toBe("block"); // empty list = all ports
  });
});

describe("parsePortSpecs", () => {
  it("returns null for empty input (all ports)", () => {
    expect(parsePortSpecs("")).toBeNull();
  });

  it("parses ports and ranges, normalizing reversed ranges and skipping empty parts", () => {
    expect(parsePortSpecs("22, 80-90")).toEqual([{ start: 22, end: 22 }, { start: 80, end: 90 }]);
    expect(parsePortSpecs("90-80")).toEqual([{ start: 80, end: 90 }]);
    expect(parsePortSpecs("22,,443 ,")).toEqual([{ start: 22, end: 22 }, { start: 443, end: 443 }]);
    expect(parsePortSpecs("65535")).toEqual([{ start: 65535, end: 65535 }]);
  });

  it("returns an empty list for separator-only input", () => {
    expect(parsePortSpecs(" , ")).toEqual([]);
  });

  it("throws on malformed specs", () => {
    expect(() => parsePortSpecs("ssh")).toThrow("bad port spec: ssh");
    expect(() => parsePortSpecs("22-")).toThrow("bad port spec: 22-");
    expect(() => parsePortSpecs("-5")).toThrow("bad port spec: -5");
    expect(() => parsePortSpecs("1 - 2")).toThrow("bad port spec: 1 - 2");
  });

  it("throws on out-of-range ports", () => {
    expect(() => parsePortSpecs("65536")).toThrow("port out of range: 65536");
    expect(() => parsePortSpecs("1-70000")).toThrow("port out of range: 1-70000");
  });
});

describe("capturedFamilies / visibleFamilies", () => {
  const domains = [cd("a.x.com", "x.com"), cd("b.y.org", "y.org"), cd("c.x.com", "x.com")];

  it("buckets by registrable domain in first-appearance order, members in server order", () => {
    const fams = capturedFamilies(domains);
    expect(fams.map((f) => f.key)).toEqual(["x.com", "y.org"]);
    expect(fams[0].members.map((d) => d.domain)).toEqual(["a.x.com", "c.x.com"]);
    expect(fams[0].pattern).toBe("*.x.com");
    expect(capturedFamilies([])).toEqual([]);
  });

  it("shows every family when the filter is empty", () => {
    const v = visibleFamilies(domains, "");
    expect(v.map((x) => [x.fam.key, x.shown.length])).toEqual([["x.com", 2], ["y.org", 1]]);
  });

  it("keeps a whole family when the filter matches its key", () => {
    const v = visibleFamilies(domains, "X.COM");
    expect(v.map((x) => x.fam.key)).toEqual(["x.com"]);
    expect(v[0].shown.map((d) => d.domain)).toEqual(["a.x.com", "c.x.com"]);
  });

  it("keeps only matching members otherwise, with the full family alongside", () => {
    const v = visibleFamilies(domains, "c.x");
    expect(v).toHaveLength(1);
    expect(v[0].shown.map((d) => d.domain)).toEqual(["c.x.com"]);
    expect(v[0].fam.members).toHaveLength(2);
    expect(visibleFamilies(domains, "nomatch")).toEqual([]);
  });
});

describe("fmtBytes / fmtDur", () => {
  it("formats byte counts", () => {
    expect(fmtBytes(null)).toBe("—");
    expect(fmtBytes(undefined)).toBe("—");
    expect(fmtBytes(0)).toBe("0 B");
    expect(fmtBytes(1023)).toBe("1023 B");
    expect(fmtBytes(1024)).toBe("1.0 KB");
    expect(fmtBytes(1536)).toBe("1.5 KB");
    expect(fmtBytes(100 * 1024)).toBe("100 KB");
    expect(fmtBytes(5 * 1024 ** 3)).toBe("5.0 GB");
    expect(fmtBytes(2048 * 1024 ** 4)).toBe("2048 TB");
  });

  it("formats durations", () => {
    expect(fmtDur(null)).toBe("—");
    expect(fmtDur(0)).toBe("0s");
    expect(fmtDur(-5)).toBe("0s");
    expect(fmtDur(59.6)).toBe("1m 0s");
    expect(fmtDur(125)).toBe("2m 5s");
    expect(fmtDur(3661)).toBe("1h 1m");
  });
});

describe("groupRefResolves", () => {
  const groups = [grp("A"), grp("B")];

  it("resolves case-insensitively and trims the group side only — null, empty and dangling refs do not resolve", () => {
    expect(groupRefResolves("a", groups)).toBe(true); // ref is matched as-is (lowercased)…
    expect(groupRefResolves("B ", groups)).toBe(false); // …but NOT trimmed: a hand-edited " B" stays ungrouped, exactly like the wire map's lookup key
    expect(groupRefResolves(null, groups)).toBe(false);
    expect(groupRefResolves("", groups)).toBe(false);
    expect(groupRefResolves("Gone", groups)).toBe(false); // dangling ref from a hand edit
  });

  it("agrees with wireExitNodes' drop on every row of the check fixture below", () => {
    const rules = [rule("g1x", "A"), rule("u1"), rule("z1", "Gone")];
    expect(rules.filter((r) => groupRefResolves(r.group, groups)).map((r) => r.pattern)).toEqual(["g1x"]); // the same rows that survive to the wire — in order
  });
});

describe("routing check (POST /api/routing/check)", () => {
  const groups: ExitGroup[] = [{ uid: "g1", name: " Video ", gateway: "gwV" }];
  const rules: ExitRule[] = [
    { uid: "r1", id: "x1", pattern: " yt\\.com ", gateway: "stale", group: "video" }, // grouped: the group's gateway wins, the ref is case-insensitive
    { uid: "r2", id: "", pattern: "a\\.com", gateway: "gwA", group: null },          // legacy ungrouped row — stays in the file but never leaves the browser
    { uid: "r3", id: "", pattern: "b", gateway: "gwB", group: "Gone" },              // dangling ref from a hand edit — dropped like an ungrouped one
  ];

  it("wireExitNodes is the save mapping: trimmed, group gateway for members, no uid, and drops every row without a resolvable group", () => {
    const w = wireExitNodes(rules, groups);
    expect(w.groups).toEqual([{ name: "Video", gateway: "gwV" }]);
    // r2 (null) and r3 ("Gone") are gone — the server now requires group membership on every rule it accepts, so they would 400 a save anyway; present rows stay intact in order
    expect(w.rules).toEqual([
      { id: "x1", pattern: "yt\\.com", gateway: "gwV", group: "Video" },
    ]);
  });

  it("routingCheckBody inherits the drop — legacy ungrouped rows never reach /api/routing/check either, while default and domain still ride along", () => {
    expect(routingCheckBody({ exitRules: rules, exitGroups: groups, exitDefault: "gwD", activeGateway: "gwLive" }, " www.yt.com ")).toEqual({
      // exactly the wireExitNodes list (filtered) — no second copy of the rule list feeds the check endpoint
      rules: [{ pattern: "yt\\.com", gateway: "gwV", group: "Video" }], // plan traffic-rules-switches: the group rides along so the server can skip off groups
      default: "gwLive", // the live pick first, like the save
      domain: "www.yt.com",
    });
    // no pick → the stored default; blank domain and no default → the keys are left out
    expect(routingCheckBody({ exitRules: [], exitGroups: [], exitDefault: "gwD" }).default).toBe("gwD");
    expect(routingCheckBody({ exitRules: [], exitGroups: [], exitDefault: "" }, "  ")).toEqual({ rules: [] });
  });

  it("checkResultLine formats the verdict with gateway labels", () => {
    const gws = [{ nodeId: "gwV", name: "video-node" }, { nodeId: "gwD", name: "home" }];
    const wire = wireExitNodes(rules, groups).rules;
    expect(checkResultLine({ ruleIndex: 0, gateway: "gwV", candidates: [] }, wire, "", gws)).toBe("rule #1 (group Video) → video-node");
    expect(checkResultLine({ ruleIndex: 1, gateway: "local", candidates: [] }, wire, "", gws)).toBe("rule #2 → this device (own internet)");
    expect(checkResultLine({ ruleIndex: null, gateway: null, candidates: ["gwD"] }, wire, "gwD", gws)).toBe("no rule → default home");
    expect(checkResultLine({ ruleIndex: null, gateway: null, candidates: [] }, wire, "", gws)).toBe("no rule → auto-pick");
  });
});

// ---- plan traffic-rules-app-groups ----------------------------------------------------------------------------------------
const ag = (name: string, gateway: string, apps: string[], uid = "a-" + name): AppGroupDraft => ({ uid, name, gateway, apps });

describe("traffic rules dirty tracking (isTrafficDirty / isAppGroupsDirty)", () => {
  const savedApps = [ag("Browsers", "gw1", ["firefox", "chromium"]), ag("Local", "local", ["steam"])];
  const base = (): Store => ({ ...initStore(), appGroups: savedApps, exitSaved: { groups: [], rules: [], appGroups: savedApps } });

  it("clean when only uids differ or a group's apps are listed in another order (members are a SET)", () => {
    const s = base();
    expect(isTrafficDirty(s)).toBe(false);
    const reUid = { ...s, appGroups: s.appGroups.map((g) => ({ ...g, uid: g.uid + "x" })) };
    expect(isTrafficDirty(reUid)).toBe(false);
    const reordered = { ...s, appGroups: [{ ...s.appGroups[0], apps: ["chromium", "firefox"] }, s.appGroups[1]] };
    expect(isTrafficDirty(reordered)).toBe(false);
    expect(isAppGroupsDirty(reordered)).toBe(false);
  });

  it("dirty on a group's name, gateway, order, membership, or an added / deleted group", () => {
    const s = base();
    const dirty = (appGroups: AppGroupDraft[]) => isTrafficDirty({ ...s, appGroups }) && isAppGroupsDirty({ ...s, appGroups });
    expect(dirty([{ ...savedApps[0], name: "Web" }, savedApps[1]])).toBe(true);
    expect(dirty([{ ...savedApps[0], gateway: "gw2" }, savedApps[1]])).toBe(true);
    expect(dirty([savedApps[1], savedApps[0]])).toBe(true); // group order
    expect(dirty([{ ...savedApps[0], apps: ["firefox"] }, savedApps[1]])).toBe(true); // an app removed…
    expect(dirty([{ ...savedApps[0], apps: ["firefox", "firefox"] }, savedApps[1]])).toBe(true); // …or swapped (a set, not a count)
    expect(dirty([...savedApps, ag("Work", "", [])])).toBe(true);
    expect(dirty([savedApps[0]])).toBe(true);
  });

  it("a domain-only edit is traffic-dirty but NOT app-dirty — the save then omits exitNodes.appGroups", () => {
    const s = { ...base(), exitGroups: [{ uid: "g1", name: "G", gateway: "gw1" }] };
    expect(isTrafficDirty(s)).toBe(true);
    expect(isAppGroupsDirty(s)).toBe(false);
  });
});

describe("app group helpers", () => {
  it("tunnelApps: every member of a non-local group (\"not chosen\" included), in group order, each once", () => {
    expect(tunnelApps([ag("A", "gw1", ["x", "y"]), ag("L", "local", ["z"]), ag("M", "", ["w", "x"])])).toEqual(["x", "y", "w"]);
    expect(tunnelApps([ag("L", "local", ["z"])])).toEqual([]);
    expect(tunnelApps([])).toEqual([]);
  });

  it("wireAppGroups: trimmed names, gateway and apps as they are, never the client uid", () => {
    const wire = wireAppGroups([ag(" Browsers ", "gw1", ["firefox"]), ag("Mig", "", [])]);
    expect(wire).toEqual([
      { name: "Browsers", gateway: "gw1", apps: ["firefox"] },
      { name: "Mig", gateway: "", apps: [] },
    ]);
    expect(JSON.stringify(wire)).not.toContain("uid");
  });

  it("appGatewayOptionIds: the exit-rule picker's ids plus the nodes app groups name — never \"\" or local", () => {
    const rules: ExitRule[] = [{ uid: "r", id: "", pattern: "p", gateway: "gwRule", group: "G" }, { uid: "r2", id: "", pattern: "q", gateway: "", group: "G" }];
    const ids = appGatewayOptionIds([{ nodeId: "gw1" }], rules, "gwDef", [ag("A", "gwOffline", []), ag("L", "local", []), ag("M", "", []), ag("B", "gw1", [])]);
    expect(ids).toEqual(["gw1", "gwRule", "gwDef", "gwOffline"]);
  });

  it("defaultAppGateway: the live node pick, else the first node, else this device — \"\" only where a node cannot be picked", () => {
    const linux = { name: "Linux", apps: true, localExit: true, appExitNodes: true };
    expect(defaultAppGateway(linux, ["gw1", "gw2"], "gw2")).toBe("gw2");
    expect(defaultAppGateway(linux, ["gw1", "gw2"], "local")).toBe("gw1");
    expect(defaultAppGateway(linux, [], null)).toBe("local");
    expect(defaultAppGateway({ name: "Android", apps: true, localExit: false, appExitNodes: false }, ["gw1"], "gw1")).toBe("");
    // plan macos-app-groups: never "this device" while the host disables it for app groups — no node either → "" (the save asks for one)
    const macos = { name: "macOS", apps: true, localExit: true, appExitNodes: true, appLocal: false, appLocalReason: "awaiting verification" };
    expect(defaultAppGateway(macos, ["gw1", "gw2"], "local")).toBe("gw1");
    expect(defaultAppGateway(macos, [], "local")).toBe("");
    expect(defaultAppGateway({ ...linux, appLocal: true }, [], null)).toBe("local");
  });
});

describe("the next connect reads the SAVED app groups, never the draft", () => {
  const android = { name: "Android", apps: true, localExit: false };
  const st = { state: "connected" as const, platform: android, routeMode: "full" as const };
  const withGroups = (saved: AppGroupDraft[], draft: AppGroupDraft[]): Store => ({ ...initStore(), st, routeMode: "full", exitDefault: "local", appGroups: draft, exitSaved: { groups: [], rules: [], appGroups: saved } });

  it("nextConnectRouteMode: Android + this device + no SAVED tunnel app → mesh; a draft that adds or removes one changes nothing", () => {
    expect(nextConnectRouteMode(withGroups([], [ag("A", "gw1", ["x"])]))).toBe("mesh"); // the draft's tunnel app is not saved yet
    expect(nextConnectRouteMode(withGroups([ag("A", "gw1", ["x"])], []))).toBe("full"); // the draft dropped it — still saved
    expect(nextConnectRouteMode(withGroups([ag("L", "local", ["x"])], []))).toBe("mesh"); // a "this device" group carries nothing into the VPN
    expect(nextConnectRouteMode(withGroups([ag("M", "", ["x"])], []))).toBe("full"); // "not chosen" still uses the tunnel
  });

  it("reconnectReasons: the mode reason follows the saved groups too", () => {
    const pending = (s: Store) => reconnectReasons({ ...s, pendingReconnect: [] });
    expect(pending(withGroups([ag("A", "gw1", ["x"])], []))).toEqual([]); // live full == next full: the unsaved removal is no reason to reconnect
    expect(pending(withGroups([], [ag("A", "gw1", ["x"])]))).toEqual(["mode"]); // saved: none → next connect runs mesh — the draft's app does not hide it
  });
});

describe("trafficSavedMessage (the one toast after a Traffic rules save)", () => {
  const linux = { name: "Linux", apps: true, localExit: true, appExitNodes: true };
  const android10 = { name: "Android", apps: true, localExit: false, appExitNodes: true };
  const android9 = { name: "Android", apps: true, localExit: false, appExitNodes: false, appExitNodesReason: "choosing an exit node per app needs Android 10 or newer" };
  const one = [ag("A", "gw1", ["x"])];

  it("domain rules alone: they apply live (only the app part has a next-connect story)", () => {
    expect(trafficSavedMessage({ platform: linux, exitDefault: "", savedAppGroups: one, sentAppGroups: null })).toBe("traffic rules saved — rules apply live");
    expect(trafficSavedMessage({ platform: null, exitDefault: "", savedAppGroups: [], sentAppGroups: null })).toBe("traffic rules saved — rules apply live");
  });

  it("linux: edits while app groups are on switch new connections live; turning them on / off waits for the next connect", () => {
    const msg = (saved: AppGroupDraft[], sent: AppGroupDraft[]) => trafficSavedMessage({ platform: linux, exitDefault: "", savedAppGroups: saved, sentAppGroups: sent });
    expect(msg(one, [ag("A", "gw2", ["x"])])).toBe("traffic rules saved — rules apply live; app rules: new connections switch within a few seconds (open ones stay where they are)");
    expect(msg([], one)).toBe("traffic rules saved — rules apply live; app rules turn on at the next connect");
    expect(msg(one, [ag("A", "gw1", [])])).toBe("traffic rules saved — rules apply live; app rules turn off at the next connect");
    expect(msg([], [ag("Empty", "gw1", [])])).toBe("traffic rules saved — rules apply live"); // no app anywhere: nothing changes for any connection
  });

  it("macOS (plan macos-app-groups): the Linux live wording — edits switch new connections, on / off waits for the next connect", () => {
    const macos = { name: "macOS", apps: true, localExit: true, appExitNodes: true, appLocal: false, appLocalReason: "r", appPaths: true };
    const msg = (saved: AppGroupDraft[], sent: AppGroupDraft[]) => trafficSavedMessage({ platform: macos, exitDefault: "", savedAppGroups: saved, sentAppGroups: sent });
    expect(msg(one, [ag("A", "gw2", ["x", "/usr/bin/curl"])])).toBe("traffic rules saved — rules apply live; app rules: new connections switch within a few seconds (open ones stay where they are)");
    expect(msg([], one)).toBe("traffic rules saved — rules apply live; app rules turn on at the next connect");
    expect(msg(one, [ag("A", "gw1", [])])).toBe("traffic rules saved — rules apply live; app rules turn off at the next connect");
  });

  it("android: membership at the next connect, node switches live on 10+; this device + no tunnel app reaches only the mesh", () => {
    expect(trafficSavedMessage({ platform: android10, exitDefault: "", savedAppGroups: [], sentAppGroups: one })).toBe(
      "traffic rules saved; app rules apply at the next connect (a group's exit-node change switches new connections live)",
    );
    expect(trafficSavedMessage({ platform: android9, exitDefault: "gw1", savedAppGroups: [], sentAppGroups: [ag("A", "", ["x"])] })).toBe("traffic rules saved; app rules apply at the next connect");
    expect(trafficSavedMessage({ platform: android10, exitDefault: "local", savedAppGroups: one, sentAppGroups: [ag("L", "local", ["x"])] })).toBe(
      "traffic rules saved; no app group uses the tunnel — the next connect reaches only the mesh, internet goes direct",
    );
  });
});

// ---- plan traffic-rules-switches ------------------------------------------------------------------------------------------
describe("traffic rules switches: dirty tracking, wire shapes, the effective view", () => {
  const savedApps = [ag("Browsers", "gw1", ["firefox"]), ag("Local", "local", ["steam"])];
  const savedGroups: ExitGroup[] = [{ uid: "g1", name: "G", gateway: "gw1", enabled: true }];
  const base = (): Store => ({
    ...initStore(),
    exitGroups: savedGroups,
    appGroups: savedApps,
    exitSaved: { groups: savedGroups, rules: [], appGroups: savedApps, appRulesEnabled: true, domainRulesEnabled: true },
  });

  it("a section switch differing from the snapshot is dirty — even with every array reference unchanged (the memo key covers it)", () => {
    const s = base();
    expect(isTrafficDirty(s)).toBe(false);
    expect(isTrafficDirty({ ...s, appRulesEnabled: false })).toBe(true); // same four references as the call above — must not hit the memo
    expect(isTrafficDirty({ ...s, domainRulesEnabled: false })).toBe(true);
    expect(isTrafficDirty(s)).toBe(false);
    expect(isAppGroupsDirty({ ...s, appRulesEnabled: false })).toBe(true);
    const domainOff: Store = { ...s, domainRulesEnabled: false };
    expect(isAppGroupsDirty(domainOff)).toBe(false);
    // a snapshot without the flags (absent = on) equals a draft that is on
    expect(isTrafficDirty({ ...s, exitSaved: { groups: savedGroups, rules: [], appGroups: savedApps } })).toBe(false);
  });

  it("a group's switch is part of its identity for dirty tracking — absent and true are the same", () => {
    const s = base();
    expect(isTrafficDirty({ ...s, exitGroups: [{ ...savedGroups[0], enabled: false }] })).toBe(true);
    expect(isTrafficDirty({ ...s, exitGroups: [{ uid: "g1", name: "G", gateway: "gw1" }] })).toBe(false);
    const offApps = [{ ...savedApps[0], enabled: false }, savedApps[1]];
    expect(isTrafficDirty({ ...s, appGroups: offApps }) && isAppGroupsDirty({ ...s, appGroups: offApps })).toBe(true);
  });

  it("wire builders emit enabled:false only for a switched-off group (an on group keeps its old shape)", () => {
    const groups: ExitGroup[] = [{ uid: "a", name: "On", gateway: "gw1", enabled: true }, { uid: "b", name: "Off", gateway: "gw2", enabled: false }, { uid: "c", name: "Plain", gateway: "gw3" }];
    const rules: ExitRule[] = [{ uid: "r1", id: "", pattern: "x", gateway: "", group: "Off" }];
    expect(wireExitNodes(rules, groups)).toEqual({
      groups: [{ name: "On", gateway: "gw1" }, { name: "Off", gateway: "gw2", enabled: false }, { name: "Plain", gateway: "gw3" }],
      rules: [{ id: "", pattern: "x", gateway: "gw2", group: "Off" }], // a member of an off group still saves — it is kept, not applied
    });
    expect(wireAppGroups([{ ...ag("A", "gw1", ["x"]), enabled: false }, ag("B", "local", [])])).toEqual([
      { name: "A", gateway: "gw1", apps: ["x"], enabled: false },
      { name: "B", gateway: "local", apps: [] },
    ]);
  });

  it("routingCheckBody: rules carry their group, off groups are listed with enabled:false, an off draft section adds domainRulesEnabled:false", () => {
    const groups: ExitGroup[] = [{ uid: "a", name: "On", gateway: "gw1" }, { uid: "b", name: " Off ", gateway: "gw2", enabled: false }];
    const rules: ExitRule[] = [{ uid: "r1", id: "", pattern: "a", gateway: "", group: "On" }, { uid: "r2", id: "", pattern: "b", gateway: "", group: "off" }];
    expect(routingCheckBody({ exitRules: rules, exitGroups: groups, exitDefault: "" })).toEqual({
      rules: [{ pattern: "a", gateway: "gw1", group: "On" }, { pattern: "b", gateway: "gw2", group: "Off" }],
      groups: [{ name: "Off", enabled: false }],
    });
    expect(routingCheckBody({ exitRules: rules, exitGroups: [groups[0]], exitDefault: "", domainRulesEnabled: false }, "x.com")).toEqual({
      rules: [{ pattern: "a", gateway: "gw1", group: "On" }],
      domainRulesEnabled: false,
      domain: "x.com",
    });
    expect(routingCheckBody({ exitRules: [], exitGroups: [], exitDefault: "", domainRulesEnabled: true })).toEqual({ rules: [] }); // on = the old body
  });

  it("activeAppGroups: section on AND group on — section off leaves none", () => {
    const groups = [ag("A", "gw1", ["x"]), { ...ag("B", "gw2", ["y"]), enabled: false }, { ...ag("C", "local", ["z"]), enabled: true }];
    expect(activeAppGroups({ appGroups: groups, appRulesEnabled: true }).map((g) => g.name)).toEqual(["A", "C"]);
    expect(activeAppGroups({ appGroups: groups }).map((g) => g.name)).toEqual(["A", "C"]); // a snapshot without the flag = on
    expect(activeAppGroups({ appGroups: groups, appRulesEnabled: false })).toEqual([]);
  });

  it("appliedRuleCount: only SAVED rules of on groups that resolve, none while the saved section is off", () => {
    const groups: ExitGroup[] = [{ uid: "a", name: "On", gateway: "gw1" }, { uid: "b", name: "Off", gateway: "gw2", enabled: false }];
    const rules: ExitRule[] = [
      { uid: "1", id: "", pattern: "a", gateway: "", group: "on" },
      { uid: "2", id: "", pattern: "b", gateway: "", group: "On" },
      { uid: "3", id: "", pattern: "c", gateway: "", group: "Off" },
      { uid: "4", id: "", pattern: "d", gateway: "", group: null }, // legacy ungrouped — never compiled
    ];
    expect(appliedRuleCount({ groups, rules })).toBe(2);
    expect(appliedRuleCount({ groups, rules, domainRulesEnabled: true })).toBe(2);
    expect(appliedRuleCount({ groups, rules, domainRulesEnabled: false })).toBe(0);
  });

  it("the next connect and the toast use the effective SAVED view: an off section or group carries no tunnel app", () => {
    const android = { name: "Android", apps: true, localExit: false, appExitNodes: true };
    const st = { state: "connected" as const, platform: android, routeMode: "full" as const };
    const next = (saved: Partial<Store["exitSaved"]>) =>
      nextConnectRouteMode({ ...initStore(), st, routeMode: "full", exitDefault: "local", exitSaved: { groups: [], rules: [], appGroups: [], ...saved } });
    const tunnel = [ag("A", "gw1", ["x"])];
    expect(next({ appGroups: tunnel })).toBe("full");
    expect(next({ appGroups: tunnel, appRulesEnabled: false })).toBe("mesh"); // the section is off: no app uses the VPN
    expect(next({ appGroups: [{ ...tunnel[0], enabled: false }] })).toBe("mesh"); // the only tunnel group is off
    // the toast is fed the effective views by its caller — an off group's apps count as none
    const linux = { name: "Linux", apps: true, localExit: true, appExitNodes: true };
    const msg = trafficSavedMessage({ platform: linux, exitDefault: "", savedAppGroups: activeAppGroups({ appGroups: tunnel }), sentAppGroups: activeAppGroups({ appGroups: tunnel, appRulesEnabled: false }) });
    expect(msg).toBe("traffic rules saved — rules apply live; app rules turn off at the next connect");
  });
});

describe("captured domains: ruled badge + sort", () => {
  const dom = (domain: string, domainGroup: string, count: number, lastSeenUtc: string): CapturedDomain => ({
    domain, count, firstSeenUtc: "", lastSeenUtc, suggestedPattern: "p:" + domain, domainGroup, groupSuggestedPattern: "g:" + domainGroup,
  });

  it("ruled = exact equality with a working-set pattern (trimmed), empty never ruled", () => {
    const set = rulePatternSet([{ pattern: " g:x.com " }, { pattern: "p:a.y.com" }, { pattern: "" }]);
    expect(isRuled("g:x.com", set)).toBe(true);
    expect(isRuled("p:a.y.com", set)).toBe(true);
    expect(isRuled("p:b.y.com", set)).toBe(false);
    expect(isRuled("G:X.COM", set)).toBe(false); // exact — no case folding, no regex evaluation
    expect(isRuled("", set)).toBe(false);
  });

  it("the comparators sort descending by count or by last seen", () => {
    const a = dom("a.x.com", "x.com", 5, "2026-01-01T00:00:10Z");
    const b = dom("b.x.com", "x.com", 9, "2026-01-01T00:00:05Z");
    expect([a, b].sort(compareMembers("count")).map((d) => d.domain)).toEqual(["b.x.com", "a.x.com"]);
    expect([b, a].sort(compareMembers("last")).map((d) => d.domain)).toEqual(["a.x.com", "b.x.com"]);
    const famX = { key: "x.com", pattern: "", members: [a, b] }; // count 14, last :10
    const famY = { key: "y.com", pattern: "", members: [dom("y.com", "y.com", 20, "2026-01-01T00:00:01Z")] }; // count 20, last :01
    expect([famX, famY].sort(compareFamilies("count")).map((f) => f.key)).toEqual(["y.com", "x.com"]);
    expect([famY, famX].sort(compareFamilies("last")).map((f) => f.key)).toEqual(["x.com", "y.com"]);
  });

  it("sortVisibleFamilies orders families by summed count / max last seen and members within each", () => {
    const domains = [
      dom("a.x.com", "x.com", 1, "2026-01-01T00:00:09Z"),
      dom("y.com", "y.com", 50, "2026-01-01T00:00:08Z"),
      dom("b.x.com", "x.com", 7, "2026-01-01T00:00:02Z"),
    ];
    const byCount = sortVisibleFamilies(visibleFamilies(domains, ""), "count");
    expect(byCount.map(({ fam }) => fam.key)).toEqual(["y.com", "x.com"]);
    expect(byCount[1].shown.map((d) => d.domain)).toEqual(["b.x.com", "a.x.com"]);
    const byLast = sortVisibleFamilies(visibleFamilies(domains, ""), "last");
    expect(byLast.map(({ fam }) => fam.key)).toEqual(["x.com", "y.com"]);
    expect(byLast[0].shown.map((d) => d.domain)).toEqual(["a.x.com", "b.x.com"]);
  });
});

describe("dnsModeLineView", () => {
  it("hides without a reported mode", () => {
    expect(dnsModeLineView(null)).toBeNull();
    expect(dnsModeLineView({ dnsMode: null })).toBeNull();
  });

  it("appends provider, pins and port for the DoH modes", () => {
    expect(dnsModeLineView({ dnsMode: "direct-doh", dohProvider: "cloudflare", dohPinned: ["1.1.1.1"], port: 5353 })?.text).toBe(
      "dns: DoH direct (this machine's connection) · cloudflare (1.1.1.1) · resolver :5353",
    );
  });

  it("system mode: labelled as not forwarded, never a provider suffix", () => {
    expect(dnsModeLineView({ dnsMode: "system", dohProvider: null, dohPinned: [], port: 5353 })).toEqual({
      text: "dns: system DNS (not forwarded)",
      warn: false,
    });
    // even a stray provider is not shown — the suffix belongs to the DoH modes only
    expect(dnsModeLineView({ dnsMode: "system", dohProvider: "cloudflare", port: 5353 })?.text).toBe("dns: system DNS (not forwarded)");
  });

  it("removed mode names (plan dns-two-mode-unification) fall back to the raw wire name, never a provider suffix", () => {
    expect(dnsModeLineView({ dnsMode: "tunnel-doh", dohProvider: "cloudflare", port: 5353 })?.text).toBe("dns: tunnel-doh");
    expect(dnsModeLineView({ dnsMode: "gateway", dohProvider: "cloudflare", port: 5353 })?.text).toBe("dns: gateway");
  });
});

describe("@shared wiring (log-search-console Phase 0)", () => {
  // Proves tsconfig paths + vite resolve.alias agree: this import only resolves if both point at src/IdNet.WebShared.
  it("resolves modules from src/IdNet.WebShared through the @shared alias", () => {
    expect(LOGCONSOLE_SHARED).toBe("logconsole-shared-v1");
  });
});

describe("effectiveLogLevel / isIncidentLine with debug", () => {
  it("an explicit debug token is its own dim level and never an incident", () => {
    expect(effectiveLogLevel("probe ok", { level: "debug" })).toBe("debug");
    expect(effectiveLogLevel("handshake failed: error 5", { level: "debug" })).toBe("debug"); // token beats the keyword heuristic
    expect(isIncidentLine("handshake failed: error 5", { level: "debug" })).toBe(false);
  });

  it("the other levels and the legacy heuristic are unchanged", () => {
    expect(effectiveLogLevel("x", { level: "error" })).toBe("err");
    expect(effectiveLogLevel("x", { level: "warn" })).toBe("warn");
    expect(effectiveLogLevel("connect failed", { level: "info" })).toBe("");
    expect(effectiveLogLevel("connect failed")).toBe("err"); // no meta → heuristic; it never guesses debug
    expect(effectiveLogLevel("debug: something")).toBe("");
    expect(isIncidentLine("x", { level: "warn" })).toBe(true);
  });
});
