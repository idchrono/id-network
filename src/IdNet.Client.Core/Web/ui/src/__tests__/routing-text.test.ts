// The text mode's grammar (issue #366), pinned in both directions against the pure module:
// - the round-trip PROPERTY the spec asks for: for every demo fixture table (all three postures × every platform
//   seed), parse(serialize(t)) equals t — order, kind, match, action, node, enabled, plus the Default;
// - every error case in the spec's exact wording (the order law, unknown node, kind/match/regex/CIDR
//   shapes, the column-0 contract), each on its 1-based line;
// - node target resolution: case-insensitive name → id, all-hex token → the id itself (offline nodes stay id-stable),
//   `auto` → no node (the editor's not-picked-yet gateway row round-trips), else the unknown-node error;
// - serialization: header comments, the `default` line, `this device` leading, repeated targets opening new sections
//   (first-match-wins survives), ids for unknown nodes, reserved-word names written as ids, "- " for disabled rows.
import { afterEach, describe, expect, it } from "vitest";
import { createDemoState } from "../../demo/fixtures";
import { parseRoutingText, serializeRoutingTable } from "../pages/routing/routingText";
import type { Rule, WireRule } from "../types";

const GW = [
  { nodeId: "aabbccdd00112233", name: "frankfurt" },
  { nodeId: "112233aabbccdd00", name: "amsterdam" },
];

const row = (kind: WireRule["kind"], match: string, action: WireRule["action"], nodeId: string | null = null, enabled = true): WireRule => ({ id: "", kind, match, action, nodeId, enabled });
const draft = (rules: WireRule[]): Rule[] => rules.map((r, i) => ({ ...r, uid: "u" + i }));
// the six fields the round trip must preserve (ids are NOT in the text — the store's rules-replace carries the saved
// snapshot's id back for each content-equal row; only a genuinely new row is minted at save)
const shape = (rs: { kind: string; match: string; action: string; nodeId: string | null; enabled: boolean }[]) => rs.map((r) => [r.kind, r.match, r.action, r.nodeId ?? "", r.enabled]);

describe("the round-trip property over the demo fixture tables (issue #366 AC)", () => {
  const saved = process.env.IDNET_UI_DEMO_TABLE;
  afterEach(() => {
    if (saved === undefined) delete process.env.IDNET_UI_DEMO_TABLE;
    else process.env.IDNET_UI_DEMO_TABLE = saved;
  });

  it("parse(serialize(t)) equals t for every demo table posture and platform — order, kind, match, action, node, enabled", () => {
    for (const tableKey of ["empty", "blacklist", "whitelist"] as const) {
      for (const platformKey of ["linux", "linux-v1", "android9", "macos", "windows"]) {
        process.env.IDNET_UI_DEMO_TABLE = tableKey;
        const demo = createDemoState(platformKey);
        const rules = draft((demo.routing.rules ?? []) as WireRule[]);
        const gateways = demo.st.gateways ?? [];
        const def = demo.routing.default ?? ""; // the whitelist posture's `block`, the others' auto
        const text = serializeRoutingTable(rules, def, gateways);
        const res = parseRoutingText(text, gateways);
        expect(res.errors, `${tableKey}/${platformKey}`).toEqual([]);
        expect(res.rows.map((r) => [r.kind, r.match, r.action, r.nodeId ?? "", r.enabled])).toEqual(shape(rules));
        expect(res.default, `${tableKey}/${platformKey} default`).toBe(def);
      }
    }
  });

  it("the offline Warsaw exit round-trips BY ID — the demo's gateway list carries only online nodes", () => {
    process.env.IDNET_UI_DEMO_TABLE = "blacklist";
    const demo = createDemoState("linux");
    const gateways = demo.st.gateways ?? [];
    const rules = draft((demo.routing.rules ?? []) as WireRule[]);
    const offline = rules.find((r) => r.nodeId && !gateways.some((g) => g.nodeId === r.nodeId))!;
    expect(offline.id).toBe("o1"); // sanity: the fixture's offline-gateway row exists
    const text = serializeRoutingTable(rules, "", gateways);
    expect(text).toContain(`node ${offline.nodeId}`); // written as the id — the name is unknown while the node is away
    const res = parseRoutingText(text, gateways);
    expect(res.errors).toEqual([]);
    expect(res.rows.find((r) => r.match === offline.match)!.nodeId).toBe(offline.nodeId); // resolved back to the same id
  });
});

