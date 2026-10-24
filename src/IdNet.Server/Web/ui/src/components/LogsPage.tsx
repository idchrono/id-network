// Server logs tab rebuilt on shared LogConsole (plan log-search-console task 08): every query control, page cursor, highlight and the
// follow poll lives in the console now — this file wires auth'd fetchers around useAdmin().api against admin GET /api/logs (task-03
// contract) and keeps the incident paste box ABOVE the console controls so old clients' copy blocks keep landing verbatim. parseLogPaste
// fills the custom-window pair exactly as today (single-timestamp ±30 min fallback unchanged); because LogConsole restores state at MOUNT,
// a recognized block is handed over through initialHashState + a key remount — the fields arrive filled AND one load of that window fires
// right away (the plan's decision record supersedes manual-search-only; the hint wording stays "press search." for muscle memory). The
// console writes each committed search into "#/logs?…" via replaceState (this SPA has no router to disturb), and download re-reads that
// hash through parseQuery/buildParams so the attachment always carries exactly what is on screen. The token header means a plain link
// cannot carry auth — like the client's buffer download it goes fetch-blob → object URL → programmatic click.
import { useCallback, useMemo, useState } from "react";
import LogConsole from "@shared/logconsole/LogConsole";
import type { PageParams, PageResult, WireLogEntry } from "@shared/logconsole/types";
import { buildParams, parseQuery } from "@shared/logconsole/queryState";
import { useAdmin } from "../store";
import { parseLogPaste } from "../utils";

const HASH_BASE = "#/logs"; // route segment the console owns: committed queries serialize under it (replaceState only)
const FOLLOW_LIMIT = 200; // small newest-first page per ~2 s tick — the interval itself lives inside LogConsole

