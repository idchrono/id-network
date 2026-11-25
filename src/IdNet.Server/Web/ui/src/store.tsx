// Typed store + context mirroring app.js's global `state` (app.js:7) plus what lived in the DOM there:
// #gate/#app visibility, #gate-error text, #conn liveness and which modal card is open; the #toasts stack
// is the kit useToasts state alongside (plan #66 P5).
// One reducer; async orchestration lives here as plain functions that read ref-backed mirrors of token/modalTag —
// exactly how vanilla's globals behaved under its imperative render*() calls.
import { createContext, useCallback, useContext, useEffect, useMemo, useReducer, useRef } from "react";
import type { ReactNode } from "react";
import { useToasts } from "@idnet/ui"; // plan #66 P5: the kit toast machinery — 4.2 s info, fold ×N, sticky errors, aria-live
import type { ToastItem as KitToastItem } from "@idnet/ui";
import type { BackupEvent, BackupsResponse, ClientRow, DashboardResponse, DownloadsResponse, PresenceEvent, TempReport } from "./types";
import { createApi, type ApiFn, type AuthStatusResponse } from "./api";
import { applyDeltaResponse, applyFullResponse, emptyDashboardCache, type DashboardCache, type DashboardRange } from "./dashboardCache";
import { ADMIN_TOKEN_TERM } from "./glossary";

export const TOKEN_KEY = "idnet.token"; // localStorage keys unchanged — a token saved by the vanilla UI still works.
// Semantics since plan server-web-2fa-totp: this key holds the admin token OR a live login SESSION token — whatever
// credential signed this browser in. With 2FA off that is the raw admin token (today's behavior); with 2FA on it is the
// session returned by POST /api/auth/login, which every API call sends as Authorization: Bearer / ?session= below.

// The gate's two honest 401 reasons (plan #81 task 12/1): the server answers every unauthorized request with one
// uniform {error}, so the copy is chosen from what the client holds — a live login session can only EXPIRE (sliding
// TTL), while a bare admin token is simply wrong when it stops opening the API.
export const TOKEN_REJECTED_COPY = `token rejected — enter a valid ${ADMIN_TOKEN_TERM}`; // bare-token mode (wording unchanged; the term is pinned in glossary.ts)
export const SESSION_EXPIRED_COPY = "session expired — sign in again"; // a session credential (2FA on) that stopped working

// Toast items are the kit's (plan #66 P5): id + msg + isErr + the fold count, owned by @idnet/ui's useToasts.
export type ToastItem = KitToastItem;

// #conn's three visual states: absent until the first setConn(), then kit ConnState "live" / "reconnecting" (plan #66 P3).
export type ConnLive = "init" | "live" | "down";

export type TabId = "overview" | "logs" | "access" | "maintenance";

// SSE recovery (spec #321 item 16). A non-200 answer on /api/events (a proxy 502 while the server restarts) makes the browser
// close the EventSource for good — readyState CLOSED, no native retry. The store then waits one backoff step, probes the
// credential once with an authenticated GET /api/clients and reopens the stream only when the probe passes; a 401 probe bounces
// to the gate through the api() wrapper, any other failure waits the next (doubled, capped) step. A stream that opens resets it.
const EVENT_SOURCE_CLOSED = 2; // EventSource.CLOSED, spelled out — the constant is not on every EventSource implementation (tests stub it)
const SSE_RETRY_MIN_MS = 1000;
const SSE_RETRY_MAX_MS = 30_000;

// The whole GET /api/auth/status answer plus when it arrived (plan #83 item 1): version drives the header's #ver,
// uptimeSeconds is a snapshot the dashboard uptime tile advances against receivedAt between probes.
export interface AuthStatusState extends AuthStatusResponse {
    receivedAt: number; // Date.now() when the response landed — the reference instant for uptimeSeconds
}