describe("parse errors — the spec's exact wording, on the row's line", () => {
  it("an ip row under a node section parses — issue #622 lifted the ban, the row rides the node", () => {
    const res = parseRoutingText("node frankfurt\n  ip 10.0.0.0/8\n", GW);
    expect(res.ok).toBe(true);
    expect(res.errors).toEqual([]);
    expect(res.rows).toEqual([{ line: 2, kind: "ip", match: "10.0.0.0/8", action: "gateway", nodeId: "aabbccdd00112233", enabled: true }]);
  });

  it("a `this device` section after a flow section — the order law, mirroring the store's wording", () => {
    // the app row under it stays valid in the still-open node section, so the order law is the ONLY error
    const res = parseRoutingText("node frankfurt\n  app org.telegram.messenger\nthis device\n  app org.x\n", GW);
    expect(res.ok).toBe(false);
    expect(res.errors).toEqual([
      { line: 3, message: 'a "this device" row must come before every flow row — the OS carves local routes before the tunnel, so this row would never win' },
    ]);
  });

  it("a SECOND `this device` section is the same error — the local rows are one leading band", () => {
    const res = parseRoutingText("this device\n  ip 10.0.0.0/8\nthis device\n  app org.x\n", GW);
    expect(res.errors).toEqual([{ line: 3, message: 'a "this device" row must come before every flow row — the OS carves local routes before the tunnel, so this row would never win' }]);
  });

  it("an unknown node name — the resolution hint in the error", () => {
    expect(parseRoutingText("node nowhere\n", GW).errors).toEqual([{ line: 1, message: 'unknown node "nowhere" — use a name from the exit-node list or the node\'s id' }]);
    expect(parseRoutingText("default nowhere\n", GW).errors).toEqual([{ line: 1, message: 'unknown node "nowhere" — use a name from the exit-node list or the node\'s id' }]);
  });

  it("a `node` section without a target, and a `default` without a value", () => {
    expect(parseRoutingText("node\n", GW).errors).toEqual([{ line: 1, message: 'a "node" section needs a target — a node name or id' }]);
    expect(parseRoutingText("default\n", GW).errors).toEqual([{ line: 1, message: "default needs auto, local, block or a node name or id" }]);
  });

  it("a row outside any section, and a row of an unknown kind", () => {
    expect(parseRoutingText("  app org.x\n", GW).errors).toEqual([{ line: 1, message: 'a row needs a section above it — "this device", "node <name>" or "block"' }]);
    expect(parseRoutingText("block\n  fax org.x\n", GW).errors).toEqual([{ line: 2, message: "kind must be app, domain or ip" }]);
  });

  it("an empty match — the neighbour's wording", () => {
    expect(parseRoutingText("block\n  app\n", GW).errors).toEqual([{ line: 2, message: "the match must not be empty" }]);
    expect(parseRoutingText("block\n  domain   \n", GW).errors).toEqual([{ line: 2, message: "the match must not be empty" }]);
  });

  it("a domain regex that does not compile — JS's own answer, in the bad-regex shape", () => {
    const res = parseRoutingText("block\n  domain (unclosed\n", GW);
    expect(res.ok).toBe(false);
    expect(res.errors[0]!.line).toBe(2);
    expect(res.errors[0]!.message).toMatch(/^bad regex '\(unclosed'/);
  });

  it("an ip row that is not an IPv4 CIDR — the expected form in the error", () => {
    for (const bad of ["10.0.0.0/33", "999.1.1.1/8", "10.0.0.1", "example.com", "192.168.050.0/24", "010.0.0.0/8"]) {
      const res = parseRoutingText(`block\n  ip ${bad}\n`, GW);
      expect(res.errors, bad).toEqual([{ line: 2, message: `'${bad}' is not a valid IPv4 CIDR — expected form 'a.b.c.d/prefix'` }]);
    }
  });

  it("column 0 takes only `default …`, a section, a comment or a blank line", () => {
    expect(parseRoutingText("hello\n", GW).errors).toEqual([
      { line: 1, message: 'column 0 takes "default …", a section ("this device" / "node <name>" / "block"), a comment (#) or a blank line' },
    ]);
    // a retired sub-word is not a section either
    expect(parseRoutingText("direct\n  app org.x\n", GW).errors).toHaveLength(2); // the word + its row (no section open)
  });

  it("errors collect across the whole text, each on its own line", () => {
    // line 1: unknown node (its section never opens); line 3 + 4 sit under `block` and fail on their own shapes
    const res = parseRoutingText("node nowhere\nblock\n  app org.x\n  ip 1.2.3.4/33\n", GW);
    expect(res.errors.map((e) => e.line)).toEqual([1, 4]);
  });
});

