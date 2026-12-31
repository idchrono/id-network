// Dev-only DEMO backend for the server admin SPA — fixture-driven layout work without a running server (plan mobile-responsive-web-ui).
//
//   npm run dev:demo                                 → open http://localhost:5173/ and enter the token "demo"
//   npm run dev:demo -- --port 5198 --strictPort     (any vite CLI args pass through)
//
// demo/dev.mjs sets IDNET_UI_DEMO=1 and starts vite; vite.config.ts imports this file ONLY then, so `npm run build` and
// `npm test` never load it (the bundles stay byte-identical, tsc's include does not reach demo/). The middleware answers
// /api/* from demo/fixtures.ts; /api/events opens a stream (the SPA's "● live") kept alive by comment frames.
// Auth: any non-empty bearer / ?token= passes (use "demo"); none → 401 like the real gate. Mutations change an in-memory
// copy that resets on restart. Not emulated: real backup archives (a stub payload) and a real server restart (see below).
// #106 audit fixtures: /api/security/* walks the Security tab through its 2FA states, and the PUBLIC /join/{token} (+
// /status) routes serve the join page over seeded tokens — /join/demo-link-live, /join/demo-link-expired, unknown.
// Plan #155 — the approved mock's state matrix, one command per state (the fixture matrix lives in fixtures.ts):
//   IDNET_UI_DEMO_DEVICES=none      no device has joined yet (empty Overview)
//   IDNET_UI_DEMO_SECURITY=pending  a 2FA setup is issued but unconfirmed (QR panel); =on 2FA enabled
//   IDNET_UI_DEMO_LOGS=none         an empty log file
//   IDNET_UI_DEMO_BACKUPS=none      no archive yet
//   IDNET_UI_DEMO_BACKUPS=unavailable  the configured backup dir is gone (unmounted disk) — the Backups page shows
//                                      the "backup directory unavailable" warn notice above its form (#412)
//   IDNET_UI_DEMO_BACKUPS=encrypted  the opt-in passphrase encryption is on (spec #638) — the Backups card's
//                                      encryption toggle renders seeded on with the create-only passphrase field,
//                                      and the seeded archives carry the sealed .tar.gz.idnetenc shape
// Spec #236 task 04 adds the settings-card states:
//   IDNET_UI_DEMO_BIND=restart      a saved 0.0.0.0 under a loopback socket — the bind section shows the restart notice
//   IDNET_UI_DEMO_BIND=failed       a saved 192.0.2.1 the host could not bind — loopback serving, the card shows the bind-failed notice (spec #409)
//   IDNET_UI_DEMO_TRUST=env         trust-proxy pinned by IDNET_WEB_TRUST_PROXY — the list and its editor are locked
//   IDNET_UI_DEMO_TEMP=none         the Maintenance temporary-files card starts clean — nothing listed, nothing to clean
// Spec #334 adds the built-in exit role's card states:
//   IDNET_UI_DEMO_EXIT=pending      the `server` record is not approved yet — the card asks for the Devices approval
//   IDNET_UI_DEMO_EXIT=degraded     approved, but the NAT setup failed — the card folds the reason in (default: on)
// Spec #461 adds the Maintenance tab's Server updates card states (default: current):
//   IDNET_UI_DEMO_SERVERUPDATE=available    an offer stands — Update behind the restart confirm
//   IDNET_UI_DEMO_SERVERUPDATE=error        the last install failed — the reason, the binary untouched
//   IDNET_UI_DEMO_SERVERUPDATE=unavailable  an offer this process cannot install (an `idnet` unit) — disabled Update + reason + command
//   IDNET_UI_DEMO_SERVERUPDATE=updating     the install ran — the card polls /api/auth/status; the demo flips the build stamp
//                                           DEMO_SEEDED_RESTART_MS after the card's first read and the page reloads into an
//                                           up-to-date card (long enough for a look, and for both widths' captures)
// Spec #640 adds the Access tab's built-in TLS card states (default: off — the shipped plain-http posture):
//   IDNET_UI_DEMO_TLS=on             serving https with a healthy certificate (subject + a 180-day expiry)
//   IDNET_UI_DEMO_TLS=expired       a certificate that lapsed 2 days ago — the card's expiry warn renders
// All route groups are LIVE in the demo: PUTs mutate the state (bind re-computes restartRequired, a public-IP pin swaps
// /api/server/address, a server update's check and run walk the card's states) so every save path is clickable.
// The PUBLIC join page is served here too: /join/{token} (+ /status) — so all six mock surfaces render without a server.
import type { Connect, Plugin } from "vite";
import { createDemoState, dashboardFor, DEMO_AUTO_ADDRESS, DEMO_SERVER_OFFER, DEMO_TLS_CERT, DEMO_TLS_KEY, hex, type DemoOptions, type DemoState } from "./fixtures";
import type { BackupConfig, LogEntryRow } from "../src/types";

