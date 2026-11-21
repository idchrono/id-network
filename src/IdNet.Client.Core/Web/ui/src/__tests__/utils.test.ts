// Characterization tests for the pure helpers — they pin CURRENT behavior so later refactors have a safety net.
import { describe, expect, it } from "vitest";
import type { AccessRule, CapturedDomain, Rule } from "../types";
import {
  ALL_NODES,
  capturedFamilies,
  checkResultLine,
  compareFamilies,
  compareMembers,
  dnsEntryTransport,
  dnsModeLineView,
  fmtDur,
  gatewayStatusLine,
  isRuled,
  localEnd,
  normalizeRules,
  observedRowCount,
  parsePortSpecs,
  peerDefaultAction,
  routingCheckBody,
  ruleKey,
  rulePatternSet,
  sortVisibleFamilies,
  stampOlder,
  trafficSavedMessage,
  unmatchedTargetLabel,
  validateDnsEntry,
  visibleFamilies,
} from "../utils";
import { fmtBytes } from "@idnet/ui";

// a row of the one table (plan one-routing-table #283) — uid defaults off the match so cases can name rows
const trow = (kind: Rule["kind"], match: string, action: Rule["action"], nodeId: string | null = null): Rule => ({ uid: "u-" + match, id: "", kind, match, action, nodeId, enabled: true });
const acc = (nodeId: string, action: "allow" | "block", ports?: { start: number; end: number }[]): AccessRule => ({ id: nodeId + action, nodeId, action, ports });
const cd = (domain: string, domainGroup: string): CapturedDomain => ({
  domain, count: 1, firstSeenUtc: "", lastSeenUtc: "", suggestedPattern: domain, domainGroup, groupSuggestedPattern: "*." + domainGroup,
});

// ---- the one ordered rule table (plan one-routing-table #283) ---------------------------------------------------

describe("localEnd / normalizeRules — the Direct boundary as a pure law", () => {
  it("localEnd is the length of the leading run of local rows", () => {
    expect(localEnd([trow("ip", "a/24", "local"), trow("ip", "b/16", "local"), trow("domain", "x.com", "gateway", "g"), trow("domain", "y", "block")])).toBe(2);
    expect(localEnd([])).toBe(0);
    expect(localEnd([trow("domain", "x.com", "gateway", "g")])).toBe(0);
    expect(localEnd([trow("ip", "a/24", "local")])).toBe(1);
  });

  it("normalizeRules puts every local row first, both groups keeping their relative order; a normal table only copies", () => {
    const r = normalizeRules([trow("domain", "x.com", "gateway", "g"), trow("ip", "a/24", "local"), trow("domain", "blk", "block"), trow("ip", "b/16", "local")]);
    expect(r.map((x) => x.match)).toEqual(["a/24", "b/16", "x.com", "blk"]);
    const clean = [trow("ip", "a/24", "local"), trow("domain", "x.com", "block")];
    const same = normalizeRules(clean);
    expect(same.map((x) => x.match)).toEqual(["a/24", "x.com"]);
    expect(same).not.toBe(clean); // a fresh array — callers may hand it to the store
    expect(normalizeRules([]).length).toBe(0);
  });

  it("ruleKey is the row's identity minus its id — trimmed, so a minted id can find its draft row", () => {
    expect(ruleKey({ kind: "domain", match: "  a.com  ", action: "gateway", nodeId: "g" })).toBe(ruleKey({ kind: "domain", match: "a.com", action: "gateway", nodeId: "g" }));
    expect(ruleKey({ kind: "domain", match: "a.com", action: "gateway", nodeId: "g" })).not.toBe(ruleKey({ kind: "domain", match: "a.com", action: "local", nodeId: "g" })); // action is part of what a row IS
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

describe("observedRowCount (the DNS capture's derived reason)", () => {
  it("counts only ENABLED DOMAIN rows of the SAVED table", () => {
    const saved = {
      rules: [
        { ...trow("domain", "a", "gateway", "g"), id: "1" },
        { ...trow("domain", "b", "gateway", "g"), id: "2", enabled: false },
        { ...trow("ip", "c", "local"), id: "3" },
        { ...trow("app", "d", "gateway", "g"), id: "4" },
      ],
    };
    expect(observedRowCount(saved)).toBe(1);
    expect(observedRowCount({ rules: [] })).toBe(0);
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

  it("ruled = exact equality with a working-set DOMAIN row's pattern (trimmed), empty never ruled", () => {
    const set = rulePatternSet([{ kind: "domain", match: " g:x.com " }, { kind: "domain", match: "p:a.y.com" }, { kind: "domain", match: "" }, { kind: "ip", match: "g:x.com" }]); // ip/app rows never rule a capture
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
