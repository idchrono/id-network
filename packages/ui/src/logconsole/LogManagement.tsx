// Shared log-management strip (plan #42 task 01) rendered above LogConsole by BOTH host SPAs: level bar, download .log, download .gz and
// "clean older than 7 days". Ported from the two hosts' duplicated LogsPage code so one markup/id scheme serves both; everything
// host-specific arrives through props — apiJson (the host's auth'd JSON wrapper: throws with the endpoint's {error} text), fetchBlob (a raw
// auth'd fetch for attachments; null = 401, the host already bounced to its gate), toast, the label word and the two filename prefixes.
// Plan #66 P6 moved it into the kit, so its internals are kit primitives: kit Button (ghost actions, danger on clean), kit Select for the
// level, kit Badge for the source, and the clean confirm is the kit Confirm dialog (plan #66 P5) — the strip renders a private
// ConfirmProvider around itself so the ask needs no app wiring, promise-based with focus starting on cancel, Escape / cancel / backdrop
// resolving false (#confirm-ok / #confirm-cancel are the kit ids both apps' tests click). The clean button is disabled for the whole
// preview→confirm→POST round trip, so focus returns to it only once it re-enables (refocusClean below).
//
// - Level: GET /api/logs/level at mount ({level, source}; a failed read hides the bar rather than lying about state). The select PUTs
//   immediately and adopts the endpoint's answer; while the source is a startup override (flag/env) a warning says it wins next restart.
// - Clean: one bounded oldest-first preview GET (`to` = now − 7 d, capped page; row 0 is the oldest doomed line) → zero rows toasts
//   "nothing to delete", otherwise the confirm asks BEFORE POST /api/logs/clean, then the deleted count is toasted. The
//   count reads "N+" when `truncated` comes back or the page is full (the client endpoint omits `truncated` on oldest-sort answers).
// - Downloads: the console's last committed search is resolved off window.location.hash through parseQuery/buildParams at click time (so
//   preset chips become concrete bounds), and only filter keys ride along — sort/limit/cursor are paging, ignored by attachment routes.
import { useCallback, useEffect, useRef, useState } from "react";
import { Badge } from "../components/Badge";
import { Button } from "../components/Button";
import { ConfirmProvider, useConfirm } from "../components/Confirm";
import { Select } from "../components/Select";
import type { WireLogEntry } from "./types";
import { buildParams, parseQuery } from "./queryState";
import "./LogConsole.css";

const LEVEL_TOKENS = ["debug", "info", "warn", "error"]; // GET/PUT /api/logs/level wire tokens (both hosts' contract)
const CLEAN_OLDER_THAN_DAYS = 7; // POST /api/logs/clean's fixed horizon — mirrors LogsEndpoints / StatsLogApi.CleanOlderThanDays
const CLEAN_PREVIEW_LIMIT = 500; // bounded preview page for the confirm dialog; a full page or `truncated` reads "N+"

export interface LogManagementProps {
  /** full = actions + level bar; toolbar = actions only (inside LogConsole controls); level = level bar only. */
  mode?: "full" | "toolbar" | "level";
  /** The host's auth'd JSON wrapper: resolves the parsed body, throws with the endpoint's {error} text on non-ok. */
  apiJson: <T = unknown>(path: string, init?: { method?: string; body?: string }) => Promise<T>;
  /** Raw auth'd fetch for an attachment route; null means 401 — the host already bounced to its gate. */
  fetchBlob: (url: string) => Promise<Response | null>;
  toast: (msg: string, isError?: boolean) => void;
  /** First word of the level label, e.g. "server" → "server log level". */
  hostLabel: string;
  /** `.log` download name prefix → `<prefix>-<stamp>.log`. */
  logFilePrefix: string;
  /** `.gz` download name prefix → `<prefix>-<stamp>.log.gz`. */
  archiveFilePrefix: string;
  /** Optional native-save hook; true = the host saved the file, skip the anchor click (a throw lands in the usual "download failed:" toast). */
  saveBlob?: (fileName: string, mimeType: string, data: Blob) => Promise<boolean>;
}

