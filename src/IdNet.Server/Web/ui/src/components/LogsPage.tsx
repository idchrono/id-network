// Server logs tab on the kit LogConsole + LogManagement (plan #42; into @idnet/ui with plan #66 P6): every query control, page cursor, highlight and the follow poll
// lives in the console — this file only wires auth'd fetchers around useAdmin().api against admin GET /api/logs (log-search-console
// task-03 contract). LogConsole restores state at MOUNT from a hash snapshot taken once ("#/logs?…" links survive a reload) and writes
// each committed search back via replaceState (this SPA has no router to disturb).
// The management strip above it (level bar, .log / .gz downloads of the committed filters, "clean older than 7 days" behind the
// kit Confirm dialog) is the kit LogManagement; the host supplies api() as its JSON wrapper and a token-auth raw fetch for the
// attachments (a plain link cannot carry the Bearer header) that bounces a 401 to the gate like every other route.
import { useCallback, useMemo, useState } from "react";
import { buildParams, LogConsole, LogManagement, PageHeader, Panel, Stack } from "@idnet/ui"; // plan #155: PageHeader + Panel + Stack compose the tab, the console owns its toolbar row
import type { ConsoleQueryState, PageParams, PageResult, WireLogEntry } from "@idnet/ui";
import { SESSION_EXPIRED_COPY, TOKEN_REJECTED_COPY, useAdmin } from "../store";

const HASH_BASE = "#/logs"; // route segment the console owns: committed queries serialize under it (replaceState only)
const FOLLOW_LIMIT = 200; // small newest-first page per ~2 s tick — the interval itself lives inside LogConsole

// PageParams → query string using exactly task-05's buildParams output keys (the console omits every default filter, so a plain
// load is "/api/logs?sort=newest" — the constant page order). Mirrors the client host's fetchPage (task 07). One builder shared by
// the paged path and the follow poll (plan #81) — a follow request must carry exactly the committed page request's params.
function logsQuery(p: PageParams): string {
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
    return q.toString();
}

export default function LogsPage() {
    const { api, toast, showGate, store } = useAdmin();

    // Mount-time snapshot for the console (a reloaded "#/logs?q=…" link restores); the console reads it once, at mount.
    const [bootHash] = useState(() => window.location.hash || "");

    const fetchPage = useCallback(async (p: PageParams): Promise<PageResult> => {
        const qs = logsQuery(p);
        const res = await api<{ entries?: WireLogEntry[]; truncated?: boolean; nextCursor?: string }>(`/api/logs${qs ? "?" + qs : ""}`);
        return {
            entries: Array.isArray(res?.entries) ? res.entries : [],
            ...(res?.truncated !== undefined && { truncated: res.truncated }),
            ...(res?.nextCursor !== undefined && { nextCursor: res.nextCursor }),
        };
    }, [api]);

    // Follow source: exactly the committed page request's params (plan #81) — the console hands over its committed state, buildParams
    // rebuilds levels/q/qnot/ci/re/from/to/sort like a committed search, and the poll anchor ADVANCES `from` past the snapshot's window
    // start (inclusive server-side, so the anchor row comes back too — LogConsole dedupes it before prepending). No committed state →
    // the pre-#81 newest-since shape. The endpoint answers newest-first; pollNewer's contract is chronological, hence the reverse.
    // Poll ticks (~2 s while toggled) are owned by the console component.
    const pollNewer = useCallback(async (sinceTs: string, committed?: ConsoleQueryState): Promise<WireLogEntry[]> => {
        const p: PageParams = committed ? buildParams(committed, undefined, Date.now()) : { sort: "newest" };
        p.limit = FOLLOW_LIMIT;
        if (sinceTs) p.from = sinceTs; // advance the committed `from` to the poll anchor; "" keeps the window/absent bound
        const res = await api<{ entries?: WireLogEntry[] }>("/api/logs?" + logsQuery(p));
        const rows = Array.isArray(res?.entries) ? res.entries : [];
        return [...rows].reverse();
    }, [api]);
    const followSource = useMemo(() => ({ pollNewer }), [pollNewer]); // stable identity — churn here would reset the console's interval

    // Attachment fetch for LogManagement: api() parses JSON, an attachment needs the raw response. 401 → gate + null (the strip stops).
    const fetchBlob = useCallback(async (url: string): Promise<Response | null> => {
        const res = await fetch(url, { headers: { Authorization: "Bearer " + store.token } });
        if (res.status === 401) {
            // The store's own honest bounce (plan #81 task 11) composed from the live auth mode: with 2FA on the stored credential
            // is a SESSION, so a 401 means it EXPIRED — only a bare admin token can be rejected. Same composition as DownloadsPage.
            showGate(store.totpRequired ? SESSION_EXPIRED_COPY : TOKEN_REJECTED_COPY);
            return null;
        }
        return res;
    }, [store.token, store.totpRequired, showGate]);

    const management = { apiJson: api, fetchBlob, toast, hostLabel: "server", logFilePrefix: "server-logs", archiveFilePrefix: "logs" };
    return (
        <section id="page-logs">
            <Stack gap="md">
                <PageHeader title="logs" subtitle="this server's log file — search, filter, download and clean" />

                {/* plan #155: one full-width Panel; the console's own toolbar row is the single row of controls —
                    search, level chips, the line count, download (.log / .gz) and clean 7 d. */}
                <Panel>
                    <LogConsole
                        fetchPage={fetchPage}
                        follow={followSource}
                        initialHashState={bootHash}
                        hashBase={HASH_BASE}
                        storageKeyPrefix="server-logs"
                        compactTime
                        showCount
                        toolbarActions={<LogManagement mode="toolbar" {...management} />}
                    />
                </Panel>

                {/* the level control stays visible and functional, outside the one-row toolbar (server contract: GET/PUT /api/logs/level) */}
                <Panel title="log level" subtitle="applies to the server log immediately — a --log-level flag or IDNET_LOG_LEVEL wins until restart">
                    <LogManagement mode="level" {...management} />
                </Panel>
            </Stack>
        </section>
    );
}
