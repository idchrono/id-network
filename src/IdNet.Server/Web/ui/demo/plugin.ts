// Dev-only DEMO backend for the server admin SPA — fixture-driven layout work without a running server (plan mobile-responsive-web-ui).
//
//   npm run dev:demo                                 → open http://localhost:5173/ and enter the token "demo"
//   npm run dev:demo -- --port 5198 --strictPort     (any vite CLI args pass through)
//
// demo/dev.mjs sets IDNET_UI_DEMO=1 and starts vite; vite.config.ts imports this file ONLY then, so `npm run build` and
// `npm test` never load it (the bundles stay byte-identical, tsc's include does not reach demo/). The middleware answers
// /api/* from demo/fixtures.ts; /api/events opens a stream (the SPA's "● live") kept alive by comment frames.
// Auth: any non-empty bearer / ?token= passes (use "demo"); none → 401 like the real gate. Mutations change an in-memory
// copy that resets on restart. Not emulated: real artifact uploads/backup archives (both answer stub payloads).
// #106 audit fixtures: /api/security/* walks the Security tab through its 2FA states, and the PUBLIC /join/{token} (+
// /status) routes serve the join page over seeded tokens — /join/demo-link-live, /join/demo-link-expired, unknown.
// #114 (plan #104 decision 3): GET /api/downloads/source answers the announced mesh default; IDNET_UI_DEMO_PINNED=1 makes
// it answer the pinned variant (--public-url) so the Downloads tab's pinned state is demoable end-to-end.
// Plan #155 — the approved mock's state matrix, one command per state (the fixture matrix lives in fixtures.ts):
//   IDNET_UI_DEMO_DEVICES=none      no device has joined yet (empty Overview)
//   IDNET_UI_DEMO_SECURITY=pending  a 2FA setup is issued but unconfirmed (QR panel); =on 2FA enabled
//   IDNET_UI_DEMO_PROXY=off|socks   proxies not listening / SOCKS5 only (default both)
//   IDNET_UI_DEMO_LOGS=none         an empty log file
//   IDNET_UI_DEMO_RELEASES=none     no release published (empty catalog + empty public downloads)
//   IDNET_UI_DEMO_BACKUPS=none      no archive yet
//   IDNET_UI_DEMO_PINNED=1          the pinned update source (kept from #114)
// Spec #236 task 04 adds the settings-card states:
//   IDNET_UI_DEMO_BIND=restart      a saved 0.0.0.0 under a loopback socket — the bind section shows the restart notice
//   IDNET_UI_DEMO_TRUST=env         trust-proxy pinned by IDNET_WEB_TRUST_PROXY — the list and its editor are locked
//   IDNET_UI_DEMO_DOWNLOADS=off     the download endpoint starts off — empty card, 503 source, switch demoable
// All three route groups are LIVE in the demo: PUTs mutate the state (bind re-computes restartRequired, a public-IP pin
// swaps /api/server/address, the downloads switch empties and restores the catalog) so every save path is clickable.
// Spec #233 — IDNET_UI_DEMO_TLS=off|issuing|issued|error|pinned seeds the TLS card's state (default issued);
//   PUT /api/tls and POST /api/tls/renew walk the LIVE state exactly like TlsEndpoints (validation, pin 400, renew
//   409), a started order publishes `issuing` and finishes `issued` 4 s later, and every transition is pushed to the
//   open /api/events streams as a `tls` frame — the card's live repaint is demoable end-to-end. PUT /api/downloads/source
//   now answers too, so the TLS follow-confirm flow works against the same live source.
// The PUBLIC pages are served here too: /join/{token} (+ /status), /downloads/ (rewritten to downloads.html, the browser
// URL kept) and /downloads/manifest.json from the fixture catalog — so all seven mock surfaces render without a server.
import type { Connect, Plugin } from "vite";
import { createDemoState, dashboardFor, DEMO_AUTO_ADDRESS, hex, tlsApplyPut, tlsApplyRenew, tlsEventOf, tlsFinishOrder, tlsViewOf, type DemoOptions, type DemoState } from "./fixtures";
import type { BackupConfig, LogEntryRow, ProxySettings } from "../src/types";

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

