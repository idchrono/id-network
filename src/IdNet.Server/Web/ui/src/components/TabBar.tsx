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

    return (
        <nav className="tab-bar">
            {TABS.map((t) => (
                <button
                    key={t.id}
                    className={`tab${store.activeTab === t.id ? " active" : ""}`}
                    onClick={() => setTab(t.id)}
                >
                    {t.label}
                </button>
            ))}
        </nav>
    );
}
