// Shared jsdom fakes for admin-SPA tests (mirrors the client ui's __tests__/fakeServer.ts): a fetch that answers /api/* from a canned
// table, plus an EventSource stub — with a stored token App boots straight into loadClients + connectSse. Exact keys win; `/api/logs…` URLs
// fall through to a small mirror of task-03's endpoint contract computed FROM the seeded LOG_SEED_KEY entries (levels set vs legacy floor
// precedence, q/qnot/ci/re/from/to/sort/limit + offset-encoded cursor → {entries[, truncated][, nextCursor]}), and GET /api/logs/download…
// streams those matches as rendered text/plain lines via blob(). Since plan sqlite-storage-and-server-dashboard task 11 the level bar's
// GET/PUT /api/logs/level answer from a live state (seeded from that override row), POST /api/logs/clean prunes the seed's >7-day rows, and
// GET /api/logs/archive… answers with the download route's exact rendered content typed application/gzip. The legacy no-param "/api/logs" row keeps answering its frozen shape
// untouched, and filtered requests still echo it when no seed was given, so every pre-existing consumer keeps working unchanged.
// Since task-05 of server-web-2fa-totp it also answers /api/auth/status from a live totpRequired toggle and runs POST /api/auth/login
// against ADMIN_TOKEN [+ VALID_CODE], handing out SESSION_TOKEN on success — see renderAtGate/stubServer({signedIn,requireTotp}).
// Since plan #81 task 11 the requireTotp mode enforces the real central session gate: every /api/* except the exempt /api/auth/* pair
// answers 401 {error:"unauthorized"} unless Authorization carries the LIVE session — expireSession() expires it (sliding TTL), and the
// stubServer/renderAtGate option failAuthStatus:N makes the next N GET /api/auth/status answer 500 (probe-failure tests). A table row
// of the form `401` (any numeric status) answers that path with the error status + {error:"unauthorized"} instead of a canned 200.
import { fireEvent, render } from "@testing-library/react";
import { createElement } from "react";
import { vi, expect } from "vitest";
import App from "../App";
import { AdminProvider, TOKEN_KEY } from "../store";

// index.tsx mounts <AdminProvider><App/></AdminProvider>; tests render the same tree.
const Root = () => createElement(AdminProvider, null, createElement(App));

export class FakeEventSource {
    static last: FakeEventSource | null = null;
    onopen: (() => void) | null = null;
    onerror: (() => void) | null = null; // assigned by the store, never fired here unless a test does it
    // Captured so a test can fire SSE frames; addEventListener-only registration means nothing fires unless asked.
    private readonly listeners = new Map<string, ((ev: MessageEvent) => void)[]>();
    constructor(public url: string) {
        FakeEventSource.last = this;
    }
    addEventListener(type: string, fn: (ev: MessageEvent) => void): void {
        const list = this.listeners.get(type);
        if (list) list.push(fn);
        else this.listeners.set(type, [fn]);
    }
    close(): void {}
    /** Delivers one frame for `type` with `payload` JSON-encoded, exactly like the server's SSE writes. */
    fire(type: string, payload: unknown): void {
        const data = JSON.stringify(payload);
        for (const fn of this.listeners.get(type) ?? []) fn({ data } as MessageEvent);
    }
}

/** Override key holding the WireLogEntry[] seed that paged GET /api/logs?<filters> answers are computed from ([] default). */
export const LOG_SEED_KEY = "/api/logs:paged";

// Default GET /api/dashboard answer for tests (plan sqlite-storage-and-server-dashboard task 10): no host samples (host
// omitted), empty traffic rows, valid month keys — exactly what a fresh server says for any ?range=…[&since=…]. Exported
// so tab-sweeping tests can seed richer rows. Since plan #6 task 05 the page always sends a query string: every
// "/api/dashboard?…" URL answers from the "/api/dashboard" row, and that row may be a function of the parsed query
// (DashboardAnswer) so tests can tell full requests from since= deltas.
export type DashboardAnswer = (q: URLSearchParams) => unknown;
export const DASHBOARD_EMPTY = {
    generatedAtUtc: "2026-01-15T12:00:00.000Z",
    traffic: { currentMonth: "2026-01", previousMonth: "2025-12", rows: [] },
};