export interface Store {
    token: string | null; // state.token (localStorage-backed) — `es` lives in a ref below, not here
    clients: ClientRow[]; // state.clients
    clientsAt: number | null; // wall-clock ms of the last successful GET /api/clients — the table's data age (plan #81 task 05)
    authed: boolean; // #app visible / #gate hidden — showApp()/showGate()
    gateError: string; // #gate-error textContent
    connLive: ConnLive; // setConn(ok) on #conn
    modalTag: string | null; // which card is open — vanilla probed DOM identity + the .hidden class instead
    modalNode: ReactNode; // the open kit <Modal> element — App renders it verbatim where ModalHost sat (plan #66 P5)
    serverAddressRev: number; // bumped by an SSE `address` event while add-device is mounted — that card refetches (app.js refreshServerAddress/serverAddressEl)
    activeTab: TabId; // which tab is selected in the tab bar (default "overview"; not persisted — boot lands on Overview, or on Logs for a shared "#/logs?…" link)
    backupsData: BackupsResponse | null; // cached GET /api/backups result for the backups tab
    downloadsData: DownloadsResponse | null; // cached GET /api/downloads result for the downloads tab
    tempData: TempReport | null; // cached GET /api/temp for the Maintenance temporary-files card (spec #237 S4) — never polled, the card refreshes after a clean
    dashboard: DashboardCache; // selected range + host-history cache — survives tab switches so polling resumes with a delta
    totpRequired: boolean; // live GET /api/auth/status answer — gate code field + which 401 copy is honest (plan #81 task 11)
    authStatus: AuthStatusState | null; // the whole probe answer + receivedAt — header version, dashboard uptime tile (plan #83 item 1); null until the first answer
}

type Action =
    | { type: "set-token"; token: string | null } // gate-form submit path only (no persistence, no view flip)
    | { type: "gate-error"; message: string } // failed-submit error line without leaving the app state
    | { type: "gate"; message: string } // showGate(error): forget the token, hide #app, show the reason
    | { type: "show-app" } // showApp(): flip views (loadAll() runs in the caller)
    | { type: "clients"; clients: ClientRow[]; at: number } // renderClients() input + the fetch's wall-clock age stamp (staleness guarded by the caller)
    | { type: "conn"; live: boolean | null } // setConn(ok); null → back to the empty init state
    | { type: "modal-open"; tag: string; node: ReactNode }
    | { type: "modal-close" }
    | { type: "server-address-rev" } // SSE `address` while add-device is open — the card watches this and re-GETs
    | { type: "set-tab"; tab: TabId } // tab bar click — switch active tab
    | { type: "backups-data"; data: BackupsResponse | null } // loadBackups() result stored for the backups tab
    | { type: "downloads-data"; data: DownloadsResponse | null } // loadDownloads() result stored for the downloads tab
    | { type: "temp-data"; data: TempReport | null } // loadTemp() result stored for the Maintenance temp card (spec #237 S4)
    | { type: "dashboard-range"; rangeHours: DashboardRange } // range selector — the cache is kept (a narrower range slices it)
    | { type: "dashboard-full"; resp: DashboardResponse; rangeHours: DashboardRange } // full GET /api/dashboard?range=Xh
    | { type: "dashboard-delta"; resp: DashboardResponse } // delta GET …&since= — merged into the cached history
    | { type: "auth-status"; status: AuthStatusState }; // GET /api/auth/status landed — whole answer stored; totpRequired keeps the gate code field + honest 401 copy (plan #81 task 11), version/uptime the header + tile (plan #83 item 1)

function reducer(s: Store, a: Action): Store {
    switch (a.type) {
        case "set-token":
            return { ...s, token: a.token };
        case "gate-error":
            return { ...s, gateError: a.message };
        case "gate":
            return { ...s, token: null, authed: false, gateError: a.message };
        case "show-app":
            return { ...s, authed: true }; // vanilla leaves the stale clients rendered until loadAll refreshes them
        case "clients":
            return { ...s, clients: a.clients, clientsAt: a.at };
        case "conn":
            return { ...s, connLive: a.live === null ? "init" : a.live ? "live" : "down" };
        case "modal-open":
            return { ...s, modalTag: a.tag, modalNode: a.node };
        case "modal-close":
            // app.js:247 closeModal — the add-device countdown/`serverAddressEl` need no store-side clear here:
            // both live in cards that unmount with the node (their effect cleanups stop the interval).
            return { ...s, modalTag: null, modalNode: null };
        case "server-address-rev":
            return { ...s, serverAddressRev: s.serverAddressRev + 1 };
        case "set-tab":
            return { ...s, activeTab: a.tab };
        case "backups-data":
            return { ...s, backupsData: a.data };
        case "downloads-data":
            return { ...s, downloadsData: a.data };
        case "temp-data":
            return { ...s, tempData: a.data };
        case "dashboard-range":
            return { ...s, dashboard: { ...s.dashboard, rangeHours: a.rangeHours } };
        case "dashboard-full":
            return { ...s, dashboard: applyFullResponse(s.dashboard, a.resp, a.rangeHours) };
        case "dashboard-delta":
            return { ...s, dashboard: applyDeltaResponse(s.dashboard, a.resp) };
        case "auth-status":
            return { ...s, authStatus: a.status, totpRequired: a.status.totpRequired };
    }
}