type Req = Connect.IncomingMessage;
type Res = Parameters<Connect.NextHandleFunction>[1];
type Body = Record<string, unknown>;
type Reply = [status: number, body: unknown, contentType?: string];

function send(res: Res, [status, body, contentType]: Reply): void {
    res.statusCode = status;
    res.setHeader("Content-Type", contentType ?? "application/json; charset=utf-8");
    res.end(status === 204 ? null : contentType ? String(body) : JSON.stringify(body ?? {})); // PUT /api/settings/bind answers a bodyless 204
}

function readBody(req: Req): Promise<Body> {
    return new Promise((resolve) => {
        let raw = "";
        req.on("data", (c: unknown) => (raw += String(c)));
        req.on("end", () => {
            try {
                resolve(raw ? (JSON.parse(raw) as Body) : {});
            } catch {
                resolve({}); // artifact uploads send raw bytes — nothing to parse
            }
        });
    });
}

function hasToken(req: Req, url: URL): boolean {
    const h = String(req.headers.authorization ?? "");
    const t = h.startsWith("Bearer ") ? h.slice(7) : (url.searchParams.get("token") ?? "");
    return t !== "" && t !== "null";
}

// GET /api/logs?<filters> — a compact mirror of the endpoint's contract (levels set or legacy `level` floor, q/qnot/ci/re,
// from/to, sort/limit/cursor). No params = the default view: newest ~500, chronological.
const LEVELS = ["debug", "info", "warn", "error"];
function filterLogs(q: URLSearchParams, logs: LogEntryRow[]): LogEntryRow[] | string {
    let rows = [...logs];
    const levels = q.get("levels");
    const floor = q.get("level");
    if (levels) rows = rows.filter((e) => levels.split(",").includes(e.level));
    else if (floor) rows = rows.filter((e) => LEVELS.indexOf(e.level) >= LEVELS.indexOf(floor));
    const from = q.get("from");
    if (from) rows = rows.filter((e) => e.tsUtc >= new Date(from).toISOString());
    const to = q.get("to");
    if (to) rows = rows.filter((e) => e.tsUtc <= new Date(to).toISOString());
    const ci = !!q.get("ci") && q.get("ci") !== "0";
    const has = (text: string, needle: string) => (ci ? text.toLowerCase().includes(needle.toLowerCase()) : text.includes(needle));
    const qt = q.get("q");
    if (qt) {
        if (q.get("re") === "1") {
            let re: RegExp;
            try {
                re = new RegExp(qt, ci ? "i" : "");
            } catch {
                return "bad 'q' — invalid regular expression";
            }
            rows = rows.filter((e) => re.test(e.message));
        } else rows = rows.filter((e) => has(e.message, qt));
    }
    const qnot = q.get("qnot");
    if (qnot) rows = rows.filter((e) => !has(e.message, qnot));
    return rows;
}

function pagedLogs(q: URLSearchParams, logs: LogEntryRow[]): Reply {
    if (![...q.keys()].length) return [200, { entries: logs.slice(-500), truncated: logs.length > 500 }];
    const rows = filterLogs(q, logs);
    if (typeof rows === "string") return [400, { error: rows }];
    const newest = q.get("sort") === "newest";
    if (newest) rows.reverse();
    const offset = newest && q.get("cursor") ? Number.parseInt(atob(q.get("cursor") ?? "").split(":")[1] ?? "0", 10) || 0 : 0;
    const limit = Math.min(Math.max(Number.parseInt(q.get("limit") ?? "5000", 10) || 5000, 1), 5000);
    const page = rows.slice(offset, offset + limit);
    const more = rows.length > offset + page.length;
    return [200, { entries: page, ...(more && { truncated: true }), ...(more && newest && { nextCursor: btoa(`n:${offset + page.length}`) }) }];
}