// ---- auth mode for the fake server (plan server-web-2fa-totp task 05) -----------------------------------------
// The gate test drives POST /api/auth/login with these; setTotpRequired flips the mode mid-test (e.g. retry after a
// wrong code), and every successful login hands back SESSION_TOKEN so tests can assert it — not ADMIN_TOKEN — is stored.
export const ADMIN_TOKEN = "fake-admin-token";
export const VALID_CODE = "123456";
export const SESSION_TOKEN = "fake-session-token";

// ---- /api/security/* for task 06 (Security tab) -------------------------------------------------------------------
// A tiny SecurityService mirror inside stubServer: seeded from overrides["/api/security/status"] and mutated by the
// three POSTs exactly like the real service — Setup re-mints while off / 409s while on; Confirm promotes only on
// VALID_CODE; Disable clears only on VALID_CODE. The messages below are the server's own copy so tests can assert the
// UI surfaces {error} verbatim. SECURITY_SECRET is the canned base32 every setup answer carries.
export const SECURITY_SECRET = "JBSWY3DPEHPK3PXP";

interface SecurityState {
    enabled: boolean;
    pending: boolean;
}

const jsonOk = (obj: unknown) => ({ status: 200, ok: true, statusText: "OK", json: async () => obj });
const jsonErr = (status: number, error: string) => ({ status, ok: false, statusText: "Error", json: async () => ({ error }) });

/** One /api/security/* answer against the live state; mirrors AuthEndpoints' four routes request-for-request. */
function answerSecurity(state: SecurityState, p: string, init?: RequestInit) {
    if (p === "/api/security/status") return jsonOk({ enabled: state.enabled, hasPendingSetup: !state.enabled && state.pending });
    let code = "";
    try {
        code = String((JSON.parse(String(init?.body)) as { code?: string }).code ?? "");
    } catch {
        /* malformed/absent body → treated as no code, answered like the endpoint's empty-code 400s */
    }
    if (p === "/api/security/totp/setup" && init?.method === "POST") {
        if (state.enabled) return jsonErr(409, "two-factor authentication is already enabled — disable it before enrolling a new secret");
        state.pending = true; // re-mints over an earlier unconfirmed pending secret
        return jsonOk({ secretBase32: SECURITY_SECRET, otpauthUri: `otpauth://totp/idnet:admin?secret=${SECURITY_SECRET}&issuer=idnet` });
    }
    if (p === "/api/security/totp/confirm" && init?.method === "POST") {
        if (!code) return jsonErr(400, 'a JSON body with the 6-digit "code" from your authenticator app is required');
        if (state.enabled || !state.pending || code !== VALID_CODE)
            return jsonErr(
                400,
                "that code did not match — use the current one from your authenticator app (if it keeps failing, check for clock drift between the phone and this server: TOTP depends on both clocks)",
            );
        state.enabled = true;
        state.pending = false;
        return jsonOk({ enabled: true });
    }
    if (p === "/api/security/totp/disable" && init?.method === "POST") {
        if (!code)
            return jsonErr(400, 'a JSON body with the current 6-digit "code" from your authenticator app is required to disable two-factor authentication');
        if (!state.enabled || code !== VALID_CODE)
            return jsonErr(400, "that code is not currently valid — disabling two-factor authentication requires the code your authenticator app shows right now");
        state.enabled = false;
        state.pending = false; // Disable clears everything, sessions included
        return jsonOk({ enabled: false });
    }
    return jsonErr(404, "not found");
}


// ---- /api/downloads/source (plan #38 task 09) -------------------------------------------------------------------
// A mirror of DownloadsEndpoints' source routes over a live state seeded from overrides["/api/downloads/source"]: PUT
// 409s while pinned, clears on null/blank back to DL_DEFAULT_BASE (the server's mesh root http://{overlayIp}:{web}/downloads/),
// 400s anything but an absolute http(s) URL without user info/query/fragment, and otherwise stores it normalized
// (lower-case scheme/host — URL does that — plus a trailing /). Error strings are the server's own wording.
export const DL_DEFAULT_BASE = "http://100.64.0.1:8787/downloads/";

