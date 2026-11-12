// The Maintenance tab (plan #120, recomposed in plan #155): the release catalog / update source (DownloadsPage) above the
// data-directory archives (BackupsPage) — the two set-and-forget server-files pages on one page. Both children keep their
// own data wiring and report their loaded payload up so this page's state strip can answer at a glance; downloads lead
// because publishing a release is the more frequent action.
import { useState } from "react";
import { PageHeader, Stack, SummaryStrip, SummaryTile } from "@idnet/ui";
import type { BackupsResponse, DownloadsResponse } from "../types";
import DownloadsPage from "./DownloadsPage";
import BackupsPage from "./BackupsPage";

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
                        detail={staging.length > 0 ? `${staging.length} staged leftover${staging.length === 1 ? "" : "s"}` : "no staged uploads"}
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
            </Stack>
        </section>
    );
}
