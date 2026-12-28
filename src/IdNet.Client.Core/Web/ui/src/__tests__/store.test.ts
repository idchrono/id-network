// Characterization tests for the store reducer — they pin CURRENT behavior so later refactors have a safety net.
import { beforeEach, describe, expect, it } from "vitest";
import { initStore, reducer, type Store } from "../store";
import type { PeerInfo, Rule, StateFrame } from "../types";
import { isTrafficDirty, wireRules } from "../utils";

// plan one-routing-table #283: one ordered rule table — the uid defaults off the id + match so expectations can name a row
const rule = (kind: Rule["kind"], match: string, action: Rule["action"], nodeId: string | null = null, id = "", enabled = true): Rule => ({
  uid: "u-" + (id || match),
  id,
  kind,
  match,
  action,
  nodeId,
  enabled,
});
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

describe("routing rules table (plan one-routing-table #283)", () => {
  const base = () =>
    store({
      st: gws(["gwA", "gwB"]),
      rules: [rule("ip", "192.168.1.0/24", "local", null, "d1"), rule("domain", "a.com", "gateway", "gwA", "r1"), rule("domain", "ads.example", "block", null, "r2")],
      exitSaved: { rules: [] as Rule[], default: "" },
    });

  it("rule-add drops an ip row at the END of the Direct prefix and an app/domain row at the very END", () => {
    const s = reducer(base(), { type: "rule-add", kind: "ip" });
    expect(s.rules.map((r) => r.action)).toEqual(["local", "local", "gateway", "block"]); // the ip row joined Direct, not the flow rows
    const ip = s.rules[1];
    expect(ip).toMatchObject({ id: "", kind: "ip", match: "", action: "local", nodeId: null, enabled: true }); // opens EMPTY — the user types the CIDR
    const s2 = reducer(base(), { type: "rule-add", kind: "app", match: "firefox.desktop" }); // the inventory picker hands the id in
    expect(s2.rules[3]).toMatchObject({ id: "", kind: "app", match: "firefox.desktop", action: "gateway", nodeId: null }); // auto node until picked
    expect(base().rules.length).toBe(3); // input untouched
  });

  it("rule-update patches in place; an ip row may take a gateway action (issue #622)", () => {
    const s = reducer(base(), { type: "rule-update", uid: "u-r1", patch: { match: "b.com" } });
    expect(s.rules.map((r) => r.match)).toEqual(["192.168.1.0/24", "b.com", "ads.example"]); // order kept — a plain edit never re-sorts
    const flipped = reducer(s, { type: "rule-update", uid: "u-r1", patch: { action: "local" } });
    expect(flipped.rules.map((r) => r.id)).toEqual(["d1", "r1", "r2"]); // a gateway→local flip RE-PLACES the row into the Direct group
    const ipGw = reducer(base(), { type: "rule-update", uid: "u-d1", patch: { action: "gateway", nodeId: "gwB" } });
    expect(ipGw.rules.find((r) => r.uid === "u-d1")).toMatchObject({ kind: "ip", action: "gateway", nodeId: "gwB" }); // the ban is lifted: the ip row rides the node…
    expect(ipGw.rules.map((r) => r.action)).toEqual(["gateway", "block", "gateway"]); // …and the local→gateway flip re-places it out of the Direct group (normalizeRules)
  });

  it("rule-update flips a row back across the boundary INTO the Direct group", () => {
    const s = reducer(base(), { type: "rule-update", uid: "u-r2", patch: { action: "local" } });
    expect(s.rules.map((r) => r.action)).toEqual(["local", "local", "gateway"]); // block→local re-places next to its new group
  });

  it("rule-remove takes exactly the addressed row out", () => {
    const s = reducer(base(), { type: "rule-remove", uid: "u-r1" });
    expect(s.rules.map((r) => r.id)).toEqual(["d1", "r2"]);
    expect(reducer(base(), { type: "rule-remove", uid: "u-nope" }).rules.length).toBe(3);
  });

  it("rule-move swaps inside one group; a move at the Direct boundary and at the ends is a no-op", () => {
    const b = store({ st: gws(["g"]), rules: [rule("ip", "a/24", "local", null, "d1"), rule("ip", "b/16", "local", null, "d2"), rule("domain", "x.com", "gateway", "g", "f1"), rule("domain", "y.com", "gateway", "g", "f2")] });
    expect(reducer(b, { type: "rule-move", uid: "u-d2", dir: -1 }).rules.map((r) => r.id)).toEqual(["d2", "d1", "f1", "f2"]);
    expect(reducer(b, { type: "rule-move", uid: "u-f1", dir: -1 }).rules.map((r) => r.id)).toEqual(["d1", "d2", "f1", "f2"]); // the group edge never crosses
    expect(reducer(b, { type: "rule-move", uid: "u-d1", dir: -1 }).rules.map((r) => r.id)).toEqual(["d1", "d2", "f1", "f2"]); // top end
    expect(reducer(b, { type: "rule-move", uid: "u-f2", dir: 1 }).rules.map((r) => r.id)).toEqual(["d1", "d2", "f1", "f2"]); // bottom end
    expect(reducer(b, { type: "rule-move", uid: "u-f2", dir: -1 }).rules.map((r) => r.id)).toEqual(["d1", "d2", "f2", "f1"]);
  });

  it("discard-exit-edits restores the snapshot with FRESH uids; the snapshot itself is untouched", () => {
    const b = store({ st: gws(["g"]), rules: [rule("domain", "x.com", "gateway", "g", "r1")], exitSaved: { rules: [rule("domain", "x.com", "gateway", "g", "r1", true)], default: "" } });
    const edited = reducer(b, { type: "rule-update", uid: "u-r1", patch: { match: "y.com" } });
    const s = reducer(edited, { type: "discard-exit-edits" });
    expect(s.rules.map((r) => [r.id, r.match])).toEqual([["r1", "x.com"]]);
    expect(s.rules[0]!.uid).not.toBe("u-r1"); // fresh uid — no DOM identity survives a discard
    expect(s.exitSaved.rules[0]!.uid).toBe("u-r1");
  });

  it("rules-replace (text mode, issue #366): a valid parse lands WHOLESALE — fresh uids, the Default moves with it, the snapshot is untouched", () => {
    const b = store({
      st: gws(["g"]),
      rules: [rule("domain", "old.com", "gateway", "g", "r1")],
      exitDefault: "block",
      exitSaved: { rules: [rule("domain", "old.com", "gateway", "g", "r1")], default: "block" },
    });
    const s = reducer(b, {
      type: "rules-replace",
      exitDefault: "",
      rules: [
        { id: "", kind: "ip", match: "10.0.0.0/8", action: "local", nodeId: null, enabled: true },
        { id: "", kind: "app", match: "org.x", action: "gateway", nodeId: "g", enabled: false },
      ],
    });
    expect(s.rules.map((r) => [r.id, r.kind, r.match, r.action, r.nodeId, r.enabled])).toEqual([
      ["", "ip", "10.0.0.0/8", "local", null, true],
      ["", "app", "org.x", "gateway", "g", false],
    ]);
    expect(s.rules.map((r) => r.uid)).toHaveLength(2);
    expect(s.rules[0]!.uid).not.toBe("u-r1"); // fresh uids — like a discard, no DOM identity of the dropped draft survives
    expect(s.rules[0]!.uid).not.toBe(s.rules[1]!.uid);
    expect(s.exitDefault).toBe(""); // the Default moves WITH the rows
    expect(s.exitSaved).toBe(b.exitSaved); // the snapshot is untouched — the bar still reads dirty against it
    expect(isTrafficDirty(s)).toBe(true);
    // normalizeRules rides as INSURANCE only: rows the grammar would never produce (a local row after a flow row)
    // still land local-first
    const unsorted = reducer(b, {
      type: "rules-replace",
      exitDefault: "",
      rules: [
        { id: "", kind: "app", match: "org.x", action: "gateway", nodeId: "g", enabled: true },
        { id: "", kind: "ip", match: "10.0.0.0/8", action: "local", nodeId: null, enabled: true },
      ],
    });
    expect(unsorted.rules.map((r) => r.action)).toEqual(["local", "gateway"]);
  });

  it("rules-replace (F1, issue #366): a parsed row whose content equals a snapshot row regains the snapshot's id — the edit→revert sequence goes dirty then quiet again", () => {
    const saved = [rule("ip", "192.168.1.0/24", "local", null, "d1"), rule("domain", "a.com", "gateway", "g", "r1")];
    const b = store({ rules: saved.map((r) => ({ ...r })), exitDefault: "", exitSaved: { rules: saved.map((r) => ({ ...r })), default: "" } });
    expect(isTrafficDirty(b)).toBe(false); // the draft IS the snapshot — the bar starts quiet
    // the text-mode EDIT: a parse that changes one row's content lands id-less — the unchanged row keeps its id, the
    // changed one is new, and the bar reads dirty (this is the lit half of the sequence)
    const edited = reducer(b, {
      type: "rules-replace",
      exitDefault: "",
      rules: [
        { id: "", kind: "ip", match: "192.168.1.0/24", action: "local", nodeId: null, enabled: true },
        { id: "", kind: "domain", match: "b.com", action: "gateway", nodeId: "g", enabled: true },
      ],
    });
    expect(edited.rules.map((r) => r.id)).toEqual(["d1", ""]); // the content-equal row carried d1 back; the new row has none
    expect(isTrafficDirty(edited)).toBe(true);
    // the text-mode REVERT: the saved content typed back, id-less again — both snapshot ids ride back and the bar goes
    // quiet, the parity table mode always had (table edits keep ids across edit-and-revert)
    const reverted = reducer(edited, {
      type: "rules-replace",
      exitDefault: "",
      rules: [
        { id: "", kind: "ip", match: "192.168.1.0/24", action: "local", nodeId: null, enabled: true },
        { id: "", kind: "domain", match: "a.com", action: "gateway", nodeId: "g", enabled: true },
      ],
    });
    expect(reverted.rules.map((r) => r.id)).toEqual(["d1", "r1"]); // both snapshot ids are back
    expect(isTrafficDirty(reverted)).toBe(false); // …and the bar reads clean against the snapshot
    // a snapshot row is taken at most once: two content-equal incoming rows share one id, the second stays new
    const dup = reducer(b, {
      type: "rules-replace",
      exitDefault: "",
      rules: [
        { id: "", kind: "domain", match: "a.com", action: "gateway", nodeId: "g", enabled: true },
        { id: "", kind: "domain", match: "a.com", action: "gateway", nodeId: "g", enabled: true },
      ],
    });
    expect(dup.rules.map((r) => r.id)).toEqual(["r1", ""]);
  });

  it("isTrafficDirty compares rows + order, never client uids; the enabled flag and a move count", () => {
    const saved = { rules: [rule("domain", "x.com", "gateway", "g", "r1")], default: "" };
    const s = store({ rules: saved.rules.map((r) => ({ ...r, uid: "zz" })), exitSaved: saved });
    expect(isTrafficDirty(s)).toBe(false); // the re-minted uid alone is not a change
    expect(isTrafficDirty({ ...s, rules: [...s.rules, rule("domain", "y.com", "block", null, "r2")] })).toBe(true);
    expect(isTrafficDirty({ ...s, rules: [rule("domain", "x.com", "gateway", "g", "r1", false)] })).toBe(true); // the enabled flag counts
    const swapped = store({ rules: [rule("ip", "l/24", "local", null, "d1"), rule("domain", "f.com", "gateway", "g", "f1")], exitSaved: { rules: [rule("domain", "f.com", "gateway", "g", "f1"), rule("ip", "l/24", "local", null, "d1")], default: "" } });
    expect(isTrafficDirty(swapped)).toBe(true); // ORDER is match priority — a move IS a change
  });

  it("the folded Default (plan one-routing-table #283): a moved select alone dirties; discard reverts; an immediate write is no drift", () => {
    const b = store({ rules: [], exitSaved: { rules: [], default: "" } });
    expect(isTrafficDirty(b)).toBe(false);
    const moved = { ...b, exitDefault: "block" };
    expect(isTrafficDirty(moved)).toBe(true); // the select moved — the Save lights up…
    const back = reducer(moved, { type: "discard-exit-edits" });
    expect(back.exitDefault).toBe(""); // …and Discard puts it back with the rows
    const landed = reducer(b, { type: "routing-default-persisted", value: "gwA" }); // the Connection page wrote the slot NOW
    expect(landed.exitDefault).toBe("gwA");
    expect(isTrafficDirty(landed)).toBe(false); // server truth: never a drift for the table draft
  });

  it("wireRules: trims the match, nodeId rides ONLY gateway rows, enabled is always sent", () => {
    const w = wireRules([rule("domain", "  a.com  ", "gateway", "gwA", "r1", false), rule("domain", "x.io", "block", null, "r2")]);
    expect(w).toEqual([
      { id: "r1", kind: "domain", match: "a.com", action: "gateway", nodeId: "gwA", enabled: false },
      { id: "r2", kind: "domain", match: "x.io", action: "block", nodeId: null, enabled: true },
    ]);
  });

  it("routing-settings fills working set AND snapshot with one array", () => {
    const b = store();
    const rows = [rule("domain", "x.com", "gateway", "g", "r1")];
    const s = reducer(b, { type: "routing-settings", settings: { rules: rows, exitDefault: "block", transport: "udp", leakGuard: false } });
    expect(s.rules).toBe(rows);
    expect(s.exitSaved.rules).toBe(rows); // the array is SHARED until the first edit replaces it
    expect(s.exitDefault).toBe("block");
    expect(s.exitSaved.default).toBe("block"); // the Default snapshot rides the same server truth (the Save fold, plan one-routing-table #283)
  });
});

