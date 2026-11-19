// Characterization tests for the pure helpers — they pin CURRENT behavior so later refactors have a safety net.
import { describe, expect, it } from "vitest";
import { initStore, type Store } from "../store";
import type { AccessRule, AppAssignment, CapturedDomain, ExitRule } from "../types";
import {
  ALL_NODES,
  dnsModeLineView,
  activeAppSections,
  appOffEdited,
  appSectionIds,
  appendAppsBySection,
  appendRulesBySection,
  appliedRuleCount,
  appsEdited,
  canonicalizeRules,
  capturedFamilies,
  checkResultLine,
  compareFamilies,
  compareMembers,
  domainOffEdited,
  domainSectionIds,
  FOLLOW_TARGET,
  fmtDur,
  gatewayStatusLine,
  isAppsPartDirty,
  isRuled,
  isTrafficDirty,
  parsePortSpecs,
  peerDefaultAction,
  routingCheckBody,
  rulePatternSet,
  sectionLabel,
  sortVisibleFamilies,
  stampOlder,
  trafficSavedMessage,
  tunnelApps,
  visibleFamilies,
  wireApps,
  wireOffList,
  wireRules,
  dnsEntryTransport,
  validateDnsEntry,
} from "../utils";
import { fmtBytes } from "@idnet/ui";

const rule = (pattern: string, gateway = "gw", id = ""): ExitRule => ({ uid: "u-" + pattern + "@" + gateway, id, pattern, gateway });
const asg = (app: string, gateway: string): AppAssignment => ({ uid: "a-" + app, app, gateway });
const acc = (nodeId: string, action: "allow" | "block", ports?: { start: number; end: number }[]): AccessRule => ({ id: nodeId + action, nodeId, action, ports });
const cd = (domain: string, domainGroup: string): CapturedDomain => ({
  domain, count: 1, firstSeenUtc: "", lastSeenUtc: "", suggestedPattern: domain, domainGroup, groupSuggestedPattern: "*." + domainGroup,
});

// ---- static per-exit-node sections (plan static-exit-node-groups) ------------------------------------------------

describe("domainSectionIds / appSectionIds", () => {
  const gws = [{ nodeId: "gw-b" }, { nodeId: "gw-a" }]; // advertisement order is the section order — NOT sorted

  it("gateway peers first (in directory order), then this device", () => {
    expect(domainSectionIds(gws, [], [])).toEqual(["gw-b", "gw-a", "local"]);
    expect(appSectionIds(gws, [], [], true)).toEqual(["gw-b", "gw-a", "local", FOLLOW_TARGET]);
  });

  it("follow-target renders only on hosts that cannot pick per app… or when data still names it", () => {
    expect(appSectionIds(gws, [], [], false)).toEqual(["gw-b", "gw-a", "local"]);
    expect(appSectionIds(gws, [asg("a", FOLLOW_TARGET)], [], false)).toEqual(["gw-b", "gw-a", "local", FOLLOW_TARGET]);
    expect(appSectionIds(gws, [], [FOLLOW_TARGET], false)).toEqual(["gw-b", "gw-a", "local", FOLLOW_TARGET]);
  });

  it("a stored member naming an offline gateway keeps its section — dimmed tail, sorted by id", () => {
    expect(domainSectionIds(gws, [rule("x", "gw-off"), rule("y", "gw-old")], [])).toEqual(["gw-b", "gw-a", "local", "gw-off", "gw-old"]);
    expect(domainSectionIds(gws, [rule("x", "local")], ["gw-b"])).toEqual(["gw-b", "gw-a", "local"]); // an off-listed gateway is no extra entry
    expect(appSectionIds(gws, [asg("a", "zz"), asg("b", "ab")], ["cd"], true)).toEqual(["gw-b", "gw-a", "local", FOLLOW_TARGET, "ab", "cd", "zz"]);
  });

  it("no advertisement at all: local alone (plus follow-target where it belongs)", () => {
    expect(domainSectionIds(null, [], [])).toEqual(["local"]);
    expect(appSectionIds(undefined, [], [], true)).toEqual(["local", FOLLOW_TARGET]);
  });

  it("sectionLabel: follow-target words, the local sentinel, plain nodes", () => {
    expect(sectionLabel(FOLLOW_TARGET, [])).toBe("follow the Connection page target");
    expect(sectionLabel("local", [])).toBe("this device (direct)");
    expect(sectionLabel("gw-a", [{ nodeId: "gw-a", name: "Alpha" }])).toBe("Alpha");
  });
});

