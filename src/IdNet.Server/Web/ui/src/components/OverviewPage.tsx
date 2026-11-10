// The Overview tab (plan #120): the Dashboard body (mesh-summary strip → host vitals → MeshAccessCard) stacked above the
// Devices body (ClientsTable → device traffic) on one scrolling page under a single page title. This re-merges what plan
// #84 task 07 split — the per-device traffic table now reads next to the host/mesh tiles again. Each child keeps its own
// data wiring (DashboardPage runs the 5 s dashboard poll and the MeshAccessCard's 30 s mesh poll; DevicesPage loads the
// dashboard slice once when it is empty and ClientsTable stays SSE-fed), so mounting both here is exactly Dashboard-then-
// Devices, one click from the nav. The page owns only the one <h2>; the children carry their own section heads.
import DashboardPage from "./DashboardPage";
import DevicesPage from "./DevicesPage";

export default function OverviewPage() {
    return (
        <section id="page-overview">
            <h2>overview</h2>
            <DashboardPage />
            <DevicesPage />
        </section>
    );
}
