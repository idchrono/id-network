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
// Virtualization: hand-rolled fixed-height windowing (~50 LOC below) — rows are LOG_ROW_HEIGHT px with nowrap + per-row x-scroll, the list
// renders only [scrollTop/ROW − OVERSCAN, (scrollTop+viewH)/ROW + OVERSCAN] between two spacer divs. jsdom reports clientHeight 0, so an
// unmeasured container falls back to FALLBACK_VIEWPORT_H which mirrors the CSS height of .log-console-list — keep all three numbers aligned.
//
// Row expansion design decision: the clicked row's detail (full message + ±CONTEXT_LINES context lines via contextFetcher) renders in a
// PINNED DETAIL PANE BELOW the virtualized strip instead of inline under the row. Inline blocks would break the fixed-row-height invariant
// that makes measurement-free windowing honest; an absolutely-positioned overlay floats over content and steals clicks. The pinned pane
// keeps every row exactly LOG_ROW_HEIGHT tall while still reading as "detail for this entry", and one-click-to-toggle semantics hold.
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import type { KeyboardEvent, ReactNode } from "react";
import { ChipGroup } from "../components/ChipGroup";
import type { Fetcher, WireLogEntry } from "./types";
import type { ConsoleQueryState, TimePreset } from "./queryState";
import { ALL_LEVELS, buildParams, defaultQueryState, parseQuery, serializeQuery } from "./queryState";
import { highlight } from "./highlight";
import "./LogConsole.css";

/** Fixed rendered row height in px — MUST equal the line/height math of `.log-console-row` in LogConsole.css. Exported for tests. */
export const LOG_ROW_HEIGHT = 24;
const OVERSCAN = 20; // rows rendered above/below the visible slice
const FALLBACK_VIEWPORT_H = 480; // unmeasured (jsdom) viewport — mirrors .log-console-list's CSS height
const FOLLOW_POLL_MS = 2000; // follow cadence when enabled (~2 s per plan)
const CONTEXT_LINES = 20; // ± context lines fetched around an expanded row
const CONTEXT_WINDOW_MS = 30 * 60_000; // wall-clock window asked of contextFetcher before slicing to CONTEXT_LINES each side
const PRESET_CHIPS: readonly TimePreset[] = ["15m", "1h", "6h", "today", "custom"];

/** The dedupe key every merge path shares (ts|level|message), like the existing client LogsPage mergeEntries. Exported for tests. */
export const entryKey = (e: WireLogEntry): string => `${String(e.tsUtc)}|${String(e.level)}|${e.message}`;

const tsMsOf = (ts?: string | null): number => {
  const t = Date.parse(String(ts ?? ""));
  return Number.isNaN(t) ? NaN : t;
};
/** Compact row timestamp for phone-class widths (#106): `MM-DD HH:MM:SS` sliced from the canonical UTC wire string
 *  without Date parsing (the wire is already UTC). Unparseable stamps render verbatim — a row never loses its time.
 *  The full ISO stays in the row's title and in the detail pane; which span is visible is a CSS media switch. */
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
  /** ± context lines for an expanded row as a chronological window query; absent disables fetching (detail still shows the full message). */
  contextFetcher?: ((fromIso: string, toIso: string) => Promise<WireLogEntry[]>) | null;
  /** Polling follow source; null/undefined hides the toggle entirely. */
  follow?: LogConsoleFollow | null;
  /** The host's current URL hash (`#/logs?q=…`) or bare query string to restore state from on mount. */
  initialHashState?: string;
  /** Route segment the hash is written under (e.g. `#/logs`), so hosts keep ownership of their routing prefix. Default "" writes just `?qs`. */
  hashBase?: string;
  /** Namespace for localStorage keys (persisted last committed search per host page). */
  storageKeyPrefix: string;
}

/** Expanded-row detail pane payload: the anchor entry plus its fetched ±context slice (null while in flight). */
interface Detail {
  key: string;
  entry: WireLogEntry;
  lines: WireLogEntry[] | null;
  ctxErr: string;
}

