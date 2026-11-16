import type { DownloadsSource, ProxySettings, ProxyUpdate, TlsStatus, TlsUpdate } from "./types";

// The api() fetch wrapper from app.js:34-47 — Bearer token, JSON body content-type only when there is a body,
// 204 → no parse, non-ok throws with the server's {error} text ("HTTP <status>" fallback), and any 401 bounces
// to the gate via onUnauthorized() + an Error("unauthorized"). Since plan #81 task 11 the wrapper carries no copy
// of its own: the server answers every gate/token 401 with the same uniform {error}, so which reason is HONEST
// ("token rejected" vs "session expired") depends on the credential the app holds — AdminProvider composes it.

export interface ApiOptions {
    method?: string; // default GET (fetch semantics, like vanilla)
    body?: string;
}

export type ApiFn = <T = unknown>(path: string, opts?: ApiOptions) => Promise<T>;

// getToken must return the CURRENT token — callers pass a ref-backed closure so async reads see the latest value.
export function createApi(getToken: () => string | null, onUnauthorized: () => void): ApiFn {
    const api = async <T>(path: string, opts: ApiOptions = {}): Promise<T> => {
        const headers: Record<string, string> = {
            Authorization: "Bearer " + getToken(), // vanilla concatenated the token even when null — same observable bytes
            ...(opts.body ? { "Content-Type": "application/json" } : {}),
        };
        const res = await fetch(path, { ...opts, headers });
        if (res.status === 401) {
            onUnauthorized();
            throw new Error("unauthorized");
        }
        let data: unknown = null;
        if (res.status !== 204) {
            try {
                data = await res.json();
            } catch {
                data = null;
            }
        }
        if (!res.ok) throw new Error(((data as { error?: string } | null)?.error) || "HTTP " + res.status);
        return data as T;
    };
    return api as ApiFn;
}

// ---- auth (plan server-web-2fa-totp) ---------------------------------------------------------------------------
// These two bypass the api() wrapper on purpose: both are public endpoints (the session gate exempts exactly them), and
// login failures must NOT trigger the wrapper's blanket "401 → showGate" bounce — at the gate a failed login just shows
// its uniform error line while the user stays put.

export interface AuthStatusResponse {
    totpRequired: boolean; // true once TOTP is enabled: the raw admin token alone no longer opens any other endpoint
    version?: string; // server build stamp (plan #83 item 1) — the header's #ver string; absent on pre-#83 servers
    uptimeSeconds?: number; // whole seconds since the server process started (plan #83 item 1) — the dashboard uptime tile
}

// GET /api/auth/status — public, secret-free. A failure means UNKNOWN, not false: the gate keeps its token-only
// layout, and the token-probe catch re-probes before declaring a 401 a rejection (plan #81 task 11).
export async function authStatus(): Promise<AuthStatusResponse> {
    const res = await fetch("/api/auth/status");
    if (!res.ok) throw new Error("HTTP " + res.status);
    return (await res.json()) as AuthStatusResponse;
}

export interface LoginResponse {
    session: string; // short-lived session token — what every subsequent request authenticates with
    expiresAt: string; // sliding-TTL expiry reported by the server (unused client-side: expiry surfaces as a 401)
}

// POST /api/auth/login {token, code} — the ONLY place the raw admin token is sent when 2FA is on. Throws with the
// server's {error} text (or "HTTP <status>") and carries .status so callers can map the uniform 401 to their own copy.
export async function login(token: string, code: string): Promise<LoginResponse> {
    const res = await fetch("/api/auth/login", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ token, code }),
    });
    let data: unknown = null;
    try {
        data = await res.json();
    } catch {
        data = null;
    }
    if (!res.ok) {
        const err = new Error(((data as { error?: string } | null)?.error) || "HTTP " + res.status) as Error & {
            status?: number;
        };
        err.status = res.status;
        throw err;
    }
    return data as LoginResponse;
}

// ---- security management (plan server-web-2fa-totp task 06) ----------------------------------------------------
// The four authenticated /api/security/* routes behind the central session gate, called through the normal api()
// wrapper: while 2FA is on they need a live session (a 401 bounces to the gate as everywhere else), and every error
// throws with the server's {error} text verbatim — that copy (clock-drift hint on repeated confirm failures etc.)
// is exactly what the Security tab shows the operator.

