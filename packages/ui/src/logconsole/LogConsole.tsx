// Shared log console viewer — the log-search-console plan grew it in src/IdNet.WebShared; plan #66 P6 moved it into the kit, where it is
// a kit component like any other: vanilla React 19 + one component-local stylesheet, embedded by BOTH host SPAs through their auth'd
// fetchers. All query/window/hash logic lives in ./queryState; match ranges in ./highlight; wire shapes in ./types — this file only
// orchestrates controls state, paging and rendering. Semantics kept from the server card: manual-trigger searches ONLY (submit button /
// Enter), mount fires exactly one load, errors are the server's own message text verbatim, truncated is a flag-only banner ("more entries
// exist past them"), and a committed filtered search that returned zero rows shows a dim no-match note instead of a blank strip — the
// three states are mutually exclusive by construction. Kit primitives do the shared vocabulary (plan #66): the time presets are the kit
// ChipGroup; the console's own compact facets (level checkboxes, ci/re/follow, search/prev/next/load-older) keep their `.log-console-*`
// looks in LogConsole.css.
//
// Virtualization: hand-rolled variable-height windowing (plan #230) — a row wraps its message to the console width, so its height
// is measured per entry through a ref callback (offsetHeight) and cached under entryKey; LOG_ROW_HEIGHT is the initial estimate and
// the jsdom fallback (jsdom reports 0). A prefix-sum array over the loaded entries drives the visible slice, the two spacer divs,
// the follow-prepend anchor and match centering; a container width change (window resize or ResizeObserver) re-wraps every row, so
// all measurements are dropped and taken again. Two corrections keep geometry honest while rows measure in: the prepend anchor
// queues estimate-vs-measured px for the viewport, and a cycled-to match is re-centered while rows around the jump grow past
// their estimates. jsdom reports clientHeight 0 too, so an unmeasured container falls back to FALLBACK_VIEWPORT_H which mirrors
// the CSS height of .log-console-list — keep that number aligned with the CSS.
//
// Rows are display-only: a row click opens nothing (the pinned row-detail pane and its ±context fetch were removed by request —
// the full message wraps into view instead of x-scrolling away, plan #230).
//
// Request generations (spec #321 item 17): every search bumps genRef, and a load-older page or follow poll remembers the generation
// it was sent under. An answer from an older generation is dropped — a late poll or older page from the previous query never
// replaces or extends the new search's rows and cursor — and merges into the list go through functional setEntries, so a poll and a
// load-older that land in the same generation never overwrite each other.
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import type { KeyboardEvent, ReactNode } from "react";
import { ChipGroup } from "../components/ChipGroup";
import { Switch } from "../components/Switch";
import type { Fetcher, WireLogEntry } from "./types";
import type { ConsoleQueryState, TimePreset } from "./queryState";
import { ALL_LEVELS, buildParams, defaultQueryState, parseQuery, serializeQuery } from "./queryState";
import { highlight } from "./highlight";
import "./LogConsole.css";

/** Single-line row height in px — the CSS `min-height` of `.log-console-row`, the windowing estimate before a row is measured and
 *  the jsdom fallback for wrapped rows (which are taller). Exported for tests. */
export const LOG_ROW_HEIGHT = 24;
const OVERSCAN = 20; // rows rendered above/below the visible slice
const FALLBACK_VIEWPORT_H = 480; // unmeasured (jsdom) viewport — mirrors .log-console-list's CSS height
const FOLLOW_POLL_MS = 2000; // follow cadence when enabled (~2 s per plan)
const PRESET_CHIPS: readonly TimePreset[] = ["15m", "1h", "6h", "today", "custom"];

/** The dedupe key every merge path shares (ts|level|message), like the existing client LogsPage mergeEntries. Exported for tests. */
export const entryKey = (e: WireLogEntry): string => `${String(e.tsUtc)}|${String(e.level)}|${e.message}`;