export function LogConsole(props: LogConsoleProps) {
  const { fetchPage, contextFetcher = null, follow = null, initialHashState = "", hashBase = "", storageKeyPrefix, toolbarActions, showCount, compactTime } = props;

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
  const [detail, setDetail] = useState<Detail | null>(null);
  const [followOn, setFollowOn] = useState(false);
  const [tailPaused, setTailPaused] = useState(false); // dim "tail paused — retrying…" line while the follow polls keep failing (plan #81)
  const [scroll, setScroll] = useState({ top: 0, h: 0 });

  const listRef = useRef<HTMLDivElement | null>(null);
  const entriesRef = useRef(entries);
  const adjustRef = useRef(0); // px to add to scrollTop after a follow-prepend (viewport anchoring)
  const pollBusyRef = useRef(false);
  const pollFailsRef = useRef(0); // consecutive poll failures — the 2nd renders the dim pause line, any success clears the streak
  const bootedRef = useRef(false);
  useEffect(() => { entriesRef.current = entries; }, [entries]);

  // ---- fetching ------------------------------------------------------------------
  const runSearch = useCallback(async (s: ConsoleQueryState): Promise<void> => {
    setLoading(true);
    setErr("");
    setMatchIndex(null);
    setDetail(null);
    try {
      const res = await fetchPage(buildParams(s, undefined, Date.now()));
      const rows = Array.isArray(res?.entries) ? res.entries : [];
      setEntries([...rows]); // display order == wire order: buildParams always asks for sort=newest
      setCursor(res?.nextCursor ?? null);
      setTruncated(res?.truncated === true);
    } catch (e) {
      setErr(errTextOf(e)); // server's own text verbatim, like the current card (400 bad regex etc.)
      setEntries([]);
      setCursor(null);
      setTruncated(false);
    } finally {
      setLoading(false);
      if (listRef.current) listRef.current.scrollTop = 0; // a fresh search starts at the top of the strip
      setScroll((sc) => ({ ...sc, top: 0 }));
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
    setLoadingOlder(true);
    setErr("");
    try {
      const res = await fetchPage(buildParams(committed, cursor, Date.now())); // already sort=newest — the only order a cursor is valid with
      const rows = Array.isArray(res?.entries) ? res.entries : [];
      setEntries((prev) => appendDedup(prev, rows)); // continuation pages are older → appended at the tail of newest-first
      setCursor(res?.nextCursor ?? null);
      setTruncated(res?.truncated === true);
    } catch (e) {
      setErr(errTextOf(e));
    } finally {
      setLoadingOlder(false);
    }
  }, [committed, cursor, fetchPage, loadingOlder]);

  // ---- follow polling -------------------------------------------------------------
  const poll = useCallback(async (): Promise<void> => {
    if (!follow || pollBusyRef.current) return;
    pollBusyRef.current = true;
    try {
      const prev = entriesRef.current;
      let sinceTs = ""; // newest known timestamp; "" when nothing loaded yet so hosts can pick their own floor
      for (const e of prev) {
        const t = tsMsOf(e.tsUtc);
        if (!Number.isNaN(t) && (sinceTs === "" || t > Date.parse(sinceTs))) sinceTs = String(e.tsUtc);
      }
      const fresh = await follow.pollNewer(sinceTs, committed); // committed filter state rides along — the tail honours the search (plan #81)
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
      if (el && el.scrollTop > 0) adjustRef.current += add.length * LOG_ROW_HEIGHT; // anchor the viewport unless already at top
      setEntries([...add, ...prev]);
    } catch {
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
    setScroll((s) => (s.top === el.scrollTop && s.h === el.clientHeight ? s : { top: el.scrollTop, h: el.clientHeight }));
  }, []);
  useLayoutEffect(() => {
    measure();
    window.addEventListener("resize", measure);
    return () => window.removeEventListener("resize", measure);
  }, [measure]);
  useLayoutEffect(() => { // apply a pending prepend-anchor before paint so rows under the cursor don't jump
    const el = listRef.current;
    if (el && adjustRef.current !== 0) { el.scrollTop += adjustRef.current; adjustRef.current = 0; }
    measure();
  }, [entries, measure]);

  const n = entries.length;
  const viewH = scroll.h || FALLBACK_VIEWPORT_H;
  const start = Math.max(0, Math.floor(scroll.top / LOG_ROW_HEIGHT) - OVERSCAN);
  const end = Math.min(n, Math.ceil((scroll.top + viewH) / LOG_ROW_HEIGHT) + OVERSCAN);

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
    el.scrollTop = Math.max(0, row * LOG_ROW_HEIGHT - Math.floor(h / 2) + LOG_ROW_HEIGHT); // roughly center the hit
    measure();
  }, [matchInfo, matchIndex, measure]);

  const onListKeys = (e: KeyboardEvent<HTMLDivElement>): void => {
    if (e.key !== "Enter" || !committed.q) return;
    e.preventDefault(); // Enter inside the results strip cycles matches instead of scrolling/activating rows
    cycle(e.shiftKey ? -1 : 1);
  };

  // ---- row expansion ----------------------------------------------------------------
  const onRowClick = (entry: WireLogEntry): void => {
    const key = entryKey(entry);
    if (detail && detail.key === key) { setDetail(null); return; } // second click collapses
    setDetail({ key, entry, lines: null, ctxErr: "" });
    if (!contextFetcher || !entry.tsUtc) return;
    const t = tsMsOf(entry.tsUtc);
    if (Number.isNaN(t)) return;
    contextFetcher(new Date(t - CONTEXT_WINDOW_MS).toISOString(), new Date(t + CONTEXT_WINDOW_MS).toISOString()).then((rows) => {
      const list = Array.isArray(rows) ? rows : []; // chronological window answer
      let idx = -1;
      for (let i = list.length - 1; i >= 0; i--) if (entryKey(list[i]) === key) { idx = i; break; }
      if (idx < 0) { idx = 0; while (idx < list.length && tsMsOf(list[idx].tsUtc) < t) idx++; } // anchor absent from the filtered answer → insertion point
      const hasSelf = idx < list.length && entryKey(list[idx]) === key;
      const before = list.slice(Math.max(0, idx - CONTEXT_LINES), idx);
      const self = hasSelf ? [list[idx]] : [entry]; // keep the anchor IN the slice so it renders marked as current
      const after = list.slice(idx + 1, idx + 1 + CONTEXT_LINES);
      const merged = [...before, ...self, ...after];
      setDetail((d) => (d && d.key === key ? { ...d, lines: merged } : d)); // a newer click wins over this stale response
    }).catch((e: unknown) => {
      setDetail((d) => (d && d.key === key ? { ...d, ctxErr: errTextOf(e) } : d));
    });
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
          <label className="log-console-follow">
            <input type="checkbox" aria-label="follow" checked={followOn} onChange={(e) => setFollowOn(e.target.checked)} />
            follow
          </label>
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

      {/* tabIndex so Enter/Shift+Enter can cycle matches while results are focused; rows stay fixed-height for the window math */}
      <div ref={listRef} className="log-console-list" tabIndex={0} onScroll={measure} onKeyDown={onListKeys}>
        {start > 0 && <div aria-hidden="true" style={{ height: start * LOG_ROW_HEIGHT }} />}
        {visible.map((e, k) => {
          const i = start + k;
          return (
            <div key={`${i}|${entryKey(e)}`} className={rowClass(e)} style={{ height: LOG_ROW_HEIGHT }} data-row={i} onClick={() => onRowClick(e)}>
              <span className="lr-ts" title={e.tsUtc ?? ""}>
                <span className="lr-ts-full">{e.tsUtc ?? ""}</span>
                <span className="lr-ts-compact">{compactTime ? clockTs(e.tsUtc) : compactTs(e.tsUtc)}</span>
              </span>
              {e.level && e.level !== "info" ? <span className="lr-lvl">[{e.level}]</span> : null}
              <span className="lr-msg">{renderMsg(e.message, matchInfo.globalsByRow.get(i))}</span>
            </div>
          );
        })}
        {end < n && <div aria-hidden="true" style={{ height: (n - end) * LOG_ROW_HEIGHT }} />}
      </div>

      {cursor && (
        <button type="button" className="log-console-older" disabled={loadingOlder} onClick={() => void loadOlder()}>{loadingOlder ? "loading…" : "load older"}</button>
      )}

      {/* pinned detail pane for the clicked row — see header comment for why this is NOT rendered inside the virtualized strip */}
      {detail && (
        <div className="log-console-detail">
          <pre className="lc-full">{detail.entry.message}</pre>
          <p className="lc-ctx-head">{detail.ctxErr || (detail.lines === null ? `fetching ±${CONTEXT_LINES} context lines…` : `±${CONTEXT_LINES} context lines around ${detail.entry.tsUtc ?? "?"}`)}</p>
          {(detail.lines ?? []).map((e, i) => (
            // key on position: a context slice may legitimately contain identical repeated lines
            <div key={`${String(e.tsUtc)}|${i}`} className={`lc-ctx-row${e.level === "debug" || e.level === "warn" || e.level === "error" ? ` lr-${e.level}` : ""}${entryKey(e) === detail.key ? " lc-ctx-current" : ""}`}>
              {`${e.tsUtc ?? ""} ${e.level && e.level !== "info" ? `[${e.level}] ` : ""}${e.message}`}
            </div>
          ))}
        </div>
      )}
    </div>
  );
}