describe("canonicalizeRules", () => {
  it("groups rows into one contiguous block per section, sections in section order, rows in file order within a block", () => {
    const sections = ["gw-a", "local"];
    const rules = [rule("2", "local"), rule("1", "gw-a"), rule("3", "local"), rule("4", "gw-a")];
    expect(canonicalizeRules(rules, sections).map((r) => r.pattern)).toEqual(["1", "4", "2", "3"]);
  });

  it("a gateway the list does not name sorts last and keeps file order (the editor adds it to the tail sections on load)", () => {
    const rules = [rule("x", "zz"), rule("y", "gw-a"), rule("z", "ab")];
    expect(canonicalizeRules(rules, ["gw-a"]).map((r) => r.pattern)).toEqual(["y", "x", "z"]);
  });

  it("copies rows — the originals are never touched", () => {
    const rules = [rule("a")];
    const out = canonicalizeRules(rules, ["gw"]);
    expect(out[0]).not.toBe(rules[0]);
  });
});

describe("appendRulesBySection / appendAppsBySection", () => {
  const sections = ["gw-a", "gw-b", "local"];

  it("a new rule lands at the END of its section's block", () => {
    const out = appendRulesBySection([rule("a1", "gw-a"), rule("b1", "gw-b")], sections, [rule("a2", "gw-a")]);
    expect(out.map((r) => [r.pattern, r.gateway])).toEqual([["a1", "gw-a"], ["a2", "gw-a"], ["b1", "gw-b"]]);
  });

  it("a memberless middle section inserts before any LATER section's rows", () => {
    const out = appendRulesBySection([rule("b1", "gw-b")], sections, [rule("l1", "local")]);
    expect(out.map((r) => r.pattern)).toEqual(["b1", "l1"]);
    const out2 = appendRulesBySection([rule("b1", "gw-b")], sections, [rule("x", "gw-a")]);
    expect(out2.map((r) => r.pattern)).toEqual(["x", "b1"]);
  });

  it("several rows append in call order", () => {
    const out = appendRulesBySection([], sections, [rule("p", "local"), rule("q", "local")]);
    expect(out.map((r) => r.pattern)).toEqual(["p", "q"]);
  });

  it("apps use the same insertion and the helpers return NEW arrays", () => {
    const apps = [asg("firefox", "gw-a"), asg("term", "local")];
    const out = appendAppsBySection(apps, sections, [asg("vim", "gw-a")]);
    expect(out.map((a) => a.app)).toEqual(["firefox", "vim", "term"]);
    expect(apps.map((a) => a.app)).toEqual(["firefox", "term"]);
  });
});

describe("wireRules / wireApps / wireOffList", () => {
  it("rules: patterns trimmed, id kept, gateway written per row, no uid", () => {
    const out = wireRules([{ uid: "x", id: "7", pattern: "  a\\.ru  ", gateway: "gw" }]);
    expect(out).toEqual([{ id: "7", pattern: "a\\.ru", gateway: "gw" }]);
  });

  it("apps: trimmed pairs, empty ids dropped, a double assignment keeps its FIRST gateway, uid never sent", () => {
    const out = wireApps([asg(" firefox ", "gw-a"), { uid: "y", app: "  ", gateway: "gw-b" }, asg("firefox", "local")]);
    expect(out).toEqual([{ app: "firefox", gateway: "gw-a" }]);
  });

  it("off-lists: trimmed, deduped, order kept — the empty follow-target id is meaningful", () => {
    expect(wireOffList(["gw-a ", "", "gw-a", "local"])).toEqual(["gw-a", "", "local"]);
  });
});