// Fixed sub-paths; any other second segment is an id (client id, backup file name).
const NAMED = new Set(["server/address", "server/mesh", "server/update", "backups/config", "settings/bind", "settings/trust-proxy", "settings/public-ip", "settings/tls", "logs/download", "security/status", "security/totp", "temp/clean"]);

// The /api/settings/* validators — the same coarse mirrors the vitest fake runs: separate literals from garbage, keep the
// endpoints' exact 400 wordings, and let the ProxyTrust phrasing name the offending entry.
const isV4 = (v: string): boolean => /^(?:\d{1,3}\.){3}\d{1,3}$/.test(v) && v.split(".").every((p) => Number(p) <= 255);
const isIpLiteral = (v: string): boolean => isV4(v) || v.includes(":");
function trustEntryError(e: string): string | null {
    const [ip, prefix, extra] = e.split("/");
    if (extra !== undefined || !isIpLiteral(ip)) return `trust-proxy: '${e}' is neither an IP address nor an IP/CIDR network`;
    if (prefix === undefined) return null;
    const n = Number(prefix);
    return Number.isInteger(n) && n >= 0 && n <= (isV4(ip) ? 32 : 128) ? null : `trust-proxy: '${e}' has an invalid /prefix (IPv4 ≤ 32, IPv6 ≤ 128)`;
}

