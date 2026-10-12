// Typed store + context mirroring app.js's global `state` (app.js:7) plus what lived in the DOM there:
// #gate/#app visibility, #gate-error text, #conn liveness, the #toasts stack and which modal card is open.
// One reducer; async orchestration lives here as plain functions that read ref-backed mirrors of token/netId/
// modalTag — exactly how vanilla's globals behaved under its imperative render*() calls.
import { createContext, useCallback, useContext, useEffect, useMemo, useReducer, useRef } from "react";
import type { ReactNode } from "react";
import type { BackupEvent, BackupsResponse, ClientRow, DownloadsResponse, NetworkInfo, PresenceEvent } from "./types";
import { createApi, type ApiFn } from "./api";
// The backups/downloads cards are rendered here so the SSE refetch handlers keep vanilla's exact shape (the open*()
// pair re-GETs and rebuilds the card node). store ↔ component import cycles resolve at render time — neither side
// touches the other during module init.
import BackupsCard from "./components/BackupsModal";
import DownloadsCard from "./components/DownloadsModal";

export const TOKEN_KEY = "idnet.token"; // localStorage keys unchanged — a token/network saved by the vanilla UI still works
export const NETID_KEY = "idnet.netId";

export interface ToastItem {
    id: number;
    msg: string;
    isErr: boolean;
}

// #conn's three visual states: empty until the first setConn(), then ● live / ○ reconnecting.
export type ConnLive = "init" | "live" | "down";

export interface Store {
    token: string | null; // state.token (localStorage-backed) — `es` lives in a ref below, not here
    networks: NetworkInfo[]; // state.networks
    netId: string | null; // state.netId (localStorage-backed)
    clients: ClientRow[]; // state.clients
    authed: boolean; // #app visible / #gate hidden — showApp()/showGate()
    gateError: string; // #gate-error textContent
    connLive: ConnLive; // setConn(ok) on #conn
    toasts: ToastItem[]; // #toasts children, each auto-removed after 5 s (app.js toast())
    modalTag: string | null; // which card is open — vanilla probed DOM identity + the .hidden class instead
    modalNode: ReactNode; // #modal-card body while a modal is open
    serverAddressRev: number; // bumped by an SSE `address` event while add-device is mounted — that card refetches (app.js refreshServerAddress/serverAddressEl)
}

type Action =
    | { type: "set-token"; token: string | null } // gate-form submit path only (no persistence, no view flip)
    | { type: "gate-error"; message: string } // failed-submit error line without leaving the app state
    | { type: "gate"; message: string } // showGate(error): forget the token, hide #app, show the reason
    | { type: "show-app" } // showApp(): flip views (loadAll() runs in the caller)
    | { type: "networks"; networks: NetworkInfo[]; netId: string | null } // loadAll()'s list + selection result
    | { type: "net-id"; netId: string | null } // sidebar click / delete-current reset
    | { type: "clients"; clients: ClientRow[] } // renderClients() input (staleness guarded by the caller)
    | { type: "conn"; live: boolean | null } // setConn(ok); null → back to the empty init state
    | { type: "toast-add"; item: ToastItem }
    | { type: "toast-drop"; id: number }
    | { type: "modal-open"; tag: string; node: ReactNode }
    | { type: "modal-close" }
    | { type: "server-address-rev" }; // SSE `address` while add-device is open — the card watches this and re-GETs

function reducer(s: Store, a: Action): Store {
    switch (a.type) {
        case "set-token":
            return { ...s, token: a.token };
        case "gate-error":
            return { ...s, gateError: a.message };
        case "gate":
            return { ...s, token: null, authed: false, gateError: a.message };
        case "show-app":
            return { ...s, authed: true }; // vanilla leaves the stale networks/clients rendered until loadAll refreshes them
        case "networks":
            return { ...s, networks: a.networks, netId: a.netId };
        case "net-id":
            return { ...s, netId: a.netId };
        case "clients":
            return { ...s, clients: a.clients };
        case "conn":
            return { ...s, connLive: a.live === null ? "init" : a.live ? "live" : "down" };
        case "toast-add":
            return { ...s, toasts: [...s.toasts, a.item] };
        case "toast-drop":
            return { ...s, toasts: s.toasts.filter((t) => t.id !== a.id) };
        case "modal-open":
            return { ...s, modalTag: a.tag, modalNode: a.node };
        case "modal-close":
            // app.js:247 closeModal — the add-device countdown/`serverAddressEl` need no store-side clear here:
            // both live in cards that unmount with the node (their effect cleanups stop the interval).
            return { ...s, modalTag: null, modalNode: null };
        case "server-address-rev":
            return { ...s, serverAddressRev: s.serverAddressRev + 1 };
    }
}

function initStore(): Store {
    return {
        token: localStorage.getItem(TOKEN_KEY) || null,
        networks: [],
        netId: localStorage.getItem(NETID_KEY) || null,
        clients: [],
        authed: false, // the bootstrap effect below runs app.js's `if (state.token) showApp(); else showGate();`
        gateError: "",
        connLive: "init",
        toasts: [],
        modalTag: null,
        modalNode: null,
        serverAddressRev: 0,
    };
}