describe("routing check (POST /api/routing/check)", () => {
  it("body: effective {pattern, gateway} rows in table order, trimmed; no uid", () => {
    const body = routingCheckBody({ exitRules: [rule(" a\\.ru ", "gw-a"), rule("b", "gw-b")], domainOff: [], exitDefault: "gw-a" });
    expect(body.rules).toEqual([{ pattern: "a\\.ru", gateway: "gw-a" }, { pattern: "b", gateway: "gw-b" }]);
    expect(body.domainOff).toBeUndefined();
    expect(body.default).toBe("gw-a");
    expect(body.domain).toBeUndefined();
  });

  it("off gateways ride along only when the draft lists them; a domain trims in", () => {
    const body = routingCheckBody({ exitRules: [], domainOff: ["gw-a", ""], exitDefault: "" }, " www.X.ru ");
    expect(body.domainOff).toEqual(["gw-a", ""]);
    expect(body.domain).toBe("www.X.ru");
    expect(body.default).toBeUndefined();
  });

  it("domainRulesEnabled only ever rides as false — an all-on draft keeps the old body shape", () => {
    expect(routingCheckBody({ exitRules: [], domainOff: [], exitDefault: "", domainRulesEnabled: true }).domainRulesEnabled).toBeUndefined();
    expect(routingCheckBody({ exitRules: [], domainOff: [], exitDefault: "", domainRulesEnabled: false }).domainRulesEnabled).toBe(false);
  });

  it("checkResultLine formats the verdict with gateway labels", () => {
    const gws = [{ nodeId: "gw-a", name: "Alpha" }];
    expect(checkResultLine({ ruleIndex: 2, gateway: "gw-a", candidates: [] }, "gw-a", gws)).toBe("rule #3 → Alpha");
    expect(checkResultLine({ ruleIndex: 0, gateway: "local", candidates: [] }, "", gws)).toBe("rule #1 → this device (direct)");
    expect(checkResultLine({ ruleIndex: null, gateway: null, candidates: [] }, "gw-a", gws)).toBe("no rule → default Alpha");
    expect(checkResultLine({ ruleIndex: null, gateway: null, candidates: [] }, "", gws)).toBe("no rule → auto (first available)");
  });
});

const trafficStore = (over: Partial<Store>): Store => ({ ...initStore(), ...over });