export interface SecurityStatus {
    enabled: boolean; // true once setup was confirmed: logins then require token + authenticator code
    hasPendingSetup: boolean; // a setup was issued but not yet confirmed (lives in server RAM until restart or enable)
}

// GET /api/security/status — what the Security tab renders on mount.
export const getSecurityStatus = (api: ApiFn): Promise<SecurityStatus> => api<SecurityStatus>("/api/security/status");

export interface TotpSetupResponse {
    secretBase32: string; // manual-entry key for authenticator apps that cannot scan the QR
    otpauthUri: string; // provisioning URI — rendered as QR (same qrcode dep as the join-link card)
}

// POST /api/security/totp/setup — mints a pending secret; nothing is enabled until confirmTotp succeeds. While 2FA is
// already on the server answers 409 ("…disable it before enrolling a new secret"), surfaced through err.message.
export const startTotpSetup = (api: ApiFn): Promise<TotpSetupResponse> =>
    api<TotpSetupResponse>("/api/security/totp/setup", { method: "POST" });

// POST /api/security/totp/confirm {code} — one current code against the pending secret flips 2FA on; wrong codes
// change nothing and retry within the window is fine.
export const confirmTotp = (api: ApiFn, code: string): Promise<{ enabled: boolean }> =>
    api<{ enabled: boolean }>("/api/security/totp/confirm", { method: "POST", body: JSON.stringify({ code }) });

// POST /api/security/totp/disable {code} — a currently-valid code proves the operator holds the device; the server then
// clears flag + secret and drops every session (this browser's login included).
export const disableTotp = (api: ApiFn, code: string): Promise<{ enabled: boolean }> =>
    api<{ enabled: boolean }>("/api/security/totp/disable", { method: "POST", body: JSON.stringify({ code }) });

// GET /api/proxy — the proxy settings + live status (plan server-socks5-proxy).
export const getProxy = (api: ApiFn): Promise<ProxySettings> => api<ProxySettings>("/api/proxy");

// PUT /api/proxy — partial update; the server answers with the full settings shape (errors throw with its {error} text).
export const putProxy = (api: ApiFn, body: ProxyUpdate): Promise<ProxySettings> =>
    api<ProxySettings>("/api/proxy", { method: "PUT", body: JSON.stringify(body) });

// GET /api/downloads/source — the public update source announced to clients (plan #38).
export const getDownloadsSource = (api: ApiFn): Promise<DownloadsSource> => api<DownloadsSource>("/api/downloads/source");

// PUT /api/downloads/source — null clears back to the http://{ip}:{dl}/downloads/ default; the server normalizes the value
// and answers the GET body (errors throw with its {error} text: 400 invalid URL, 409 pinned by the server option).
export const putDownloadsSource = (api: ApiFn, publicUrl: string | null): Promise<DownloadsSource> =>
    api<DownloadsSource>("/api/downloads/source", { method: "PUT", body: JSON.stringify({ publicUrl }) });

// ---- built-in TLS / Let's Encrypt (spec #233) -------------------------------------------------------------------
// The three /api/tls routes the TLS card owns, through the normal api() wrapper — every error throws with the server's
// {error} text verbatim (the domain/email 400s name the exact shape the CA accepts; the pinned 400 says which flag wins).

// GET /api/tls — the card's whole state + the read-only downloads block behind it.
export const getTls = (api: ApiFn): Promise<TlsStatus> => api<TlsStatus>("/api/tls");

// PUT /api/tls — partial save (nulls keep the stored values); the server validates the MERGED result, persists it and
// starts/stops the service, answering the full GET shape. 400 while pinned by --tls-domain / IDNET_TLS_DOMAIN.
export const putTls = (api: ApiFn, body: TlsUpdate): Promise<TlsStatus> =>
    api<TlsStatus>("/api/tls", { method: "PUT", body: JSON.stringify(body) });

// POST /api/tls/renew — wake the issuance/renewal loop now instead of on its plan; 409 while the TLS is off.
export const renewTls = (api: ApiFn): Promise<TlsStatus> => api<TlsStatus>("/api/tls/renew", { method: "POST" });
