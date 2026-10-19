// Logs dialog (plan file-logging-incident-analysis task 06): GET /api/logs with a UTC window, level floor and substring
// filter over the day files + live ring. Manual search only by design — no auto-refresh; opening runs one default-view
// fetch (no params = newest ~500). The paste box takes the client's incident copy block (`from=`/`to=` lines per task 05)
// or a single ISO timestamp and fills both fields from it. Auth flows through api() exactly like every other admin fetch:
// a 401 bounces to the gate, a 400 renders the server's {error} text verbatim.
import { useCallback, useEffect, useState } from "react";
import type { LogEntryRow, LogsResponse } from "../types";
import { logsQuery, parseLogPaste } from "../utils";
import { useAdmin } from "../store";

export default function LogsCard() {
    const { api, closeModal } = useAdmin();
    // datetime-local fields are UTC wall-clock at second precision (the endpoint reads naive values as UTC; Z is appended on send).
    const [from, setFrom] = useState("");
    const [to, setTo] = useState("");
    const [level, setLevel] = useState("all"); // "all" never ships — the server's level param is a FLOOR (warn matches warn AND error)
    const [q, setQ] = useState("");
    const [paste, setPaste] = useState("");
    const [hint, setHint] = useState(""); // paste feedback only; errors live in .error like everywhere else
    const [rows, setRows] = useState<LogEntryRow[]>([]);
    const [truncated, setTruncated] = useState(false);
    const [errText, setErr] = useState("");
    const [loading, setLoading] = useState(false);

    // One search reads the controls as passed — explicit args keep mount and click paths identical (no stale-closure drift).
    const search = useCallback(
        async (f: string, t: string, lv: string, query: string): Promise<void> => {
            setLoading(true);
            setErr(""); // clear before every attempt, like the backups card (:489) — errors are passthrough text from api()
            try {
                const data = await api<LogsResponse>(logsQuery(f, t, lv, query));
                setRows(data.entries ?? []);
                setTruncated(data.truncated === true); // `truncated` is a flag only: the endpoint never reports M beyond this page
            } catch (e) {
                setErr((e as Error).message); // 401 → "unauthorized" (+ gate bounce in api()); 400 → server's own hint text
            } finally {
                setLoading(false);
            }
        },
        [api],
    );

    // Open on the default view: no params = newest ~500 ring+today lines, so a reviewer sees something before touching controls.
    useEffect(() => {
        void search("", "", "all", "");
    }, [search]);

    const onPasteChange = (text: string): void => {
        setPaste(text);
        if (!text.trim()) {
            setHint(""); // box emptied — nothing to say about it anymore
            return;
        }
        const w = parseLogPaste(text);
        if (!w) {
            setHint("not a copy block or ISO timestamp yet");
            return;
        }
        setFrom(w.from);
        setTo(w.to);
        setHint("window filled from the pasted timestamps — press search."); // filling only: searches stay manual (documented)
    };

    // Level colouring reuses the SPA's --warn/--err tokens via dedicated row modifiers (the global .warn/.error carry
    // paragraph-sized margins — wrong for list rows).
    const rowClass = (r: LogEntryRow): string => r.level === "warn" || r.level === "error" ? `log-row lr-${r.level}` : "log-row";

    return (
        <div className="card">
            <h2>server logs</h2>
            <p>{"Day files + live ring, queried in UTC. Leave the window empty for the newest ~500 lines; paste an incident block from a client's log view to jump straight to its timestamps."}</p>

            {/* controls — every fetch is behind search(); opening did exactly one default-view GET */}
            <div className="field">
                <label htmlFor="logs-from">from (UTC)</label>
                <input id="logs-from" type="datetime-local" step={1} value={from} onChange={(e) => setFrom(e.target.value)} />
            </div>
            <div className="field">
                <label htmlFor="logs-to">to (UTC)</label>
                <input id="logs-to" type="datetime-local" step={1} value={to} onChange={(e) => setTo(e.target.value)} />
            </div>
            <div className="field">
                <label htmlFor="logs-level">level floor</label>
                {/* the endpoint's level is a FLOOR — warn matches warn AND error; "all" simply omits the param */}
                <select id="logs-level" value={level} onChange={(e) => setLevel(e.target.value)}>
                    <option value="all">all</option>
                    <option value="info">info and up</option>
                    <option value="warn">warn and up</option>
                    <option value="error">error only</option>
                </select>
            </div>
            <div className="field">
                <label htmlFor="logs-q">contains (case-sensitive)</label>
                <input id="logs-q" placeholder="substring of the message line" value={q} onChange={(e) => setQ(e.target.value)} />
            </div>
            <div className="field">
                <label htmlFor="logs-paste">paste an incident block or one timestamp</label>
                {/* task-05 copy format: `from=<ISO>` / `to=<ISO>` then a blank line and all window lines; the lone-ts fallback is ±30 min */}
                <textarea id="logs-paste" rows={4} placeholder={"from=2026-10-19T12:33:05.123Z\nto=2026-10-19T12:38:41.900Z\n\n…window lines…\n—or just one ISO timestamp for ±30 min around it"} value={paste} onChange={(e) => onPasteChange(e.target.value)} />
                <p className="dim" id="logs-paste-hint">{hint}</p>
            </div>

            {/* btns order follows the backups card: action, close, inline error */}
            <div className="btns">
                <button
                    id="logs-search"
                    className="primary"
                    disabled={loading} // no auto-refresh anywhere — this button (and mount) are the only fetch triggers
                    onClick={() => void search(from, to, level, q)}
                >
                    {loading ? "searching…" : "search"}
                </button>
                <button id="logs-close" className="ghost" onClick={closeModal}>
                    close
                </button>
                <p className="error">{errText}</p>
            </div>

            {/* the truncated flag is a boolean — M beyond this page is unknowable from the wire shape, so the banner says "more exist", not "of M" */}
            {truncated && (
                <p id="logs-truncated" className="warn">
                    {`showing ${rows.length}, and more entries exist past them — narrow the window or add filters.`}
                </p>
            )}

            {!loading && rows.length === 0 ? ( // friendly empty state only once a settled answer says there is nothing to show
                <p id="logs-empty" className="dim">{"no matching lines — widen the window, lower the level floor, or clear the search."}</p>
            ) : (
                <div id="logs-list" className="logs-list">
                    {rows.map((r, i) => (
                        // key on index: rows are a settled page replaced wholesale per search; ts+message alone could collide.
                        <div key={i} className={rowClass(r)}>
                            {/* the canonical UTC stamp renders verbatim — what you see is exactly what from=/to= accept back */}
                            <span className="lr-ts">{r.tsUtc}</span>
                            {r.level !== "info" && <span className="lr-lvl">[{r.level}]</span>}
                            <span className="lr-msg">{r.message}</span>
                        </div>
                    ))}
                </div>
            )}
        </div>
    );
}