describe("traffic rules dirty tracking (isTrafficDirty / appsEdited / off-list edits)", () => {
  const snapshot: Store["exitSaved"] = {
    rules: [rule("a", "gw-a", "1"), rule("b", "gw-a", "2"), rule("c", "local", "3")],
    apps: [asg("firefox", "gw-a"), asg("term", "local")],
    domainOff: ["gw-a"],
    appOff: [],
  };
  const draft = (over: Partial<Store> = {}): Store =>
    trafficStore({
      exitRules: snapshot.rules.map((r) => ({ ...r, uid: "fresh-" + r.pattern })), // fresh uids, same content
      apps: snapshot.apps.map((a) => ({ ...a, uid: "fresh-" + a.app })),
      domainOff: [...snapshot.domainOff],
      appOff: [...snapshot.appOff],
      exitSaved: snapshot,
      ...over,
    });

  it("clean when only uids differ, apps are listed in another order, or the off-lists differ only in order", () => {
    const s = draft();
    expect(isTrafficDirty(s)).toBe(false);
    expect(isTrafficDirty(draft({ apps: [asg("term", "local"), asg("firefox", "gw-a")] }))).toBe(false); // a SET — order was never meaningful
    expect(isTrafficDirty(draft({ domainOff: ["gw-a", "gw-a"] }))).toBe(false); // an off-list is a SET of gateway ids — a duplicate is the same content
    expect(isAppsPartDirty(draft())).toBe(false);
  });

  it("off-list edits flip both sides of the dirty view", () => {
    expect(isTrafficDirty(draft({ domainOff: [] }))).toBe(true);
    expect(domainOffEdited(draft({ domainOff: ["gw-a"] }))).toBe(false);
    expect(domainOffEdited(draft({ domainOff: ["gw-a", "gw-b"] }))).toBe(true);
    expect(appOffEdited(draft({ appOff: ["gw-b"] }))).toBe(true);
    expect(isAppsPartDirty(draft({ appOff: ["gw-b"] }))).toBe(true);
  });

  it("dirty on a pattern, gateway, rule order, id, or an added / deleted row", () => {
    const s = draft();
    expect(isTrafficDirty(s)).toBe(false);
    expect(isTrafficDirty(draft({ exitRules: [rule("A", "gw-a", "1"), ...snapshot.rules.slice(1).map((r) => ({ ...r, uid: "x" }))] }))).toBe(true); // patterns are case-sensitive regexes
    expect(isTrafficDirty(draft({ exitRules: [{ uid: "n", id: "2", pattern: "b", gateway: "local" }, ...snapshot.rules.slice(0, 1), ...snapshot.rules.slice(2).map((r) => ({ ...r }))] }))).toBe(true); // moved to another section
    expect(isTrafficDirty(draft({ exitRules: [snapshot.rules[1], snapshot.rules[0], snapshot.rules[2]].map((r) => ({ ...r, uid: "x" + r.pattern })) }))).toBe(true); // order IS match priority
    expect(isTrafficDirty(draft({ exitRules: [rule("a", "gw-a", "1"), rule("b", "gw-a", "2"), rule("c", "local", "3"), rule("d", "gw-b", "")] }))).toBe(true);
    expect(isTrafficDirty(draft({ exitRules: [rule("a", "gw-a", "1")] }))).toBe(true);
  });

  it("a domain-only edit is traffic-dirty but NOT app-dirty — the save then omits exitNodes.apps and appOff", () => {
    const s = draft({ exitRules: snapshot.rules.map((r) => ({ ...r, uid: "x" })), appOff: ["gw-b"] }); // appOff IS the app part
    expect(appsEdited(s)).toBe(false);
    const dOnly = draft({ exitRules: [rule("zzz", "gw-a", ""), rule("a", "gw-a", "1"), rule("b", "gw-a", "2"), rule("c", "local", "3")] });
    expect(isTrafficDirty(dOnly)).toBe(true);
    expect(appsEdited(dOnly)).toBe(false);
    expect(appOffEdited(dOnly)).toBe(false);
    expect(isAppsPartDirty(dOnly)).toBe(false);
  });

  it("an app edit marks both views; a gateway move of one app is an edit too", () => {
    const s = draft({ apps: [asg("firefox", "local"), asg("term", "local")] });
    expect(appsEdited(s)).toBe(true);
    expect(isTrafficDirty(s)).toBe(true);
    expect(isAppsPartDirty(s)).toBe(true);
  });
});

describe("activeAppSections / tunnelApps", () => {
  const s = {
    apps: [asg("firefox", "gw-a"), asg("vim", "gw-a"), asg("term", "local"), asg("maps", FOLLOW_TARGET)],
    appOff: ["local"],
  };
  it("folds flat pairs into per-gateway sections, dropping off-listed ones", () => {
    expect(activeAppSections(s)).toEqual([
      { gateway: "gw-a", apps: ["firefox", "vim"] },
      { gateway: FOLLOW_TARGET, apps: ["maps"] },
    ]);
  });
  it("the App rules switch off leaves none", () => {
    expect(activeAppSections({ ...s, appRulesEnabled: false })).toEqual([]);
  });
  it("tunnelApps: every section but the local one, each app once", () => {
    expect(tunnelApps(activeAppSections({ ...s, appOff: [] }))).toEqual(["firefox", "vim", "maps"]); // "local" (this device) carries no tunnel traffic
  });
});