export interface Admin {
    store: Store;
    api: ApiFn; // the app.js wrapper with this session's token wired in
    toast(msg: string, isError?: boolean): void;
    showGate(message?: string): void; // app.js:51 — forgets the stored token and closes SSE
    showApp(): void; // app.js:61 — flip views + loadAll()
    setToken(token: string | null): void; // gate-form submit only (vanilla sets state.token before persisting)
    setGateError(message: string): void;
    selectNetwork(netId: string): void; // sidebar li click: persist the pick, refetch its clients
    clearNetSelection(): void; // app.js:337 — state.netId = null after deleting it (loadAll rewrites localStorage)
    loadAll(): Promise<void>; // app.js:67 — networks + selection + clients + SSE
    loadClients(netId: string): Promise<void>; // app.js:84 — guarded against a stale network switch
    openModal(tag: string, node: ReactNode): void; // modal(card); the tag replaces vanilla's DOM identity probe
    closeModal(): void;
    openBackups(): void; // app.js:470 — GET /api/backups then (re)open its card; a failed fetch only toasts like vanilla
    openDownloads(): void; // app.js:684 — GET /api/downloads then (re)open the catalog/upload card
}

const Ctx = createContext<Admin | null>(null);

export function useAdmin(): Admin {
    const a = useContext(Ctx);
    if (!a) throw new Error("useAdmin() outside <AdminProvider>");
    return a;
}

let toastSeq = 0; // vanilla had no ids — DOM nodes removed after 5 s; the id is React's key for that removal