describe("page + sub-tab routing (plan traffic-rules-app-groups; plan #124 adds the Diagnostics sub-tab; #353 retired Routing's)", () => {
  it("the page action carries diagSub; an omitted sub keeps the last pick — nav away and back reopens the same panel", () => {
    let s = reducer(store(), { type: "page", page: "diagnostics", diagSub: "logs" }); // hashchange passes the parsed sub explicitly…
    expect(s).toMatchObject({ page: "diagnostics", diagSub: "logs" });
    s = reducer(s, { type: "page", page: "connection" }); // …a nav click omits it…
    expect(s).toMatchObject({ page: "connection", diagSub: "logs" }); // …and the pick survives the detour…
    s = reducer(s, { type: "page", page: "diagnostics" });
    expect(s.diagSub).toBe("logs"); // …so returning lands back on Logs, not on the bare checks default
  });

  it("the hashchange echo of our own write stays silent — equal page + sub return the same state", () => {
    const s0 = store({ page: "diagnostics", diagSub: "stats" });
    expect(reducer(s0, { type: "page", page: "diagnostics", diagSub: "stats" })).toBe(s0); // no rewrite loop
    const s1 = store({ page: "routing" });
    expect(reducer(s1, { type: "page", page: "routing", diagSub: "checks" })).toBe(s1); // same rule for the bare routing page (#353: no routing sub any more)
  });

  it("initStore seeds page + diagSub from the hash — sub forms and the retired bookmarks (plan #124)", () => {
    try {
      history.replaceState(null, "", "/#/diagnostics/stats");
      expect(initStore()).toMatchObject({ page: "diagnostics", diagSub: "stats" });
      history.replaceState(null, "", "/#/statistics"); // the retired tab lands on its panel…
      expect(initStore()).toMatchObject({ page: "diagnostics", diagSub: "stats" });
      history.replaceState(null, "", "/#/logs?q=err"); // …with the console's committed search (the "?…" tail stays in the hash)
      expect(initStore()).toMatchObject({ page: "diagnostics", diagSub: "logs" });
      history.replaceState(null, "", "/#/dns"); // #352: the DNS page is retired — the bookmark lands on Connection
      expect(initStore()).toMatchObject({ page: "connection", diagSub: "checks" });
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

describe("update-changed (plan update-push-on-publish)", () => {
  it("bumps the monotonic updateRev counter — UpdatePanel refetches /api/update on it", () => {
    const base = store({ updateRev: 7 });
    expect(reducer(base, { type: "update-changed" }).updateRev).toBe(8); // an SSE "update" frame → the card's fetch effect re-runs…
    expect(reducer(reducer(base, { type: "update-changed" }), { type: "update-changed" }).updateRev).toBe(9); // …every frame counts
  });

  it("starts at zero and touches nothing else", () => {
    const s = reducer(store(), { type: "update-changed" });
    expect(s.updateRev).toBe(1);
    expect({ ...s, updateRev: 0 }).toEqual({ ...store(), updateRev: 0 }); // the bump is the ONLY field that moves — no unrelated slice resets
  });
});
