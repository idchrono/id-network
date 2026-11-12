// The Overview tab (plan #120, recomposed in plan #155): the Dashboard body (mesh-summary strip → host panel → mesh
// card) stacked above the Devices body (device panel → traffic panel) under one page head. Each child keeps its own
// data wiring — DashboardPage runs the 5 s dashboard poll and the mesh card's 30 s poll, ClientsTable stays SSE-fed —
// so mounting both here is exactly Dashboard-then-Devices, one click from the nav. The page owns the one PageHeader;
// the children carry their own Panel titles.
import { PageHeader, Stack } from "@idnet/ui";
import DashboardPage from "./DashboardPage";
import DevicesPage from "./DevicesPage";

export default function OverviewPage() {
    return (
        <section id="page-overview">
            <Stack gap="md">
                <PageHeader title="overview" subtitle="this server, its devices and the traffic between them" />
                <DashboardPage />
                <DevicesPage />
            </Stack>
        </section>
    );
}