export function AdminProvider({ children }: { children: ReactNode }) {
    const [store, dispatch] = useReducer(reducer, null, initStore);

    // Ref mirrors of the mutable globals so async callbacks read live values like vanilla did.
    const tokenRef = useRef<string | null>(store.token);
    const netIdRef = useRef<string | null>(store.netId);
    const modalTagRef = useRef<string | null>(null);
    const esRef = useRef<EventSource | null>(null);

    const toast = useCallback((msg: string, isError = false): void => {
        // app.js:234 — append a .toast(.err) node, remove it after 5000 ms.
        const id = ++toastSeq;
        dispatch({ type: "toast-add", item: { id, msg, isErr: isError } });
        setTimeout(() => dispatch({ type: "toast-drop", id }), 5000);
    }, []);

    // modal(card) — the tag replaces vanilla's DOM identity probe; used by trigger sites and by openBackups/openDownloads below.
    const openModal = useCallback((tag: string, node: ReactNode): void => {
        modalTagRef.current = tag;
        dispatch({ type: "modal-open", tag, node });
    }, []);

    // Vanilla rebuilt the whole card DOM on every refresh (openBackups/openDownloads re-ran from scratch), discarding
    // unsaved edits — a fresh key per open forces React to remount instead of reconciling state across refreshes.
    const cardRevRef = useRef(0);

    // app.js:350-361 refreshServerAddress — vanilla probed `serverAddressEl.isConnected`; the tag check is that probe,
    // and the mounted AddDeviceCard watches serverAddressRev to re-run its GET /api/server/address.
    const refreshServerAddress = useCallback((): void => {
        if (modalTagRef.current !== "add-device") return;
        dispatch({ type: "server-address-rev" });
    }, []);

    // app.js:470-562 openBackups — GET, toast-and-return on failure, rebuild the card from fresh data. Called by the
    // header button and (via modalTagRef === "backups") by the SSE `backup` event below.
    const openBackups = useCallback(async (): Promise<void> => {
        let data: BackupsResponse;
        try {
            data = await apiRef.current<BackupsResponse>("/api/backups");
        } catch (e) {
            toast((e as Error).message, true);
            return;
        }
        openModal("backups", <BackupsCard key={++cardRevRef.current} data={data} />);
    }, [openModal, toast]);

    // app.js:684-765 openDownloads — same shape for the catalog card incl. the release upload section; the SSE
    // `downloads` event re-runs it while the card is open (publish/delete appear without a restart).
    const openDownloads = useCallback(async (): Promise<void> => {
        let data: DownloadsResponse;
        try {
            data = await apiRef.current<DownloadsResponse>("/api/downloads");
        } catch (e) {
            toast((e as Error).message, true);
            return;
        }
        openModal("downloads", <DownloadsCard key={++cardRevRef.current} data={data} />);
    }, [openModal, toast]);

    const closeSse = useCallback((): void => {
        // app.js:227 — close and drop, then setConn(false).
        if (esRef.current) {
            esRef.current.close();
            esRef.current = null;
        }
        dispatch({ type: "conn", live: false });
    }, []);

    const loadClients = useCallback(
        async (netId: string): Promise<void> => {
            // app.js:84 — events are cache invalidation; the guard ignores a response for a network we left.
            try {
                const api = apiRef.current;
                const data = await api<{ clients: ClientRow[] }>(`/api/networks/${encodeURIComponent(netId)}/clients`);
                if (netIdRef.current === netId) dispatch({ type: "clients", clients: data.clients }); // renderClients()
            } catch (e) {
                const m = String((e as Error).message);
                if (!m.includes("unauthorized")) toast("load clients: " + m, true);
            }
        },
        [toast],
    );

    const connectSse = useCallback((): void => {
        // app.js:199-225 verbatim — one EventSource with the token query fallback; onerror only flips #conn,
        // reconnecting is native EventSource behavior (no manual retry), close happens in showGate().
        closeSse();
        // String() keeps vanilla's implicit coercion of a null token into the URL ("null") — connect only runs authed.
        const es = new EventSource(`/api/events?token=${encodeURIComponent(String(tokenRef.current))}`);
        esRef.current = es;
        es.addEventListener("presence", (ev) => {
            let d: PresenceEvent;
            try {
                d = JSON.parse((ev as MessageEvent).data) as PresenceEvent;
            } catch {
                return;
            }
            toast(`${d.joined ? "joined" : "left"}: ${d.name || d.nodeIdHex} (${d.networkId})`);
            void loadClients(d.networkId); // contract: events are cache invalidation — refetch for truth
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
            // contract: events are cache invalidation — refetch for truth while the dialog is the open modal
            if (modalTagRef.current === "backups") openBackups();
        });
        es.addEventListener("downloads", () => {
            // publish/delete changed the catalog server-side — refetch for truth while the card is the open modal
            if (modalTagRef.current === "downloads") openDownloads();
        });
        es.onopen = () => {
            dispatch({ type: "conn", live: true });
            void loadClients(String(netIdRef.current)); // vanilla passed state.netId unguarded — a null pick hits /networks/null/clients like it did
        };
        es.onerror = () => dispatch({ type: "conn", live: false }); // EventSource reconnects on its own
    }, [closeSse, toast, refreshServerAddress, openBackups, openDownloads, loadClients]);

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
        // app.js:67 — networks list, keep/repair the selected netId (default first), its clients, then SSE.
        try {
            const data = await apiRef.current<{ networks: NetworkInfo[] }>("/api/networks");
            let netId = netIdRef.current;
            if (!netId || !data.networks.some((n) => n.networkId === netId)) {
                const def = data.networks.find((n) => n.networkId === "default");
                netId = (def || data.networks[0])?.networkId || null;
                localStorage.setItem(NETID_KEY, netId || "");
            }
            netIdRef.current = netId;
            dispatch({ type: "networks", networks: data.networks, netId }); // renderNetworks() + renderNetHead()
            if (netId) await loadClients(netId);
            connectSse();
        } catch (e) {
            const m = String((e as Error).message);
            if (m.includes("unauthorized")) return; // showGate already ran inside api()
            showGate(m);
        }
    }, [loadClients, connectSse, showGate]);

    const loadAllRef = useRef(loadAll);
    loadAllRef.current = loadAll;

    const showApp = useCallback((): void => {
        // app.js:61 — hide the gate and pull everything.
        dispatch({ type: "show-app" });
        void loadAll();
    }, [loadAll]);

    const api = useMemo(() => createApi(() => tokenRef.current, (message) => showGate(message)), [showGate]);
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
            if (esRef.current) esRef.current.close(); // teardown only; no setConn on unmount
        };
        // eslint-disable-next-line react-hooks/exhaustive-deps — mount-only bootstrap, like the vanilla script body
    }, []);

    const value: Admin = useMemo(
        () => ({
            store,
            api,
            toast,
            showGate,
            showApp,
            setToken(token) {
                tokenRef.current = token; // gate-form submit sets state.token before persisting (app.js:276-281)
                dispatch({ type: "set-token", token });
            },
            setGateError(message) {
                dispatch({ type: "gate-error", message });
            },
            selectNetwork(netId) {
                // app.js:99 — the sidebar li click.
                netIdRef.current = netId;
                localStorage.setItem(NETID_KEY, netId);
                dispatch({ type: "net-id", netId }); // renderNetworks() re-highlights from state
                void loadClients(netId);
            },
            clearNetSelection() {
                // app.js:337 — the delete-current-network path nulls state.netId without touching localStorage;
                // the following loadAll() repairs and persists a valid pick.
                netIdRef.current = null;
                dispatch({ type: "net-id", netId: null });
            },
            loadAll,
            loadClients,
            openModal,
            closeModal() {
                // app.js:247 — the link countdown clears itself when DeviceAddedCard unmounts (effect cleanup).
                modalTagRef.current = null;
                dispatch({ type: "modal-close" });
            },
            openBackups: () => void openBackups(),
            openDownloads: () => void openDownloads(),
        }),
        [store, api, toast, showGate, showApp, loadAll, loadClients, openModal, openBackups, openDownloads],
    );

    return <Ctx.Provider value={value}>{children}</Ctx.Provider>;
}