export function route(s: DemoState, method: string, url: URL, b: Body): Reply {
    const seg = url.pathname.split("/").slice(2).map(decodeURIComponent); // after "/api/"
    const [res, a] = seg;
    const key = `${method} ${res}` + (a === undefined ? "" : "/" + (NAMED.has(`${res}/${a}`) ? a : ":id"));

    // #197: POST /api/clients/{id}/join-link — the re-issue. A joined device is replaced only with the explicit intent,
    // exactly like the server: the row goes offline on the same identity fields and its previous token reads "replaced";
    // a never-connected device just gets a fresh live token for its unused config.
    if (method === "POST" && res === "clients" && seg[2] === "join-link") {
        const client = s.clients.find((c) => c.clientId === a);
        if (!client) return [404, { error: `unknown client '${a}'` }];
        if (client.everConnected === true && b.replace !== true) {
            return [409, { error: "the device has already connected — its current config is in use; regenerate its join link from the device row, where the replacement is confirmed" }];
        }

        const token = hex(24);
        s.joinLinks.set(token, null);
        const expires = new Date(Date.now() + 15 * 60_000).toISOString();
        let answer = client;
        if (client.everConnected === true) {
            const previous = s.deviceLinks.get(client.clientId);
            if (previous) s.joinLinks.set(previous, "replaced"); // the old link dies with the identity
            s.deviceLinks.set(client.clientId, token);
            answer = { ...client, online: false, transport: null, lastSeenUtc: null };
            s.clients = s.clients.map((c) => (c.clientId === client.clientId ? answer : c));
        }
        return [201, { client: answer, joinLink: `https://${s.address.host}/join/${token}`, joinExpiresAtUtc: expires }];
    }

    switch (key) {
        case "GET clients":
            return [200, { clients: s.clients }];
        case "POST clients": {
            const name = String(b.name ?? "new-device");
            const client = { clientId: "c" + (s.clients.length + 1).toString().padStart(3, "0"), name, nodeIdHex: hex(16), online: false, overlayIp: `10.77.0.${s.clients.length + 2}`, createdAtUtc: new Date().toISOString(), clientVersion: null, everConnected: false };
            s.clients.push(client);
            const exp = new Date(Date.now() + 15 * 60_000).toISOString();
            // #106: the real path format (ClientsEndpoints.cs CreatedLink) — /join/{token}, 201, and the token is a
            // live entry in the join store so the fixture page + status answer for it.
            const token = hex(24);
            s.joinLinks.set(token, null);
            return [201, { client, joinLink: `https://${s.address.host}/join/${token}`, joinExpiresAtUtc: exp }];
        }
        case "DELETE clients/:id":
            s.clients = s.clients.map((c) => (c.clientId === a ? { ...c, revoked: true, online: false, transport: null } : c));
            return [200, {}];
        case "GET server/address":
            return [200, s.address];
        case "GET server/mesh":
            return [200, s.mesh];
        // plan #155: the mock's Overview needs host vitals, their 12 h history and the device-traffic table, sliced to
        // the requested range (and to `since` for the store's deltas) — see dashboardFor in fixtures.ts.
        case "GET dashboard":
            return [200, dashboardFor(s, url.searchParams)];
        case "GET backups":
            return [200, s.backups];
        case "POST backups": {
            // spec #638: the create request may carry the passphrase (the web UI's field) — the demo never
            // validates, stores or echoes it; the archive name carries the format like the real server's.
            const enc = s.backups.config.encryption?.enabled === true;
            const backup = { fileName: `idnet-backup-${new Date().toISOString().replace(/[-:]/g, "").slice(0, 15)}${enc ? ".tar.gz.idnetenc" : ".zip"}`, createdAtUtc: new Date().toISOString(), sizeBytes: 51_234, sha256: hex(32), encrypted: enc };
            s.backups = { ...s.backups, backups: [backup, ...s.backups.backups] };
            return [201, { backup }];
        }
        case "PATCH backups/config": {
            const patch = b as Partial<BackupConfig>;
            const config: BackupConfig = { ...s.backups.config, ...patch };
            // spec #638: the encryption block merges partials (the card diffs { enabled } / { iterations })
            if (patch.encryption !== undefined)
                config.encryption = { ...(s.backups.config.encryption ?? { enabled: false, iterations: 600000 }), ...patch.encryption };
            s.backups = { ...s.backups, config };
            return [200, s.backups.config];
        }
        case "GET backups/:id": // the archive link (?token=) — a stub body, not a real zip
            return [200, `demo backup archive ${a}\n`, "application/octet-stream"];
        case "DELETE backups/:id":
            s.backups = { ...s.backups, backups: s.backups.backups.filter((x) => x.fileName !== a) };
            return [200, {}];
        // spec #461: the Server updates card. Check answers the current snapshot with a fresh check stamp; run mirrors the
        // real gate's 409s (no offer / no capability) and otherwise answers 202 + `updating`, then "restarts" (scheduleRestart).
        case "GET server/update":
            return [200, s.serverUpdate];
        case "POST server/update": {
            if (seg[2] === "check") {
                if (s.serverUpdate.state !== "updating") s.serverUpdate = { ...s.serverUpdate, lastCheck: { ...(s.serverUpdate.lastCheck ?? { outcome: "not-newer" }), atUtc: new Date().toISOString() } };
                return [200, s.serverUpdate];
            }
            if (seg[2] === "run") {
                if (s.serverUpdate.state === "updating") return [409, { error: "an update is already being applied" }];
                if (s.serverUpdate.state !== "update-available") return [409, { error: "no server update available" }];
                if (!s.serverUpdate.canInstall) return [409, { error: s.serverUpdate.installUnavailable ?? "this server cannot install updates itself" }];
                s.serverUpdate = { ...s.serverUpdate, state: "updating", version: null };
                scheduleRestart(s);
                return [202, s.serverUpdate];
            }
            return [404, { error: `demo: no fixture for POST server/update/${String(seg[2])}` }];
        }
        case "GET temp": // the Maintenance temporary-files card (spec #237 S4) — GET answers the seeded debris report
            return [200, s.temp];
        case "POST temp/clean": {
            // like the real sweep: everything listed goes in one pass — the demo has no live paths that can refuse —
            // and the report after it is the zero one the card reloads into its empty state
            const [freedBytes, removed] = [s.temp.totalBytes, s.temp.totalCount];
            s.temp = { totalBytes: 0, totalCount: 0, items: [] };
            return [200, { freedBytes, removed, failed: [] }];
        }
        case "GET logs":
            return pagedLogs(url.searchParams, s.logs);
        case "GET logs/download": {
            const rows = filterLogs(url.searchParams, s.logs);
            if (typeof rows === "string") return [400, { error: rows }];
            return [200, rows.map((e) => `${e.tsUtc} ${e.level !== "info" ? `[${e.level}] ` : ""}${e.message}`).join("\n") + "\n", "text/plain; charset=utf-8"];
        }
        // #106: the Security tab's fixtures — the real shapes of AuthEndpoints.cs:208-222 / api.ts, walked in order:
        // setup mints a fake secret (pending), confirm flips 2FA on, disable flips it back off. Codes are not checked.
        case "GET security/status":
            return [200, s.security];
        case "POST security/totp": {
            const step = seg[2];
            if (step === "setup") {
                if (s.security.enabled) return [409, { error: "two-factor is already enabled — disable it before enrolling a new secret" }];
                s.security = { ...s.security, hasPendingSetup: true };
                const secret = "DEMOBASE32SECRETDEMOBASE32SECRET22"; // fixed — the QR and manual key render it, no real TOTP math
                return [200, { secretBase32: secret, otpauthUri: `otpauth://totp/idnet-server:admin?secret=${secret}&issuer=idnet-server&period=30` }];
            }
            if (step === "confirm") {
                s.security = { enabled: true, hasPendingSetup: false };
                return [200, { enabled: true }];
            }
            if (step === "disable") {
                s.security = { enabled: false, hasPendingSetup: false };
                return [200, { enabled: false }];
            }
            return [404, { error: `demo: no fixture for POST security/totp/${String(step)}` }];
        }
        // spec #236 task 04: the three server-access sections, live. PUT /api/settings/bind persists and 204s — a running
        // Kestrel cannot rebind, so restartRequired flips when the saved value stops matching the live socket.
        case "GET settings/bind":
            return [200, s.bind];
        case "PUT settings/bind": {
            if (!("host" in b) || (b.host !== null && typeof b.host !== "string"))
                return [400, { error: 'bad \'host\' — expected an IP literal (e.g. "0.0.0.0") or null' }];
            const raw = typeof b.host === "string" ? b.host.trim() : "";
            if (raw === "") s.bind = { host: s.bind.effectiveHost, effectiveHost: s.bind.effectiveHost, restartRequired: false };
            else if (!isIpLiteral(raw)) return [400, { error: 'bad \'host\' — expected an IP literal (e.g. "0.0.0.0", "192.168.1.5", "::")' }];
            else s.bind = { host: raw, effectiveHost: s.bind.effectiveHost, restartRequired: raw !== s.bind.effectiveHost };
            return [204, null];
        }
        case "GET settings/trust-proxy":
            return [200, s.trustProxy];
        case "PUT settings/trust-proxy": {
            // The real route accepts the raw JSON ARRAY as its body — readBody passes it through untyped.
            if (!Array.isArray(b) || b.some((e) => typeof e !== "string"))
                return [400, { error: 'bad \'entries\' — expected a JSON array of IP/CIDR strings (e.g. ["10.0.0.0/24"])' }];
            const entries = (b as unknown as string[]).map((e) => e.trim()).filter((e) => e !== "");
            for (const e of entries) {
                const err = trustEntryError(e);
                if (err !== null) return [400, { error: err }];
            }
            if (s.trustProxy.source === "env") return [200, s.trustProxy]; // persisted server-side; the env seed keeps winning the view
            s.trustProxy = { entries, source: "settings" };
            return [200, s.trustProxy];
        }
        case "GET settings/public-ip":
            return [200, s.publicIp];
        case "PUT settings/public-ip": {
            if (!("ip" in b) || (b.ip !== null && typeof b.ip !== "string"))
                return [400, { error: "bad 'ip' — expected an IPv4 address string or null" }];
            const raw = typeof b.ip === "string" ? b.ip.trim() : "";
            if (raw === "") {
                s.publicIp = { ip: null, source: "default" };
                s.address = { ...DEMO_AUTO_ADDRESS }; // clearing hands the effective host straight back to auto-detection
            } else if (!isV4(raw)) return [400, { error: 'bad \'ip\' — expected an IPv4 address (e.g. "203.0.113.9")' }];
            else {
                s.publicIp = { ip: raw, source: "settings" };
                s.address = { host: raw, source: "pin" }; // join links and new configs follow this address from now on
            }
            return [200, s.publicIp];
        }
        // spec #640: the built-in TLS card. PUT persists any subset of enabled/certPath/keyPath (204 — a running
        // Kestrel cannot swap its scheme live, so restartRequired flips when the saved value stops matching the
        // served one); the card re-GETs. The WHOLE body validates before a byte moves, like the real endpoint
        // (SettingsEndpoints.cs): each field with its own 400 wording, an empty/non-object body naming the
        // required shape; null/blank on a path clears it back to the <data>/tls/ convention the view reports.
        case "GET settings/tls":
            return [200, s.tls];
        case "PUT settings/tls": {
            if (typeof b !== "object" || b === null || Array.isArray(b))
                return [400, { error: "a JSON body with 'enabled', 'certPath' and/or 'keyPath' is required" }];
            let enabled: boolean | null = null;
            let certPath: string | null = null;
            let keyPath: string | null = null;
            if ("enabled" in b) {
                if (b.enabled !== null && typeof b.enabled !== "boolean")
                    return [400, { error: "bad 'enabled' — expected true, false or null" }];
                enabled = b.enabled === null ? false : (b.enabled as boolean);
            }
            if ("certPath" in b) {
                if (b.certPath !== null && typeof b.certPath !== "string")
                    return [400, { error: "bad 'certPath' — expected a file path or null" }];
                certPath = typeof b.certPath === "string" && b.certPath.trim() !== "" ? b.certPath.trim() : DEMO_TLS_CERT;
            }
            if ("keyPath" in b) {
                if (b.keyPath !== null && typeof b.keyPath !== "string")
                    return [400, { error: "bad 'keyPath' — expected a file path or null" }];
                keyPath = typeof b.keyPath === "string" && b.keyPath.trim() !== "" ? b.keyPath.trim() : DEMO_TLS_KEY;
            }
            if (enabled === null && certPath === null && keyPath === null)
                return [400, { error: "a JSON body with 'enabled', 'certPath' and/or 'keyPath' is required" }];
            s.tls = {
                ...s.tls,
                ...(enabled !== null ? { enabled, restartRequired: enabled !== s.tls.serving } : {}),
                ...(certPath !== null ? { certPath } : {}),
                ...(keyPath !== null ? { keyPath } : {}),
            };
            return [204, null];
        }
        default:
            return [404, { error: `demo: no fixture for ${method} ${url.pathname}` }];
    }
}