const tsMsOf = (ts?: string | null): number => {
  const t = Date.parse(String(ts ?? ""));
  return Number.isNaN(t) ? NaN : t;
};
/** Compact row timestamp for phone-class widths (#106): `MM-DD HH:MM:SS` sliced from the canonical UTC wire string
 *  without Date parsing (the wire is already UTC). Unparseable stamps render verbatim — a row never loses its time.
 *  The full ISO stays in the row's title; which span is visible is a CSS media switch. */
const clockTs = (ts?: string | null): string => {
  if (!ts) return "";
  const d = new Date(ts);
  if (Number.isNaN(d.getTime())) return String(ts);
  return d.toISOString().slice(11, 23);
};

const compactTs = (ts?: string | null): string => {
  const m = /^\d{4}-(\d{2})-(\d{2})T(\d{2}:\d{2}:\d{2})/.exec(String(ts ?? ""));
  return m ? `${m[1]}-${m[2]} ${m[3]}` : String(ts ?? "");
};
const errTextOf = (e: unknown): string => String((e as Error)?.message ?? e);

/** Append older-page entries at the tail of a newest-first list, dropping anything already loaded on the shared key. */
function appendDedup(prev: WireLogEntry[], incoming: readonly WireLogEntry[]): WireLogEntry[] {
  const seen = new Set(prev.map(entryKey));
  const out = [...prev];
  for (const e of incoming) if (!seen.has(entryKey(e))) { seen.add(entryKey(e)); out.push(e); }
  return out;
}

/** Bootstrap state precedence: hash params win, then the host's persisted query from localStorage, then plain defaults. */
function loadInitial(hashState: string, storageKeyPrefix: string): ConsoleQueryState {
  const fromHash = parseQuery(hashState);
  if (serializeQuery(fromHash)) return fromHash;
  try {
    const raw = localStorage.getItem(`${storageKeyPrefix}:logconsole`); // last committed search per host page
    if (raw) return parseQuery(raw);
  } catch { /* privacy-mode/blocked storage just means "no memory" */ }
  return defaultQueryState();
}

/** Write the committed search back to the URL without touching history (replaceState never fires hashchange — the client SPA's router stays quiet). */
function syncHash(hashBase: string, s: ConsoleQueryState): void {
  const qs = serializeQuery(s);
  history.replaceState(null, "", location.pathname + location.search + (qs ? `${hashBase}?${qs}` : hashBase));
}

function persist(storageKeyPrefix: string, s: ConsoleQueryState): void {
  try { localStorage.setItem(`${storageKeyPrefix}:logconsole`, serializeQuery(s)); } catch { /* non-fatal */ }
}

/** Optional live-tailing source: cursor/timestamp polling only (the client SSE Live mode deliberately stays outside this component).
 *  `committed` is the console's committed filter state at poll time (plan #81): a host that builds its own request must honour it exactly
 *  like a committed page request, so the tail never streams rows the user filtered away. Optional in the signature — hosts that ignore it
 *  (the client SPA predating #81, the Storybook story) keep compiling and streaming unfiltered. */
export interface LogConsoleFollow {
  pollNewer: (sinceTs: string, committed?: ConsoleQueryState) => Promise<WireLogEntry[]>;
}

export interface LogConsoleProps {
  /** Optional actions rendered at the end of the controls strip (client Logs: download/clean). */
  toolbarActions?: ReactNode;
  /** Show the current page count in the controls strip. */
  showCount?: boolean;
  /** Use the compact HH:MM:SS.mmm timestamp on desktop too (client Logs card). */
  compactTime?: boolean;
  /** One page of GET /api/logs semantics — each host wraps its own auth'd fetch around this signature. */
  fetchPage: Fetcher;
  /** Polling follow source; null/undefined hides the toggle entirely. */
  follow?: LogConsoleFollow | null;
  /** The host's current URL hash (`#/logs?q=…`) or bare query string to restore state from on mount. */
  initialHashState?: string;
  /** Route segment the hash is written under (e.g. `#/logs`), so hosts keep ownership of their routing prefix. Default "" writes just `?qs`. */
  hashBase?: string;
  /** Namespace for localStorage keys (persisted last committed search per host page). */
  storageKeyPrefix: string;
}

