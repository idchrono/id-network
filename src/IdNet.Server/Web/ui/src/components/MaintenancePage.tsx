// The Maintenance tab (plan #120, recomposed in plan #155): the release catalog / update source (DownloadsPage) above the
// data-directory archives (BackupsPage) — the two set-and-forget server-files pages on one page. Both children keep their
// own data wiring and report their loaded payload up so this page's state strip can answer at a glance; downloads lead
// because publishing a release is the more frequent action. The disk's debris closes the page (spec #237 S4): the kit
// temporary-files card over the server inventory, same data discipline as the client's Storage sub-tab — it loads when
// the tab first opens and refreshes after a clean, it never polls.
import { useCallback, useEffect, useState } from "react";
import { Button, PageHeader, Stack, SummaryStrip, SummaryTile, TempFilesPanel, fmtBytes, useConfirm } from "@idnet/ui";
import type { BackupsResponse, DownloadsResponse } from "../types";
import { useAdmin } from "../store";
import DownloadsPage from "./DownloadsPage";
import BackupsPage from "./BackupsPage";

// The temporary-files card (spec #237 S4): presentational kit TempFilesPanel over the store.tempData cache; this section
// owns the flow — lazy first load, the confirm gate before Clean (it deletes files), the freed-size toast naming what
// refused deletion, and the reload after every clean so the panel always shows the very selection the button reclaimed.
// A failed GET never blanks the tab (the client StoragePage convention): a retry prompt before any answer, a stale note
// under a shown panel.
function TempCard() {
    const { api, store, toast, loadTemp } = useAdmin();
    const ask = useConfirm();
    const [failed, setFailed] = useState(false); // the last GET failed: prompt-with-retry before any answer, stale hint above a shown panel
    const [busy, setBusy] = useState(false);
    const report = store.tempData;

    useEffect(() => {
        if (report) return; // the cache survived the tab switch — what loaded stands
        void loadTemp().then((r) => setFailed(r === null));
    }, [report, loadTemp]);

    const reload = useCallback(async () => setFailed((await loadTemp()) === null), [loadTemp]);

    const clean = useCallback(async () => {
        const total = report?.totalBytes ?? 0;
        if (!(await ask({ title: "Clean temporary files", message: `delete ${fmtBytes(total)} of abandoned debris? A registered staged release, a running upload or backup and anything younger than its window are never touched.`, confirmLabel: "clean", danger: true }))) return;
        setBusy(true);
        try {
            const r = await api<{ freedBytes: number; removed: number; failed: { path: string; error: string }[] }>("/api/temp/clean", { method: "POST" });
            toast(r.failed.length ? `${fmtBytes(r.freedBytes)} freed — ${r.failed.length} could not be removed` : `${fmtBytes(r.freedBytes)} freed`);
        } catch (e) {
            toast((e as Error).message, true);
        } finally {
            setBusy(false);
        }
        await reload(); // whatever survived is what the card must now show
    }, [api, ask, report, reload, toast]);

    return (
        <div id="page-temp">
            {report && (
                <TempFilesPanel
                    id="temp-panel"
                    items={report.items}
                    busy={busy}
                    onClean={() => void clean()}
                    emptyText="no temporary files — abandoned release uploads, crashed backup writes and stale store or download writes all left no debris."
                    hint={
                        <p>
                            Each row is one class of abandoned debris — a release upload interrupted before its publish, a
                            crashed backup&rsquo;s half-written archive, half-finished store or download writes. Clean deletes
                            exactly the rows listed: a staged release this server can still publish, an upload or backup in
                            progress, and anything younger than its window are never listed and never removed. A file that
                            refuses deletion — a permissions corner, a vanished race — stays and the rest of the sweep still goes.
                        </p>
                    }
                />
            )}
            {failed && (
                <p id="temp-load-failed" className="dim">
                    {report ? "the temporary-files inventory could not be refreshed — what is shown may already be stale — " : "the temporary-files inventory could not be read — "}
                    {/* retry yields while a clean is in flight (its reload owns the next answer), like the panel's own button */}
                    <Button id="temp-retry" disabled={busy} onClick={() => void reload()}>retry</Button>
                </p>
            )}
        </div>
    );
}

export default function MaintenancePage() {
    const [downloads, setDownloads] = useState<DownloadsResponse | null>(null);
    const [backups, setBackups] = useState<BackupsResponse | null>(null);
    const versions = downloads?.versions ?? [];
    const latest = versions.find((v) => v.latest)?.version ?? versions[0]?.version;
    const archives = backups?.backups ?? [];
    const staging = downloads?.staging ?? [];
    return (
        <section id="page-maintenance">
            <Stack gap="md">
                <PageHeader title="maintenance" subtitle="the release catalog clients update from, and the data-directory archives" />

                <SummaryStrip>
                    <SummaryTile
                        id="maint-releases"
                        label="releases"
                        value={downloads === null ? "…" : String(versions.length)}
                        detail={versions.length === 0 ? "nothing published yet" : `${versions[0]?.artifacts.length ?? 0} platforms on the newest`}
                    />
                    <SummaryTile
                        id="maint-latest"
                        label="latest"
                        value={latest ?? "—"}
                        tone={latest != null ? "accent" : "neutral"}
                        detail={staging.length > 0 ? `${staging.length} staged upload${staging.length === 1 ? "" : "s"}` : "no staged uploads"}
                    />
                    <SummaryTile
                        id="maint-archives"
                        label="archives"
                        value={backups === null ? "…" : String(archives.length)}
                        detail={archives.length === 0 ? "no archive yet" : `keeping ${backups?.config.keep ?? "?"}`}
                    />
                    <SummaryTile
                        id="maint-endpoint"
                        label="download endpoint"
                        value={downloads === null ? "…" : downloads.enabled ? "on" : "off"}
                        tone={downloads?.enabled ? "accent" : "warn"}
                        detail="clients update from it"
                    />
                </SummaryStrip>

                <DownloadsPage onState={setDownloads} />
                <BackupsPage onState={setBackups} />
                <TempCard />
            </Stack>
        </section>
    );
}
