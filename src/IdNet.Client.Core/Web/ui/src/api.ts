// The /api/* fetch wrapper, ported from app.js's api(): JSON content type always on, Bearer token when we have one,
// 401 → back to the gate (the message is shown there), non-ok → throw with the server's error text.
// Native mode (plan android-web-ui-parity task 08): the shell never has a token — getToken() stays null there, so no
// Authorization header is ever sent; the in-process Android host trusts its own intercepted origin by design.

export interface ApiOptions {
  method?: string; // default GET
  body?: string;
}

export type ApiFn = <T = unknown>(path: string, opts?: ApiOptions) => Promise<T>;

// getToken/on401 are injected so this module stays free of React and store imports (and testable). The token getter must
// always return the CURRENT token — callers pass a ref-backed closure.
export function createApi(getToken: () => string | null, on401: (message: string) => void): ApiFn {
  const api = async <T>(path: string, opts: ApiOptions = {}): Promise<T> => {
    const headers: Record<string, string> = Object.assign({ "Content-Type": "application/json" });
    const token = getToken();
    if (token) headers.Authorization = "Bearer " + token;
    const res = await fetch(path, { method: opts.method ?? "GET", body: opts.body, headers });
    if (res.status === 401) { on401("token rejected — enter a valid token"); throw new Error("unauthorized"); }
    const data: unknown = res.status === 204 ? null : await res.json().catch(() => ({}));
    if (!res.ok) throw new Error(((data as { error?: string }) || {}).error || res.statusText);
    return data as T;
  };
  return api as ApiFn;
}
