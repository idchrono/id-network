// The /api/* fetch wrapper, ported from app.js's api(): JSON content type always on, Bearer token when we have one,
// 401 → back to the gate (the message is shown there), non-ok → throw with the server's error text. A 401 throws the gate's
// own wording too (spec #321 item 20), so a caller that surfaces the error — the sign-in's auth-fail — never shows a raw
// "unauthorized"; it throws TokenRejectedError (issue #455), the type the sign-in's catch splits retryable failures on.
// Native mode (plan android-web-ui-parity task 08): the shell never has a token — getToken() stays null there, so no
// Authorization header is ever sent; the in-process Android host trusts its own intercepted origin by design.

export interface ApiOptions {
  method?: string; // default GET
  body?: string;
}

/** The gate's line for a token the host refused — the 401 bounce and the failed sign-in say the same thing. */
export const TOKEN_REJECTED = "token rejected — enter a valid token";

// Issue #455: the sign-in failure that means "the token is dead" — the shell forgets the stored copy and shows the gate's
// line, while every other failure (a restarting host, a dropped request) keeps the token and retries. A dedicated class so
// enter()'s catch can tell them apart without matching on message text.
export class TokenRejectedError extends Error {
  constructor() {
    super(TOKEN_REJECTED);
    this.name = "TokenRejectedError";
  }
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
    if (res.status === 401) { on401(TOKEN_REJECTED); throw new TokenRejectedError(); }
    const data: unknown = res.status === 204 ? null : await res.json().catch(() => ({}));
    if (!res.ok) throw new Error(((data as { error?: string }) || {}).error || res.statusText);
    return data as T;
  };
  return api as ApiFn;
}
