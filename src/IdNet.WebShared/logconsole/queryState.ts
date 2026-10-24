// Console control state + URL-hash round-trip + preset time-window math (plan log-search-console, Phase 3 core). Param names/values mirror
// the GET /api/logs contract of both hosts exactly (LogsEndpoints.cs / StatsLogEndpoints.cs): inclusive UTC ISO from/to, `levels` as a
// comma set over debug|info|warn|error, q/qnot substring-or-regex text predicates under ci/re flags, sort newest|oldest defaulting to oldest.
// Defaults are omitted everywhere — serializeQuery keeps plain searches minimal, buildParams never sends a param the server would default.
import type { LogLevelToken, PageParams } from "./types";

/** Canonical level order; serialization always emits subsets in this order so hashes stay stable/copy-pasteable. */
export const ALL_LEVELS: readonly LogLevelToken[] = ["debug", "info", "warn", "error"];

const PRESETS = new Set<string>(["15m", "1h", "6h", "today", "custom"]);

/** Time-chip ids; relative chips resolve against fetch-time `now`, custom passes the datetime-local fields through. */
export type TimePreset = "15m" | "1h" | "6h" | "today" | "custom";

/** Page order on the wire ("oldest" is the endpoint default and stays out of requests/hashes). */
export type SortOrder = "newest" | "oldest";

/** Everything the console's controls hold — one source of truth for URL state, request building and (later) the LogConsole component. */
export interface ConsoleQueryState {
  /** Checked level facets; all three checked is the default → no `levels` param on the wire or in the hash. An empty selection normalizes back to "all". */
  levels: LogLevelToken[];
  /** Text filter (`q`); "" means none. */
  q: string;
  /** Exclusion filter, mapped to the wire name `qnot`; "" means none. Never highlights. */
  exclude: string;
  /** Case-insensitive compare (`ci=1`); endpoints are case-sensitive by default → false is omitted. */
  ci: boolean;
  /** Regex mode over MESSAGE only (`re=1`). */
  re: boolean;
  /** Time chip id; null = all time (no from/to ever emitted). */
  preset: TimePreset | null;
  /** datetime-local values used when preset === "custom"; naive values are treated as UTC, mirroring both endpoints' parse contract. */
  customFrom: string;
  customTo: string;
  /** Wire sort order; "oldest" is the server default → omitted from requests and hashes. */
  sort: SortOrder;
}

/** Fresh default state: every facet checked, no text filters, all-time window, oldest-first — serializes to "". */
export function defaultQueryState(): ConsoleQueryState {
  return { levels: [...ALL_LEVELS], q: "", exclude: "", ci: false, re: false, preset: null, customFrom: "", customTo: "", sort: "oldest" };
}

/** Dedupe + canonical-order a level selection; invalid tokens drop, an empty result normalizes to "all levels". */
function normalizeLevels(levels: readonly string[]): LogLevelToken[] {
  const sel = ALL_LEVELS.filter((l) => levels.some((x) => x.trim().toLowerCase() === l));
  return sel.length > 0 ? [...sel] : [...ALL_LEVELS];
}

/** Hash query part (no `#/logs?` prefix — hosts compose that themselves) for a state; defaults produce the empty string. */
export function serializeQuery(s: ConsoleQueryState): string {
  const p = new URLSearchParams();
  if (s.q) p.set("q", s.q);
  const sel = normalizeLevels(s.levels);
  if (sel.length < ALL_LEVELS.length) p.set("levels", sel.join(",")); // only explicit subsets travel; all-checked is the server default
  if (s.exclude) p.set("exclude", s.exclude);
  if (s.ci) p.set("ci", "1");
  if (s.re) p.set("re", "1");
  if (s.preset) {
    p.set("preset", s.preset);
    if (s.preset === "custom") {
      if (s.customFrom) p.set("from", s.customFrom);
      if (s.customTo) p.set("to", s.customTo);
    }
  }
  if (s.sort !== "oldest") p.set("sort", s.sort);
  return p.toString();
}

/** Restore a state from a full hash (`#/logs?...`, `#?...`) or a bare query string — Back/Forward and pasted-URL friendly. Unknown params
 *  and bad values fall back to their defaults rather than throwing, so hand-written links never break the console. */
