// The app shell from index.html: the kit TokenGate (#gate) always mounted next to the authed view (#app), toggled with
// .hidden exactly like vanilla's classList.add/remove — same ids/classes so the styles apply unchanged; while it shows, a 2FA
// server reveals the gate's TOTP code slot (plan server-web-2fa-totp: authStatus decides, login exchanges for a session token).
// Tabbed UI: the kit AppHeader keeps only title + connection indicator + logout; a NavBar below it switches between
// Dashboard / Devices / Backups / Downloads / Proxy / Logs pages rendered inline in <main>. Open modals render where ModalHost
// sat (the kit Modal, unmounted while closed — plan #66 P5); ConfirmProvider sits at the app root so useConfirm dialogs (revoke,
// backup/release delete) can open anywhere; the kit Toasts stack shows store.toasts.
import { useEffect, useState } from "react";
import { AppHeader, ConfirmProvider, Toasts, TokenGate } from "@idnet/ui";
import type { ConnStateKind } from "@idnet/ui";
import { TOKEN_KEY, useAdmin } from "./store";
import { authStatus, login } from "./api";
import NavBar from "./components/NavBar";
import DashboardPage from "./components/DashboardPage";
import DevicesPage from "./components/DevicesPage";
import BackupsPage from "./components/BackupsPage";
import DownloadsPage from "./components/DownloadsPage";
import LogsPage from "./components/LogsPage";
import ProxyPage from "./components/ProxyPage";
import SecurityPage from "./components/SecurityPage";

export default function App() {
    const a = useAdmin();
    const store = a.store;
    // plan #60 task 04: the header element is the NavBar's portal target — its compact ☰ form (menu/menuInto)
    // lands inside <header> at the DOM position the old PageMenu had; the strip renders below the header.
    const [headerEl, setHeaderEl] = useState<HTMLElement | null>(null);

    // Plan server-web-2fa-totp: while the gate is showing, ask the server whether a second factor is required. Any
    // failure (e.g. a network blip) leaves this false → today's token-probe flow unchanged.
    const [totpRequired, setTotpRequired] = useState(false);
    useEffect(() => {
        if (store.authed) return; // only needed at the gate; re-checked each time a 401 bounces us back to it
        let alive = true;
        authStatus().then(
            (s) => {
                if (alive) setTotpRequired(!!s.totpRequired);
            },
            () => {},
        );
        return () => {
            alive = false;
        };
    }, [store.authed]);

    // app.js:273-286 — submit validates non-empty (the gate does), tries the token against /api/clients first; only a success
    // persists it. With totpRequired the session path replaces that probe: POST /api/auth/login {token,code} and persist ONLY the
    // returned session token — the raw admin token never touches localStorage on this path.
    const onSubmit = (t: string, c: string) => {
        if (totpRequired) {
            void login(t, c).then(
                (r) => {
                    a.setToken(r.session); // in-memory credential for api()/SSE…
                    localStorage.setItem(TOKEN_KEY, r.session); // …and persisted — the session, never the admin token
                    a.showApp();
                },
                (e: Error & { status?: number }) => {
                    // Uniform failure copy mirroring the server's uniform 401: never reveals token vs code. Other
                    // statuses (e.g. 429 lockout) carry their own informative server message.
                    a.setGateError(e.status === 401 ? "invalid token or code" : e.message);
                },
            );
            return;
        }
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

    // setConn(ok) on #conn (app.js:193): empty until the first call, then kit ConnState — disc + "live" / "reconnecting" (plan #66 P3),
    // carried through the kit AppHeader's conn prop (undefined until the first call → no indicator, plan #66 P6).
    const conn: { kind: ConnStateKind; label: string } | null =
        store.connLive === "live" ? { kind: "connected", label: "live" } : store.connLive === "down" ? { kind: "connecting", label: "reconnecting" } : null;

    return (
        <ConfirmProvider>
            <TokenGate
                product="mesh control"
                subtitle={
                    <>
                        Enter the admin token printed by <code>idnet-server --web</code>.
                    </>
                }
                error={store.gateError}
                tokenPlaceholder="admin token"
                requireCode={totpRequired}
                hidden={store.authed}
                onSubmit={onSubmit}
            />

            <div id="app" className={store.authed ? undefined : "hidden"}>
                <AppHeader ref={setHeaderEl} product="mesh control" conn={conn} onLogout={() => a.showGate()} />

                <NavBar menuInto={headerEl} />

                <main>
                    {store.activeTab === "dashboard" && <DashboardPage />}
                    {store.activeTab === "devices" && <DevicesPage />}
                    {store.activeTab === "backups" && <BackupsPage />}
                    {store.activeTab === "downloads" && <DownloadsPage />}
                    {store.activeTab === "proxy" && <ProxyPage />}
                    {store.activeTab === "logs" && <LogsPage />}
                    {store.activeTab === "security" && <SecurityPage />}
                </main>

                <Toasts toasts={a.toasts} onDismiss={a.dismissToast} />
            </div>

            {/* #modal sits outside both views in index.html — where the always-mounted ModalHost was; the kit Modal
                mounts only while open and unmounts on close, which is what returns focus to the opener (plan #66 P5) */}
            {store.modalNode}
        </ConfirmProvider>
    );
}