export default function LogsPage() {
    const { api, toast, showGate, store } = useAdmin();

    // Mount-time boot snapshot for the console (a reloaded "#/logs?q=…" link restores); paste seeds replace it via remount below.
    const [bootHash] = useState(() => window.location.hash || "");
    const [seed, setSeed] = useState<{ n: number; hash: string } | null>(null);
    const [paste, setPaste] = useState("");
    const [hint, setHint] = useState(""); // paste feedback only; search errors live in the console's own error line

    // PageParams → query string using exactly task-05's buildParams output keys (the console already omits every default, so a plain
    // load is the bare "/api/logs" whose legacy default view answers newest ~500). Mirrors the client host's fetchPage (task 07).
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
        const res = await api<{ entries?: WireLogEntry[]; truncated?: boolean; nextCursor?: string }>(`/api/logs${qs ? "?" + qs : ""}`);
        return {
            entries: Array.isArray(res?.entries) ? res.entries : [],
            ...(res?.truncated !== undefined && { truncated: res.truncated }),
            ...(res?.nextCursor !== undefined && { nextCursor: res.nextCursor }),
        };
    }, [api]);

    // ± context for an expanded row: the same endpoint with a tight from/to window around its timestamp (oldest-first, exactly what
    // LogConsole expects back from a contextFetcher).
    const contextFetcher = useCallback(async (fromIso: string, toIso: string): Promise<WireLogEntry[]> => {
        const q = new URLSearchParams({ from: fromIso, to: toIso });
        const res = await api<{ entries?: WireLogEntry[] }>("/api/logs?" + q.toString());
        return Array.isArray(res?.entries) ? res.entries : [];
    }, [api]);

    // Follow source: newest-since query (`from=<lastTs>&sort=newest&limit small`). `from` is inclusive server-side so the anchor row comes
    // back too — LogConsole dedupes on ts|level|message before prepending. The endpoint answers newest-first; pollNewer's contract is
    // chronological, hence the reverse. Poll ticks (~2 s while toggled) are owned by the console component.
    const pollNewer = useCallback(async (sinceTs: string): Promise<WireLogEntry[]> => {
        const q = new URLSearchParams({ sort: "newest", limit: String(FOLLOW_LIMIT) });
        if (sinceTs) q.set("from", sinceTs);
        const res = await api<{ entries?: WireLogEntry[] }>("/api/logs?" + q.toString());
        const rows = Array.isArray(res?.entries) ? res.entries : [];
        return [...rows].reverse();
    }, [api]);
    const followSource = useMemo(() => ({ pollNewer }), [pollNewer]); // stable identity — churn here would reset the console's interval

    // Paste box (task-05 copy format): a `from=`/`to=` block or lone ISO stamp fills the console's custom window exactly as searched.
    // Remounting with the seeded hash is how values reach a component that only reads state at mount; each recognized paste re-seeds.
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
        const qs = new URLSearchParams({ preset: "custom", from: w.from, to: w.to }).toString();
        history.replaceState(null, "", location.pathname + location.search + `${HASH_BASE}?${qs}`); // download reads the current filters back off the hash
        setSeed((s) => ({ n: (s?.n ?? 0) + 1, hash: `${HASH_BASE}?${qs}` }));
        setHint("window filled from the pasted timestamps — press search."); // filling only: further searches stay manual (documented)
    };

    // Download: GET /api/logs/download?<current filters> as an authorized blob fetch (a plain <a href> cannot carry the Bearer header).
    // "Current filters" = the console's last committed search (or a seeded paste window), resolved through shared queryState so preset
    // chips become concrete from/to bounds at click time. sort/limit/cursor are paging and ignored by the endpoint — never sent.
    const download = useCallback(async (): Promise<void> => {
        const p = buildParams(parseQuery(window.location.hash || ""), undefined, Date.now());
        const q = new URLSearchParams();
        if (p.from) q.set("from", p.from);
        if (p.to) q.set("to", p.to);
        if (p.levels?.length) q.set("levels", p.levels.join(","));
        if (p.q) q.set("q", p.q);
        if (p.qnot) q.set("qnot", p.qnot);
        if (p.ci) q.set("ci", "1");
        if (p.re) q.set("re", "1");
        const qs = q.toString();
        try {
            // api() parses JSON — a text/plain attachment needs the raw fetch; 401 bounces to the gate exactly like every other route.
            const res = await fetch(`/api/logs/download${qs ? "?" + qs : ""}`, { headers: { Authorization: "Bearer " + store.token } });
            if (res.status === 401) {
                showGate("token rejected — enter a valid admin token");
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
            a.download = `server-logs-${new Date().toISOString().replace(/[:.]/g, "-")}.log`;
            document.body.appendChild(a);
            a.click();
            a.remove();
            URL.revokeObjectURL(url);
        } catch (e) {
            toast(`download failed: ${(e as Error).message}`, true); // passthrough of the server's own {error} text, like search errors
        }
    }, [store.token, toast, showGate]);

    return (
        <div className="card page">
            <h2>server logs</h2>
            <p>{"Day files + live ring, queried in UTC. Paste an incident block from a client's log view to jump straight to its timestamps; the console filters, pages and follows below."}</p>

            {/* paste box stays ABOVE the console controls exactly as today — old clients' copy blocks must keep landing */}
            <div className="field">
                <label htmlFor="logs-paste">paste an incident block or one timestamp</label>
                {/* task-05 copy format: `from=<ISO>` / `to=<ISO>` then a blank line and all window lines; the lone-ts fallback is ±30 min */}
                <textarea id="logs-paste" rows={4} placeholder={"from=2026-10-19T12:33:05.123Z\nto=2026-10-19T12:38:41.900Z\n\n…window lines…\n—or just one ISO timestamp for ±30 min around it"} value={paste} onChange={(e) => onPasteChange(e.target.value)} />
                <p className="dim" id="logs-paste-hint">{hint}</p>
            </div>

            <div className="btns">
                <button id="logs-download" onClick={() => void download()}>download .log</button>
            </div>

            {/* key bump = paste-seeded remount (console restores state only at mount); otherwise one console per tab visit */}
            <LogConsole
                key={seed ? String(seed.n) : "boot"}
                fetchPage={fetchPage}
                contextFetcher={contextFetcher}
                follow={followSource}
                initialHashState={seed?.hash ?? bootHash}
                hashBase={HASH_BASE}
                storageKeyPrefix="server-logs"
            />
        </div>
    );
}