export function LogConsole(props: LogConsoleProps) {
  const { fetchPage, follow = null, initialHashState = "", hashBase = "", storageKeyPrefix, toolbarActions, showCount, compactTime } = props;

  // draft = live control values; committed = the last SEARCHED state (what results/highlighting/cursors are built from). Only a submit commits.
  const [boot] = useState(() => loadInitial(initialHashState, storageKeyPrefix));
  const [draft, setDraft] = useState<ConsoleQueryState>(boot);
  const [committed, setCommitted] = useState<ConsoleQueryState>(boot);
  const [entries, setEntries] = useState<WireLogEntry[]>([]); // newest-first display order at all times
  const [cursor, setCursor] = useState<string | null>(null);
  const [truncated, setTruncated] = useState(false);
  const [errText, setErr] = useState("");
  const [loading, setLoading] = useState(false);
  const [loadingOlder, setLoadingOlder] = useState(false);
  const [matchIndex, setMatchIndex] = useState<number | null>(null); // global index into matchInfo.rowsFlat
  const [followOn, setFollowOn] = useState(false);
  const [tailPaused, setTailPaused] = useState(false); // dim "tail paused — retrying…" line while the follow polls keep failing (plan #81)
  const [scroll, setScroll] = useState({ top: 0, h: 0 });

  const listRef = useRef<HTMLDivElement | null>(null);
  const entriesRef = useRef(entries);
  const adjustRef = useRef(0); // px to add to scrollTop after a follow-prepend (viewport anchoring)
  const pollBusyRef = useRef(false);
  const pollFailsRef = useRef(0); // consecutive poll failures — the 2nd renders the dim pause line, any success clears the streak
  const bootedRef = useRef(false);
  const genRef = useRef(0); // the current search generation — answers stamped with an older one are dropped
  const [heightsVer, setHeightsVer] = useState(0); // bump per new/dropped measurement — rebuilds the prefix sums below
  const heightsRef = useRef(new Map<string, number>()); // measured row height per entryKey; absent → the LOG_ROW_HEIGHT estimate
  const stripWidthRef = useRef(0); // strip width the measurements were taken at — a width change re-wraps every row
  // Prepend rows are brand-new keys, so their anchor height can only be the estimate; once they render, this map is the
  // correction queue (entryKey → px the viewport already compensated by) and the anchor effect adds measured − used (#230).
  const pendingAnchorRef = useRef(new Map<string, number>());
  // A cycled-to match sits at an ESTIMATE prefix sum until the rows around the jump render and grow — the chase effect
  // re-centers it as measurements land (bounded passes; cleared by a user scroll, a fresh search or settling).
  const centerRef = useRef<{ key: string; passes: number } | null>(null);
  const centerAppliedRef = useRef(0); // scrollTop our last centering write actually produced (jsdom keeps writes; browsers may clamp)
  useEffect(() => { entriesRef.current = entries; }, [entries]);

  // ---- fetching ------------------------------------------------------------------
  const runSearch = useCallback(async (s: ConsoleQueryState): Promise<void> => {
    const gen = ++genRef.current; // supersedes every request still in flight, an earlier search's included
    setLoading(true);
    setLoadingOlder(false); // a pending older page belongs to the superseded query — its answer is dropped below
    setErr("");
    setMatchIndex(null);
    // A full page replacement invalidates every geometry intent: no chase, no pending anchor corrections, and the height
    // cache restarts (it is a viewport cache, not a store — unbounded growth across searches is never worth it).
    centerRef.current = null;
    pendingAnchorRef.current.clear();
    if (heightsRef.current.size > 0) { heightsRef.current.clear(); setHeightsVer((v) => v + 1); }
    try {
      const res = await fetchPage(buildParams(s, undefined, Date.now()));
      if (gen !== genRef.current) return; // a newer search owns the list now
      const rows = Array.isArray(res?.entries) ? res.entries : [];
      setEntries([...rows]); // display order == wire order: buildParams always asks for sort=newest
      setCursor(res?.nextCursor ?? null);
      setTruncated(res?.truncated === true);
    } catch (e) {
      if (gen !== genRef.current) return;
      setErr(errTextOf(e)); // server's own text verbatim, like the current card (400 bad regex etc.)
      setEntries([]);
      setCursor(null);
      setTruncated(false);
    } finally {
      if (gen === genRef.current) {
        setLoading(false);
        if (listRef.current) listRef.current.scrollTop = 0; // a fresh search starts at the top of the strip
        setScroll((sc) => ({ ...sc, top: 0 }));
      }
    }
  }, [fetchPage]);

  // Exactly one load on mount — ref-guarded so StrictMode double-mounts or identity churn can't duplicate it.
  useEffect(() => {
    if (bootedRef.current) return;
    bootedRef.current = true;
    void runSearch(boot);
  }, [runSearch, boot]);

  const commit = useCallback((): void => {
    const s: ConsoleQueryState = { ...draft };
    setCommitted(s);
    syncHash(hashBase, s);
    persist(storageKeyPrefix, s);
    void runSearch(s);
  }, [draft, hashBase, storageKeyPrefix, runSearch]);

  const loadOlder = useCallback(async (): Promise<void> => {
    if (!cursor || loadingOlder) return;
    const gen = genRef.current;
    setLoadingOlder(true);
    setErr("");
    try {
      const res = await fetchPage(buildParams(committed, cursor, Date.now())); // already sort=newest — the only order a cursor is valid with
      if (gen !== genRef.current) return; // the page continues a superseded query — its rows and cursor are not this list's
      const rows = Array.isArray(res?.entries) ? res.entries : [];
      setEntries((prev) => appendDedup(prev, rows)); // continuation pages are older → appended at the tail of newest-first
      setCursor(res?.nextCursor ?? null);
      setTruncated(res?.truncated === true);
    } catch (e) {
      if (gen === genRef.current) setErr(errTextOf(e));
    } finally {
      if (gen === genRef.current) setLoadingOlder(false);
    }
  }, [committed, cursor, fetchPage, loadingOlder]);

  // ---- follow polling -------------------------------------------------------------
  const poll = useCallback(async (): Promise<void> => {
    if (!follow || pollBusyRef.current) return;
    pollBusyRef.current = true;
    const gen = genRef.current;
    try {
      const prev = entriesRef.current;
      let sinceTs = ""; // newest known timestamp; "" when nothing loaded yet so hosts can pick their own floor
      for (const e of prev) {
        const t = tsMsOf(e.tsUtc);
        if (!Number.isNaN(t) && (sinceTs === "" || t > Date.parse(sinceTs))) sinceTs = String(e.tsUtc);
      }
      const fresh = await follow.pollNewer(sinceTs, committed); // committed filter state rides along — the tail honours the search (plan #81)
      if (gen !== genRef.current) return; // tailed the superseded query — the next tick polls the new one
      pollFailsRef.current = 0; // a successful poll ends any failure streak — the pause line (if any) drops with it
      setTailPaused(false);
      if (!Array.isArray(fresh) || fresh.length === 0) return;
      const seen = new Set(prev.map(entryKey));
      const add: WireLogEntry[] = [];
      for (let i = fresh.length - 1; i >= 0; i--) { // chronological answer → walk backwards to prepend newest-first
        const e = fresh[i];
        const k = entryKey(e);
        if (!seen.has(k)) { seen.add(k); add.push(e); }
      }
      if (add.length === 0) return;
      const el = listRef.current;
      // anchor the viewport unless already at top — every added row counts with its measured height, or the estimate while it is
      // not rendered yet (plan #230: wrapped rows no longer share one fixed height); the anchor effect below corrects the
      // estimate to the measured height once the row actually renders.
      if (el && el.scrollTop > 0) {
        const measured = heightsRef.current;
        const pending = pendingAnchorRef.current;
        for (const e of add) pending.set(entryKey(e), measured.get(entryKey(e)) ?? LOG_ROW_HEIGHT);
        if (pending.size > 2000) pending.delete(pending.keys().next().value as string); // insertion-ordered cap: a console left
        // in follow for days must not accumulate whole log lines as keys forever
        adjustRef.current += add.reduce((px, e) => px + (measured.get(entryKey(e)) ?? LOG_ROW_HEIGHT), 0);
      }
      setEntries((cur) => { // prepend onto the list as it is NOW — a load-older page may have landed while the poll was out
        const have = new Set(cur.map(entryKey));
        const keep = add.filter((e) => !have.has(entryKey(e)));
        return keep.length === 0 ? cur : [...keep, ...cur];
      });
    } catch {
      if (gen !== genRef.current) return; // a superseded query's failure says nothing about the new tail
      // failures stay non-fatal — the interval keeps ticking and retries — but a frozen tail no longer reads as live: the second
      // consecutive failure surfaces a dim pause line (plan #81). A 401 has already bounced the gate through the host's api() wrapper.
      pollFailsRef.current += 1;
      if (pollFailsRef.current >= 2) setTailPaused(true);
    } finally {
      pollBusyRef.current = false;
    }
  }, [follow, committed]);

  useEffect(() => {
    if (!followOn || !follow) return; // toggle-off AND unmount both clear the interval here
    const id = window.setInterval(() => void poll(), FOLLOW_POLL_MS);
    return () => window.clearInterval(id);
  }, [followOn, follow, poll]);

  // ---- windowing ------------------------------------------------------------------
  const measure = useCallback((): void => {
    const el = listRef.current;
    if (!el) return;
    // A scroll we did not write ourselves means the user moved — the centering chase stops chasing.
    if (centerRef.current && Math.abs(el.scrollTop - centerAppliedRef.current) > 1) centerRef.current = null;
    if (el.clientWidth > 0 && stripWidthRef.current !== el.clientWidth) {
      if (stripWidthRef.current > 0) { heightsRef.current.clear(); setHeightsVer((v) => v + 1); } // a width change re-wraps every row — all measurements are stale
      stripWidthRef.current = el.clientWidth;
    }
    setScroll((s) => (s.top === el.scrollTop && s.h === el.clientHeight ? s : { top: el.scrollTop, h: el.clientHeight }));
  }, []);
  useLayoutEffect(() => {
    measure();
    window.addEventListener("resize", measure);
    // A ResizeObserver catches width changes that never fire window resize (panel collapse, scrollbar appearing); jsdom
    // has none, where the estimate path already keeps geometry deterministic.
    let ro: ResizeObserver | null = null;
    if (listRef.current && typeof ResizeObserver !== "undefined") {
      ro = new ResizeObserver(() => measure());
      ro.observe(listRef.current);
    }
    return () => { window.removeEventListener("resize", measure); ro?.disconnect(); };
  }, [measure]);
  useLayoutEffect(() => { // apply a pending prepend-anchor before paint so rows under the cursor don't jump
    const el = listRef.current;
    if (el && adjustRef.current !== 0) { el.scrollTop += adjustRef.current; adjustRef.current = 0; }
    measure();
  }, [entries, measure]);

  const n = entries.length;
  const viewH = scroll.h || FALLBACK_VIEWPORT_H;

  // Row heights: one measurement per entry per strip width — the first attach reads offsetHeight (jsdom's 0 keeps the estimate,
  // matching the clientHeight fallback), later attaches skip the read so scroll churn never forces layout. A height change bumps
  // heightsVer, rebuilding the prefix sums; the sums drive slice, spacers, prepend anchor and match centering (plan #230).
  const measureRow = (key: string) => (el: HTMLDivElement | null): void => {
    if (!el || heightsRef.current.has(key)) return;
    const h = el.offsetHeight;
    if (h > 0) {
      heightsRef.current.set(key, h);
      setHeightsVer((v) => v + 1);
    }
  };
  const offsets = useMemo(() => {
    const measured = heightsRef.current;
    const offs = new Array<number>(n + 1);
    offs[0] = 0;
    for (let i = 0; i < n; i++) offs[i + 1] = offs[i] + (measured.get(entryKey(entries[i])) ?? LOG_ROW_HEIGHT);
    return offs;
  }, [entries, heightsVer, n]);
  const rowAt = (y: number): number => { // the row covering offset y — n when y is past the end
    if (n === 0) return 0;
    let lo = 0;
    let hi = n - 1;
    while (lo < hi) {
      const mid = (lo + hi + 1) >> 1;
      if (offsets[mid] <= y) lo = mid; else hi = mid - 1;
    }
    return y >= offsets[n] ? n : lo;
  };
  const start = Math.max(0, rowAt(scroll.top) - OVERSCAN);
  const end = Math.min(n, rowAt(scroll.top + viewH) + 1 + OVERSCAN);

  // Anchor correction (plan #230): prepend rows anchor at the estimate (they cannot be measured before first render);
  // once they have rendered, the correction queue moves the viewport the difference, so content under the cursor stays put.
  useLayoutEffect(() => {
    const el = listRef.current;
    const pending = pendingAnchorRef.current;
    if (!el || pending.size === 0) return;
    const live = new Set(entries.map(entryKey)); // the CURRENT render's entries — entriesRef syncs in a passive effect and lags
    const measured = heightsRef.current;
    let shift = 0;
    for (const [key, used] of pending) {
      if (!live.has(key)) { pending.delete(key); continue; } // gone with a search or a page reload — nothing to hold
      const h = measured.get(key);
      if (h !== undefined && h !== used) { pending.set(key, h); shift += h - used; }
    }
    if (shift !== 0) { el.scrollTop += shift; centerAppliedRef.current = el.scrollTop; }
    measure();
  }, [entries, offsets, measure]);
  // Centering chase (plan #230): the first jump lands on the estimate prefix sum; rows that render around it then grow
  // and shift every offset below — re-center while measurements keep landing (bounded passes, settled/user-move clears).
  useLayoutEffect(() => {
    const pending = centerRef.current;
    const el = listRef.current;
    if (!pending || !el) return;
    const i = entries.findIndex((e) => entryKey(e) === pending.key);
    if (i < 0) { centerRef.current = null; return; } // the match left the loaded set (a search replaced it)
    const h = el.clientHeight || FALLBACK_VIEWPORT_H;
    const want = Math.max(0, offsets[i] - Math.floor(h / 2) + LOG_ROW_HEIGHT);
    if (Math.abs(el.scrollTop - want) <= 1 || pending.passes <= 0) { centerRef.current = null; return; }
    centerRef.current = { key: pending.key, passes: pending.passes - 1 };
    el.scrollTop = want;
    centerAppliedRef.current = el.scrollTop;
    measure();
  }, [entries, offsets, measure]);

  // ---- match index over loaded pages ----------------------------------------------
  const matchInfo = useMemo(() => { // global per-match row list + row→globals map for tagging <mark>s of the current hit
    const rowsFlat: number[] = [];
    const globalsByRow = new Map<number, number[]>();
    if (committed.q) {
      for (let i = 0; i < entries.length; i++) {
        const ranges = highlight(entries[i].message, { q: committed.q, ci: committed.ci, re: committed.re });
        if (ranges.length === 0) continue;
        const g: number[] = [];
        for (let k = 0; k < ranges.length; k++) g.push(rowsFlat.push(i) - 1);
        globalsByRow.set(i, g);
      }
    }
    return { rowsFlat, globalsByRow, total: rowsFlat.length };
  }, [entries, committed]);

  const cycle = useCallback((dir: 1 | -1): void => {
    const total = matchInfo.total;
    if (total === 0) return;
    const cur = matchIndex !== null && matchIndex < total ? matchIndex : null;
    const next = cur === null ? (dir > 0 ? 0 : total - 1) : ((cur + dir) % total + total) % total; // wraps across loaded pages
    setMatchIndex(next);
    const el = listRef.current;
    const row = matchInfo.rowsFlat[next];
    if (!el || row === undefined) return;
    const h = el.clientHeight || FALLBACK_VIEWPORT_H;
    el.scrollTop = Math.max(0, offsets[row] - Math.floor(h / 2) + LOG_ROW_HEIGHT); // roughly center the hit — the offset is the prefix sum, so wrapped rows before it shift it (plan #230)
    centerAppliedRef.current = el.scrollTop;
    centerRef.current = { key: entryKey(entries[row]), passes: 6 }; // and keep it centered while measurements around the jump land
    measure();
  }, [entries, matchInfo, matchIndex, measure, offsets]);

  const onListKeys = (e: KeyboardEvent<HTMLDivElement>): void => {
    if (e.key !== "Enter" || !committed.q) return;
    e.preventDefault(); // Enter inside the results strip cycles matches instead of scrolling/activating rows
    cycle(e.shiftKey ? -1 : 1);
  };

  // ---- rendering ---------------------------------------------------------------------
  const renderMsg = (message: string, globals: number[] | undefined): ReactNode => {
    const ranges = highlight(message, committed); // q/ci/re straight off the committed query — qnot never highlights by construction
    if (ranges.length === 0) return message;
    const out: ReactNode[] = [];
    let pos = 0;
    ranges.forEach(([a, b], g) => {
      if (a > pos) out.push(message.slice(pos, a));
      const gi = globals?.[g] ?? -1;
      out.push(<mark key={g} className={gi >= 0 && gi === matchIndex ? "lc-hit lc-hit-current" : "lc-hit"}>{message.slice(a, b)}</mark>);
      pos = b;
    });
    if (pos < message.length) out.push(message.slice(pos));
    return out;
  };
  const rowClass = (e: WireLogEntry): string => e.level === "debug" || e.level === "warn" || e.level === "error" ? `log-console-row lr-${e.level}` : "log-console-row";

  const shownMatches = matchIndex !== null && matchIndex < matchInfo.total ? matchIndex + 1 : 0;
  const visible = entries.slice(start, end);

  // No-match note: only a committed search whose filters can actually exclude rows (q/exclude/time window/level subset — buildParams
  // normalizes an empty level selection back to "all", ci/re are flags on q, not filters) that came back empty with no error and no
  // truncation. An unfiltered first load or follow-mode empty tail stays silent; the error line and truncated banner win, never together.
  const hasCommittedFilters = committed.q !== "" || committed.exclude !== "" || committed.preset !== null
    || (committed.levels.length > 0 && committed.levels.length < ALL_LEVELS.length);
  const showNoMatch = hasCommittedFilters && entries.length === 0 && errText === "" && !truncated;

  return (
    <div className={"log-console" + (compactTime ? " compact-time" : "")}>
      {/* controls commit ONLY on submit (button click or Enter in a field) — no debounce auto-search anywhere */}
      <form className="log-console-controls" onSubmit={(e) => { e.preventDefault(); commit(); }}>
        <input className="log-console-q" aria-label="contains" placeholder="search log lines…" value={draft.q} onChange={(e) => setDraft((d) => ({ ...d, q: e.target.value }))} />
        <button
          type="button"
          className={"chip log-console-level-all" + (draft.levels.length === ALL_LEVELS.length ? " active" : "")}
          aria-pressed={draft.levels.length === ALL_LEVELS.length}
          onClick={() => setDraft((d) => ({ ...d, levels: d.levels.length === ALL_LEVELS.length ? [] : [...ALL_LEVELS] }))}
        >
          all
        </button>
        {ALL_LEVELS.map((lv) => (
          <label key={lv} className="log-console-level">
            <input
              type="checkbox"
              aria-label={`level ${lv}`}
              checked={draft.levels.includes(lv)}
              onChange={() => setDraft((d) => ({ ...d, levels: d.levels.includes(lv) ? d.levels.filter((x) => x !== lv) : ALL_LEVELS.filter((x) => x === lv || d.levels.includes(x)) }))}
            />
            {lv}
          </label>
        ))}
        {/* exclude + ci/re behind a collapsed "advanced" disclosure (plan #74 task 03) — purely visual grouping: the controls stay
            form controls in this form, so Enter still commits and draft/commit/hash/persist semantics are untouched */}
        <details className="log-console-advanced">
          <summary>advanced</summary>
          <input className="log-console-exclude" aria-label="exclude" placeholder="exclude" value={draft.exclude} onChange={(e) => setDraft((d) => ({ ...d, exclude: e.target.value }))} />
          <label><input type="checkbox" aria-label="case insensitive" checked={draft.ci} onChange={(e) => setDraft((d) => ({ ...d, ci: e.target.checked }))} />ci</label>
          <label><input type="checkbox" aria-label="regex" checked={draft.re} onChange={(e) => setDraft((d) => ({ ...d, re: e.target.checked }))} />re</label>
        </details>
        {/* the time-window presets are the kit ChipGroup — the pressed chip is the active window (plan #66: one chip primitive, one look) */}
        <ChipGroup
          options={PRESET_CHIPS.map((p) => ({ value: p, label: p }))}
          value={draft.preset}
          onChange={(p) => setDraft((d) => ({ ...d, preset: d.preset === p ? null : (p as TimePreset) }))}
          label="time window"
        />
        {draft.preset === "custom" && (
          <>
            <input className="log-console-dt" type="datetime-local" step={1} aria-label="from (UTC)" value={draft.customFrom} onChange={(e) => setDraft((d) => ({ ...d, customFrom: e.target.value }))} />
            <input className="log-console-dt" type="datetime-local" step={1} aria-label="to (UTC)" value={draft.customTo} onChange={(e) => setDraft((d) => ({ ...d, customTo: e.target.value }))} />
          </>
        )}
        <button type="submit" className="log-console-search" disabled={loading}>{loading ? "searching…" : "search"}</button>
        {follow && (
          <span className="log-console-follow">
            <Switch size="sm" checked={followOn} onChange={setFollowOn} ariaLabel="follow" label="follow" />
          </span>
        )}
        {showCount && <span className="log-console-total">{entries.length} lines</span>}
        {toolbarActions}
      </form>

      <p className="log-console-error">{errText}</p>
      {truncated && ( // flag-only contract — M beyond the page is unknowable, same wording as today's server card
        <p className="log-console-truncated">{`showing ${entries.length}, and more entries exist past them — narrow the window or add filters.`}</p>
      )}
      {!!committed.q && (
        <div className="log-console-matches">
          <span className="log-console-count">{`${shownMatches}/${matchInfo.total}`}</span>
          <button type="button" className="log-console-prev" aria-label="previous match" disabled={matchInfo.total === 0} onClick={() => cycle(-1)}>prev</button>
          <button type="button" className="log-console-next" aria-label="next match" disabled={matchInfo.total === 0} onClick={() => cycle(1)}>next</button>
        </div>
      )}
      {showNoMatch && <p className="log-console-no-match">no entries match — relax the filters.</p>}
      {/* failed follow tail (plan #81) — borrows the dim no-match note look, own hook class; gone as soon as a poll succeeds again */}
      {tailPaused && <p className="log-console-no-match log-console-tailpaused">tail paused — retrying…</p>}

      {/* tabIndex so Enter/Shift+Enter can cycle matches while results are focused; rows wrap and carry their measured height in the window math */}
      <div ref={listRef} className="log-console-list" tabIndex={0} onScroll={measure} onKeyDown={onListKeys}>
        {start > 0 && <div aria-hidden="true" style={{ height: offsets[start] }} />}
        {visible.map((e, k) => {
          const i = start + k;
          return (
            <div key={`${i}|${entryKey(e)}`} className={rowClass(e)} data-row={i} ref={measureRow(entryKey(e))}>
              <span className="lr-ts" title={e.tsUtc ?? ""}>
                <span className="lr-ts-full">{e.tsUtc ?? ""}</span>
                <span className="lr-ts-compact">{compactTime ? clockTs(e.tsUtc) : compactTs(e.tsUtc)}</span>
              </span>
              {e.level && e.level !== "info" ? <span className="lr-lvl">[{e.level}]</span> : null}
              <span className="lr-msg">{renderMsg(e.message, matchInfo.globalsByRow.get(i))}</span>
            </div>
          );
        })}
        {end < n && <div aria-hidden="true" style={{ height: offsets[n] - offsets[end] }} />}
      </div>

      {cursor && (
        <button type="button" className="log-console-older" disabled={loadingOlder} onClick={() => void loadOlder()}>{loadingOlder ? "loading…" : "load older"}</button>
      )}
    </div>
  );
}
