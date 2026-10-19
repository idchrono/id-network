// The app shell from index.html: the token gate (#gate) always mounted next to the authed view (#app), toggled with
// .hidden exactly like vanilla's classList.add/remove — same ids/classes so style.css applies unchanged.
import { useEffect, useRef } from "react";
import type { FormEvent } from "react";
import { TOKEN_KEY, useAdmin } from "./store";
import ClientsTable from "./components/ClientsTable";
import { AddDeviceCard } from "./components/AddDeviceFlow";
import MeshAccessCard from "./components/MeshAccessCard";
import Toasts from "./components/Toasts";
import ModalHost from "./components/ModalHost";
import LogsCard from "./components/LogsModal";

export default function App() {
    const a = useAdmin();
    const store = a.store;
    const tokenInputRef = useRef<HTMLInputElement>(null);

    // app.js:58 — showGate focuses the input on next tick (the gate stays mounted, so autoFocus alone would not re-fire).
    useEffect(() => {
        if (!store.authed) setTimeout(() => tokenInputRef.current?.focus(), 0);
    }, [store.authed]);

    // app.js:273-286 — submit validates non-empty, tries the token against /api/clients first; only a success persists it.
    const onSubmit = (ev: FormEvent<HTMLFormElement>) => {
        ev.preventDefault();
        const t = tokenInputRef.current?.value.trim() || "";
        if (!t) return;
        a.setToken(t); // state.token = t before the call, so api() sends it — persistence only on success (app.js:279)
        void a.api("/api/clients").then(
            () => {
                localStorage.setItem(TOKEN_KEY, t);
                a.showApp();
            },
            (e: Error) => {
                // app.js catch: forget the token in memory only — no removeItem here.
                a.setToken(null);
                a.setGateError(
                    String(e.message).includes("unauthorized") ? "token rejected — enter a valid admin token" : e.message,
                );
            },
        );
    };

    // setConn(ok) on #conn (app.js:193): empty until the first call, then ● live / ○ reconnecting.
    const connText = store.connLive === "live" ? "● live" : store.connLive === "down" ? "○ reconnecting" : "";

    return (
        <>
            <div id="gate" className={"gate" + (store.authed ? " hidden" : "")}>
                <form id="gate-form" className="card" onSubmit={onSubmit}>
                    <h1>
                        idnet <span className="dim">mesh control</span>
                    </h1>
                    <p className="dim">
                        Enter the admin token printed by <code>idnet-server --web</code>.
                    </p>
                    <input ref={tokenInputRef} id="token-input" type="password" placeholder="admin token" autoComplete="off" autoFocus />
                    <button type="submit" className="primary">
                        Connect
                    </button>
                    <p id="gate-error" className="error">
                        {store.gateError}
                    </p>
                </form>
            </div>

            <div id="app" className={store.authed ? undefined : "hidden"}>
                <header>
                    <h1>
                        idnet <span className="dim">mesh control</span>
                    </h1>
                    <div className="header-right">
                        <span id="conn" className={"conn" + (store.connLive === "live" ? " ok" : store.connLive === "down" ? " bad" : "")}>
                            {connText}
                        </span>
                        {/* app.js:468/:682 — header buttons open their modals via store.openBackups/openDownloads (GET first, toast on failure) */}
                        <button id="backups" className="ghost" title="server data backups — schedule, retention, create now, download, delete (a full credential dump)" onClick={() => a.openBackups()}>
                            backups
                        </button>
                        <button id="downloads" className="ghost" title="published client artifacts — versions and sha-256 (read-only; publishing happens by deploy)" onClick={() => a.openDownloads()}>
                            downloads
                        </button>
                        {/* logs (plan file-logging-incident-analysis task 06): day files + live ring over GET /api/logs — UTC window, level floor, substring */}
                        <button id="logs" className="ghost" title="server logs — newest ~500 lines; filter by UTC window, level floor or substring (accepts a client incident copy block)" onClick={() => a.openModal("logs", <LogsCard />)}>
                            logs
                        </button>
                        <button id="logout" className="ghost" title="forget the token and sign in again" onClick={() => a.showGate()}>
                            change token
                        </button>
                    </div>
                </header>

                <main>
                    <section>
                        {/* the server hosts exactly one network — the per-network sidebar/head (vanilla's networks list,
                            rename/delete) is gone; the devices area opens straight with its one action */}
                        <div className="net-head">
                            <h2>devices</h2>
                            <span className="spacer"></span>
                            <button
                                id="add-device"
                                className="primary"
                                onClick={() => a.openModal("add-device", <AddDeviceCard />)}
                            >
                                + add device
                            </button>
                        </div>
                        <ClientsTable />
                        {/* plan server-mesh-web-ui task 04 — where the panel answers inside the mesh (compact, below the table) */}
                        <MeshAccessCard />
                    </section>
                </main>

                <Toasts />
            </div>

            {/* #modal sits outside both views in index.html — always mounted, .hidden toggles it */}
            <ModalHost />
        </>
    );
}
