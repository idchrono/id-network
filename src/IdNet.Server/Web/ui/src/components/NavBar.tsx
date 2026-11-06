import { Button, NavBar as KitNavBar } from "@idnet/ui";
import { useAdmin } from "../store";
import type { TabId } from "../store";

// exported: the same tabs also drive the compact ☰ sheet (the kit NavBar's menu form) — plan mobile-responsive-web-ui task 05
// ordered by frequency of use (plan #84 finding 6): frequent/diagnostic first, set-and-forget last.
export const TABS: { id: TabId; label: string }[] = [
    { id: "dashboard", label: "Dashboard" }, // plan sqlite-storage-and-server-dashboard task 10 — first + default tab
    { id: "devices", label: "Devices" },
    { id: "logs", label: "Logs" },
    { id: "proxy", label: "Proxy" },
    { id: "security", label: "Security" }, // plan server-web-2fa-totp task 06
    { id: "downloads", label: "Downloads" },
    { id: "backups", label: "Backups" },
];

export default function NavBar({ menuInto }: { menuInto?: HTMLElement | null }) {
    const { store, setTab, showGate } = useAdmin();

    // plan #60 task 04: one kit NavBar, two responsive forms — the canonical strip
    // (nav.tab-bar > button.tab.active[aria-current=page], the kit's DOM now, no vocabulary props) and
    // the compact ☰ toggle + sheet, portaled into the app header via menuInto (the old PageMenu call
    // in App.tsx; its "change token" footer moved here unchanged).
    return (
        <KitNavBar
            items={TABS}
            current={store.activeTab}
            onSelect={(id) => setTab(id as TabId)}
            menu={{
                footer: (
                    <Button variant="ghost" title="forget the token and sign in again" onClick={() => showGate()}>
                        change token
                    </Button>
                ),
            }}
            menuInto={menuInto}
        />
    );
}
