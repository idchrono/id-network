// The Logs page (old #page-logs) split into two sub-tabs (plan log-search-console task 07), mirroring Routing's pattern:
// the active sub lives in the store (logsSub), App's hash effects mirror it as "#/logs/search" (bare "#/logs" = live), and
// both panels stay MOUNTED under .hidden once booted so drafts and buffers survive every switch.
//
// LIVE (exactly today's buffer view): the tail fed by the SSE "log" event (capped at 400 lines in the store, exactly
// app.js's appendLog cap) and seeded from GET /api/logs on entry. Auto-scroll follows the tail only while the box sits at
// its bottom — scrolling up pauses it (so history stays readable) and the floating "↓ follow" button resumes it. A
// substring filter, per-line warn/error colouring, copy-all and a .log download sit on top. Warn/err rows are clickable:
// activating one opens an incident window of ±50 lines around it — every row carries its UTC ISO timestamp + level marker
// next to the message (the SSE frame's tsUtc/level when present), prev/next walks the loaded warn/error occurrences, and a
// copy button emits `from=<ts>` / `to=<ts>`, a blank line and all window lines for task-06's server UI. When the clicked
// row sits near an edge of what is loaded (the ±50 clipped), deeper context comes from GET own /api/logs?from=&to=.
//
// SEARCH (plan log-search-console): the shared LogConsole wired to this host's auth'd api(). fetchPage maps PageParams →
// GET /api/logs?<buildParams output keys> (token flows through useClient().api; defaults omit everything, so a plain load
// hits the bare endpoint whose frozen legacy {lines} answer simply renders as "no matching lines"). contextFetcher is the
// same endpoint with from/to around a row's ts. No follow source here — SSE lives in Live. The console serializes its
// committed query into "#/logs/search?q=…" via replaceState (router matchers strip the "?…"), keeping Back/Forward sane.
// It lazy-mounts on the first visit so entering the app never fires a Search request nobody asked for, then stays mounted.
//
// Log-management controls (plan sqlite-storage-and-server-dashboard task 14, mirroring the server admin UI's task 11): a level bar loads
// GET /api/logs/level at mount and PUTs on change (source badge + a warning while a startup flag/env override will re-assert itself next
// restart); "clean older than 7 days" previews with one bounded oldest-first query over /api/logs, confirms BEFORE any POST through the
// accessible useConfirm dialog (this SPA bans native confirm — modal-confirm.test.tsx scans for it), then toasts the deleted count; and a
// .gz button hits /api/logs/archive with the exact committed search filters resolved off the hash (sort/limit/cursor are paging — never
// ride on an attachment). The client endpoint answers oldest-sort queries without `truncated`, so a full preview page reads "~N+".
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import LogConsole from "@shared/logconsole/LogConsole";
import type { PageParams, PageResult, WireLogEntry as SharedWireLogEntry } from "@shared/logconsole/types";
import { buildParams, parseQuery } from "@shared/logconsole/queryState";
import { useClient } from "../client";
import Modal from "../components/Modal";
import { useConfirm } from "../components/Confirm";
import { shallowEqual, useStore } from "../store";
import type { LogsSub } from "../store";
import { adjacentIncident, effectiveLogLevel, incidentCopyText, incidentFetchRanges, incidentIndices, incidentWindow, isAtBottom, isoUtcMs } from "../utils";

// A filtered /api/logs entry (task-02 shape): chronological {tsUtc, level, message}, cap 5000.
interface WireLogEntry {
  tsUtc?: string | null;
  level?: "debug" | "info" | "warn" | "error" | null;
  message: string;
}

const SUB_TABS: { sub: LogsSub; label: string }[] = [
  { sub: "live", label: "Live" },
  { sub: "search", label: "Search" },
];