describe("trafficSavedMessage (the one toast after a Traffic rules save)", () => {
  const linux = { name: "Linux", apps: true, localExit: true, appExitNodes: true };
  const macos = { name: "macOS", apps: true, localExit: true, appExitNodes: true, appLocal: false };
  const android = { name: "Android", apps: true, localExit: false, appExitNodes: true };
  const plain = { name: "Windows" };
  const msg = (platform: object | null, exitDefault: string, before: { gateway: string; apps: string[] }[], after: { gateway: string; apps: string[] }[] | null) =>
    trafficSavedMessage({ platform: platform as never, exitDefault, savedAppSections: before, sentAppSections: after });

  it("linux: edits while app rules are on switch new connections live; turning them on / off waits for the next connect", () => {
    expect(msg(linux, "gw", [{ gateway: "gw", apps: ["a"] }], [{ gateway: "gw", apps: ["a", "b"] }])).toBe("traffic rules saved — rules apply live; app rules: new connections switch within a few seconds (open ones stay where they are)");
    expect(msg(linux, "gw", [], [{ gateway: "gw", apps: ["a"] }])).toBe("traffic rules saved — rules apply live; app rules turn on at the next connect");
    expect(msg(linux, "gw", [{ gateway: "gw", apps: ["a"] }], [])).toBe("traffic rules saved — rules apply live; app rules turn off at the next connect");
    expect(msg(linux, "gw", [], [])).toBe("traffic rules saved — rules apply live"); // no app before or after — nothing changes for any connection
    expect(msg(linux, "gw", [{ gateway: "gw", apps: ["a"] }], null)).toBe("traffic rules saved — rules apply live"); // the app part was not sent
  });

  it("macOS: the Linux live wording — on / off waits for the next connect", () => {
    expect(msg(macos, "gw", [{ gateway: "gw", apps: ["a"] }], [{ gateway: "gw", apps: ["a", "b"] }])).toContain("new connections switch within a few seconds");
    expect(msg(macos, "gw", [], [{ gateway: "gw", apps: ["a"] }])).toContain("turn on at the next connect");
  });

  it("android: membership at the next connect, node switches live on 10+; this device + no tunnel app reaches only the mesh", () => {
    expect(msg(android, "gw", [], [{ gateway: "gw", apps: ["a"] }])).toBe("traffic rules saved; app rules apply at the next connect (an app's exit-node switch changes new connections live)");
    expect(msg({ ...android, appExitNodes: false }, "gw", [], [{ gateway: "", apps: ["a"] }])).toBe("traffic rules saved; app rules apply at the next connect");
    expect(msg(android, "local", [{ gateway: "gw", apps: ["a"] }], [])).toBe("traffic rules saved; no app uses the tunnel — the next connect sends every connection through the mesh");
  });

  it("a host without per-destination routing says the rules are kept, not applied", () => {
    expect(msg({ ...plain, localExit: false }, "gw", [], null)).toBe("traffic rules saved");
    expect(msg({ ...plain, localExit: false, apps: true }, "gw", [], [{ gateway: "gw", apps: ["a"] }])).toBe("traffic rules saved; app rules apply at the next connect");
  });
});