// The demo's stand-in for systemd's Restart=always: DEMO_RESTART_MS after an install the "new binary" answers — the build
// stamp GET /api/auth/status reports moves to the offer and the card's snapshot is up to date on it, so the card's poll
// sees the change and reloads the page into the new build.
const DEMO_RESTART_MS = 6000;
// The seeded `updating` state's "restart" waits longer and is armed by the card's first read, not by the demo's start —
// otherwise it is over before anyone (or ui-visual-check-server.mjs, at either width) looks.
const DEMO_SEEDED_RESTART_MS = 20_000;
function scheduleRestart(s: DemoState, delayMs: number = DEMO_RESTART_MS): void {
    setTimeout(() => {
        s.version = DEMO_SERVER_OFFER;
        s.serverUpdate = { currentVersion: DEMO_SERVER_OFFER, latestVersion: DEMO_SERVER_OFFER, state: "up-to-date", canInstall: true, lastCheck: { atUtc: new Date().toISOString(), outcome: "not-newer", detail: DEMO_SERVER_OFFER } };
    }, delayMs);
}

// One env switch per mock state; an unknown value keeps the default so a typo never blanks a page silently.
function envSwitch<T extends string>(name: string, allowed: readonly T[], fallback: T): T {
    const value = process.env[name];
    return value != null && (allowed as readonly string[]).includes(value) ? (value as T) : fallback;
}