// Fixed sub-paths; any other second segment is an id (client id, backup file name, release version).
const NAMED = new Set(["server/address", "server/mesh", "backups/config", "downloads/publish", "downloads/artifact", "downloads/source", "downloads/config", "settings/bind", "settings/trust-proxy", "settings/public-ip", "logs/download", "security/status", "security/totp", "tls/renew"]);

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
            const backup = { fileName: `idnet-backup-${new Date().toISOString().replace(/[-:]/g, "").slice(0, 15)}.zip`, createdAtUtc: new Date().toISOString(), sizeBytes: 51_234, sha256: hex(32) };
            s.backups = { ...s.backups, backups: [backup, ...s.backups.backups] };
            return [201, { backup }];
        }
        case "PATCH backups/config":
            s.backups = { ...s.backups, config: { ...s.backups.config, ...(b as Partial<BackupConfig>) } };
            return [200, s.backups.config];
        case "GET backups/:id": // the archive link (?token=) — a stub body, not a real zip
            return [200, `demo backup archive ${a}\n`, "application/octet-stream"];
        case "DELETE backups/:id":
            s.backups = { ...s.backups, backups: s.backups.backups.filter((x) => x.fileName !== a) };
            return [200, {}];
        case "GET downloads":
            // spec #236: a disabled endpoint answers an empty card regardless of what the dir holds — same view rule here.
            return [200, s.downloads.enabled ? s.downloads : { ...s.downloads, versions: [], staging: [] }];
        case "GET downloads/source": // #114 — the announced mesh default, or the pinned variant under IDNET_UI_DEMO_PINNED=1
            if (!s.downloads.enabled) return [503, { error: "downloads are disabled on this server" }]; // the server-verbatim 503 body (DownloadsEndpoints.cs)
            return [200, s.downloadsSource];
        // spec #236 task 04: the LIVE endpoint switch — GET/PUT /api/downloads/config, applied without a restart.
        case "GET downloads/config":
            return [200, { enabled: s.downloads.enabled, dir: s.downloads.dir }];
        case "PUT downloads/config": {
            if (b.enabled === undefined && b.dir === undefined) return [400, { error: 'a JSON body with "enabled" (bool) and/or "dir" (string) is required' }];
            if (b.enabled !== undefined && typeof b.enabled !== "boolean") return [400, { error: "bad 'enabled' — expected true|false" }];
            if (b.dir !== undefined && (typeof b.dir !== "string" || b.dir.trim() === "")) return [400, { error: "bad 'dir' — expected a non-empty path string" }];
            s.downloads = {
                ...s.downloads,
                enabled: typeof b.enabled === "boolean" ? b.enabled : s.downloads.enabled,
                dir: typeof b.dir === "string" ? b.dir.trim() : s.downloads.dir,
            };
            return [200, { enabled: s.downloads.enabled, dir: s.downloads.dir }];
        }
        case "PUT downloads/source": // spec #233: the TLS follow-confirm writes through this route — mirror the real one:
            // pinned → 409, blank → mesh default, anything else normalized (trailing / appended) like DownloadsEndpoints.
            if (s.downloadsSource.pinned) return [409, { error: "the public update source is pinned by --public-url / IDNET_PUBLIC_URL" }];
            {
                const raw = String((b as { publicUrl?: unknown }).publicUrl ?? "").trim();
                if (!raw) {
                    s.downloadsSource = { publicUrl: null, effectiveBaseUrl: "http://10.77.0.1:8787/downloads/", pinned: false };
                    return [200, s.downloadsSource];
                }
                if (!/^https?:\/\/[^/]+/i.test(raw)) return [400, { error: `publicUrl '${raw}' is not an absolute http(s) URL (e.g. https://vpn.example.com/downloads/)` }];
                const url = raw.endsWith("/") ? raw : raw + "/";
                s.downloadsSource = { publicUrl: url, effectiveBaseUrl: url, pinned: false };
                return [200, s.downloadsSource];
            }
        case "PUT downloads/artifact": // /api/downloads/artifact/{version}/{name}, raw bytes
            return [200, { version: seg[2], name: seg[3], sha256: hex(32), size: 0 }];
        case "POST downloads/publish": {
            const version = String(b.version ?? "demo");
            const release = { version, latest: true, artifacts: [{ platform: "win-x64", file: `idnet-client-${version}-win-x64.zip`, sha256: hex(32), size: 18_000_000 }] };
            s.downloads = { ...s.downloads, versions: [release, ...s.downloads.versions.map((v) => ({ ...v, latest: null }))] };
            return [200, release];
        }
        case "DELETE downloads/:id":
            s.downloads = { ...s.downloads, versions: s.downloads.versions.filter((v) => v.version !== a) };
            return [200, {}];
        case "GET logs":
            return pagedLogs(url.searchParams, s.logs);
        case "GET logs/download": {
            const rows = filterLogs(url.searchParams, s.logs);
            if (typeof rows === "string") return [400, { error: rows }];
            return [200, rows.map((e) => `${e.tsUtc} ${e.level !== "info" ? `[${e.level}] ` : ""}${e.message}`).join("\n") + "\n", "text/plain; charset=utf-8"];
        }
        case "GET proxy":
            return [200, s.proxy];
        case "PUT proxy": {
            const { password, ...rest } = b as Partial<ProxySettings> & { password?: string };
            s.proxy = { ...s.proxy, ...rest, hasPassword: s.proxy.hasPassword || !!password };
            return [200, s.proxy];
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
        // spec #233: the TLS card's fixtures — GET answers the live view, PUT/POST renew mutate the seed exactly like
        // TlsEndpoints (merge, validation, pin 400, renew 409 — see tlsApplyPut/tlsApplyRenew in fixtures.ts). A save
        // that (re)starts the order leaves the seed at `issuing`; the plugin emits the frame and finishes it seconds
        // later, so the SSE-driven card repaint is demoable.
        case "GET tls":
            return [200, tlsViewOf(s)];
        case "PUT tls": {
            const err = tlsApplyPut(s, b);
            return err ? [err[0], { error: err[1] }] : [200, tlsViewOf(s)];
        }
        case "POST tls/renew": {
            const err = tlsApplyRenew(s);
            return err ? [err[0], { error: err[1] }] : [200, tlsViewOf(s)];
        }
        default:
            return [404, { error: `demo: no fixture for ${method} ${url.pathname}` }];
    }
}

