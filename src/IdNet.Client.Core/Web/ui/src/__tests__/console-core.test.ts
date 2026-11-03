// Core logic of the shared log console (@shared/logconsole) exercised from THIS SPA's suite — the identical table runs in the server UI too,
// proving one set of sources compiles and behaves the same under both hosts' strict tsconfigs (plan log-search-console, task 05).
import { describe, expect, it } from "vitest";
import { ALL_LEVELS, buildParams, defaultQueryState, parseQuery, resolveWindow, serializeQuery } from "@shared/logconsole/queryState";
import type { ConsoleQueryState } from "@shared/logconsole/queryState";
import { highlight } from "@shared/logconsole/highlight";
import type { PageParams, PageResult, WireLogEntry } from "@shared/logconsole/types";

const NOW = Date.parse("2026-10-19T12:34:56.789Z"); // fixed fake clock for all window math below
const msg = "Timeout ERROR retry err again"; // lowercase "err" only at index 20; "ERROR" uppercased at 8..12

describe("queryState hash round-trip", () => {
  it("defaults serialize to an empty query string and minimal params", () => {
    const s = defaultQueryState();
    expect(serializeQuery(s)).toBe("");
    expect(buildParams(s, undefined, NOW)).toEqual({ sort: "newest" }); // only the constant page order → GET /api/logs?sort=newest
  });

  it("serialize -> parse is lossless for non-default states", () => {
    const states: ConsoleQueryState[] = [
      { ...defaultQueryState(), q: "timeout retry", levels: ["warn", "error"], ci: true, preset: "15m" },
      { ...defaultQueryState(), exclude: "noise & spaces=here", re: true, preset: "custom", customFrom: "2026-10-18T08:30", customTo: "2026-10-18T09:00" },
      { ...defaultQueryState(), q: "a&b=c d", levels: ["info"], preset: "today" },
    ];
    for (const s of states) expect(parseQuery("#/logs?" + serializeQuery(s))).toEqual(s);
  });

  it("parses hand-written Back/Forward-style hashes; bad values fall back to defaults", () => {
    const want: ConsoleQueryState = {
      levels: ["warn", "error"], q: "err", exclude: "dns", ci: true, re: false, preset: "6h", customFrom: "", customTo: "",
    };
    expect(parseQuery("#/logs?q=err&levels=warn,error&ci=1&re=0&exclude=dns&preset=6h&sort=newest")).toEqual(want); // stale sort= ignored
    expect(parseQuery("q=err&levels=warn,error&ci=1&re=0&exclude=dns&preset=6h&sort=newest")).toEqual(want); // bare query string too
    expect(parseQuery("#/logs?preset=nope&sort=sideways&levels=bogus")).toEqual(defaultQueryState()); // junk never throws or sticks
    expect(serializeQuery(parseQuery("#/logs?q=err&sort=oldest"))).toBe("q=err"); // an old hash's sort never survives a re-serialize
    const flags = parseQuery("ci=0&re=yes"); // endpoints' FlagOn mirror: only "" and "0" are off
    expect([flags.ci, flags.re]).toEqual([false, true]);
  });
});

describe("resolveWindow presets (fixed fake now)", () => {
  const at = (preset: ConsoleQueryState["preset"]) => resolveWindow({ ...defaultQueryState(), preset }, NOW);

  it("relative chips end at now", () => {
    expect(at("15m")).toEqual({ fromIso: "2026-10-19T12:19:56.789Z", toIso: "2026-10-19T12:34:56.789Z" });
    expect(at("1h")).toEqual({ fromIso: "2026-10-19T11:34:56.789Z", toIso: "2026-10-19T12:34:56.789Z" });
    expect(at("6h")).toEqual({ fromIso: "2026-10-19T06:34:56.789Z", toIso: "2026-10-19T12:34:56.789Z" });
  });

  it("today spans 00:00Z..now (UTC, not local)", () => {
    expect(at("today")).toEqual({ fromIso: "2026-10-19T00:00:00.000Z", toIso: "2026-10-19T12:34:56.789Z" });
  });

  it("custom passes datetime-local values through as UTC and drops empty/garbage bounds", () => {
    const s = { ...defaultQueryState(), preset: "custom" as const, customFrom: "2026-10-18T08:30", customTo: "" };
    expect(resolveWindow(s, NOW)).toEqual({ fromIso: "2026-10-18T08:30:00.000Z", toIso: null }); // naive == UTC, mirroring both endpoints
    expect(resolveWindow({ ...s, customFrom: "not a date" }, NOW).fromIso).toBeNull();
  });

  it("no preset means no window at all", () => {
    expect(at(null)).toEqual({ fromIso: null, toIso: null });
  });
});