export default function demoPlugin(): Plugin {
    const options: DemoOptions = {
        devices: envSwitch("IDNET_UI_DEMO_DEVICES", ["full", "none"] as const, "full"),
        security: envSwitch("IDNET_UI_DEMO_SECURITY", ["off", "pending", "on"] as const, "off"),
        logs: envSwitch("IDNET_UI_DEMO_LOGS", ["full", "none"] as const, "full"),
        backups: envSwitch("IDNET_UI_DEMO_BACKUPS", ["full", "none", "unavailable", "encrypted"] as const, "full"),
        bind: envSwitch("IDNET_UI_DEMO_BIND", ["clean", "restart", "failed"] as const, "clean"),
        trustProxy: envSwitch("IDNET_UI_DEMO_TRUST", ["settings", "env"] as const, "settings"),
        temp: envSwitch("IDNET_UI_DEMO_TEMP", ["full", "none"] as const, "full"),
        exit: envSwitch("IDNET_UI_DEMO_EXIT", ["on", "pending", "degraded"] as const, "on"),
        tls: envSwitch("IDNET_UI_DEMO_TLS", ["on", "off", "expired"] as const, "off"),
        serverUpdate: envSwitch("IDNET_UI_DEMO_SERVERUPDATE", ["current", "available", "error", "unavailable", "updating"] as const, "current"),
    };
    const s = createDemoState(options);
    let seededRestart = s.serverUpdate.state === "updating"; // the seeded `updating` state restarts like a pressed one

    const handler: Connect.NextHandleFunction = (req, res, next) => {
        const url = new URL(req.url ?? "/", "http://demo");
        // #106: the join endpoints are public and NOT under /api/ on the real server (ClientsEndpoints.cs) — same here,
        // answered before the token gate. /status reads the join store; the page URL itself is answered by letting
        // Vite serve join.html (rewriting req.url only — the browser keeps /join/<token>, which is where join.tsx
        // reads the token from and builds its `<path>/status` probe and deep link).
        const join = /^\/join\/([^/]+?)(\/status)?\/?$/.exec(url.pathname);
        if (join) {
            const token = decodeURIComponent(join[1] ?? "");
            if (join[2]) {
                // the real status body: { live, reason } — reason null while live, else the JoinLinks.cs word
                const dead = s.joinLinks.has(token) ? s.joinLinks.get(token) : "unknown";
                return send(res, [200, { live: dead === null, reason: dead === null ? null : dead }]);
            }
            req.url = "/join.html";
            return next();
        }
        if (!url.pathname.startsWith("/api/")) return next();
        // GET /api/auth/status is the one public API call (AuthEndpoints.cs: the gate and the header read it before a
        // token exists). Plan #155: the Overview uptime tile and the header version come from here, so the demo answers it.
        if (url.pathname === "/api/auth/status") {
            return send(res, [200, { totpRequired: s.security.enabled, version: s.version, uptimeSeconds: 536_400 }]);
        }
        if (!hasToken(req, url)) return send(res, [401, { error: "unauthorized" }]);

        if (url.pathname === "/api/events") {
            // The SPA flips to "● live" on open; its data events (presence/backup/server-update/address) are cache invalidations, so
            // the demo sends none — only comment frames that keep the stream (and the indicator) up.
            res.writeHead(200, { "Content-Type": "text/event-stream", "Cache-Control": "no-cache", Connection: "keep-alive" });
            res.write(": demo stream open\n\n");
            const timer = setInterval(() => res.write(": keepalive\n\n"), 15_000);
            req.on("close", () => clearInterval(timer));
            return;
        }

        if (seededRestart && req.method === "GET" && url.pathname === "/api/server/update") {
            seededRestart = false;
            scheduleRestart(s, DEMO_SEEDED_RESTART_MS);
        }
        void readBody(req).then((b) => {
            const reply = route(s, req.method ?? "GET", url, b);
            send(res, reply);
        });
    };

    return {
        name: "idnet-server-demo",
        apply: "serve",
        configureServer(server) {
            server.middlewares.use(handler);
        },
    };
}
