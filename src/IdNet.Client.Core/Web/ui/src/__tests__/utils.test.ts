// Characterization tests for the pure helpers — they pin CURRENT behavior so later refactors have a safety net.
import { describe, expect, it } from "vitest";
import type { Rule } from "../types";
import {
  capacityVerdict,
  checkResultLine,
  fmtDur,
  gatewayStatusLine,
  normalizeRules,
  routingCheckBody,
  sectionize,
  stampOlder,
  trafficSavedMessage,
  unmatchedTargetLabel,
} from "../utils";
import { fmtBytes } from "@idnet/ui";

// a row of the one table (plan one-routing-table #283) — uid defaults off the match so cases can name rows
const trow = (kind: Rule["kind"], match: string, action: Rule["action"], nodeId: string | null = null): Rule => ({ uid: "u-" + match, id: "", kind, match, action, nodeId, enabled: true });

// ---- the one ordered rule table (plan one-routing-table #283) ---------------------------------------------------

describe("normalizeRules — the Direct boundary as a pure law", () => {
  it("normalizeRules puts every local row first, both groups keeping their relative order; a normal table only copies", () => {
    const r = normalizeRules([trow("domain", "x.com", "gateway", "g"), trow("ip", "a/24", "local"), trow("domain", "blk", "block"), trow("ip", "b/16", "local")]);
    expect(r.map((x) => x.match)).toEqual(["a/24", "b/16", "x.com", "blk"]);
    const clean = [trow("ip", "a/24", "local"), trow("domain", "x.com", "block")];
    const same = normalizeRules(clean);
    expect(same.map((x) => x.match)).toEqual(["a/24", "x.com"]);
    expect(same).not.toBe(clean); // a fresh array — callers may hand it to the store
    expect(normalizeRules([]).length).toBe(0);
  });
});

// ---- the table's display grouping (issue #368) -------------------------------------------------------------------

describe("sectionize — contiguous (action, nodeId) runs, order preserved", () => {
  it("an empty table has no sections", () => {
    expect(sectionize([])).toEqual([]);
  });

  it("the leading local run is one section; a repeated target opens a new one — rows are never merged or reordered", () => {
    const rules = [
      trow("ip", "a/24", "local"),
      trow("ip", "b/16", "local"),
      trow("domain", "x.com", "gateway", "g1"),
      trow("domain", "y.com", "gateway", "g2"),
      trow("domain", "z.com", "gateway", "g1"), // a second run of g1 — its own section
      trow("domain", "blk", "block"),
    ];
    const secs = sectionize(rules);
    expect(secs.map((s) => s.key)).toEqual(["local", "node:g1", "node:g2", "node:g1", "block"]);
    expect(secs.map((s) => s.action)).toEqual(["local", "gateway", "gateway", "gateway", "block"]);
    expect(secs[0]!.rows.map((r) => r.match)).toEqual(["a/24", "b/16"]);
    expect(secs[2]!.nodeId).toBe("g2");
    expect(secs[3]!.nodeId).toBe("g1");
    expect(secs[3]!.rows.map((r) => r.match)).toEqual(["z.com"]);
    expect(secs.flatMap((s) => s.rows)).toEqual(rules); // the flat order stands — the bands never reorder it
  });

  it("a gateway row with no node picked is its own `auto` section", () => {
    const secs = sectionize([trow("domain", "x.com", "gateway", null)]);
    expect(secs.map((s) => s.key)).toEqual(["node:auto"]);
    expect(secs[0]!.nodeId).toBeNull();
    expect(secs[0]!.action).toBe("gateway");
  });

  it("non-adjacent rows of one node stay in separate sections; adjacent same-node rows share one", () => {
    const rules = [trow("domain", "a", "gateway", "g1"), trow("domain", "b", "block"), trow("domain", "c", "gateway", "g1")];
    expect(sectionize(rules).map((s) => s.key)).toEqual(["node:g1", "block", "node:g1"]);
  });

  it("non-gateway rows carry no nodeId; adjacent block rows share one section", () => {
    const secs = sectionize([trow("ip", "a/24", "local"), trow("domain", "x", "block"), trow("domain", "y", "block")]);
    expect(secs.map((s) => s.key)).toEqual(["local", "block"]);
    expect(secs[0]!.nodeId).toBeNull();
    expect(secs[1]!.nodeId).toBeNull();
    expect(secs[1]!.rows).toHaveLength(2);
  });
});

