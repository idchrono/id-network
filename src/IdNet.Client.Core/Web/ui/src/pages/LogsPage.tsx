// The logs panel of the Diagnostics page on the kit LogConsole + LogManagement (plan #42; the pair moved into @idnet/ui with
// plan #66 P6; plan #124 collapsed it from a tab into the "#/diagnostics/logs" sub-tab, keeping the #page-logs id) — in the
// server admin UI's logs-tab card geometry (plan #49): the card holds the management strip (level bar, .log / .gz downloads of
// the committed filters, "clean older than 7 days" behind the kit Confirm dialog) above ONE console as its direct children. Every query
// control, page cursor, highlight and the follow poll live in the console; this file only wires
// auth'd fetchers around useClient().api against the client's own GET /api/logs (task-02 shape).
//
// fetchPage maps PageParams → GET /api/logs?<buildParams output keys> (the console always sends sort=newest, so even an unfiltered load gets
// the entries-shape answer, never the frozen legacy {lines}). The follow source polls the COMMITTED search with `from=<lastTs>`,
// `sort=newest&limit=200` every ~2 s (the interval lives in LogConsole) — the server host's wrapper, verbatim (spec #321 item 18).
// The console serializes its committed query into "#/diagnostics/logs?q=…" via replaceState (App's router matchers ignore the "?…" tail).
// The panel body lazy-mounts the first time the logs sub-tab is visible (entering the app never fires a logs request nobody asked for),
// snapshotting location.hash then so a reloaded "#/diagnostics/logs?q=…" — or a legacy "#/logs?q=…" landing through the hash rewrite —
// restores, and stays mounted afterwards so drafts and loaded pages survive sub-tab switches.
import { useCallback, useMemo, useState } from "react";
import { buildParams, LogConsole, LogManagement, Panel, Stack } from "@idnet/ui";
import type { ConsoleQueryState, PageParams, PageResult, WireLogEntry } from "@idnet/ui";
import { useClient } from "../client";
import { downloadBlob } from "../transport";

const HASH_BASE = "#/diagnostics/logs"; // route segment the console owns: committed queries serialize under it (replaceState only) — plan #124
const FOLLOW_LIMIT = 200; // small newest-first page per ~2 s tick — the interval itself lives inside LogConsole

// PageParams → query string using exactly task-05's buildParams output keys (the console omits every default filter, so a plain
// load is "/api/logs?sort=newest" — the constant page order). Mirrors the server host's logsQuery: one builder shared by the paged
// path and the follow poll, so a follow request carries exactly the committed page request's params.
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

export default function LogsPage({ hidden }: { hidden: boolean }) {
  const { api, d, getState, toast } = useClient();

  // Lazy-boot latch (derived state): the first render with the logs sub-tab visible snapshots location.hash for the
  // console's mount-time restore; visibility itself rides on the Diagnostics panel div's .hidden.
  const [bootHash, setBootHash] = useState<string | null>(null);
  if (bootHash === null && !hidden) setBootHash(location.hash || "");

  const fetchPage = useCallback(async (p: PageParams): Promise<PageResult> => {
    const qs = logsQuery(p);
    const res = await api<{ entries?: WireLogEntry[]; truncated?: boolean; nextCursor?: string }>(`/api/logs${qs ? "?" + qs : ""}`);
    return {
      entries: Array.isArray(res?.entries) ? res.entries : [],
      ...(res?.truncated !== undefined && { truncated: res.truncated }),
      ...(res?.nextCursor !== undefined && { nextCursor: res.nextCursor }),
    };
  }, [api]);

  // Follow source: exactly the committed page request's params (spec #321 item 18, the server page's plan #81 shape) — the console
  // hands over its committed state, buildParams rebuilds levels/q/qnot/ci/re/from/to/sort like a committed search, and the poll
  // anchor ADVANCES `from` past the window start (inclusive server-side, so the anchor row comes back too — LogConsole dedupes on
  // ts|level|message before prepending). No committed state → the plain newest-since shape. The endpoint answers newest-first;
  // pollNewer's contract is chronological, hence the reverse. Poll ticks (~2 s while toggled) are owned by the console component.
  const pollNewer = useCallback(async (sinceTs: string, committed?: ConsoleQueryState): Promise<WireLogEntry[]> => {
    const p: PageParams = committed ? buildParams(committed, undefined, Date.now()) : { sort: "newest" };
    p.limit = FOLLOW_LIMIT;
    if (sinceTs) p.from = sinceTs; // advance the committed `from` to the poll anchor; "" keeps the window/absent bound
    const res = await api<{ entries?: WireLogEntry[] }>("/api/logs?" + logsQuery(p));
    const rows = Array.isArray(res?.entries) ? res.entries : [];
    return [...rows].reverse();
  }, [api]);
  const followSource = useMemo(() => ({ pollNewer }), [pollNewer]); // stable identity — churn here would reset the console's interval

  // Attachment fetch for LogManagement: api() parses JSON, an attachment needs the raw response (a plain <a href> cannot carry the
  // Bearer header). 401 → gate + null (the strip stops), like every other route.
  const fetchBlob = useCallback(async (url: string): Promise<Response | null> => {
    const token = getState().token;
    const res = await fetch(url, { headers: token ? { Authorization: "Bearer " + token } : {} });
    if (res.status === 401) {
      d({ type: "gate", message: "token rejected — enter a valid token" });
      return null;
    }
    return res;
  }, [getState, d]);

  const management = {
    apiJson: api,
    fetchBlob,
    toast,
    hostLabel: "client",
    logFilePrefix: "idnet-client",
    archiveFilePrefix: "idnet-client",
    saveBlob: (name: string, mime: string, blob: Blob) => downloadBlob(name, mime, blob),
  };

  return (
    <Panel id="page-logs">
      {bootHash !== null && (
        <>
          {/* One console/card (plan #146): download + clean live in the console's own toolbar; the log-level control
              stays available behind a disclosure so the mock toolbar does not grow a second row. */}
          <Stack gap="md">
            <LogConsole
              fetchPage={fetchPage}
              follow={followSource}
              initialHashState={bootHash}
              hashBase={HASH_BASE}
              storageKeyPrefix="client-logs"
              compactTime
              showCount
              toolbarActions={<LogManagement mode="toolbar" {...management} />}
            />
            <Panel title="Log level" subtitle="The client's persisted log level; a startup flag/env still wins at restart.">
              <LogManagement mode="level" {...management} />
            </Panel>
          </Stack>
        </>
      )}
    </Panel>
  );
}