describe("buildParams omission rules", () => {
  it("only non-default controls (plus the constant sort=newest) reach the wire; exclude maps to qnot; cursor rides when given", () => {
    const p: PageParams = buildParams(
      { ...defaultQueryState(), levels: ["warn", "error"], q: "err", exclude: "dns", ci: true, re: true, preset: "1h" },
      "CURSOR", NOW);
    expect(p).toEqual({
      from: "2026-10-19T11:34:56.789Z", to: "2026-10-19T12:34:56.789Z", levels: ["warn", "error"],
      q: "err", qnot: "dns", ci: true, re: true, sort: "newest", cursor: "CURSOR",
    }); // never a `limit` key — the endpoint's own cap keeps legacy requests minimal
  });

  it("all-checked levels normalize away (no explicit-set param)", () => {
    const shuffled = [ALL_LEVELS[2], ALL_LEVELS[0], ALL_LEVELS[3], ALL_LEVELS[1]]; // any order covering all four must omit `levels`
    expect(buildParams({ ...defaultQueryState(), levels: shuffled }, undefined, NOW)).toEqual({ sort: "newest" });
  });

  it("debug is a first-class level: canonical order, default set, hash round-trip", () => {
    expect(ALL_LEVELS).toEqual(["debug", "info", "warn", "error"]); // lowest first, the server's ordering
    expect(defaultQueryState().levels).toEqual(["debug", "info", "warn", "error"]); // all checked by default…
    expect(serializeQuery(defaultQueryState())).toBe(""); // …and the default never travels in the hash…
    expect(buildParams(defaultQueryState(), undefined, NOW)).toEqual({ sort: "newest" }); // …nor as a `levels` param
    const s = { ...defaultQueryState(), levels: ["debug", "error"] as typeof ALL_LEVELS[number][] };
    expect(parseQuery(serializeQuery(s))).toEqual(s); // a subset with debug round-trips
    expect(parseQuery("#/logs?levels=error,DEBUG").levels).toEqual(["debug", "error"]); // case-insensitive, re-ordered canonically
    expect(buildParams(s, undefined, NOW)).toEqual({ levels: ["debug", "error"], sort: "newest" });
    expect(buildParams({ ...defaultQueryState(), levels: ["info", "warn", "error"] }, undefined, NOW)).toEqual({ levels: ["info", "warn", "error"], sort: "newest" }); // unchecking debug IS a subset now
  });
});

describe("highlight ranges mirror server matching", () => {
  it("substring matches are ordinal unless ci", () => {
    expect(highlight(msg, { q: "err" })).toEqual([[20, 23]]);
    expect(highlight(msg, { q: "err", ci: true })).toEqual([[8, 11], [20, 23]]);
  });

  it("regex mode matches over the message with optional ci", () => {
    expect(highlight("a1 b22 c333", { q: "\\d+", re: true })).toEqual([[1, 2], [4, 6], [8, 11]]);
    expect(highlight("foo FOO bar foo", { q: "f.o", re: true, ci: true })).toEqual([[0, 3], [4, 7], [12, 15]]);
  });

  it("invalid regex returns [] and never throws", () => {
    expect(() => highlight("abc", { q: "(unclosed", re: true })).not.toThrow();
    expect(highlight("abc", { q: "(unclosed", re: true })).toEqual([]);
  });

  it("empty q yields no ranges; exclusion terms are simply not an input (qnot never highlights)", () => {
    expect(highlight("anything", { q: "" })).toEqual([]);
    expect(highlight("anything", { q: "", re: true })).toEqual([]);
    expect(highlight("dns error dns", { q: "error" })).toEqual([[4, 9]]); // the excluded word "dns" is never marked
  });

  it("ranges stay non-overlapping and zero-width matches emit nothing", () => {
    expect(highlight("aaaa", { q: "aa" })).toEqual([[0, 2], [2, 4]]);
    expect(highlight("ab", { q: "x*", re: true })).toEqual([]);
  });
});

describe("shared wire types compile into real shapes here", () => {
  it("WireLogEntry/PageResult satisfy a fetcher-shaped function", async () => {
    const entry: WireLogEntry = { tsUtc: "2026-10-19T12:34:56.789Z", level: "warn", message: msg };
    const result: PageResult = { entries: [entry], truncated: false };
    const fetchPage = async (p: PageParams): Promise<PageResult> => (p.q === msg ? result : { entries: [] });
    expect((await fetchPage({ q: msg })).entries).toHaveLength(1);
    expect((await fetchPage({})).entries).toHaveLength(0);
  });
});