const SEARCH_HASH_BASE = "#/logs/search"; // the route segment LogConsole owns; its params serialize under it
const LEVEL_TOKENS = ["debug", "info", "warn", "error"]; // GET/PUT /api/logs/level wire tokens (StatsLogApi contract)
const CLEAN_OLDER_THAN_DAYS = 7; // POST /api/logs/clean's fixed horizon — mirrors StatsLogApi.CleanOlderThanDays
const CLEAN_PREVIEW_LIMIT = 500; // bounded preview page for the confirm dialog; a full page reads "~N+" (`truncated` absent on oldest-sort)
const entryKey = (e: WireLogEntry): string => `${String(e.tsUtc)}|${String(e.level)}|${e.message}`; // the server's own dedupe key
const tsMsOf = (ts: string | null | undefined): number => {
  const t = Date.parse(String(ts ?? ""));
  return Number.isNaN(t) ? Infinity : t;
};

// Merge fetched entries into an already-sorted list, dropping exact duplicates and keeping chronological order.
function mergeEntries(prev: WireLogEntry[], incoming: WireLogEntry[]): WireLogEntry[] {
  const keys = new Set(prev.map(entryKey));
  const out = [...prev];
  for (const e of incoming) if (!keys.has(entryKey(e))) { keys.add(entryKey(e)); out.push(e); }
  return out.sort((a, b) => tsMsOf(a.tsUtc) - tsMsOf(b.tsUtc)); // stable — equal stamps keep arrival order
}

