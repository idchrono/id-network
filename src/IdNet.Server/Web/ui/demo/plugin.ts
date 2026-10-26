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
import type { Connect, Plugin } from "vite";
import { createDemoState, hex, type DemoState } from "./fixtures";
import type { BackupConfig, LogEntryRow, ProxySettings } from "../src/types";

type Req = Connect.IncomingMessage;
type Res = Parameters<Connect.NextHandleFunction>[1];
type Body = Record<string, unknown>;
type Reply = [status: number, body: unknown, contentType?: string];

function send(res: Res, [status, body, contentType]: Reply): void {
    res.statusCode = status;
    res.setHeader("Content-Type", contentType ?? "application/json; charset=utf-8");
    res.end(contentType ? String(body) : JSON.stringify(body ?? {}));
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
const NAMED = new Set(["server/address", "server/mesh", "backups/config", "downloads/publish", "downloads/artifact", "logs/download"]);

function route(s: DemoState, method: string, url: URL, b: Body): Reply {
    const seg = url.pathname.split("/").slice(2).map(decodeURIComponent); // after "/api/"
    const [res, a] = seg;
    const key = `${method} ${res}` + (a === undefined ? "" : "/" + (NAMED.has(`${res}/${a}`) ? a : ":id"));
    switch (key) {
        case "GET clients":
            return [200, { clients: s.clients }];
        case "POST clients": {
            const name = String(b.name ?? "new-device");
            const client = { clientId: "c" + (s.clients.length + 1).toString().padStart(3, "0"), name, nodeIdHex: hex(16), online: false, overlayIp: `10.77.0.${s.clients.length + 2}`, createdAtUtc: new Date().toISOString(), clientVersion: null };
            s.clients.push(client);
            const exp = new Date(Date.now() + 15 * 60_000).toISOString();
            return [200, { client, joinLink: `https://${s.address.host}/join#t=${hex(24)}&n=${encodeURIComponent(name)}`, joinExpiresAtUtc: exp }];
        }
        case "DELETE clients/:id":
            s.clients = s.clients.map((c) => (c.clientId === a ? { ...c, revoked: true, online: false, transport: null } : c));
            return [200, {}];
        case "GET server/address":
            return [200, s.address];
        case "GET server/mesh":
            return [200, s.mesh];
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
            return [200, s.downloads];
        case "PUT downloads/artifact": // /api/downloads/artifact/{version}/{name}, raw bytes
            return [200, { version: seg[2], name: seg[3], sha256: hex(32), size: 0 }];
        case "POST downloads/publish": {
            const version = String(b.version ?? "demo");
            const release = { version, latest: true, artifacts: [{ platform: "windows-x64", file: `idnet-client-${version}-windows-x64.zip`, sha256: hex(32), size: 18_000_000 }] };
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
        default:
            return [404, { error: `demo: no fixture for ${method} ${url.pathname}` }];
    }
}

export default function demoPlugin(): Plugin {
    const s = createDemoState();

    const handler: Connect.NextHandleFunction = (req, res, next) => {
        const url = new URL(req.url ?? "/", "http://demo");
        if (!url.pathname.startsWith("/api/")) return next();
        if (!hasToken(req, url)) return send(res, [401, { error: "unauthorized" }]);

        if (url.pathname === "/api/events") {
            // The SPA flips to "● live" on open; its data events (presence/backup/downloads/address) are cache invalidations, so
            // the demo sends none — only comment frames that keep the stream (and the indicator) up.
            res.writeHead(200, { "Content-Type": "text/event-stream", "Cache-Control": "no-cache", Connection: "keep-alive" });
            res.write(": demo stream open\n\n");
            const timer = setInterval(() => res.write(": keepalive\n\n"), 15_000);
            req.on("close", () => clearInterval(timer));
            return;
        }

        void readBody(req).then((b) => send(res, route(s, req.method ?? "GET", url, b)));
    };

    return {
        name: "idnet-server-demo",
        apply: "serve",
        configureServer(server) {
            server.middlewares.use(handler);
        },
    };
}
