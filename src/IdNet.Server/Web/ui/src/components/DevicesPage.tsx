// The devices tab content, extracted from App.tsx for parity with the other tabs. Holds the SectionHead (h2 + add-device
// button), ClientsTable and MeshAccessCard — all three were always-visible in the original shell; now they render only
// when store.activeTab === "devices". AddDeviceFlow opens as the kit Modal via store.openModal (plan #66 P5).
import { Button, SectionHead } from "@idnet/ui"; // plan #66 P4: the head on the kit SectionHead
import { useAdmin } from "../store";
import ClientsTable from "./ClientsTable";
import { AddDeviceCard } from "./AddDeviceFlow";
import MeshAccessCard from "./MeshAccessCard";

export default function DevicesPage() {
    const a = useAdmin();

    return (
        <section>
            {/* the server hosts exactly one network — the per-network sidebar/head (vanilla's networks list,
                rename/delete) is gone; the devices area opens straight with its one action */}
            <SectionHead
                title="devices"
                actions={
                    <Button
                        id="add-device"
                        variant="primary"
                        onClick={() => a.openModal("add-device", <AddDeviceCard />)}
                    >
                        + add device
                    </Button>
                }
            />
            <ClientsTable />
            {/* plan server-mesh-web-ui task 04 — where the panel answers inside the mesh (compact, below the table) */}
            <MeshAccessCard />
        </section>
    );
}
