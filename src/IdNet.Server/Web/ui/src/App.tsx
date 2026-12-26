// The app shell from index.html: the kit TokenGate (#gate) always mounted next to the authed view (#app), toggled with
// .hidden exactly like vanilla's classList.add/remove — same ids/classes so the styles apply unchanged; while it shows, a 2FA
// server reveals the gate's TOTP code slot (plan server-web-2fa-totp: authStatus decides, login exchanges for a session token).
// Tabbed UI: the kit AppHeader keeps only title + connection indicator + logout; a NavBar below it switches between
// Overview / Logs / Access / Maintenance pages rendered inline in <main> (plan #120 collapsed the 7 tabs into these 4 —
// each page is one click and composes the former pages). Open modals render where ModalHost
// sat (the kit Modal, unmounted while closed — plan #66 P5); ConfirmProvider sits at the app root so useConfirm dialogs (revoke,
// backup/release delete) can open anywhere; the kit Toasts stack shows store.toasts.
import { useEffect, useRef, useState } from "react";
import { AppHeader, ConfirmProvider, PageShell, Toasts, TokenGate } from "@idnet/ui";
import type { ConnStateKind } from "@idnet/ui";
import { TOKEN_KEY, TOKEN_REJECTED_COPY, useAdmin } from "./store";
import { ADMIN_TOKEN_TERM } from "./glossary";
import { authStatus, login } from "./api";
import NavBar from "./components/NavBar";
import LogsPage from "./components/LogsPage";
import OverviewPage from "./components/OverviewPage";
import AccessPage from "./components/AccessPage";
import MaintenancePage from "./components/MaintenancePage";

export default function App() {
    const a = useAdmin();
    const store = a.store;
    // exhaustive-deps wants the root `a` for a member-function call (a.setAuthStatus), and `a`'s identity changes
    // with every store dispatch (the provider's value memo lists `store`) — so pull the stable useCallback out
    // instead: same reference, and the effect's re-run condition stays exactly what it was (store.authed only).
    const { setAuthStatus } = a;
    // plan #60 task 04: the header element is the NavBar's portal target — its compact ☰ form (menu/menuInto)
    // lands inside <header> at the DOM position the old PageMenu had; the strip renders below the header.
    const [headerEl, setHeaderEl] = useState<HTMLElement | null>(null);

    // Plan server-web-2fa-totp: ask the server whether a second factor is required — at the gate for the code field,
    // and since plan #81 task 11 also on an authed boot: a stored credential can be a login session, and the store's
    // honest 401 copy (session expired vs token rejected) needs this answer in hand. A failure means UNKNOWN, not
    // false: keep the previous answer, remember it failed, and the token-probe catch re-probes before calling a 401
    // a rejection.
    const totpRequired = store.totpRequired;
    const probeFailedRef = useRef(false);
    useEffect(() => {
        let alive = true;
        authStatus().then(
            (s) => {
                if (!alive) return;
                probeFailedRef.current = false;
                setAuthStatus(s); // whole answer (plan #83 item 1) — totpRequired for the gate/401 copy, version for the header, uptime for the dashboard tile
            },
            () => {
                if (alive) probeFailedRef.current = true;
            },
        );
        return () => {
            alive = false;
        };
    }, [store.authed, setAuthStatus]);

    // app.js:273-286 — submit validates non-empty (the gate does), tries the token against /api/clients first; only a success
    // persists it. With totpRequired the session path replaces that probe: POST /api/auth/login {token,code} and persist ONLY the
    // returned session token — the raw admin token never touches localStorage on this path.
    const onSubmit = (t: string, c: string) => {
        if (totpRequired) {
            void login(t, c).then(
                (r) => {
                    a.setToken(r.session, true); // in-memory credential for api()/SSE… marked as a session (plan #81 task 11)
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
                if (!String(e.message).includes("unauthorized")) {
                    a.setGateError(e.message);
                    return;
                }
                // A 401 with a token that never got a working auth-status answer (plan #81 task 11): a 2FA server answers
                // the bare admin token with a 401 as a matter of course — re-probe before calling it a rejection, and if
                // 2FA is on, re-render the gate WITH the code field asking for the code instead.
                if (!probeFailedRef.current) {
                    a.setGateError(TOKEN_REJECTED_COPY);
                    return;
                }
                void authStatus().then(
                    (s) => {
                        probeFailedRef.current = false;
                        if (s.totpRequired) {
                            a.setAuthStatus(s);
                            a.setGateError(`two-factor is on — enter the ${ADMIN_TOKEN_TERM} and the 6-digit code`);
                        } else {
                            a.setGateError(TOKEN_REJECTED_COPY);
                        }
                    },
                    () => a.setGateError(TOKEN_REJECTED_COPY), // still unreachable: the plain rejection stands
                );
            },
        );
    };

    // setConn(ok) on #conn (app.js:193): empty until the first call, then kit ConnState — disc + "live" / "reconnecting" (plan #66 P3),
    // carried through the kit AppHeader's conn prop (undefined until the first call → no indicator, plan #66 P6). Since
    // plan #83 item 8 the down label says what is actually true — the SSE stream is paused for retry but the dashboard's
    // polling keeps working, so "reconnecting" no longer overstates the outage (kind stays "connecting", the warn disc).
    const conn: { kind: ConnStateKind; label: string } | null =
        store.connLive === "live"
            ? { kind: "connected", label: "live" }
            : store.connLive === "down"
              ? { kind: "connecting", label: "live data paused — retrying" }
              : null;

    return (
        <ConfirmProvider>
            <TokenGate
                product="mesh control"
                subtitle={
                    <>
                        Enter the {ADMIN_TOKEN_TERM} from env <code>IDNET_WEB_TOKEN</code>, or from the{" "}
                        <code>web-token</code> file in the server&apos;s data directory when it was generated.
                    </>
                }
                error={store.gateError}
                tokenPlaceholder={ADMIN_TOKEN_TERM}
                requireCode={totpRequired}
                hidden={store.authed}
                onSubmit={onSubmit}
            />

            <div id="app" className={store.authed ? undefined : "hidden"}>
                {/* version = the server's build stamp from the auth-status probe (plan #83 item 1) — the kit AppHeader renders #ver when defined */}
                <AppHeader ref={setHeaderEl} product="mesh control" conn={conn} version={store.authStatus?.version ?? undefined} onLogout={() => a.showGate()} />

                <NavBar menuInto={headerEl} />

                {/* plan #155: the page column (width, padding, rhythm) is the kit PageShell — no page stylesheet owns it */}
                <PageShell>
                    {store.activeTab === "overview" && <OverviewPage />}
                    {store.activeTab === "logs" && <LogsPage />}
                    {store.activeTab === "access" && <AccessPage />}
                    {store.activeTab === "maintenance" && <MaintenancePage />}
                </PageShell>

                <Toasts toasts={a.toasts} onDismiss={a.dismissToast} />
            </div>

            {/* #modal sits outside both views in index.html — where the always-mounted ModalHost was; the kit Modal
                mounts only while open and unmounts on close, which is what returns focus to the opener (plan #66 P5) */}
            {store.modalNode}
        </ConfirmProvider>
    );
}
