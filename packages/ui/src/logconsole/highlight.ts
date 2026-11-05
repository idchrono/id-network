// Match ranges for `<mark>` rendering over a row message (plan log-search-console, Phase 3 core). Mirrors the server text predicate exactly
// (TextOk in LogsEndpoints.cs / StatsLogEndpoints.cs): substring under Ordinal vs OrdinalIgnoreCase chosen by ci, or a regex over MESSAGE only.
// qnot NEVER highlights — highlight() doesn't even take it. Invalid regex yields no ranges and must not throw, so one bad pattern can't kill
// the whole results list. Ranges are [start, end), ascending and non-overlapping, ready to slice into <mark> segments.

/** A half-open character range `[start, end)` inside the row message. */
export type HighlightRange = [number, number];

/** Effective query semantics for highlighting: only `q` produces ranges; `ci` relaxes compares, `re` switches q to message-only regex mode. */
export interface HighlightOptions {
  q: string;
  ci?: boolean;
  re?: boolean;
}

/** All match ranges of the query within `message`, left-to-right and non-overlapping. Empty q → []; invalid regex → [] without throwing. */
export function highlight(message: string, opts: HighlightOptions): HighlightRange[] {
  const q = opts.q ?? "";
  if (!q || !message) return []; // no text filter → nothing to mark (mirrors TextOk's "no predicate" path)

  if (opts.re) {
    let pattern: RegExp;
    try {
      // Global + last-index walk = successive non-overlapping matches, like .NET NonBacktracking's Matches(); ci maps to IgnoreCase verbatim.
      pattern = new RegExp(q, opts.ci ? "gi" : "g");
    } catch {
      return []; // a pattern the engine rejects must never break rendering — the server answers such queries with a 400 instead
    }

    const ranges: HighlightRange[] = [];
    for (let m = pattern.exec(message); m !== null; m = pattern.exec(message)) {
      if (m[0].length > 0) ranges.push([m.index, m.index + m[0].length]);
      else pattern.lastIndex += 1; // zero-width match: step past it so the loop terminates and emits no empty range
    }
    return ranges;
  }

  // Substring mode: ordinal indexOf; case-insensitivity via lowercased copies mirrors OrdinalIgnoreCase closely enough for ASCII log text.
  const hay = opts.ci ? message.toLowerCase() : message;
  const needle = opts.ci ? q.toLowerCase() : q;
  if (!needle) return [];

  const ranges: HighlightRange[] = [];
  for (let i = hay.indexOf(needle); i >= 0; i = hay.indexOf(needle, i + needle.length)) {
    ranges.push([i, i + needle.length]); // advance past each hit → non-overlapping by construction
  }
  return ranges;
}