// /downloads/manifest.json — the same document DownloadsCatalog writes: the latest release marker plus every version's
// artifacts. The public page reads it on every load (Downloads.cs VersionsHtml in the vanilla UI).
function downloadsManifest(s: DemoState): { latest: string | null; versions: { version: string; artifacts: { platform: string; file: string; sha256: string; size: number }[] }[] } {
    const latest = s.downloads.versions.find((v) => v.latest)?.version ?? s.downloads.versions[0]?.version ?? null;
    return {
        latest,
        versions: s.downloads.versions.map((v) => ({
            version: v.version,
            artifacts: v.artifacts.map((a) => ({ platform: a.platform, file: a.file, sha256: a.sha256, size: a.size })),
        })),
    };
}

// One env switch per mock state; an unknown value keeps the default so a typo never blanks a page silently.
function envSwitch<T extends string>(name: string, allowed: readonly T[], fallback: T): T {
    const value = process.env[name];
    return value != null && (allowed as readonly string[]).includes(value) ? (value as T) : fallback;
}

export default function demoPlugin(): Plugin {
    const options: DemoOptions = {
        pinnedSource: process.env.IDNET_UI_DEMO_PINNED === "1",
        devices: envSwitch("IDNET_UI_DEMO_DEVICES", ["full", "none"] as const, "full"),
        security: envSwitch("IDNET_UI_DEMO_SECURITY", ["off", "pending", "on"] as const, "off"),
        proxy: envSwitch("IDNET_UI_DEMO_PROXY", ["off", "socks", "both"] as const, "both"),
        logs: envSwitch("IDNET_UI_DEMO_LOGS", ["full", "none"] as const, "full"),
        releases: envSwitch("IDNET_UI_DEMO_RELEASES", ["full", "none"] as const, "full"),
        backups: envSwitch("IDNET_UI_DEMO_BACKUPS", ["full", "none"] as const, "full"),
        bind: envSwitch("IDNET_UI_DEMO_BIND", ["clean", "restart"] as const, "clean"),
        trustProxy: envSwitch("IDNET_UI_DEMO_TRUST", ["settings", "env"] as const, "settings"),
        downloads: envSwitch("IDNET_UI_DEMO_DOWNLOADS", ["on", "off"] as const, "on"),
        tls: envSwitch("IDNET_UI_DEMO_TLS", ["off", "issuing", "issued", "error", "pinned"] as const, "issued"),
    };
    const s = createDemoState(options);

    // Spec #233: the open /api/events streams — every TLS state transition of the fixture service is pushed to them as
    // a `tls` frame, exactly the SSE contract the card lives off (the SPA repaints the card from the event).
    const tlsStreams = new Set<Res>();
    const emitTls = (): void => {
        const frame = `event: tls\ndata: ${JSON.stringify(tlsEventOf(s.tls))}\n\n`;
        for (const stream of tlsStreams) stream.write(frame);
    };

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
        // Plan #155: the public downloads page lives at /downloads/ on the real server, but its Vite source is
        // downloads.html — rewrite the URL only (the browser keeps /downloads/, which is what the page's absolute
        // manifest fetch and its artifact links build on). The manifest is served from the same fixture catalog.
        if (url.pathname === "/downloads" || url.pathname === "/downloads/") {
            req.url = "/downloads.html";
            return next();
        }
        if (url.pathname === "/downloads/manifest.json") return send(res, [200, downloadsManifest(s)]);
        // Artifact paths are answered by shape, never by a name list, so the spec #234 server files
        // (/downloads/<version>/idnet-server-linux-x64) download from the demo exactly like the client ones.
        if (/^\/downloads\/[^/]+\/[^/]+$/.test(url.pathname)) return send(res, [200, "demo artifact\n", "application/octet-stream"]);
        if (!url.pathname.startsWith("/api/")) return next();
        // GET /api/auth/status is the one public API call (AuthEndpoints.cs: the gate and the header read it before a
        // token exists). Plan #155: the Overview uptime tile and the header version come from here, so the demo answers it.
        if (url.pathname === "/api/auth/status") {
            return send(res, [200, { totpRequired: s.security.enabled, version: "2026.11.12-demo", uptimeSeconds: 536_400 }]);
        }
        if (!hasToken(req, url)) return send(res, [401, { error: "unauthorized" }]);

        if (url.pathname === "/api/events") {
            // The SPA flips to "● live" on open; its data events (presence/backup/downloads/address) are cache invalidations, so
            // the demo sends none — only comment frames that keep the stream (and the indicator) up. Spec #233 adds the
            // `tls` frames: every fixture TLS transition is pushed to the registered streams.
            res.writeHead(200, { "Content-Type": "text/event-stream", "Cache-Control": "no-cache", Connection: "keep-alive" });
            res.write(": demo stream open\n\n");
            tlsStreams.add(res);
            const timer = setInterval(() => res.write(": keepalive\n\n"), 15_000);
            req.on("close", () => {
                tlsStreams.delete(res);
                clearInterval(timer);
            });
            return;
        }

        void readBody(req).then((b) => {
            const before = s.tls;
            const reply = route(s, req.method ?? "GET", url, b);
            send(res, reply);
            // spec #233: a TLS mutation publishes its transition like the real StateChanged does — the frame goes out
            // after the PUT/renew reply, and an order that started finishes `issued` 4 s later (the scripted CA wait),
            // so the card's issuing → issued repaint is reviewable in the demo.
            if (s.tls !== before) {
                emitTls();
                if (s.tls.state === "issuing") setTimeout(() => { tlsFinishOrder(s); emitTls(); }, 4000);
            }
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
