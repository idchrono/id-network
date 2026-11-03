// Shared log-management strip (plan #42 task 01) rendered above LogConsole by BOTH host SPAs: level bar, download .log, download .gz and
// "clean older than 7 days". Ported from the two hosts' duplicated LogsPage code so one markup/id scheme serves both; everything
// host-specific arrives through props — apiJson (the host's auth'd JSON wrapper: throws with the endpoint's {error} text), fetchBlob (a raw
// auth'd fetch for attachments; null = 401, the host already bounced to its gate), toast, the label word and the two filename prefixes.
//
// - Level: GET /api/logs/level at mount ({level, source}; a failed read hides the bar rather than lying about state). The select PUTs
//   immediately and adopts the endpoint's answer; while the source is a startup override (flag/env) a warning says it wins next restart.
// - Clean: one bounded oldest-first preview GET (`to` = now − 7 d, capped page; row 0 is the oldest doomed line) → zero rows toasts
//   "nothing to delete", otherwise the accessible confirm below asks BEFORE POST /api/logs/clean, then the deleted count is toasted. The
//   count reads "N+" when `truncated` comes back or the page is full (the client endpoint omits `truncated` on oldest-sort answers).
// - Downloads: the console's last committed search is resolved off window.location.hash through parseQuery/buildParams at click time (so
//   preset chips become concrete bounds), and only filter keys ride along — sort/limit/cursor are paging, ignored by attachment routes.
//
// The confirm dialog is self-contained (pattern of the client SPA's Confirm/Modal, no import from either host): promise-based, role="dialog"
// + aria-modal labelled by its title, focus starts on cancel and Tab cycles inside, Escape / cancel / backdrop resolve false, and focus
// returns to the clean button once the round trip ends (it is disabled while in flight, so the return waits for it to re-enable).
import { useCallback, useEffect, useId, useRef, useState } from "react";
import type { ReactNode } from "react";
import type { WireLogEntry } from "./types";
import { buildParams, parseQuery } from "./queryState";
import "./LogConsole.css";

const LEVEL_TOKENS = ["debug", "info", "warn", "error"]; // GET/PUT /api/logs/level wire tokens (both hosts' contract)
const CLEAN_OLDER_THAN_DAYS = 7; // POST /api/logs/clean's fixed horizon — mirrors LogsEndpoints / StatsLogApi.CleanOlderThanDays
const CLEAN_PREVIEW_LIMIT = 500; // bounded preview page for the confirm dialog; a full page or `truncated` reads "N+"

