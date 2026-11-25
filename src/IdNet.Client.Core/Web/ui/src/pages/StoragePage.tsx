// The Storage panel of the Diagnostics page (spec #237 S3): the temporary-files inventory — total, per-class rows and
// the Clean action — rendered by the kit TempFilesPanel; this page owns only the data flow. The GET loads on the
// sub-tab's first opening (the LogsPage lazy-mount discipline: every panel stays mounted, sign-in must not hit the
// disk inventory of a surface nobody opened) and refreshes after a clean, so the panel always shows the very selection
// the button just reclaimed. Clean confirms first (it deletes files), then POSTs /api/temp/clean and toasts the freed
// size — naming what stayed when some entries refused deletion. A failed GET never leaves a blank tab: a retry prompt
// stands before the first answer, and a stale note sits under an already-shown panel.
import { useCallback, useEffect, useRef, useState } from "react";
import { Button, TempFilesPanel, fmtBytes, useConfirm } from "@idnet/ui";
import { useClient } from "../client";
import type { TempCleanResult, TempReport } from "../types";

export default function StoragePage({ hidden }: { hidden: boolean }) {
  const { api, toast } = useClient();
  const ask = useConfirm();
  const [report, setReport] = useState<TempReport | null>(null);
  const [failed, setFailed] = useState(false); // the last GET failed: a prompt with retry before any answer, a stale hint above the panel after one
  const [busy, setBusy] = useState(false);
  const opened = useRef(false); // lazy-mount latch: the first visibility pulls, later switches re-show what loaded

  const load = useCallback(async () => {
    try {
      setReport(await api<TempReport>("/api/temp"));
      setFailed(false); // an answer stands: whatever failed note there was no longer describes what is shown
    } catch {
      // unreachable host: the panel keeps its last shape (or, before any answer, shows the prompt below instead of going blank) — Clean reports fetch errors itself
      setFailed(true);
    }
  }, [api]);

  useEffect(() => {
    if (hidden || opened.current) return;
    opened.current = true;
    void load();
  }, [hidden, load]);

  const clean = useCallback(async () => {
    const total = report?.totalBytes ?? 0;
    if (!(await ask({ title: "Clean temporary files", message: `delete ${fmtBytes(total)} of abandoned debris? A running download, the staged update and anything younger than an hour are never touched.`, confirmLabel: "clean", danger: true }))) return;
    setBusy(true);
    try {
      const r = await api<TempCleanResult>("/api/temp/clean", { method: "POST" });
      toast(r.failed.length ? `${fmtBytes(r.freedBytes)} freed — ${r.failed.length} could not be removed` : `${fmtBytes(r.freedBytes)} freed`);
    } catch (e) {
      toast((e as Error).message, true);
    } finally {
      setBusy(false);
    }
    await load(); // whatever survived is what the panel must now show
  }, [ask, api, report, toast, load]);

  return (
    <div id="page-storage">
      {report && <TempFilesPanel id="temp-panel" items={report.items} busy={busy} onClean={() => void clean()} />}
      {failed && (
        // the load-failure line (the diagnostics empty-prompt convention): never a blank tab — a prompt to retry before any
        // answer, and under a shown panel the honest note that its rows may be stale, with the same retry
        <p id="temp-load-failed" className="dim">
          {report ? "the inventory could not be refreshed — what is shown may already be stale — " : "the temporary-files inventory could not be read — "}
          {/* retry yields while a clean is in flight (the button disabled like the panel's own): its reload owns the next answer */}
          <Button id="temp-retry" disabled={busy} onClick={() => void load()}>retry</Button>
        </p>
      )}
    </div>
  );
}