describe("node target resolution", () => {
  it("a case-insensitive name match wins and resolves to the gateway's id", () => {
    const res = parseRoutingText("node FRANKFURT\n  app org.x\n", GW);
    expect(res.ok).toBe(true);
    expect(res.rows[0]).toMatchObject({ nodeId: "aabbccdd00112233", action: "gateway" });
  });

  it("an all-hex token stands for the id itself — folded to lowercase like the store folds ids", () => {
    const res = parseRoutingText("node 00FFAABB\n  app org.x\n", GW);
    expect(res.ok).toBe(true);
    expect(res.rows[0]!.nodeId).toBe("00ffaabb");
  });

  it("`auto` reads as no node — the editor's not-picked-yet gateway row round-trips", () => {
    const res = parseRoutingText("node auto\n  app org.x\n", GW);
    expect(res.ok).toBe(true);
    expect(res.rows[0]).toMatchObject({ action: "gateway", nodeId: null });
    // and the draft it mirrors serializes back to the same word
    const text = serializeRoutingTable(draft([row("app", "org.x", "gateway", null)]), "", GW);
    expect(text).toContain("node auto");
  });

  it("a repeated target opens a NEW section — first-match-wins precedence survives the round trip", () => {
    const rules = draft([row("app", "org.a", "gateway", "aabbccdd00112233"), row("app", "org.b", "gateway", "112233aabbccdd00"), row("app", "org.c", "gateway", "aabbccdd00112233")]);
    const text = serializeRoutingTable(rules, "", GW);
    expect(text.match(/^node /gm)).toHaveLength(3); // three sections for two gateways
    const res = parseRoutingText(text, GW);
    expect(res.errors).toEqual([]);
    expect(shape(res.rows)).toEqual(shape(rules));
  });
});

describe("the default line", () => {
  it("auto reads as unset; local and block ride as-is; a node word resolves to its id", () => {
    expect(parseRoutingText("default auto\n", GW).default).toBe("");
    expect(parseRoutingText("default local\n", GW).default).toBe("local");
    expect(parseRoutingText("default block\n", GW).default).toBe("block");
    expect(parseRoutingText("default amsterdam\n", GW).default).toBe("112233aabbccdd00");
    expect(parseRoutingText("default 00ff\n", GW).default).toBe("00ff");
  });

  it("serialize writes the Default in the same words — name when known, id otherwise, auto when unset", () => {
    const rules = draft([]);
    expect(serializeRoutingTable(rules, "", GW)).toContain("default auto\n");
    expect(serializeRoutingTable(rules, "local", GW)).toContain("default local\n");
    expect(serializeRoutingTable(rules, "block", GW)).toContain("default block\n");
    expect(serializeRoutingTable(rules, "aabbccdd00112233", GW)).toContain("default frankfurt\n");
    expect(serializeRoutingTable(rules, "deadbeef", GW)).toContain("default deadbeef\n"); // an offline node: its id
  });
});

describe("serializeRoutingTable — the grouped text itself", () => {
  it("an empty table is the header comments and the auto Default — nothing else", () => {
    const text = serializeRoutingTable([], "", GW);
    expect(text).toBe(
      "# Traffic rules — one ordered table: first match wins, top to bottom.\n" +
        '# Sections: "this device" (out without the tunnel) · "node <name|id>" (through an\n' +
        '# exit node) · "block" (refused). Rows: app <id> | domain <regex> | ip <cidr>,\n' +
        '# prefixed "- " to keep a row stored but off. Whole lines starting with # are comments.\n' +
        "\n" +
        "default auto\n",
    );
  });

  it("`this device` leads, flow rows follow in table order, disabled rows wear the \"- \" prefix", () => {
    const rules = draft([
      row("ip", "192.168.1.0/24", "local"),
      row("app", "org.mozilla.firefox", "local", null, false),
      row("domain", "a\\.com", "gateway", "aabbccdd00112233"),
      row("domain", "ads\\.example", "block"),
    ]);
    const text = serializeRoutingTable(rules, "", GW);
    expect(text).toContain("this device\n  ip 192.168.1.0/24\n  - app org.mozilla.firefox\n");
    expect(text.indexOf("this device")).toBeLessThan(text.indexOf("node frankfurt"));
    expect(text.indexOf("node frankfurt")).toBeLessThan(text.indexOf("block\n"));
    expect(text).toContain("block\n  domain ads\\.example\n");
  });

  it("a node the gateway list does not know is written as its id — offline nodes stay id-stable", () => {
    const rules = draft([row("app", "org.x", "gateway", "00ff1122")]);
    expect(serializeRoutingTable(rules, "", GW)).toContain("node 00ff1122\n  app org.x\n");
  });

  it("a node literally named a reserved word serializes BY ID — the text never grows an ambiguous word", () => {
    const reserved = [{ nodeId: "beef01", name: "block" }];
    const rules = draft([row("app", "org.x", "gateway", "beef01")]);
    const text = serializeRoutingTable(rules, "", reserved);
    expect(text).toContain("node beef01\n");
    expect(text).not.toContain("node block\n");
    // and it parses back to the same id (the hex fallback, not the block section)
    const res = parseRoutingText(text, reserved);
    expect(res.errors).toEqual([]);
    expect(res.rows[0]).toMatchObject({ action: "gateway", nodeId: "beef01" });
  });

  it("comments and blank lines in the INPUT are ignored — whole lines only, never inline", () => {
    const text = "# a comment\n\n  # an indented comment\ndefault auto\n\nthis device\n  # not a row either\n  app org.x # the hash is part of the match\n";
    const res = parseRoutingText(text, GW);
    expect(res.ok).toBe(true);
    expect(res.rows).toHaveLength(1);
    expect(res.rows[0]!.match).toBe("org.x # the hash is part of the match"); // no inline comments — a domain regex may contain #
  });
});
