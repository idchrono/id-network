// The app shell from index.html: the token gate (#gate) always mounted next to the authed view (#app), toggled with
// .hidden exactly like vanilla's classList.add/remove — same ids/classes so style.css applies unchanged. Tabbed UI:
// the header keeps only title + connection indicator + logout; a TabBar below it switches between Devices / Backups /
// Downloads / Proxy / Logs pages rendered inline in <main>. ModalHost stays mounted for AddDeviceFlow.
import { useEffect, useRef } from "react";
import type { FormEvent } from "react";
import { TOKEN_KEY, useAdmin } from "./store";
import type { TabId } from "./store";
import Toasts from "./components/Toasts";
import ModalHost from "./components/ModalHost";
import TabBar, { TABS } from "./components/TabBar";
import PageMenu from "@shared/responsive/PageMenu";
import DevicesPage from "./components/DevicesPage";
import BackupsPage from "./components/BackupsPage";
import DownloadsPage from "./components/DownloadsPage";
import LogsPage from "./components/LogsPage";
import ProxyPage from "./components/ProxyPage";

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
                    <PageMenu
                        items={TABS}
                        current={store.activeTab}
                        onSelect={(id) => a.setTab(id as TabId)}
                        footer={
                            <button className="ghost" title="forget the token and sign in again" onClick={() => a.showGate()}>
                                change token
                            </button>
                        }
                    />
                    <h1>
                        idnet <span className="dim">mesh control</span>
                    </h1>
                    <div className="header-right">
                        <span id="conn" className={"conn" + (store.connLive === "live" ? " ok" : store.connLive === "down" ? " bad" : "")}>
                            {connText}
                        </span>
                        <button id="logout" className="ghost" title="forget the token and sign in again" onClick={() => a.showGate()}>
                            change token
                        </button>
                    </div>
                </header>

                <TabBar />

                <main>
                    {store.activeTab === "devices" && <DevicesPage />}
                    {store.activeTab === "backups" && <BackupsPage />}
                    {store.activeTab === "downloads" && <DownloadsPage />}
                    {store.activeTab === "proxy" && <ProxyPage />}
                    {store.activeTab === "logs" && <LogsPage />}
                </main>

                <Toasts />
            </div>

            {/* #modal sits outside both views in index.html — always mounted, .hidden toggles it */}
            <ModalHost />
        </>
    );
}