interface DownloadsSourceState {
    publicUrl: string | null;
    pinnedUrl: string | null; // set → pinned, and it is what clients get
}

function normalizeSource(raw: string): string | null {
    let u: URL;
    try {
        u = new URL(raw.trim());
    } catch {
        return null;
    }
    if ((u.protocol !== "http:" && u.protocol !== "https:") || !u.hostname || u.username || u.password || u.search || u.hash) return null;
    return `${u.protocol}//${u.host}${u.pathname.endsWith("/") ? u.pathname : u.pathname + "/"}`;
}

function answerDownloadsSource(state: DownloadsSourceState, init?: RequestInit) {
    const view = () => ({
        ...(state.publicUrl && { publicUrl: state.publicUrl }),
        effectiveBaseUrl: state.pinnedUrl ?? state.publicUrl ?? DL_DEFAULT_BASE,
        pinned: state.pinnedUrl !== null,
    });
    if (init?.method !== "PUT") return jsonOk(view());
    if (state.pinnedUrl !== null) return jsonErr(409, "the public update source is pinned by --public-downloads-url / IDNET_PUBLIC_DOWNLOADS_URL");
    let body: unknown;
    try {
        body = JSON.parse(String(init.body));
    } catch {
        return jsonErr(400, "invalid JSON body");
    }
    const v = (body as { publicUrl?: unknown } | null)?.publicUrl;
    if (typeof body !== "object" || body === null || !("publicUrl" in body) || (v !== null && typeof v !== "string"))
        return jsonErr(400, 'a JSON body { "publicUrl": string | null } is required');
    if (v === null || v.trim() === "") {
        state.publicUrl = null;
        return jsonOk(view());
    }
    const normalized = normalizeSource(v);
    if (!normalized)
        return jsonErr(400, `publicUrl '${v}' is not an absolute http(s) URL without user info, query or fragment (e.g. https://vpn.example.com/downloads/)`);
    state.publicUrl = normalized;
    return jsonOk(view());
}

let totpRequiredMode = false; // live value served by GET /api/auth/status; reset by stubServer, flipped via the setter
export const setTotpRequired = (on: boolean): void => {
    totpRequiredMode = on;
};

