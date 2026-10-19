// The Logs page (old #page-logs): the tailing log buffer fed by the SSE "log" event (capped at 400 lines in the store,
// exactly app.js's appendLog cap) and seeded from GET /api/logs on entry. Auto-scroll follows the tail only while the box
// sits at its bottom — scrolling up pauses it (so history stays readable) and the floating "↓ follow" button resumes it.
// A substring filter, per-line warn/error colouring, copy-all and a .log download sit on top. Warn/err rows are clickable:
// activating one opens an incident window of ±50 lines around it — every row carries its UTC ISO timestamp + level marker
// next to the message (the SSE frame's tsUtc/level when present), prev/next walks the loaded warn/error occurrences, and a
// copy button emits `from=<ts>` / `to=<ts>`, a blank line and all window lines for task-06's server UI. When the clicked
// row sits near an edge of what is loaded (the ±50 clipped), deeper context comes from GET own /api/logs?from=&to=.
import { useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import { useClient } from "../client";
import Modal from "../components/Modal";
import { shallowEqual, useStore } from "../store";
import { adjacentIncident, effectiveLogLevel, incidentCopyText, incidentFetchRanges, incidentIndices, incidentWindow, isAtBottom, isoUtcMs } from "../utils";

// A filtered /api/logs entry (task-02 shape): chronological {tsUtc, level, message}, cap 5000.
interface WireLogEntry {
  tsUtc?: string | null;
  level?: "info" | "warn" | "error" | null;
  message: string;
}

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
  const { copyText, api } = useClient();
  const logLines = useStore((x) => x.logLines); // the only slices this page renders — a stats frame never touches them
  const logMeta = useStore((x) => x.logMeta, shallowEqual);
  const boxRef = useRef<HTMLDivElement>(null);
  const [follow, setFollow] = useState(true);
  const [filter, setFilter] = useState("");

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
                  {level && <b className="ir-lvl">{level === "err" ? "[error]" : "[warn]"}</b>}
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