function initStore(): Store {
    return {
        token: localStorage.getItem(TOKEN_KEY) || null,
        clients: [],
        clientsAt: null, // nothing fetched yet — the stale marker needs data first
        authed: false, // the bootstrap effect below runs app.js's `if (state.token) showApp(); else showGate();`
        gateError: "",
        connLive: "init",
        modalTag: null,
        modalNode: null,
        serverAddressRev: 0,
        // The dashboard is the landing tab (plan sqlite-storage-and-server-dashboard task 10); a shared "#/logs?…"
        // link is the one boot-time override (plan #82 item 8) — LogsPage restores the shared filters from the same
        // hash at mount, so the link opens the console already filtered instead of the dashboard.
        activeTab: window.location.hash.startsWith("#/logs") ? "logs" : "overview",
        backupsData: null,
        downloadsData: null,
        tempData: null, // the disk inventory loads when the Maintenance card first mounts, not at sign-in (spec #237 S4)
        dashboard: emptyDashboardCache(),
        totpRequired: false, // unknown until GET /api/auth/status lands; failures keep the token-only layout
        authStatus: null, // the whole answer arrives with the same probe — version/uptime read only once it is in hand
    };
}

export interface Admin {
    store: Store;
    api: ApiFn; // the app.js wrapper with this session's token wired in
    toasts: KitToastItem[]; // the kit useToasts stack App renders (plan #66 P5)
    dismissToast(id: number): void; // the × on a sticky error toast
    toast(msg: string, isError?: boolean): void;
    showGate(message?: string): void; // app.js:51 — forgets the stored token and closes SSE
    showApp(): void; // app.js:61 — flip views + loadAll()
    setToken(token: string | null, viaSession?: boolean): void; // gate-form submit only (vanilla sets state.token before persisting);
    // viaSession marks the credential as a POST /api/auth/login session — what makes a later 401 an expiry, not a rejection (plan #81 task 11)
    setGateError(message: string): void;
    setAuthStatus(status: AuthStatusResponse): void; // the whole GET /api/auth/status answer — totpRequired drives the gate code field and the honest 401 copy, version/uptime the header + dashboard tile (plan #83 item 1)
    loadAll(): Promise<void>; // app.js:67 — clients + SSE (the networks list/selection step is gone: one network)
    loadClients(): Promise<void>; // app.js:84 — the clients refetch behind SSE events and the add-device flow
    openModal(tag: string, node: ReactNode): void; // modal(card) — node is the open kit <Modal> element (plan #66 P5); the tag replaces vanilla's DOM identity probe
    closeModal(): void;
    setTab(tab: TabId): void; // tab bar click — switch active tab
    loadBackups(): Promise<void>; // GET /api/backups and store result in store.backupsData (no modal)
    loadDownloads(): Promise<void>; // GET /api/downloads and store result in store.downloadsData (no modal)
    loadTemp(): Promise<TempReport | null>; // GET /api/temp and store result in store.tempData; resolves the report, or null when the read failed (spec #237 S4)
    setRange(rangeHours: DashboardRange): void; // dashboard range selector — keeps the history cache
    applyFull(resp: DashboardResponse, rangeHours: DashboardRange): void; // replace the dashboard history (cache now covers rangeHours)
    applyDelta(resp: DashboardResponse): void; // merge a since= delta into the dashboard history and trim by server time
}

