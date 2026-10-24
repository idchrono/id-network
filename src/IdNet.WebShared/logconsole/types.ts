// Wire + param shapes of the shared log console (plan log-search-console, Phase 3 core). These mirror the GET /api/logs contract of BOTH
// hosts exactly (Server/Web/LogsEndpoints.cs, Client.Core/Web/StatsLogEndpoints.cs): entries are `{tsUtc, level, message}`, success answers
// are `{entries[, truncated][, nextCursor]}`, and every PageParams field carries the server's own query-param name (`qnot`, not `exclude`).
// Defaults are absent fields — buildParams omits them so a plain search stays a minimal request.

/** Lowercase level tokens as they appear on the wire and in day files. */
export type LogLevelToken = "debug" | "info" | "warn" | "error";

/** One log row as served by GET /api/logs; tsUtc is canonical UTC ISO (`...Z`), level may be null for unparseable lines. */
export interface WireLogEntry {
  tsUtc?: string | null;
  level?: LogLevelToken | null;
  message: string;
}

/** Query params of one page request; names match the endpoints verbatim, omitted fields mean "server default". */
export interface PageParams {
  /** Inclusive window start, UTC ISO ...Z. */
  from?: string;
  /** Inclusive window end, UTC ISO ...Z. */
  to?: string;
  /** Explicit level set (comma-joined on the wire); takes precedence over any legacy floor param. */
  levels?: LogLevelToken[];
  /** Text filter: ordinal substring, or regex over the message only when re is set. */
  q?: string;
  /** Exclusion filter: rows whose message contains this (under ci) never appear; never highlighted. */
  qnot?: string;
  /** Case-insensitive compare for q/qnot substrings and regex. */
  ci?: boolean;
  /** Treat q as a regex over MESSAGE only (never timestamp/level). */
  re?: boolean;
  /** Page order; server default is oldest — omit it to keep legacy-shaped requests unchanged. */
  sort?: "newest" | "oldest";
  /** Server clamps to [1, 5000]; left absent so the endpoint's own cap applies. */
  limit?: number;
  /** Opaque continuation token from a previous nextCursor; valid only with sort=newest. */
  cursor?: string;
}

/** One page answer of GET /api/logs. */
export interface PageResult {
  entries: WireLogEntry[];
  /** Present only on paged sort=newest answers that have older content remaining. */
  nextCursor?: string;
  /** More matches exist beyond the returned window. */
  truncated?: boolean;
}

/** Host-supplied page fetcher (each SPA wraps its own auth'd fetch around this signature). */
export type Fetcher = (p: PageParams) => Promise<PageResult>;