describe("capacityVerdict — the draft's distance to the host's slot count (spec #370)", () => {
  // the law it mirrors: AppGatewaySlots.NodesOf over AppRoutes.FromRules — distinct, non-empty, non-local node ids
  // across ENABLED app→gateway rows; the band it feeds is advisory and never gates Save.
  const arow = (nodeId: string | null, over: Partial<Rule> = {}): Rule => ({ uid: "u-" + (nodeId ?? "none"), id: "", kind: "app", match: "org.example." + (nodeId ?? "none"), action: "gateway", nodeId, enabled: true, ...over });
  const distinct = (n: number) => Array.from({ length: n }, (_, i) => arow("node-" + String(i).padStart(2, "0")));

  it("16 distinct node ids across enabled app→gateway rows with slots=15 cross by one", () => {
    expect(capacityVerdict(distinct(16), 15)).toEqual({ exceeded: 1, max: 15 });
    expect(capacityVerdict(distinct(18), 15)).toEqual({ exceeded: 3, max: 15 });
  });

  it("the same node named twice counts once — 15 distinct stay within the ceiling, a 16th distinct crosses", () => {
    expect(capacityVerdict([...distinct(15), arow("node-00")], 15)).toBeNull();
    expect(capacityVerdict([...distinct(15), arow("node-15")], 15)).toEqual({ exceeded: 1, max: 15 });
  });

  it("disabled rows, local/block actions, empty node ids and domain/ip rows are not counted", () => {
    const rules: Rule[] = [
      ...distinct(15),
      arow("node-15", { enabled: false }), // disabled — kept and edited, never matches
      arow(null), // no node picked — nothing to slot
      arow("node-16", { action: "local", nodeId: null }), // a direct app row takes no slot
      arow("node-17", { action: "block", nodeId: null }), // a refused app row takes no slot
      { uid: "u-d", id: "", kind: "domain", match: "a\\.com", action: "gateway", nodeId: "node-18", enabled: true }, // domain rows ride the domain rules, not slots
      { uid: "u-i", id: "", kind: "ip", match: "10.0.0.0/8", action: "local", nodeId: null, enabled: true },
    ];
    expect(capacityVerdict(rules, 15)).toBeNull();
  });

  it("the \"local\" sentinel never takes a slot (NodesOf's Gateway.Local law)", () => {
    expect(capacityVerdict([...distinct(15), arow("local")], 15)).toBeNull();
  });

  it("slots=null — the host has no slot mechanism — answers null however big the draft is", () => {
    expect(capacityVerdict(distinct(40), null)).toBeNull();
    expect(capacityVerdict(distinct(40), undefined)).toBeNull();
  });
});

describe("routing check body + the result line (POST /api/routing/check)", () => {
  it("body: draft table in order, default omitted while auto, app/domain/ip trimmed in", () => {
    const st = { rules: [trow("domain", "a\\.com", "gateway", "gw1")], exitDefault: "" };
    expect(routingCheckBody(st, { domain: "  a.example  ", ip: "  " })).toEqual({ rules: [{ id: "", kind: "domain", match: "a\\.com", action: "gateway", nodeId: "gw1", enabled: true }], domain: "a.example" });
    const withDef = routingCheckBody({ ...st, exitDefault: "block" }, { app: " firefox.desktop " });
    expect(withDef.default).toBe("block");
    expect(withDef.app).toBe("firefox.desktop");
  });

  it("the result line counts rows from ONE like the server's “row #N” wording; the fall-through speaks the Default's words", () => {
    const gws = [{ nodeId: "gw1", name: "frankfurt" }];
    expect(checkResultLine({ rowIndex: 2, action: "gateway", nodeId: "gw1" }, "", gws)).toBe("row #3 → frankfurt");
    expect(checkResultLine({ rowIndex: 0, action: "local", nodeId: null }, "", gws)).toBe("row #1 → this device (direct)");
    expect(checkResultLine({ rowIndex: 1, action: "block", nodeId: null }, "", gws)).toBe("row #2 → blocked");
    expect(checkResultLine({ rowIndex: null, action: "auto", nodeId: null }, "", gws)).toBe("no row → auto (first available)");
    expect(checkResultLine({ rowIndex: null, action: "block", nodeId: null }, "block", gws)).toBe("no row → block — refuse");
    expect(unmatchedTargetLabel("gw1", gws)).toBe("frankfurt");
  });
});

describe("trafficSavedMessage (the one toast after a table save)", () => {
  it("live here — and the next connect where the engine cannot apply per destination", () => {
    expect(trafficSavedMessage({ name: "Linux", apps: true, localExit: true, appExitNodes: true })).toBe("routing table saved — rows apply live");
    expect(trafficSavedMessage({ name: "macOS", apps: true, localExit: true, appExitNodes: true })).toBe("routing table saved — rows apply live");
    expect(trafficSavedMessage({ name: "Android", apps: true, localExit: false, appExitNodes: true })).toBe("routing table saved — applies at the next connect");
    expect(trafficSavedMessage(null)).toBe("routing table saved — rows apply live"); // platform unknown — say the desktop truth, like the flag's absence before
  });
});

// #361: the peerDefaultAction and parsePortSpecs suites left with the per-peer access rules — every port to
// every peer is open, there is no rule state left to predict.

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