const Ctx = createContext<Admin | null>(null);

export function useAdmin(): Admin {
    const a = useContext(Ctx);
    if (!a) throw new Error("useAdmin() outside <AdminProvider>");
    return a;
}

export function AdminProvider({ children }: { children: ReactNode }) {
    const [store, dispatch] = useReducer(reducer, null, initStore);

    // Ref mirrors of the mutable globals so async callbacks read live values like vanilla did.
    const tokenRef = useRef<string | null>(store.token);
    const modalTagRef = useRef<string | null>(null);
    const esRef = useRef<EventSource | null>(null);
    const sseRetryRef = useRef<{ timer: ReturnType<typeof setTimeout> | null; delayMs: number }>({ timer: null, delayMs: SSE_RETRY_MIN_MS });
    const connectSseRef = useRef<() => void>(() => {}); // the retry timer reopens through the latest connectSse
    const activeTabRef = useRef<TabId>(store.activeTab);
    // Auth-mode mirrors for the 401 bounce (plan #81 task 11): a live session credential (this browser logged in via
    // POST /api/auth/login) or a server that requires 2FA — either way the stored credential is a SESSION, so a 401
    // means it EXPIRED, never that the admin token was retyped. Read synchronously inside the api() bounce callback.
    const sessionCredRef = useRef(false);
    const totpRequiredRef = useRef(false);

    // The #toasts stack (app.js toast():234) is the kit's since plan #66 P5: info auto-hides at 4.2 s, identical
    // messages fold into ×N, errors stay until dismissed, the stack is aria-live. `toast`/`dismiss` are stable.
    const { toasts, toast, dismiss: dismissToast } = useToasts();

    // modal(card) — the tag replaces vanilla's DOM identity probe; used by AddDeviceFlow.
    const openModal = useCallback((tag: string, node: ReactNode): void => {
        modalTagRef.current = tag;
        dispatch({ type: "modal-open", tag, node });
    }, []);

    // app.js:350-361 refreshServerAddress — vanilla probed `serverAddressEl.isConnected`; the tag check is that probe,
    // and the mounted AddDeviceCard watches serverAddressRev to re-run its GET /api/server/address.
    const refreshServerAddress = useCallback((): void => {
        if (modalTagRef.current !== "add-device") return;
        dispatch({ type: "server-address-rev" });
    }, []);

    // Tab-aware data loaders: fetch and store without opening modals. Used by the tab bar and SSE refresh.
    const loadBackups = useCallback(async (): Promise<void> => {
        try {
            const data = await apiRef.current<BackupsResponse>("/api/backups");
            dispatch({ type: "backups-data", data });
        } catch (e) {
            toast((e as Error).message, true);
        }
    }, [toast]);

    const loadDownloads = useCallback(async (): Promise<void> => {
        try {
            const data = await apiRef.current<DownloadsResponse>("/api/downloads");
            dispatch({ type: "downloads-data", data });
        } catch (e) {
            toast((e as Error).message, true);
        }
    }, [toast]);

    // The Maintenance temp card's inventory read (spec #237 S4). A failure resolves null WITHOUT a toast: the card
    // itself carries the honest failure line with its retry (the client StoragePage convention) — a second toast on
    // every Maintenance open would just echo it.
    const loadTemp = useCallback(async (): Promise<TempReport | null> => {
        try {
            const data = await apiRef.current<TempReport>("/api/temp");
            dispatch({ type: "temp-data", data });
            return data;
        } catch {
            return null;
        }
    }, []);

    const setTab = useCallback((tab: TabId): void => {
        activeTabRef.current = tab;
        dispatch({ type: "set-tab", tab });
    }, []);

    const setAuthStatus = useCallback((status: AuthStatusResponse): void => {
        totpRequiredRef.current = !!status.totpRequired; // the 401-copy mirror updates with the same answer, at the same instant (plan #81 task 11)
        dispatch({ type: "auth-status", status: { ...status, receivedAt: Date.now() } });
    }, []);

    const closeSse = useCallback((): void => {
        // app.js:227 — close and drop, then setConn(false). A pending reconnect step is dropped with the stream: a fresh
        // connectSse or a sign-out both replace it.
        const retry = sseRetryRef.current;
        if (retry.timer !== null) {
            clearTimeout(retry.timer);
            retry.timer = null;
        }
        if (esRef.current) {
            esRef.current.close();
            esRef.current = null;
        }
        dispatch({ type: "conn", live: false });
    }, []);

    const loadClients = useCallback(async (): Promise<void> => {
        // app.js:84 — events are cache invalidation; the refetch runs against the single hosted network.
        try {
            const api = apiRef.current;
            const data = await api<{ clients: ClientRow[] }>("/api/clients");
            dispatch({ type: "clients", clients: data.clients, at: Date.now() }); // renderClients() + the age stamp the table's stale marker measures
        } catch (e) {
            const m = String((e as Error).message);
            if (!m.includes("unauthorized")) toast("load clients: " + m, true);
        }
    }, [toast]);

    // One backoff step of the SSE recovery (see SSE_RETRY_MIN_MS above): wait, probe the credential once, reopen on success.
    const scheduleSseRetry = useCallback((): void => {
        const retry = sseRetryRef.current;
        if (retry.timer !== null) return; // a step is already pending
        const delayMs = retry.delayMs;
        retry.delayMs = Math.min(delayMs * 2, SSE_RETRY_MAX_MS);
        retry.timer = setTimeout(() => {
            retry.timer = null;
            if (!tokenRef.current) return; // signed out while waiting
            apiRef.current("/api/clients").then(
                () => {
                    if (tokenRef.current) connectSseRef.current();
                },
                () => {
                    if (tokenRef.current) scheduleSseRetry(); // still unreachable — a 401 already bounced to the gate (token cleared)
                },
            );
        }, delayMs);
    }, []);

    const connectSse = useCallback((): void => {
        // app.js:199-225 — one EventSource with the token query fallback; onerror flips #conn and, while the browser is still
        // reconnecting on its own, that is all. Once it has given up (readyState CLOSED after an HTTP error) the store takes over
        // with scheduleSseRetry (spec #321 item 16); close happens in showGate().
        closeSse();
        // String() keeps vanilla's implicit coercion of a null token into the URL ("null") — connect only runs authed.
        // Since plan server-web-2fa-totp the credential travels under BOTH query names (EventSource cannot set headers):
        // ?token= is what the legacy per-endpoint Authorized() fallback reads while 2FA is off (unchanged behavior), and
        // ?session= is what the central session gate reads while 2FA is on. Same stored value in both slots; whichever
        // enforcement is live sees its own parameter and ignores the other.
        const cred = encodeURIComponent(String(tokenRef.current));
        const es = new EventSource(`/api/events?token=${cred}&session=${cred}`);
        esRef.current = es;
        es.addEventListener("presence", (ev) => {
            let d: PresenceEvent;
            try {
                d = JSON.parse((ev as MessageEvent).data) as PresenceEvent;
            } catch {
                return;
            }
            toast(`${d.joined ? "joined" : "left"}: ${d.name || d.nodeIdHex}`);
            void loadClients(); // contract: events are cache invalidation — refetch for truth
        });
        es.addEventListener("address", () => refreshServerAddress()); // the auto-detected server ip changed — update the read-only line
        es.addEventListener("backup", (ev) => {
            let d: BackupEvent;
            try {
                d = JSON.parse((ev as MessageEvent).data) as BackupEvent;
            } catch {
                return;
            }
            toast(d.status === "completed" ? `backup created: ${d.fileName || ""}` : "backup failed");
            // contract: events are cache invalidation — refetch for truth while the Maintenance tab (backups + downloads) is open
            if (activeTabRef.current === "maintenance") void loadBackups();
        });
        es.addEventListener("downloads", () => {
            // publish/delete changed the catalog server-side — refetch for truth while the Maintenance tab is open
            if (activeTabRef.current === "maintenance") void loadDownloads();
        });
        es.onopen = () => {
            sseRetryRef.current.delayMs = SSE_RETRY_MIN_MS; // a working stream restarts the backoff ladder
            dispatch({ type: "conn", live: true });
            void loadClients(); // the stream is live — refresh once so the table starts truthful
        };
        es.onerror = () => {
            dispatch({ type: "conn", live: false });
            if (es.readyState !== EVENT_SOURCE_CLOSED || esRef.current !== es) return; // the browser is still retrying on its own
            es.close();
            esRef.current = null;
            scheduleSseRetry();
        };
    }, [closeSse, toast, refreshServerAddress, loadClients, loadBackups, loadDownloads, scheduleSseRetry]);
    connectSseRef.current = connectSse;

    const showGate = useCallback(
        (message?: string): void => {
            // app.js:51 — forget the token everywhere and bounce to the gate.
            tokenRef.current = null;
            localStorage.removeItem(TOKEN_KEY);
            closeSse();
            dispatch({ type: "gate", message: message || "" });
        },
        [closeSse],
    );

    const loadAll = useCallback(async (): Promise<void> => {
        // app.js:67 minus the networks list/selection — the server hosts one network, so only clients + SSE remain.
        await loadClients();
        if (!tokenRef.current) return; // a 401 inside loadClients already bounced to the gate (showGate clears the token)
        connectSse();
    }, [loadClients, connectSse]);

    const loadAllRef = useRef(loadAll);
    loadAllRef.current = loadAll;

    const showApp = useCallback((): void => {
        // app.js:61 — hide the gate and pull everything.
        dispatch({ type: "show-app" });
        void loadAll();
    }, [loadAll]);

    // The wrapper carries no copy (plan #81 task 11): compose the honest reason from the live auth-mode refs at bounce time.
    const api = useMemo(
        () =>
            createApi(
                () => tokenRef.current,
                () => showGate(sessionCredRef.current || totpRequiredRef.current ? SESSION_EXPIRED_COPY : TOKEN_REJECTED_COPY),
            ),
        [showGate],
    );
    const apiRef = useRef(api);
    apiRef.current = api;

    // app.js:769 — the init line. Runs once after mount with whatever localStorage handed us.
    useEffect(() => {
        if (tokenRef.current) {
            dispatch({ type: "show-app" }); // showApp(): flip views, then pull everything
            void loadAllRef.current();
        } else {
            showGate("");
        }
        return () => {
            if (sseRetryRef.current.timer !== null) clearTimeout(sseRetryRef.current.timer);
            if (esRef.current) esRef.current.close(); // teardown only; no setConn on unmount
        };
        // eslint-disable-next-line react-hooks/exhaustive-deps — mount-only bootstrap, like the vanilla script body
    }, []);

    const value: Admin = useMemo(
        () => ({
            store,
            api,
            toasts,
            dismissToast,
            toast,
            showGate,
            showApp,
            setToken(token, viaSession) {
                tokenRef.current = token; // gate-form submit sets state.token before persisting (app.js:276-281)
                sessionCredRef.current = viaSession === true && token !== null; // a login session can expire; a bare token gets rejected
                dispatch({ type: "set-token", token });
            },
            setGateError(message) {
                dispatch({ type: "gate-error", message });
            },
            setAuthStatus,
            loadAll,
            loadClients,
            openModal,
            closeModal() {
                // app.js:247 — the link countdown clears itself when DeviceAddedCard unmounts (effect cleanup).
                modalTagRef.current = null;
                dispatch({ type: "modal-close" });
            },
            setTab,
            loadBackups: () => loadBackups(),
            loadDownloads: () => loadDownloads(),
            loadTemp: () => loadTemp(),
            setRange(rangeHours) {
                dispatch({ type: "dashboard-range", rangeHours });
            },
            applyFull(resp, rangeHours) {
                dispatch({ type: "dashboard-full", resp, rangeHours });
            },
            applyDelta(resp) {
                dispatch({ type: "dashboard-delta", resp });
            },
        }),
        [store, api, toasts, dismissToast, toast, showGate, showApp, loadAll, loadClients, openModal, setTab, loadBackups, loadDownloads, loadTemp, setAuthStatus],
    );

    return <Ctx.Provider value={value}>{children}</Ctx.Provider>;
}