// Spec #233 — live TLS state for /api/tls, mirroring TlsEndpoints: the seeded row (a TlsStatus-shaped object; its
// embedded `downloads` block is what the card's follow/disable warnings read) is merged on PUT — shape validation on
// the MERGED result, enabling/disabling or a domain change (re)starts the order → "issuing", disable → "disabled",
// pinned answers the pin 400 and changes nothing. POST /api/tls/renew 409s while off, like the endpoint.
// setTlsState() jumps the live state the way the real service transitions (issuing → issued/error): a test pairs it
// with FakeEventSource.fire("tls", …) and the card's refetch renders the new truth.
interface TlsMirror {
    enabled: boolean;
    domain: string;
    email?: string | null;
    pinnedByFlag: boolean;
    state: "disabled" | "issuing" | "issued" | "error";
    issuer?: string | null;
    notAfter?: string | null;
    error?: string | null;
    remediation?: string | null;
    downloads: { enabled: boolean; pinned: boolean; effectiveBaseUrl?: string | null };
}
const TLS_DOMAIN_HINT = "a hostname like vpn.example.com — no scheme, port, path or IP address (unicode hostnames are accepted and stored as punycode)";
const TLS_EMAIL_HINT = "a contact address like ops@example.com";
const TLS_DOMAIN_OK = /^(?!\d+(\.\d+){3}$)[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+$/;
const TLS_EMAIL_OK = /^[^@\s]+@[^@\s]+(\.[^@\s.]+)+$/;
const TLS_OFF: TlsMirror = { enabled: false, domain: "", email: null, pinnedByFlag: false, state: "disabled", downloads: { enabled: false, pinned: false, effectiveBaseUrl: null } };
let tlsState: TlsMirror = TLS_OFF;
export const setTlsState = (patch: Partial<TlsMirror>): void => {
    tlsState = { ...tlsState, ...patch };
};

function putTlsMirror(init?: RequestInit) {
    if (tlsState.pinnedByFlag) {
        return jsonErr(400, `the built-in TLS is pinned by --tls-domain / IDNET_TLS_DOMAIN (domain ${tlsState.domain}) — it is read-only while pinned; drop the pin to manage TLS here`);
    }
    let body: Record<string, unknown>;
    try {
        body = JSON.parse(String(init?.body ?? "{}")) as Record<string, unknown>;
    } catch {
        return jsonErr(400, "invalid JSON body");
    }
    const rawDomain = body.domain != null ? String(body.domain).trim().toLowerCase() : null;
    const rawEmail = body.email != null ? String(body.email).trim() : null;
    if (rawDomain !== null && rawDomain !== "" && !TLS_DOMAIN_OK.test(rawDomain)) return jsonErr(400, `domain must be ${TLS_DOMAIN_HINT}, got "${rawDomain}"`);
    if (rawEmail !== null && rawEmail !== "" && !TLS_EMAIL_OK.test(rawEmail)) return jsonErr(400, `email must be ${TLS_EMAIL_HINT}, got "${rawEmail}"`);
    const domain = rawDomain !== null ? rawDomain : tlsState.domain;
    const email = rawEmail !== null ? rawEmail : tlsState.email;
    const enabled = body.enabled != null ? body.enabled === true : tlsState.enabled;
    if (enabled && !domain) return jsonErr(400, `domain is required to enable TLS — it must be ${TLS_DOMAIN_HINT}`);
    if (enabled && !(email && TLS_EMAIL_OK.test(email))) return jsonErr(400, `email is required to enable TLS — Let's Encrypt uses it as the account contact (${TLS_EMAIL_HINT})`);
    const restarts = enabled && (!tlsState.enabled || domain !== tlsState.domain);
    tlsState = enabled
        ? restarts
            ? { ...tlsState, enabled: true, domain, email, state: "issuing", issuer: null, notAfter: null, error: null, remediation: null }
            : { ...tlsState, enabled: true, domain, email }
        : { ...tlsState, enabled: false, domain, email, state: "disabled", issuer: null, notAfter: null, error: null, remediation: null };
    return jsonOk(tlsState);
}

function renewTlsMirror() {
    if (tlsState.state === "disabled") return jsonErr(409, "the built-in TLS is off — enable it first (the TLS card, or --tls-domain DOMAIN --tls-email EMAIL)");
    if (!tlsState.domain) return jsonErr(409, "the built-in TLS has no domain to renew — save one in the TLS card first");
    return jsonOk(tlsState);
}

// Plan #81 task 11 knobs (reset by every stubServer):
// requireTotp enforces the central session gate like AuthEndpoints.UseSessionGate — a live session credential or 401.
// expireSession() flips the issued SESSION_TOKEN to the expired state: the sliding TTL ran out while the operator
// browsed, so the NEXT /api/* call carrying it bounces to the gate. failAuthStatus counts down GET /api/auth/status
// failures (500) to drive the "probe failed on boot, re-probe later" flows.
let sessionLive = true;
let authStatusFailures = 0;
export const expireSession = (): void => {
    sessionLive = false;
};

interface SeedEntry {
    tsUtc?: string | null;
    level?: "info" | "warn" | "error" | null;
    message: string;
}

const stampOf = (e: SeedEntry): number => (e.tsUtc ? Date.parse(e.tsUtc) : NaN);

// Mirror of LogsEndpoints' filter semantics over the in-memory seed (task-03 contract): inclusive UTC ISO from/to, legacy floor `level`
// superseded by an explicit `levels` set when both ship, q substring or regex under ci/re, qnot exclusion under ci. Returns either an
// error marker (the established `bad '<param>' — …` 400 wording) or the chronologically-sorted rows.
function applyFilters(q: URLSearchParams, seed: SeedEntry[]): { status: number; error?: string; rows?: SeedEntry[] } {
    let rows = [...seed];
    const from = q.get("from");
    if (from) rows = rows.filter((e) => !Number.isNaN(stampOf(e)) && stampOf(e) >= Date.parse(from));
    const to = q.get("to");
    if (to) rows = rows.filter((e) => !Number.isNaN(stampOf(e)) && stampOf(e) <= Date.parse(to));

    const LEVELS = ["info", "warn", "error"];
    const levels = q.get("levels");
    if (levels) {
        // explicit set wins over the floor; a bad token is the endpoint's 400 ("expected comma-separated info|warn|error")
        const set = new Set(levels.split(",").map((s) => s.trim().toLowerCase()));
        for (const t of set) if (!LEVELS.includes(t)) return { status: 400, error: "bad 'levels' — expected comma-separated info|warn|error" };
        rows = rows.filter((e) => set.has(String(e.level ?? "info")));
    } else {
        const level = q.get("level"); // legacy FLOOR: warn matches warn AND error
        if (level) {
            const floor = LEVELS.indexOf(level.trim().toLowerCase());
            if (floor < 0) return { status: 400, error: "bad 'level' — expected info|warn|error" };
            rows = rows.filter((e) => LEVELS.indexOf(String(e.level ?? "info")) >= floor);
        }
    }

    const ci = q.get("ci") !== null && q.get("ci") !== "" && q.get("ci") !== "0"; // FlagOn semantics
    const sub = (text: string, needle: string): boolean => (ci ? text.toLowerCase().includes(needle.toLowerCase()) : text.includes(needle));
    const qText = q.get("q");
    if (qText) {
        if (q.get("re") === "1") {
            try {
                const re = new RegExp(qText, ci ? "i" : "");
                rows = rows.filter((e) => re.test(e.message));
            } catch {
                return { status: 400, error: "bad 'q' — invalid regular expression" }; // api() surfaces this text verbatim, like the endpoint does
            }
        } else {
            rows = rows.filter((e) => sub(e.message, qText));
        }
    }
    const qnot = q.get("qnot");
    if (qnot) rows = rows.filter((e) => !sub(e.message, qnot));

    rows.sort((a, b) => (Number.isNaN(stampOf(a)) ? -Infinity : stampOf(a)) - (Number.isNaN(stampOf(b)) ? -Infinity : stampOf(b)));
    return { status: 200, rows };
}

// One paged GET /api/logs?<filters> answer: sort newest|oldest (default oldest), limit clamped to [1,5000] (default 5000), cursor =
// base64 "<tag>:<offset>" honored only with sort=newest → {entries[, truncated][, nextCursor]} exactly like task-03's route.
function servePagedLogs(q: URLSearchParams, seed: SeedEntry[]): { status: number; error?: string; body?: Record<string, unknown> } {
    const filtered = applyFilters(q, seed);
    if (filtered.status !== 200) return { status: filtered.status, error: filtered.error };
    let rows = filtered.rows ?? [];

    const newest = q.get("sort") === "newest"; // bad sort values are tolerated here — the console never sends one and no test needs the 400
    if (newest) rows = [...rows].reverse();

    let offset = 0;
    const cursor = q.get("cursor");
    if (cursor && newest) {
        let decoded = "";
        try {
            decoded = atob(cursor);
        } catch {
            /* falls through to the bad-cursor marker below */
        }
        const n = Number.parseInt(decoded.split(":")[1] ?? "", 10);
        if (!Number.isFinite(n) || n < 0) return { status: 400, error: "bad 'cursor' — expected an opaque token from a previous response" };
        offset = n;
    }
    const limit = Math.min(Math.max(Number.parseInt(q.get("limit") ?? "5000", 10) || 5000, 1), 5000);
    const page = rows.slice(offset, offset + limit);
    const hasMore = rows.length > offset + page.length;
    return {
        status: 200,
        body: { entries: page, ...(hasMore && { truncated: true }), ...(hasMore && newest && { nextCursor: btoa(`n:${offset + page.length}`) }) },
    };
}

// The download route's answer: every filtered match rendered chronologically ("ts [level] message"), text/plain attachment semantics.
function renderDownload(rows: SeedEntry[]): string {
    return rows.map((e) => `${String(e.tsUtc ?? "")} ${e.level && e.level !== "info" ? `[${e.level}] ` : ""}${e.message}`).join("\n") + "\n";
}

/** Signs the SPA in with a stored token against `overrides` on top of { "/api/clients": [] }; returns the fetch mock (calls = [path, init]). */
export function stubServer(
    overrides: Record<string, unknown> = {},
    opts: { signedIn?: boolean; requireTotp?: boolean; failAuthStatus?: number } = {},
) {
    localStorage.clear(); // also drops LogConsole's persisted query — every test boots the console from defaults unless it seeds one
    if (opts.signedIn !== false) localStorage.setItem(TOKEN_KEY, "t"); // a stored token signs in on load — same path as a returning admin
    totpRequiredMode = opts.requireTotp === true; // auth mode starts off unless the test asks for the 2FA gate
    sessionLive = true; // plan #81 task 11: the gate (when on) starts with a live session; expireSession() ends it
    authStatusFailures = opts.failAuthStatus ?? 0; // next N GET /api/auth/status answer 500 — a failed probe, not a "false" one
    history.replaceState(null, "", "/"); // no #/logs?… hash left over from a previous test — LogConsole restores from it at mount
    // The dashboard row is defaulted since plan sqlite-storage-and-server-dashboard task 10 made DashboardPage the
    // landing tab — every renderAuthed mounts and polls it; overrides replace it wholesale like every other entry.
    // Plan #120 merged the tabs (Overview = dashboard + devices, Access = security + proxy, Maintenance = downloads +
    // backups), so a tab now mounts its sibling page too: the backups/proxy rows are the real contract's empty shape
    // (mirroring the dashboard/clients defaults above) so an unseeded sibling renders its empty state instead of
    // throwing on a bare {}. Any test that seeds these overrides them wholesale.
    const table: Record<string, unknown> = {
        "/api/clients": { clients: [] },
        "/api/dashboard": DASHBOARD_EMPTY,
        "/api/backups": { config: { enabled: false, intervalHours: 24, keep: 7, directory: "" }, running: false, backups: [] },
        "/api/proxy": { enabled: false, port: 1080, httpEnabled: false, httpPort: 3128, username: "", hasPassword: false, allowMode: "all", allowedDevices: [], status: { state: "disabled", listeners: [] } },
        ...overrides,
    };
    const seed = (table[LOG_SEED_KEY] ?? []) as SeedEntry[];
    // Live TOTP state for /api/security/* — seeded from the override row and mutated across POSTs like SecurityService.
    const secSeed = (table["/api/security/status"] ?? {}) as { enabled?: boolean; hasPendingSetup?: boolean };
    const security: SecurityState = { enabled: secSeed.enabled === true, pending: secSeed.hasPendingSetup === true };
    // Live log-level state for /api/logs/level (plan sqlite-storage-and-server-dashboard task 11 tests): seeded from that override row,
    // mutated by PUT exactly like LogsEndpoints — valid token moves the level and flips source to "settings", anything else answers the
    // endpoint's own 400 wording and changes nothing. POST /api/logs/clean prunes strictly-older-than-7-days seed rows and reports the
    // deleted range (bounds omitted when nothing matched — the API's WhenWritingNull contract).
    const lvlSeed = (table["/api/logs/level"] ?? {}) as { level?: string; source?: string };
    const logLevel = { level: lvlSeed.level ?? "info", source: lvlSeed.source ?? "default" };
    // Live public update source (plan #38): seeded from that override row — pinned seeds pin its effectiveBaseUrl.
    const srcSeed = (table["/api/downloads/source"] ?? {}) as { publicUrl?: string | null; effectiveBaseUrl?: string | null; pinned?: boolean };
    const dlSource: DownloadsSourceState = {
        publicUrl: srcSeed.publicUrl ?? null,
        pinnedUrl: srcSeed.pinned ? (srcSeed.effectiveBaseUrl ?? null) : null,
    };
    // Live TLS state for /api/tls (spec #233): seeded from the override row (defaults = off), mutated by PUT like
    // TlsEndpoints; setTlsState() scripts the service's own transitions for the SSE-driven tests.
    const tlsSeed = (table["/api/tls"] ?? {}) as Partial<TlsMirror>;
    tlsState = { ...TLS_OFF, ...tlsSeed, downloads: { ...TLS_OFF.downloads, ...(tlsSeed.downloads ?? {}) } };
    const fetchMock = vi.fn(async (path: string | URL, _init?: RequestInit) => {
        const p = String(path);
        // Plan #81 task 11 — mirror of the central session gate (AuthEndpoints.UseSessionGate): while 2FA is on, every
        // /api/* except the exempt /api/auth/* pair opens only on the live session credential; the rest get the gate's
        // uniform 401 {error:"unauthorized"} — same body for a bare admin token and for an expired session.
        if (totpRequiredMode && !p.startsWith("/api/auth/")) {
            const auth = (_init?.headers as Record<string, string> | undefined)?.Authorization;
            if (!(sessionLive && auth === "Bearer " + SESSION_TOKEN)) return jsonErr(401, "unauthorized");
        }
        if (p === "/api/auth/status" && authStatusFailures > 0) {
            authStatusFailures -= 1;
            return jsonErr(500, "auth status unavailable"); // a probe failure — the client must not read it as totpRequired:false
        }
        if (p.startsWith("/api/security/")) return answerSecurity(security, p, _init);
        if (p === "/api/downloads/source") return answerDownloadsSource(dlSource, _init);
        if (p === "/api/tls" || p === "/api/tls/renew") {
            if (p === "/api/tls" && _init?.method === "PUT") return putTlsMirror(_init);
            if (p === "/api/tls/renew") return renewTlsMirror();
            return jsonOk(tlsState);
        }
        if (p === "/api/logs/level") {
            if (_init?.method === "PUT") {
                let want = "";
                try {
                    want = String((JSON.parse(String(_init.body)) as { level?: string }).level ?? "");
                } catch {
                    /* malformed body reads like a missing level — one 400 wording, mirrors the endpoint */
                }
                if (!["debug", "info", "warn", "error"].includes(want)) return jsonErr(400, "bad 'level' — expected debug|info|warn|error");
                logLevel.level = want;
                logLevel.source = "settings";
            }
            return jsonOk({ ...logLevel });
        }
        if (p === "/api/logs/clean" && _init?.method === "POST") {
            const cutoff = Date.now() - 7 * 86_400_000; // the endpoint's fixed CleanOlderThanDays horizon
            const doomed = seed.filter((e) => !Number.isNaN(stampOf(e)) && stampOf(e) < cutoff).map(stampOf).sort((a, b) => a - b);
            return jsonOk({
                olderThanDays: 7,
                deleted: doomed.length,
                ...(doomed.length > 0 && { oldestUtc: new Date(doomed[0]).toISOString(), newestUtc: new Date(doomed[doomed.length - 1]).toISOString() }),
            });
        }
        let body = table[p];
        const dash = /^\/api\/dashboard(?:\?(.*))?$/.exec(p); // DashboardPage's ?range=Xh[&since=…] — one canned row (or answer fn) for all
        if (dash) {
            const row = table["/api/dashboard"];
            body = typeof row === "function" ? (row as DashboardAnswer)(new URLSearchParams(dash[1] ?? "")) : row;
        }
        if (typeof body === "number") return jsonErr(body, "unauthorized"); // numeric row (plan #81 task 11): the path answers the error status
        if (body === undefined) {
            // ---- /api/auth/* (plan server-web-2fa-totp): status answers the live toggle, login validates token [+ code] ----
            if (p === "/api/auth/status")
                return { status: 200, ok: true, statusText: "OK", json: async () => ({ totpRequired: totpRequiredMode }) };
            if (p === "/api/auth/login" && _init?.method === "POST") {
                let sent: { token?: string; code?: string } = {};
                try {
                    sent = JSON.parse(String(_init.body)) as { token?: string; code?: string };
                } catch {
                    /* malformed body → failed login, answered like every other failure */
                }
                const ok = sent.token === ADMIN_TOKEN && (!totpRequiredMode || sent.code === VALID_CODE);
                return ok
                    ? {
                          status: 200,
                          ok: true,
                          statusText: "OK",
                          json: async () => ({ session: SESSION_TOKEN, expiresAt: new Date(Date.now() + 30 * 60_000).toISOString() }),
                      }
                    : { status: 401, ok: false, statusText: "Unauthorized", json: async () => ({ error: "invalid credentials" }) }; // uniform, mirrors the server
            }
            const dl = /^\/api\/logs\/download(?:\?(.*))?$/.exec(p);
            const ar = /^\/api\/logs\/archive(?:\?(.*))?$/.exec(p); // task 06's gzip sibling: same filters + rendered content, gzipped server-side
            const pg = /^\/api\/logs\?(.*)$/.exec(p);
            if (dl || ar) {
                const filtered = applyFilters(new URLSearchParams((dl ?? ar)![1] ?? ""), seed);
                return filtered.status === 200
                    ? { status: 200, ok: true, statusText: "OK", blob: async () => new Blob([renderDownload(filtered.rows ?? [])], { type: dl ? "text/plain" : "application/gzip" }), json: async () => ({}) }
                    : { status: filtered.status, ok: false, statusText: "Bad Request", json: async () => ({ error: filtered.error }) };
            }
            if (pg) {
                const res = servePagedLogs(new URLSearchParams(pg[1]), seed);
                if (seed.length === 0 && table["/api/logs"] !== undefined) body = table["/api/logs"]; // legacy passthrough: no seed → the canned row answers every /api/logs… URL like before
                else
                    return res.status === 200
                        ? { status: 200, ok: true, statusText: "OK", json: async () => res.body ?? {} }
                        : { status: res.status, ok: false, statusText: "Bad Request", json: async () => ({ error: res.error }) };
            }
        }
        if (body === undefined && p.startsWith("/api/logs")) body = table["/api/logs"] ?? { entries: [], truncated: false };
        return { status: 200, ok: true, statusText: "OK", json: async () => body ?? {} };
    });
    vi.stubGlobal("EventSource", FakeEventSource);
    vi.stubGlobal("fetch", fetchMock);
    return fetchMock;
}

export const settle = (): Promise<void> => new Promise((r) => setTimeout(r, 20));

/** Renders App signed-in and waits for the gate to flip away (no jest-dom here — plain className check like the vanilla classList). */
export async function renderAuthed(overrides: Record<string, unknown> = {}) {
    const fetchMock = stubServer(overrides);
    const view = render(createElement(Root));
    await settle(); // bootstrap effect → loadClients GET lands and #app loses .hidden synchronously after it
    expect(view.container.querySelector("#app")?.className ?? "hidden").not.toContain("hidden");
    return { fetchMock, view };
}

/** Renders App with NO stored token — boots straight to #gate; requireTotp drives the /api/auth/status answer (and the
 *  session gate), failAuthStatus fails that first probe, overrides seed the table (plan #81 task 11). */
export async function renderAtGate(opts: { requireTotp?: boolean; failAuthStatus?: number; overrides?: Record<string, unknown> } = {}) {
    const { overrides, ...auth } = opts;
    const fetchMock = stubServer(overrides ?? {}, { signedIn: false, ...auth });
    const view = render(createElement(Root));
    await settle(); // let the mount-time GET /api/auth/status land before the test inspects the gate
    return { fetchMock, view };
}

/** Clicks the Logs tab in the tab bar; resolves once the page's mount-time default-view GET has landed. */
export async function openLogs(): Promise<void> {
    const tabs = [...document.querySelectorAll<HTMLButtonElement>(".tab-bar .tab")];
    const btn = tabs.find((b) => b.textContent === "Logs");
    if (!btn) throw new Error("the Logs tab is missing from the tab bar");
    fireEvent.click(btn); // wrapped in act() by testing-library — LogsPage mounts on this discrete event
    await settle(); // …and its mount-time GET /api/logs (no params = default view) lands before assertions run
}