describe("traffic rules switches: dirty tracking, off-lists, the effective view", () => {
  const snapshot: Store["exitSaved"] = { rules: [rule("a", "gw-a", "1")], apps: [asg("firefox", "gw-a")], domainOff: [], appOff: [] };
  const st = (over: Partial<Store> = {}): Store =>
    trafficStore({
      exitRules: snapshot.rules.map((r) => ({ ...r })),
      apps: snapshot.apps.map((a) => ({ ...a })),
      exitSaved: snapshot,
      ...over,
    });

  it("a section switch differing from the snapshot is dirty — even with every array reference unchanged (the memo key covers it)", () => {
    const s = st();
    expect(isTrafficDirty(s)).toBe(false);
    expect(isTrafficDirty(st({ appRulesEnabled: false }))).toBe(true);
    expect(isTrafficDirty(st({ domainRulesEnabled: false }))).toBe(true);
    expect(isTrafficDirty(st({ appRulesEnabled: true, domainRulesEnabled: true }))).toBe(false); // absent snapshot flags read as on
  });

  it("routingCheckBody: rules carry their gateway, off gateways ride along, an off draft section adds domainRulesEnabled:false", () => {
    const body = routingCheckBody({ exitRules: [rule("a", "gw-a"), rule("b", "")], domainOff: ["gw-a"], exitDefault: "", domainRulesEnabled: false });
    expect(body.rules).toEqual([{ pattern: "a", gateway: "gw-a" }, { pattern: "b", gateway: "" }]);
    expect(body.domainOff).toEqual(["gw-a"]);
    expect(body.domainRulesEnabled).toBe(false);
  });

  it("activeAppSections: section on AND gateway not off-listed — section off leaves none", () => {
    expect(activeAppSections(st())).toEqual([{ gateway: "gw-a", apps: ["firefox"] }]);
    expect(activeAppSections(st({ appOff: ["gw-a"] }))).toEqual([]);
    expect(activeAppSections(st({ appRulesEnabled: false }))).toEqual([]);
  });

  it("appliedRuleCount: only SAVED rules of gateways that are not off-listed, none while the saved section is off", () => {
    expect(appliedRuleCount({ rules: [rule("a", "gw-a"), rule("b", "gw-b")], domainOff: [] })).toBe(2);
    expect(appliedRuleCount({ rules: [rule("a", "gw-a"), rule("b", "gw-b")], domainOff: ["gw-b"] })).toBe(1);
    expect(appliedRuleCount({ rules: [rule("a", "gw-a")], domainOff: [], domainRulesEnabled: false })).toBe(0);
  });

  it("the next connect and the toast use the effective SAVED view: an off section or off-listed gateway carries no tunnel app", () => {
    const android = { state: "idle" as const, status: "idle", peers: [], platform: { name: "Android", apps: true, localExit: false } };
    const s = { ...initStore(), st: { ...initStore().st, ...android }, exitDefault: "local", exitSaved: { rules: [], apps: [asg("firefox", "")], domainOff: [], appOff: [""] } };
    expect(trafficSavedMessage({ platform: { name: "Android", apps: true, localExit: false } as never, exitDefault: "local", savedAppSections: activeAppSections(s.exitSaved), sentAppSections: activeAppSections(s.exitSaved) }))
      .toContain("sends every connection through the mesh");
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
  // plan #102 dedupe: the line is the DoH warning only — the DNS tab owns the mode/provider words (its plan #92 tests left with them)
  it("hidden while no DoH errors are reported — mode, provider, pins and port print nowhere here (the parameter type no longer even carries them)", () => {
    expect(dnsModeLineView(null)).toBeNull();
    expect(dnsModeLineView({})).toBeNull();
    expect(dnsModeLineView({ doH: { errorCount: 0 } })).toBeNull();
    expect(dnsModeLineView({ doH: null })).toBeNull();
  });

  it("a DoH error is the only content: count + last message, warn set regardless of the error's age", () => {
    expect(dnsModeLineView({ doH: { errorCount: 2, lastErrorMessage: "timeout" } })).toEqual({
      text: "dns: 2 DoH error(s), last: timeout",
      warn: true,
    });
    // the retired 60 s recency gate: the view no longer even reads lastErrorAtUtc — any error count warns (it resets with the session)
    expect(dnsModeLineView({ doH: { errorCount: 1 } })).toEqual({
      text: "dns: 1 DoH error(s), last: ?",
      warn: true,
    });
  });
});

describe("gatewayStatusLine", () => {
  it("an active id not in the live list renders gatewayLabel's 12-char short form, never the raw 64-char hex (plan #92 dedupe)", () => {
    const gone64 = "3f7c1e8a9b2d4c6e0f1a2b3c4d5e6f708192a3b4c5d6e7f8091a2b3c4d5e6f70"; // a real public-key-hex node id
    const gateways = [{ nodeId: "gw1aaaaaaaa", name: "berlin", overlayIp: "10.0.0.9" }];
    const line = gatewayStatusLine({ activeGateway: gone64, gateways });
    expect(line).toBe("routing via 3f7c1e8a9b2d… (?)");
    expect(line).not.toContain(gone64); // the hero/status lines never emit the 64-char token
    expect(gatewayStatusLine({ activeGateway: "gone", gateways })).toBe("routing via gone… (?)"); // short unknown ids get the same form
  });
});

// ---- validateDnsEntry (plan dns-forwarding #135) ------------------------------------------------
// The mirror of IdNet.Core/Dns/DnsForwarderGrammar — the rejection string must stay the server's 400
// wording VERBATIM (the same string C# DnsForwarderGrammar.Error produces; kept in sync by this pin).
const GRAMMAR_400 = (entry: string) =>
  `unknown DNS forwarder '${entry}' — use cloudflare, google, adguard, system, an https URL (http only for a LAN/private address) or an IPv4 address (optionally with :port)`;

describe("validateDnsEntry (plan dns-forwarding #135)", () => {
  it("accepts presets (any case), https URLs and IPv4[:port] entries", () => {
    for (const ok of ["cloudflare", "Google", "ADGUARD", "system", "System", "SYSTEM", "https://dns.example/dns-query", "192.168.1.1", "192.168.1.1:5300", "8.8.8.8:53"]) {
      expect(validateDnsEntry(ok)).toBeNull();
    }
    expect(validateDnsEntry("   ")).toBeNull(); // empty means nothing entered, not invalid
  });

  it("accepts plain-http entries only to private destinations (plan #221)", () => {
    for (const ok of ["http://192.168.1.10:8053/dns-query", "http://10.0.0.5/dns-query", "http://100.64.0.1/dns-query", "http://127.0.0.1:8053/dns-query", "http://169.254.1.1/dns-query", "http://localhost:8053/dns-query", "http://LOCALHOST/dns-query", "http://[::1]:8053/dns-query"]) {
      expect(validateDnsEntry(ok)).toBeNull();
    }
    for (const bad of ["http://203.0.113.53/dns-query", "http://8.8.8.8/dns-query", "http://2001:4860:4860::8888/dns-query", "http://100.128.0.1/dns-query", "http://172.32.0.1/dns-query", "http://LOCAL.example/dns-query"]) {
      expect(validateDnsEntry(bad)).toBe(GRAMMAR_400(bad));
    }
  });

  it("rejects hostnames and loopback with the server's 400 wording verbatim", () => {
    expect(validateDnsEntry("dns.example.com")).toBe(GRAMMAR_400("dns.example.com"));
    expect(validateDnsEntry("127.0.0.1")).toBe(GRAMMAR_400("127.0.0.1"));
    expect(validateDnsEntry("127.0.0.1:5353")).toBe(GRAMMAR_400("127.0.0.1:5353"));
    expect(validateDnsEntry("0.0.0.0")).toBe(GRAMMAR_400("0.0.0.0"));
    expect(validateDnsEntry("10.1")).toBe(GRAMMAR_400("10.1")); // no abbreviated addresses
    expect(validateDnsEntry("1.2.3.4:0")).toBe(GRAMMAR_400("1.2.3.4:0"));
    expect(validateDnsEntry("1.2.3.4:65536")).toBe(GRAMMAR_400("1.2.3.4:65536"));
    expect(validateDnsEntry("1.2.3.4:")).toBe(GRAMMAR_400("1.2.3.4:"));
    expect(validateDnsEntry("http://clear.example")).toBe(GRAMMAR_400("http://clear.example"));
  });

  it("reproduces the exact C# grammar text (pinned here, lives in DnsForwarderGrammar.cs)", () => {
    expect(validateDnsEntry("dns.example.com")).toBe(
      "unknown DNS forwarder 'dns.example.com' — use cloudflare, google, adguard, system, an https URL (http only for a LAN/private address) or an IPv4 address (optionally with :port)",
    );
  });

  it("dnsEntryTransport classifies the row chip by shape", () => {
    expect(dnsEntryTransport("cloudflare")).toBe("DoH");
    expect(dnsEntryTransport("https://dns.google/dns-query")).toBe("DoH");
    expect(dnsEntryTransport("192.168.1.1")).toBe("DNS");
    expect(dnsEntryTransport("192.168.1.1:5300")).toBe("DNS");
    expect(dnsEntryTransport("system")).toBe("DNS"); // plan system-dns #167: the alias expands to plain servers
    expect(dnsEntryTransport("System")).toBe("DNS");
  });
});

// ---- stampOlder (issue #271: the header staleness flag's only judgement) ----------------------
describe("stampOlder (strict newer/equal/older over dot-separated numeric stamps)", () => {
  it("older stamp vs newer server stamp — and the strict reverse", () => {
    expect(stampOlder("2026.11.16.001945", "2026.11.18.222915")).toBe(true); // the #271 field case, three days behind
    expect(stampOlder("2026.11.18.222915", "2026.11.16.001945")).toBe(false); // a client NEWER than its server never flags
  });

  it("equal stamps are never older — either way", () => {
    expect(stampOlder("2026.11.18.222915", "2026.11.18.222915")).toBe(false);
  });

  it("segments compare NUMERICALLY, not lexicographically", () => {
    expect(stampOlder("2026.9.1", "2026.10.1")).toBe(true); // "9" < "10" as numbers; lexicographically this is false
    expect(stampOlder("2026.11.16.099999", "2026.11.16.100000")).toBe(true); // leading-zero segments stay numeric
    expect(stampOlder("2026.11.9.1", "2026.11.10.1")).toBe(true);
  });

  it("prefix-wise: a stamp that runs out while matching is the older one", () => {
    expect(stampOlder("2026.11.16", "2026.11.16.001945")).toBe(true);
    expect(stampOlder("2026.11.16.001945", "2026.11.16")).toBe(false);
    expect(stampOlder("2026.11.16.001945", "2026.11.16.001945")).toBe(false);
  });

  it("dev stamps are not comparable — the flag stays silent, never lies", () => {
    expect(stampOlder("2026.10.26-9f8e7d", "2026.11.18.222915")).toBe(false);
    expect(stampOlder("2026.11.18.222915", "2026.10.26-9f8e7d")).toBe(false);
    expect(stampOlder("2026.10.20-1a2b3c", "2026.10.24-55aa01")).toBe(false); // two dev builds: equal prefix, silent
  });

  it("a missing or empty stamp on either side never flags", () => {
    for (const bad of [null, undefined, "", "   "]) {
      expect(stampOlder(bad, "2026.11.18.222915")).toBe(false); // no serverVersion yet (never connected) — no false alarm
      expect(stampOlder("2026.11.16.001945", bad)).toBe(false);
      expect(stampOlder(bad, bad)).toBe(false);
    }
  });

  it("any junk segment poisons the pair in both directions", () => {
    expect(stampOlder("2026.11.16.rc1", "2026.11.18.222915")).toBe(false);
    expect(stampOlder("2026.11.16.", "2026.11.18.222915")).toBe(false); // an empty segment is junk, not 0
    expect(stampOlder("v2026.11.16.001945", "2026.11.18.222915")).toBe(false); // the header adds the v — the store value never carries it
  });
});
