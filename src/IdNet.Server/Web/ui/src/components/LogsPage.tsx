// Server logs tab on the shared LogConsole + LogManagement (plan #42): every query control, page cursor, highlight and the follow poll
// lives in the console — this file only wires auth'd fetchers around useAdmin().api against admin GET /api/logs (log-search-console
// task-03 contract). Cross-device incidents need no paste box: note the UTC window in a client's Logs console and search the same window
// here. LogConsole restores state at MOUNT from a hash snapshot taken once ("#/logs?…" links survive a reload) and writes each committed
// search back via replaceState (this SPA has no router to disturb).
// The management strip above it (level bar, .log / .gz downloads of the committed filters, "clean older than 7 days" behind the shared
// accessible confirm) is the shared LogManagement; the host supplies api() as its JSON wrapper and a token-auth raw fetch for the
// attachments (a plain link cannot carry the Bearer header) that bounces a 401 to the gate like every other route.
import { useCallback, useMemo, useState } from "react";
import LogConsole from "@shared/logconsole/LogConsole";
import LogManagement from "@shared/logconsole/LogManagement";
import type { PageParams, PageResult, WireLogEntry } from "@shared/logconsole/types";
import { useAdmin } from "../store";

const HASH_BASE = "#/logs"; // route segment the console owns: committed queries serialize under it (replaceState only)
const FOLLOW_LIMIT = 200; // small newest-first page per ~2 s tick — the interval itself lives inside LogConsole

export default function LogsPage() {
    const { api, toast, showGate, store } = useAdmin();

    // Mount-time snapshot for the console (a reloaded "#/logs?q=…" link restores); the console reads it once, at mount.
    const [bootHash] = useState(() => window.location.hash || "");

    // PageParams → query string using exactly task-05's buildParams output keys (the console omits every default filter, so a plain
    // load is "/api/logs?sort=newest" — the constant page order). Mirrors the client host's fetchPage (task 07).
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

    // Attachment fetch for LogManagement: api() parses JSON, an attachment needs the raw response. 401 → gate + null (the strip stops).
    const fetchBlob = useCallback(async (url: string): Promise<Response | null> => {
        const res = await fetch(url, { headers: { Authorization: "Bearer " + store.token } });
        if (res.status === 401) {
            showGate("token rejected — enter a valid admin token");
            return null;
        }
        return res;
    }, [store.token, showGate]);

    return (
        <div className="card page">
            <h2>server logs</h2>
            <p>{"Day files + live ring, queried in UTC. To follow an incident across devices, note its UTC window in a client's Logs console and search the same window here; the console filters, pages and follows below."}</p>

            <LogManagement apiJson={api} fetchBlob={fetchBlob} toast={toast} hostLabel="server" logFilePrefix="server-logs" archiveFilePrefix="logs" />

            {/* one console per tab visit — it restores state from the mount-time hash snapshot */}
            <LogConsole
                fetchPage={fetchPage}
                contextFetcher={contextFetcher}
                follow={followSource}
                initialHashState={bootHash}
                hashBase={HASH_BASE}
                storageKeyPrefix="server-logs"
            />
        </div>
    );
}
