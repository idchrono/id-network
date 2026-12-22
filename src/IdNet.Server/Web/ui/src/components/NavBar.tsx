import { Button, NavBar as KitNavBar } from "@idnet/ui";
import { useAdmin } from "../store";
import type { TabId } from "../store";

// exported: the same tabs also drive the compact ☰ sheet (the kit NavBar's menu form) — plan mobile-responsive-web-ui task 05
// ordered by frequency of use (plan #84 finding 6): monitoring + diagnostics first, set-and-forget last. Plan #120 collapsed
// the 7 tabs into 4 task-oriented pages — Overview (dashboard + devices), Logs, Access (2fa), Maintenance
// (server updates + backups + temporary files, spec #461); one click reaches every destination.
export const TABS: { id: TabId; label: string }[] = [
    { id: "overview", label: "Overview" }, // plan #120: dashboard + devices on one landing page
    { id: "logs", label: "Logs" },
    { id: "access", label: "Access" }, // plan #120: two-factor + proxies — "who can reach the server, with what credential"
    { id: "maintenance", label: "Maintenance" }, // spec #461: server updates + backups + temporary files — the set-and-forget server upkeep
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
