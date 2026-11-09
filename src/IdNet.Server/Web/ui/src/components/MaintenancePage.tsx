// The Maintenance tab (plan #120): the release catalog / update source (DownloadsPage) stacked above the data-directory
// archives (BackupsPage) — the two set-and-forget server-files pages on one page. Both loaders run while this tab is open:
// the `backup` and `downloads` SSE frames refetch their lists on activeTab === "maintenance" (store.tsx), and each page
// also fetches on mount. Downloads leads because publishing a release is the more frequent action. The page owns the single
// <h2>; the two pages keep their own Cards and wiring untouched.
import DownloadsPage from "./DownloadsPage";
import BackupsPage from "./BackupsPage";

export default function MaintenancePage() {
    return (
        <section id="page-maintenance">
            <h2>maintenance</h2>
            <DownloadsPage />
            <BackupsPage />
        </section>
    );
}