export interface LogManagementProps {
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

interface ConfirmOptions {
  title: string;
  message: ReactNode;
  confirmLabel: string;
}

export default function LogManagement({ apiJson, fetchBlob, toast, hostLabel, logFilePrefix, archiveFilePrefix }: LogManagementProps) {
  const [levelInfo, setLevelInfo] = useState<{ level: string; source: string } | null>(null);
  const [cleaning, setCleaning] = useState(false); // preview→confirm→POST round trip in flight — button disabled meanwhile
  const [asking, setAsking] = useState<ConfirmOptions | null>(null);
  const resolveRef = useRef<((ok: boolean) => void) | null>(null);
  const cleanRef = useRef<HTMLButtonElement>(null);
  const refocusClean = useRef(false); // the dialog closed while the trigger was disabled — focus it once it re-enables

  useEffect(() => {
    void apiJson<{ level?: unknown; source?: unknown }>("/api/logs/level")
      .then((res) => {
        if (typeof res?.level === "string") setLevelInfo({ level: res.level, source: String(res.source ?? "") });
      })
      .catch(() => {
        /* no route (old host) or a failed read → the bar stays hidden rather than lying about state */
      });
  }, [apiJson]);

  useEffect(() => {
    if (!cleaning && refocusClean.current) {
      refocusClean.current = false;
      cleanRef.current?.focus();
    }
  }, [cleaning]);

  const ask = useCallback((opts: ConfirmOptions): Promise<boolean> => {
    resolveRef.current?.(false); // a second ask supersedes an unanswered one
    setAsking(opts);
    return new Promise<boolean>((resolve) => {
      resolveRef.current = resolve;
    });
  }, []);

  const answer = useCallback((ok: boolean): void => {
    const resolve = resolveRef.current;
    resolveRef.current = null;
    refocusClean.current = true;
    setAsking(null);
    resolve?.(ok);
  }, []);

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
      });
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
  // endpoint's own {error} text through the toast.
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
      const url = URL.createObjectURL(await res.blob());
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
  }, [fetchBlob, toast]);

  return (
    <div id="logs-management" className="log-mgmt">
      <div className="btns log-mgmt-actions">
        <button id="logs-download" className="ghost" title="the last committed search's content as plain text" onClick={() => void fetchAttachment("download", `${logFilePrefix}-${stamp()}.log`)}>
          download .log
        </button>
        <button id="logs-archive" className="ghost" title="the same filtered content gzip-compressed" onClick={() => void fetchAttachment("archive", `${archiveFilePrefix}-${stamp()}.log.gz`)}>
          download .gz
        </button>
        <button
          id="logs-clean"
          ref={cleanRef}
          className="ghost danger"
          disabled={cleaning}
          title={"delete persisted log lines older than " + CLEAN_OLDER_THAN_DAYS + " days — shows what would go first"}
          onClick={() => void cleanOldLogs()}
        >
          {cleaning ? "checking…" : `clean older than ${CLEAN_OLDER_THAN_DAYS} days`}
        </button>
      </div>

      {levelInfo && (
        <div className="field log-mgmt-level" id="logs-level-bar">
          <label htmlFor="logs-level">
            {`${hostLabel} log level `}
            <span className="badge" id="logs-level-source">{`source: ${levelInfo.source}`}</span>
          </label>
          <select id="logs-level" value={levelInfo.level} onChange={(e) => void changeLevel(e.target.value)}>
            {LEVEL_TOKENS.map((l) => (
              <option key={l} value={l}>{l}</option>
            ))}
          </select>
          {(levelInfo.source === "flag" || levelInfo.source === "env") && (
            <p className="log-mgmt-warning" id="logs-level-warning">
              {"a startup override (--log-level / IDNET_LOG_LEVEL) wins again at the next restart — this change applies now, until then."}
            </p>
          )}
        </div>
      )}

      {asking && (
        <ConfirmDialog title={asking.title} onClose={() => answer(false)}>
          <p id="logs-confirm-message">{asking.message}</p>
          <div className="btns">
            <button id="logs-confirm-ok" className="danger" onClick={() => answer(true)}>
              {asking.confirmLabel}
            </button>
            <button id="logs-confirm-cancel" className="ghost" data-autofocus onClick={() => answer(false)}>
              cancel
            </button>
          </div>
        </ConfirmDialog>
      )}
    </div>
  );
}

const FOCUSABLE = 'a[href], button:not([disabled]), input:not([disabled]):not([type="hidden"]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])';

// Focus-trapped modal card: focuses [data-autofocus] on open, Tab / Shift+Tab wrap inside, Escape or a click ON the backdrop closes.
function ConfirmDialog({ title, onClose, children }: { title: ReactNode; onClose: () => void; children: ReactNode }) {
  const titleId = useId();
  const cardRef = useRef<HTMLDivElement>(null);
  const onCloseRef = useRef(onClose); // the key handler is bound once — always call the latest onClose
  useEffect(() => {
    onCloseRef.current = onClose;
  });

  useEffect(() => {
    const card = cardRef.current!;
    const first = card.querySelector<HTMLElement>("[data-autofocus]") || card.querySelector<HTMLElement>(FOCUSABLE) || card;
    first.focus();
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") {
        e.preventDefault();
        onCloseRef.current();
        return;
      }
      if (e.key !== "Tab") return;
      const els = [...card.querySelectorAll<HTMLElement>(FOCUSABLE)];
      if (!els.length) {
        e.preventDefault();
        return;
      }
      const at = els.indexOf(document.activeElement as HTMLElement);
      if (e.shiftKey && at <= 0) {
        e.preventDefault();
        els[els.length - 1].focus(); // wrap backwards (also pulls a stray focus back in)
      } else if (!e.shiftKey && (at === -1 || at === els.length - 1)) {
        e.preventDefault();
        els[0].focus(); // wrap forwards
      }
    };
    document.addEventListener("keydown", onKey);
    return () => document.removeEventListener("keydown", onKey);
  }, []);

  return (
    <div
      className="log-mgmt-backdrop"
      onClick={(e) => {
        if (e.target === e.currentTarget) onClose();
      }}
    >
      <div id="logs-confirm" className="log-mgmt-dialog" role="dialog" aria-modal="true" aria-labelledby={titleId} tabIndex={-1} ref={cardRef}>
        <h2 id={titleId}>{title}</h2>
        {children}
      </div>
    </div>
  );
}