const stamp = (): string => new Date().toISOString().replace(/[:.]/g, "-");

// The committed search's filters only — the same set for .log and .gz, so both attachments carry byte-identical filtering.
function currentFilterParams(): string {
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
}

export function LogManagement({ mode = "full", ...props }: LogManagementProps) {
  // the kit Confirm dialog with its own provider — the strip is embeddable standalone, no host wiring required
  return (
    <ConfirmProvider>
      <LogManagementStrip mode={mode} {...props} />
    </ConfirmProvider>
  );
}

function LogManagementStrip({ apiJson, fetchBlob, toast, hostLabel, logFilePrefix, archiveFilePrefix, saveBlob, mode = "full" }: LogManagementProps) {
  const ask = useConfirm(); // kit Confirm: promise-based, focus starts on cancel, Escape/backdrop resolve false
  const [levelInfo, setLevelInfo] = useState<{ level: string; source: string } | null>(null);
  const [cleaning, setCleaning] = useState(false); // preview→confirm→POST round trip in flight — button disabled meanwhile
  const cleanRef = useRef<HTMLButtonElement>(null);
  const refocusClean = useRef(false); // the dialog closed while the trigger was disabled — focus it once it re-enables

  useEffect(() => {
    if (mode === "toolbar") return; // toolbar mode only contributes the download/clean buttons
    void apiJson<{ level?: unknown; source?: unknown }>("/api/logs/level")
      .then((res) => {
        if (typeof res?.level === "string") setLevelInfo({ level: res.level, source: String(res.source ?? "") });
      })
      .catch(() => {
        /* no route (old host) or a failed read → the bar stays hidden rather than lying about state */
      });
  }, [apiJson, mode]);

  useEffect(() => {
    if (!cleaning && refocusClean.current) {
      refocusClean.current = false;
      cleanRef.current?.focus();
    }
  }, [cleaning]);

  const changeLevel = useCallback(async (next: string): Promise<void> => {
    try {
      const res = await apiJson<{ level?: unknown; source?: unknown }>("/api/logs/level", { method: "PUT", body: JSON.stringify({ level: next }) });
      setLevelInfo({ level: String(res?.level ?? next), source: String(res?.source ?? "settings") });
      toast(`log level → ${String(res?.level ?? next)}`);
    } catch (e) {
      toast(`set log level failed: ${(e as Error).message}`, true); // controlled select reverts — state never moved
    }
  }, [apiJson, toast]);

  const cleanOldLogs = useCallback(async (): Promise<void> => {
    setCleaning(true);
    try {
      const cutoff = new Date(Date.now() - CLEAN_OLDER_THAN_DAYS * 86_400_000).toISOString();
      const q = new URLSearchParams({ to: cutoff, limit: String(CLEAN_PREVIEW_LIMIT) }).toString();
      const res = await apiJson<{ entries?: WireLogEntry[]; truncated?: boolean }>("/api/logs?" + q);
      const rows = Array.isArray(res?.entries) ? res.entries : [];
      if (rows.length === 0) {
        toast(`no log lines older than ${CLEAN_OLDER_THAN_DAYS} days — nothing to delete`); // a store-less host (Android) lands here too
        return;
      }
      const n = `${rows.length}${res?.truncated === true || rows.length >= CLEAN_PREVIEW_LIMIT ? "+" : ""}`;
      const ok = await ask({
        title: "Clean logs",
        message: `${n} persisted log lines are older than ${CLEAN_OLDER_THAN_DAYS} days (oldest ${String(rows[0]?.tsUtc ?? "?")}). Delete them? This cannot be undone.`,
        confirmLabel: "delete lines",
        danger: true,
      });
      refocusClean.current = true; // the trigger was disabled while the dialog showed — kit Modal's opener-restore cannot land on it
      if (!ok) return;
      const done = await apiJson<{ deleted?: number }>("/api/logs/clean", { method: "POST" });
      toast(`deleted ${String(done?.deleted ?? 0)} log lines older than ${CLEAN_OLDER_THAN_DAYS} days`);
    } catch (e) {
      toast(`clean failed: ${(e as Error).message}`, true); // passthrough of the endpoint's own {error}
    } finally {
      setCleaning(false);
    }
  }, [apiJson, ask, toast]);

  // fetch → blob → object URL → programmatic click → revoke (a plain <a href> cannot carry the Bearer header); non-ok answers pass the
  // endpoint's own {error} text through the toast. A host saveBlob hook runs on the blob first: resolving true means the host took the
  // bytes (the Android WebView drops blob: anchor clicks), so the anchor path below is skipped entirely.
  const fetchAttachment = useCallback(async (route: string, fileName: string): Promise<void> => {
    const qs = currentFilterParams();
    try {
      const res = await fetchBlob(`/api/logs/${route}${qs ? "?" + qs : ""}`);
      if (!res) return; // 401 — the host already showed its gate
      if (!res.ok) {
        let msg = "";
        try {
          msg = ((await res.json()) as { error?: string })?.error ?? "";
        } catch { /* non-JSON body — fall through to the status text */ }
        throw new Error(msg || "HTTP " + res.status);
      }
      const blob = await res.blob();
      if (saveBlob && (await saveBlob(fileName, blob.type || "", blob))) return;
      const url = URL.createObjectURL(blob);
      const a = document.createElement("a");
      a.href = url;
      a.download = fileName;
      document.body.appendChild(a);
      a.click();
      a.remove();
      URL.revokeObjectURL(url);
    } catch (e) {
      toast(`download failed: ${(e as Error).message}`, true);
    }
  }, [fetchBlob, saveBlob, toast]);

  return (
    <div id={mode === "level" ? "logs-level-management" : "logs-management"} className={"log-mgmt log-mgmt-" + mode}>
      {mode !== "level" && <div className="btns log-mgmt-actions">
        <Button id="logs-download" variant="ghost" title="the last committed search's content as plain text" type="button" onClick={() => void fetchAttachment("download", `${logFilePrefix}-${stamp()}.log`)}>
          {mode === "toolbar" ? "download" : "download .log"}
        </Button>
        <Button id="logs-archive" variant="ghost" title="the same filtered content gzip-compressed" type="button" onClick={() => void fetchAttachment("archive", `${archiveFilePrefix}-${stamp()}.log.gz`)}>
          download .gz
        </Button>
        <Button
          id="logs-clean"
          ref={cleanRef}
          variant="danger"
          className="ghost"
          disabled={cleaning}
          title={"delete persisted log lines older than " + CLEAN_OLDER_THAN_DAYS + " days — shows what would go first"}
          type="button"
          onClick={() => void cleanOldLogs()}
        >
          {cleaning ? "checking…" : mode === "toolbar" ? `clean ${CLEAN_OLDER_THAN_DAYS}d` : `clean older than ${CLEAN_OLDER_THAN_DAYS} days`}
        </Button>
      </div>}

      {mode !== "toolbar" && (mode === "level" || levelInfo) && (
        <div className="field log-mgmt-level" id="logs-level-bar">
          <label htmlFor="logs-level">
            {`${hostLabel} log level `}
            {levelInfo && <Badge id="logs-level-source">{`source: ${levelInfo.source}`}</Badge>}
          </label>
          <Select id="logs-level" value={levelInfo?.level ?? "info"} onChange={(e) => void changeLevel(e.target.value)}>
            {LEVEL_TOKENS.map((l) => (
              <option key={l} value={l}>{l}</option>
            ))}
          </Select>
          {levelInfo && (levelInfo.source === "flag" || levelInfo.source === "env") && (
            <p className="log-mgmt-warning" id="logs-level-warning">
              {"a startup override (--log-level / IDNET_LOG_LEVEL) wins again at the next restart — this change applies now, until then."}
            </p>
          )}
        </div>
      )}
    </div>
  );
}
