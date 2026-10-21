import type { ProxySettings, ProxyUpdate } from "./types";

// The api() fetch wrapper from app.js:34-47 — Bearer token, JSON body content-type only when there is a body,
// 204 → no parse, non-ok throws with the server's {error} text ("HTTP <status>" fallback), and any 401 bounces
// to the gate via onUnauthorized("token rejected — enter a valid admin token") + an Error("unauthorized").

export interface ApiOptions {
    method?: string; // default GET (fetch semantics, like vanilla)
    body?: string;
}

export type ApiFn = <T = unknown>(path: string, opts?: ApiOptions) => Promise<T>;

// getToken must return the CURRENT token — callers pass a ref-backed closure so async reads see the latest value.
export function createApi(getToken: () => string | null, onUnauthorized: (message: string) => void): ApiFn {
    const api = async <T>(path: string, opts: ApiOptions = {}): Promise<T> => {
        const headers: Record<string, string> = {
            Authorization: "Bearer " + getToken(), // vanilla concatenated the token even when null — same observable bytes
            ...(opts.body ? { "Content-Type": "application/json" } : {}),
        };
        const res = await fetch(path, { ...opts, headers });
        if (res.status === 401) {
            onUnauthorized("token rejected — enter a valid admin token");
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

// GET /api/proxy — the proxy settings + live status (plan server-socks5-proxy).
export const getProxy = (api: ApiFn): Promise<ProxySettings> => api<ProxySettings>("/api/proxy");

// PUT /api/proxy — partial update; the server answers with the full settings shape (errors throw with its {error} text).
export const putProxy = (api: ApiFn, body: ProxyUpdate): Promise<ProxySettings> =>
    api<ProxySettings>("/api/proxy", { method: "PUT", body: JSON.stringify(body) });
