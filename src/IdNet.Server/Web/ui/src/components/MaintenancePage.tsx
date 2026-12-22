// The Maintenance tab (plan #120, recomposed in plan #155 and again by spec #461): the server's own updates
// (ServerUpdatePanel) above the data-directory archives (BackupsPage) — the set-and-forget server upkeep on one page. Both
// children keep their own data wiring and report their loaded payload up so this page's state strip can answer at a
// glance; the server's update leads because it is the one action here that restarts the server. The disk's debris closes
// the page (spec #237 S4): the kit temporary-files card over the server inventory, same data discipline as the client's
// Storage sub-tab — it loads when the tab first opens and refreshes after a clean, it never polls.
import { useCallback, useEffect, useState } from "react";
import { Button, PageHeader, Stack, SummaryStrip, SummaryTile, TempFilesPanel, fmtBytes, useConfirm } from "@idnet/ui";
import type { BackupsResponse, ServerUpdateResponse } from "../types";
import { useAdmin } from "../store";
import ServerUpdatePanel from "./ServerUpdatePanel";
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
        if (!(await ask({ title: "Clean temporary files", message: `delete ${fmtBytes(total)} of abandoned debris? A running backup and anything younger than its window are never touched.`, confirmLabel: "clean", danger: true }))) return;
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
                    emptyText="no temporary files — crashed backup writes and stale data-directory writes left no debris."
                    hint={
                        <p>
                            Each row is one class of abandoned debris — a crashed backup&rsquo;s half-written archive, a
                            half-finished data-directory write. Clean deletes exactly the rows listed: a backup in progress and
                            anything younger than its window are never listed and never removed. A file that refuses deletion —
                            a permissions corner, a vanished race — stays and the rest of the sweep still goes.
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

// The strip's server tile: the running build, toned by what the card can do about it.
function serverTile(u: ServerUpdateResponse | null): { value: string; tone: "accent" | "warn" | "neutral"; detail: string } {
    if (u === null) return { value: "…", tone: "neutral", detail: "reading the update state" };
    if (u.state === "update-available") return { value: `v${u.currentVersion}`, tone: "accent", detail: `v${u.version ?? "?"} available` };
    if (u.state === "updating") return { value: `v${u.currentVersion}`, tone: "accent", detail: "restarting into the new build" };
    if (u.state === "error") return { value: `v${u.currentVersion}`, tone: "warn", detail: "the last update attempt failed" };
    return { value: `v${u.currentVersion}`, tone: "neutral", detail: "up to date" };
}

export default function MaintenancePage() {
    const [server, setServer] = useState<ServerUpdateResponse | null>(null);
    const [backups, setBackups] = useState<BackupsResponse | null>(null);
    const archives = backups?.backups ?? [];
    const tile = serverTile(server);
    return (
        <section id="page-maintenance">
            <Stack gap="md">
                <PageHeader title="maintenance" subtitle="this server's own updates, the data-directory archives and the disk's debris" />

                <SummaryStrip>
                    <SummaryTile id="maint-server" label="server build" value={tile.value} tone={tile.tone} detail={tile.detail} />
                    <SummaryTile
                        id="maint-archives"
                        label="archives"
                        value={backups === null ? "…" : String(archives.length)}
                        detail={archives.length === 0 ? "no archive yet" : `keeping ${backups?.config.keep ?? "?"}`}
                    />
                </SummaryStrip>

                <ServerUpdatePanel onState={setServer} />
                <BackupsPage onState={setBackups} />
                <TempCard />
            </Stack>
        </section>
    );
}