export default function LogsPage({ hidden }: { hidden: boolean }) {
  const { copyText, api, d, getState, toast } = useClient();
  const ask = useConfirm(); // accessible promise confirm — native dialogs are banned in this SPA (modal-confirm.test.tsx)
  const logsSub = useStore((x) => x.logsSub); // one source of truth with App's hash sync (routingSub precedent)
  const logLines = useStore((x) => x.logLines); // the only slices this page renders — a stats frame never touches them
  const logMeta = useStore((x) => x.logMeta, shallowEqual);
  const boxRef = useRef<HTMLDivElement>(null);
  const [follow, setFollow] = useState(true);
  const [filter, setFilter] = useState("");

  // Search lazy-boot latch (derived state): the first time Search becomes active we snapshot location.hash so LogConsole
  // restores a reloaded "#/logs/search?q=…" link; from then on it stays mounted and keeps its own draft/committed state.
  const [searchBootHash, setSearchBootHash] = useState<string | null>(null);
  if (searchBootHash === null && logsSub === "search") setSearchBootHash(location.hash || "");

  // PageParams → query string using exactly task-05's buildParams output keys (the console already omits every default,
  // so an unfiltered load is the bare "/api/logs" whose frozen legacy shape yields no entries).
  const fetchPage = useCallback(async (p: PageParams): Promise<PageResult> => {
    const q = new URLSearchParams();
    if (p.from) q.set("from", p.from);
    if (p.to) q.set("to", p.to);
    if (p.levels?.length) q.set("levels", p.levels.join(","));
    if (p.q) q.set("q", p.q);
    if (p.qnot) q.set("qnot", p.qnot);
    if (p.ci) q.set("ci", "1"); // FlagOn semantics server-side: present means on — mirror serializeQuery's "1"
    if (p.re) q.set("re", "1");
    if (p.sort) q.set("sort", p.sort);
    if (typeof p.limit === "number") q.set("limit", String(p.limit));
    if (p.cursor) q.set("cursor", p.cursor);
    const qs = q.toString();
    const res = await api<{ entries?: SharedWireLogEntry[]; truncated?: boolean; nextCursor?: string }>(`/api/logs${qs ? "?" + qs : ""}`);
    return {
      entries: Array.isArray(res?.entries) ? res.entries : [],
      ...(res?.truncated !== undefined && { truncated: res.truncated }),
      ...(res?.nextCursor !== undefined && { nextCursor: res.nextCursor }),
    };
  }, [api]);

  // ± context for an expanded row: the same endpoint with a tight from/to window around its timestamp (oldest-first,
  // exactly what LogConsole expects back from a contextFetcher).
  const contextFetcher = useCallback(async (fromIso: string, toIso: string): Promise<SharedWireLogEntry[]> => {
    const q = new URLSearchParams({ from: fromIso, to: toIso });
    const res = await api<{ entries?: SharedWireLogEntry[] }>("/api/logs?" + q.toString());
    return Array.isArray(res?.entries) ? res.entries : [];
  }, [api]);

  // ---- log-management controls (plan sqlite-storage-and-server-dashboard task 14, mirroring the server admin UI's task 11) ----------

  // Level bar: GET /api/logs/level at mount answers {level, source}; the select PUTs immediately and adopts the server's answer
  // (source flips to "settings"). A flag/env startup override wins again at the NEXT boot — hence the warning while those show.
  const [levelInfo, setLevelInfo] = useState<{ level: string; source: string } | null>(null);
  const [cleaning, setCleaning] = useState(false); // clean preview→confirm→POST round trip in flight — button disabled meanwhile
  useEffect(() => {
    void api<{ level?: unknown; source?: unknown }>("/api/logs/level")
      .then((res) => {
        if (typeof res?.level === "string") setLevelInfo({ level: res.level, source: String(res.source ?? "") });
      })
      .catch(() => {
        /* no route (old host) or a failed read → the selector stays hidden rather than lying about state */
      });
  }, [api]);

  const changeLevel = useCallback(async (next: string): Promise<void> => {
    try {
      const res = await api<{ level?: unknown; source?: unknown }>("/api/logs/level", { method: "PUT", body: JSON.stringify({ level: next }) });
      setLevelInfo({ level: String(res?.level ?? next), source: String(res?.source ?? "settings") });
      toast(`log level → ${String(res?.level ?? next)}`);
    } catch (e) {
      toast(`set log level failed: ${(e as Error).message}`, true); // controlled select reverts — state never moved
    }
  }, [api, toast]);

  // Clean horizon mirrors POST /api/logs/clean's fixed 7-day cutoff (StatsLogApi.CleanOlderThanDays). The preview is one bounded
  // filtered GET (`to` = cutoff, oldest-first default sort, capped page): row 0 is the oldest doomed line. This endpoint omits
  // `truncated` on oldest-sort answers, so a full page alone bounds the count from below ("~N+").
  const cleanOldLogs = useCallback(async (): Promise<void> => {
    setCleaning(true);
    try {
      const cutoff = new Date(Date.now() - CLEAN_OLDER_THAN_DAYS * 86_400_000).toISOString();
      const q = new URLSearchParams({ to: cutoff, limit: String(CLEAN_PREVIEW_LIMIT) }).toString();
      const res = await api<{ entries?: SharedWireLogEntry[]; truncated?: boolean }>("/api/logs?" + q);
      const rows = Array.isArray(res?.entries) ? res.entries : [];
      if (rows.length === 0) {
        toast(`no log lines older than ${CLEAN_OLDER_THAN_DAYS} days — nothing to delete`); // Android (no store) lands here too: valid empty answer, deleted:0 posture
        return;
      }
      const n = `${rows.length}${res?.truncated === true || rows.length >= CLEAN_PREVIEW_LIMIT ? "+" : ""}`;
      const ok = await ask({
        title: "Clean logs",
        message: `${n} persisted log lines are older than ${CLEAN_OLDER_THAN_DAYS} days (oldest ${String(rows[0]?.tsUtc ?? "?")}). Delete them? This cannot be undone.`,
        confirmLabel: "delete lines",
        danger: true,
      });
      if (!ok) return;
      const done = await api<{ deleted?: number }>("/api/logs/clean", { method: "POST" });
      toast(`deleted ${String(done?.deleted ?? 0)} log lines older than ${CLEAN_OLDER_THAN_DAYS} days`);
    } catch (e) {
      toast(`clean failed: ${(e as Error).message}`, true); // passthrough of the endpoint's own {error}, like search errors
    } finally {
      setCleaning(false);
    }
  }, [api, ask, toast]);

  // Current filters = the Search console's last committed query (resolved through shared queryState so preset chips become concrete
  // from/to bounds at click time). sort/limit/cursor are paging and ignored by the attachment routes — never sent. A bare "#/logs"
  // hash parses to no params → an unfiltered archive, exactly what is on screen when nothing was ever searched.
  const currentFilterParams = useCallback((): string => {
    const p = buildParams(parseQuery(window.location.hash || ""), undefined, Date.now());
    const q = new URLSearchParams();
    if (p.from) q.set("from", p.from);
    if (p.to) q.set("to", p.to);
    if (p.levels?.length) q.set("levels", p.levels.join(","));
    if (p.q) q.set("q", p.q);
    if (p.qnot) q.set("qnot", p.qnot);
    if (p.ci) q.set("ci", "1");
    if (p.re) q.set("re", "1");
    return q.toString();
  }, []);

  // Authorized blob download for one /api/logs/<route> attachment: api() parses JSON and a plain <a href> cannot carry auth — raw fetch
  // with the store's token → object URL → programmatic click → revoke; 401 bounces to the gate like every other route (the api wrapper's
  // own on401 never sees this fetch), non-ok passes the endpoint's {error} text through the toast.
  const fetchAttachment = useCallback(async (route: string, fileName: string): Promise<void> => {
    const qs = currentFilterParams();
    try {
      const token = getState().token;
      const res = await fetch(`/api/logs/${route}${qs ? "?" + qs : ""}`, { headers: token ? { Authorization: "Bearer " + token } : {} });
      if (res.status === 401) {
        d({ type: "gate", message: "token rejected — enter a valid token" });
        return;
      }
      if (!res.ok) {
        let msg = "";
        try {
          msg = ((await res.json()) as { error?: string })?.error ?? "";
        } catch { /* non-JSON body — fall through to the status text */ }
        throw new Error(msg || "HTTP " + res.status);
      }
      const url = URL.createObjectURL(await res.blob());
      const a = document.createElement("a");
      a.href = url;
      a.download = fileName;
      document.body.appendChild(a);
      a.click();
      a.remove();
      URL.revokeObjectURL(url);
    } catch (e) {
      toast(`download failed: ${(e as Error).message}`, true); // passthrough of the endpoint's own {error} text, like search errors
    }
  }, [currentFilterParams, getState, d, toast]);

  // The gzip sibling (/api/logs/archive, task 13): same filters resolved at click time, served as logs-<stamp>.log.gz content-type
  // application/gzip — the local name keeps this page's idnet-client-<stamp> download naming.
  const downloadArchive = useCallback((): Promise<void> => fetchAttachment("archive", `idnet-client-${new Date().toISOString().replace(/[:.]/g, "-")}.log.gz`), [fetchAttachment]);


  // Incident modal state: the clicked line's index into loaded history (null closes), plus fetched deeper context kept in
  // page-local state so it never disturbs logLines — follow/filter/copy-all of the plain view stay exactly as they were.
  const [sel, setSel] = useState<number | null>(null);
  const [deeperBefore, setDeeperBefore] = useState<WireLogEntry[]>([]);
  const [deeperAfter, setDeeperAfter] = useState<WireLogEntry[]>([]);

  // The filter as an index list so each row keeps its store position (meta lookup + modal anchoring). Blank shows all.
  const visible = useMemo(() => {
    const q = filter.trim().toLowerCase();
    return logLines.map((line, i) => ({ line, i })).filter(({ line }) => !q || line.toLowerCase().includes(q));
  }, [logLines, filter]);

  useLayoutEffect(() => {
    const el = boxRef.current;
    if (el && follow && !hidden) el.scrollTop = el.scrollHeight; // also on re-show: a hidden box has no height to scroll
  }, [visible, follow, hidden]);

  // Deeper context for an edge-clipped window. The anchors snapshot at selection time — the effect keys only on `sel`, so a
  // live SSE tail while the modal is open never re-triggers fetches; one attempt per direction per selected anchor via fetchedRef.
  const storeTs = useMemo(() => logLines.map((_, i) => ({ tsUtc: logMeta[i]?.tsUtc ?? null })), [logLines, logMeta]);
  const fetchedRef = useRef(new Set<string>());
  useEffect(() => {
    if (sel === null || !storeTs.length) return;
    let live = true;
    const ranges = incidentFetchRanges(storeTs, sel);
    if (ranges.before && !fetchedRef.current.has(`b:${ranges.before.to}`)) {
      fetchedRef.current.add(`b:${ranges.before.to}`);
      const q = new URLSearchParams(); // from omitted → unbounded below; to inclusive one tick before the oldest known stamp in view
      q.set("to", isoUtcMs(ranges.before.to));
      api<{ entries?: WireLogEntry[] }>("/api/logs?" + q.toString())
        .then((r) => live && r.entries?.length !== undefined && setDeeperBefore((prev) => mergeEntries(prev, r.entries || [])))
        .catch(() => {}); // own endpoint unreachable: the modal just shows what is loaded
    }
    if (ranges.after && !fetchedRef.current.has(`a:${ranges.after.from}`)) {
      fetchedRef.current.add(`a:${ranges.after.from}`);
      const q = new URLSearchParams(); // from inclusive one tick after the newest known stamp in view; to omitted → unbounded above
      q.set("from", isoUtcMs(ranges.after.from));
      api<{ entries?: WireLogEntry[] }>("/api/logs?" + q.toString())
        .then((r) => live && r.entries?.length !== undefined && setDeeperAfter((prev) => mergeEntries(prev, r.entries || [])))
        .catch(() => {});
    }
    return () => { live = false; };
    // eslint-disable-next-line react-hooks/exhaustive-deps -- storeTs/api intentionally snapshot at click time; the `sel` change is the only trigger wanted (a live SSE tail must not re-fire fetches)
  }, [sel]);

  const viewRows: WireLogEntry[] = useMemo(
    () => [...deeperBefore, ...logLines.map((line, i) => ({ message: line, tsUtc: logMeta[i]?.tsUtc ?? null, level: logMeta[i]?.level ?? null })), ...deeperAfter], // fetched context wraps the loaded block; chronological within each segment (mergeEntries sorts), store order between them
    [deeperBefore, deeperAfter, logLines, logMeta],
  );

  const clicked = sel === null ? -1 : Math.min(sel + deeperBefore.length, viewRows.length - 1); // index into the merged rows — fetched-before shifts the loaded block right
  const win = sel === null || !viewRows.length ? null : incidentWindow(clicked, viewRows.length);
  const windowLines = win ? viewRows.slice(win.lo, win.hi + 1) : [];
  const clickedInWindow = win ? clicked - win.lo : -1; // the current-row marker is compared against slice-local indices

  // The copy block always ships its lines ("optionally all lines" resolved to: yes). from/to bound the earliest/latest known
  // stamps among window rows; null only when none is known (pure legacy seed) — fetched context counts once it lands.
  const copyBlock = win ? incidentCopyText(viewRows.map((r) => ({ text: r.message, tsUtc: r.tsUtc })), clicked) : null;

  // prev/next walks LOADED history only (plan wording); recomputed per render so LOG_CAP trimming shifts it correctly.
  const rail = useMemo(() => incidentIndices(logLines, logMeta), [logLines, logMeta]);
  const selSafe = sel === null ? -1 : Math.min(sel, logLines.length - 1);
  const prevIncident = adjacentIncident(rail, selSafe, -1);
  const nextIncident = adjacentIncident(rail, selSafe, 1);

  const download = () => {
    const url = URL.createObjectURL(new Blob([logLines.join("\n") + "\n"], { type: "text/plain" }));
    const a = document.createElement("a");
    a.href = url;
    a.download = `idnet-client-${new Date().toISOString().replace(/[:.]/g, "-")}.log`;
    document.body.appendChild(a);
    a.click();
    a.remove();
    URL.revokeObjectURL(url);
  };

  return (
    <div id="page-logs" className={"single page" + (hidden ? " hidden" : "")}>
      <section className="card-block">
        {/* sub-tabs exactly like Routing's segmented control; the hash effect mirrors the pick into "#/logs/search" */}
        <div className="subtabs" role="tablist" aria-label="log views">
          {SUB_TABS.map((t) => (
            <button
              key={t.sub}
              id={"subtab-" + t.sub}
              data-logs-sub={t.sub}
              role="tab"
              className={logsSub === t.sub ? "active" : undefined}
              aria-selected={logsSub === t.sub}
              onClick={() => d({ type: "page", page: "logs", logsSub: t.sub })}
            >
              {t.label}
            </button>
          ))}
        </div>

        {/* log-management controls (task 14): shared by both sub-tabs — the level and retention are process-wide, and the .gz carries the
            Search console's last committed filters whatever sub-tab you happen to look at */}
        <div className="btns" id="log-controls">
          <button id="log-archive" className="ghost" title="the last committed search's content gzip-compressed" onClick={() => void downloadArchive()}>download .gz</button>
          <button
            id="log-clean"
            className="ghost danger"
            disabled={cleaning}
            title={"delete persisted log lines older than " + CLEAN_OLDER_THAN_DAYS + " days — shows what would go first"}
            onClick={() => void cleanOldLogs()}
          >
            {cleaning ? "checking…" : `clean older than ${CLEAN_OLDER_THAN_DAYS} days`}
          </button>
        </div>

        {/* level management bar: effective level + its source; changing it PUTs immediately and applies live */}
        {levelInfo && (
          <div className="field" id="log-level-bar">
            <label htmlFor="log-level">
              {"client log level "}
              <span className="badge" id="log-level-source">{`source: ${levelInfo.source}`}</span>
            </label>
            <select id="log-level" value={levelInfo.level} onChange={(e) => void changeLevel(e.target.value)}>
              {LEVEL_TOKENS.map((l) => (
                <option key={l} value={l}>{l}</option>
              ))}
            </select>
            {(levelInfo.source === "flag" || levelInfo.source === "env") && (
              <p className="warn-text" id="log-level-warning">
                {"a startup override (--log-level / IDNET_LOG_LEVEL) wins again at the next restart — this change applies now, until then."}
              </p>
            )}
          </div>
        )}

        {/* Live stays mounted always — SSE buffer, follow state and the incident modal anchor are store/page state this very view owns */}
        <div id="logs-panel-live" role="tabpanel" data-logs-panel="live" aria-labelledby="subtab-live" className={logsSub === "live" ? undefined : " hidden"}>
          <div className="net-head">
            <h2>Log</h2>
            <span className="spacer"></span>
            <input id="log-filter" className="log-filter" aria-label="filter log lines" placeholder="filter…" spellCheck="false" value={filter} onChange={(e) => setFilter(e.target.value)} />
            <button id="log-copy" className="ghost" onClick={() => void copyText(logLines.join("\n"), `${logLines.length} log line(s)`)}>
              copy all
            </button>
            <button id="log-download" className="ghost" onClick={download}>
              download .log
            </button>
          </div>
          <div className="log-wrap">
            <div id="log" className="log" role="log" ref={boxRef} onScroll={(e) => setFollow(isAtBottom(e.currentTarget))}>
              {visible.map(({ line, i }) => {
                const level = effectiveLogLevel(line, logMeta[i]); // explicit SSE token when present, else the legacy keyword heuristic (seed path)
                const clickable = level === "err" || level === "warn"; // an incident entry point; plain rows stay inert like before — no extra class, so existing styling/tests hold
                return (
                  <div
                    key={i}
                    className={"log-line" + (level ? " " + level : "")}
                    role={clickable ? "button" : undefined}
                    tabIndex={clickable ? 0 : -1}
                    aria-label={clickable ? "open incident window around this line" : undefined}
                    onClick={() => clickable && setSel(i)}
                    onKeyDown={(e) => { if (!clickable) return; if (e.key === "Enter") setSel(i); else if (e.key === " ") { e.preventDefault(); setSel(i); } }}
                  >
                    {line}
                  </div>
                );
              })}
            </div>
            {!follow && (
              <button id="log-follow" className="log-follow primary" onClick={() => setFollow(true)}>
                ↓ follow
              </button>
            )}
          </div>
        </div>

        {/* Search lazy-mounts on its first activation and then survives every switch (drafts + loaded pages persist) */}
        {searchBootHash !== null && (
          <div id="logs-panel-search" role="tabpanel" data-logs-panel="search" aria-labelledby="subtab-search" className={logsSub === "search" ? undefined : " hidden"}>
            <LogConsole
              fetchPage={fetchPage}
              contextFetcher={contextFetcher}
              follow={null} // SSE tailing lives in the Live sub-tab — no polling source here
              initialHashState={searchBootHash}
              hashBase={SEARCH_HASH_BASE}
              storageKeyPrefix="client-logs"
            />
          </div>
        )}
      </section>

      {sel !== null && win && windowLines.length > 0 && (
        <Modal title={`Incident — ${windowLines.length} line(s) around the clicked warn/error`} onClose={() => setSel(null)}>
          <p className="hint" id="incident-note">±50 lines of context{deeperBefore.length + deeperAfter.length ? " including fetched file-backed entries" : ""}. Copy hands a parseable UTC window (from/to stamps, then all lines).</p>
          <div id="incident-lines" role="log" className="incident-log">
            {windowLines.map((r, k) => {
              const level = effectiveLogLevel(r.message, r); // explicit token first; heuristic fallback for stamp-less seed rows
              const si = k - deeperBefore.length; // loaded-line position when this row comes from the store (fetched context is display-only)
              const inStore = sel !== null && si >= 0 && si < logLines.length;
              const jumpable = inStore && (level === "err" || level === "warn"); // only loaded incidents are selectable targets; fetched context is display-only
              return (
                <div key={k} className={"log-line incident-row" + (level ? " " + level : "")}>
                  <span className="ir-ts">{r.tsUtc || "—"}</span>
                  {level && <b className="ir-lvl">{level === "err" ? "[error]" : level === "debug" ? "[debug]" : "[warn]"}</b>}
                  <span className={"ir-msg" + (k === clickedInWindow ? " ir-current" : "")} role={jumpable ? "button" : undefined} tabIndex={jumpable ? 0 : -1} onClick={() => jumpable && setSel(si)} onKeyDown={(e) => { if (!jumpable) return; if (e.key === "Enter") setSel(si); else if (e.key === " ") { e.preventDefault(); setSel(si); } }}>
                    {r.message}
                  </span>
                </div>
              );
            })}
          </div>
          <div className="btns">
            <button id="incident-prev" disabled={prevIncident === null} onClick={() => prevIncident !== null && setSel(prevIncident)}>← prev</button>
            <button id="incident-next" disabled={nextIncident === null} onClick={() => nextIncident !== null && setSel(nextIncident)}>next →</button>
            <span className="spacer"></span>
            {copyBlock ? (
              <button id="incident-copy" data-autofocus className="primary" onClick={() => void copyText(copyBlock, "incident window")}>copy</button>
            ) : (
              <span className="dim">no UTC timestamps in this window yet — nothing to name from/to by</span>
            )}
            <button id="incident-close" className="ghost" onClick={() => setSel(null)}>close</button>
          </div>
        </Modal>
      )}
    </div>
  );
}