export function parseQuery(hashString: string): ConsoleQueryState {
  const cut = hashString.indexOf("?");
  const p = new URLSearchParams(cut >= 0 ? hashString.slice(cut + 1) : hashString);
  const s = defaultQueryState(); // fresh arrays every call — parsed states must never share the ALL_LEVELS copy
  s.q = p.get("q") ?? "";
  const rawLevels = p.get("levels");
  s.levels = rawLevels ? normalizeLevels(rawLevels.split(",")) : [...ALL_LEVELS];
  s.exclude = p.get("exclude") ?? "";
  // Flag semantics mirror the endpoints' FlagOn: present means on unless the value is exactly "0" (kept in copied URLs).
  s.ci = flag(p.get("ci"));
  s.re = flag(p.get("re"));
  const preset = p.get("preset");
  s.preset = preset !== null && PRESETS.has(preset) ? (preset as TimePreset) : null;
  s.customFrom = p.get("from") ?? "";
  s.customTo = p.get("to") ?? "";
  s.sort = p.get("sort") === "newest" ? "newest" : "oldest";
  return s;
}

function flag(v: string | null): boolean {
  return v !== null && v !== "" && v !== "0";
}

/** Resolve a state's time window to inclusive UTC ISO bounds at `nowMs` (injected for testability); all-time and empty custom bounds are null. */
export function resolveWindow(s: ConsoleQueryState, nowMs: number): { fromIso: string | null; toIso: string | null } {
  switch (s.preset) {
    case "15m":
      return { fromIso: iso(nowMs - 15 * 60_000), toIso: iso(nowMs) };
    case "1h":
      return { fromIso: iso(nowMs - 60 * 60_000), toIso: iso(nowMs) };
    case "6h":
      return { fromIso: iso(nowMs - 6 * 60 * 60_000), toIso: iso(nowMs) };
    case "today": {
      const n = new Date(nowMs);
      return { fromIso: iso(Date.UTC(n.getUTCFullYear(), n.getUTCMonth(), n.getUTCDate())), toIso: iso(nowMs) }; // 00:00Z..now
    }
    case "custom":
      return { fromIso: naiveToIsoUtc(s.customFrom), toIso: naiveToIsoUtc(s.customTo) };
    default:
      return { fromIso: null, toIso: null };
  }
}

/** datetime-local passthrough ("2026-10-18T08:30" or date-only): naive values are taken as UTC exactly like both endpoints' ParseIsoUtc;
 *  offset-bearing ISO instants convert normally; garbage yields a missing bound instead of throwing. */
function naiveToIsoUtc(v: string): string | null {
  const s = v.trim();
  if (!s) return null;
  const m = /^(\d{4}-\d{2}-\d{2})(?:[T ](\d{2}:\d{2}(?::\d{2})?(?:\.\d+)?))?$/.exec(s);
  const d = m ? new Date(`${m[1]}T${m[2] ?? "00:00"}Z`) : new Date(s);
  return Number.isNaN(d.getTime()) ? null : d.toISOString();
}

function iso(ms: number): string {
  return new Date(ms).toISOString();
}

/** Build one page request's params at `nowMs` (injectable for tests), omitting every default so an unfiltered search sends NO query string,
 *  and mapping the control field names onto the wire (`exclude` → `qnot`). `cursor` is only ever set by the load-older flow. */
export function buildParams(s: ConsoleQueryState, cursor?: string, nowMs: number = Date.now()): PageParams {
  const p: PageParams = {};
  const w = resolveWindow(s, nowMs);
  if (w.fromIso) p.from = w.fromIso;
  if (w.toIso) p.to = w.toIso;
  const sel = normalizeLevels(s.levels);
  if (sel.length < ALL_LEVELS.length) p.levels = sel;
  if (s.q) p.q = s.q;
  if (s.exclude) p.qnot = s.exclude; // wire name differs from the control-state field on purpose
  if (s.ci) p.ci = true;
  if (s.re) p.re = true;
  if (s.sort !== "oldest") p.sort = s.sort;
  if (cursor) p.cursor = cursor;
  return p; // limit intentionally never set — the endpoint's own cap keeps legacy requests byte-shaped
}
