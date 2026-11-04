import { TabBar as KitTabBar } from "@idnet/ui";
import { useAdmin } from "../store";
import type { TabId } from "../store";

// exported: the compact ☰ PageMenu in App.tsx lists the same tabs (plan mobile-responsive-web-ui task 05)
export const TABS: { id: TabId; label: string }[] = [
    { id: "dashboard", label: "Dashboard" }, // plan sqlite-storage-and-server-dashboard task 10 — first + default tab
    { id: "devices", label: "Devices" },
    { id: "backups", label: "Backups" },
    { id: "downloads", label: "Downloads" },
    { id: "proxy", label: "Proxy" },
    { id: "logs", label: "Logs" },
    { id: "security", label: "Security" }, // plan server-web-2fa-totp task 06
];

export default function TabBar() {
    const { store, setTab } = useAdmin();

    // plan #57 task 03: the markup moved to the kit TabBar (task 01). No ARIA mode here — the admin
    // bar keeps its class-only DOM (nav.tab-bar > button.tab.active), reproduced by the vocabulary props.
    return (
        <KitTabBar
            className="tab-bar"
            itemClassName="tab"
            items={TABS.map((t) => ({ id: t.id, label: t.label }))}
            current={store.activeTab}
            onSelect={(id) => setTab(id as TabId)}
        />
    );
}
