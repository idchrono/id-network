import { useAdmin } from "../store";
import type { TabId } from "../store";

const TABS: { id: TabId; label: string }[] = [
    { id: "devices", label: "Devices" },
    { id: "backups", label: "Backups" },
    { id: "downloads", label: "Downloads" },
    { id: "proxy", label: "Proxy" },
    { id: "logs", label: "Logs" },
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
