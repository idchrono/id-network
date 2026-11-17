// Storybook-only demo API (plan #155): the real page components render against the same fixtures the dev demo serves,
// so a story shows the shipped composition instead of a second hand-built mock. Installed per story, removed on unmount.
// Spec #236 task 04: the /api/settings/* and /api/downloads/config routes answer live (PUTs mutate the state like the
// dev plugin does), and DemoApiOptions.demo passes the fixture state switches, so composite stories can show the
// env-pinned trust list, the restart-required bind and the downloads-off card without a server.
import { createDemoState, dashboardFor, DEMO_AUTO_ADDRESS, tlsApplyPut, tlsApplyRenew, tlsViewOf, type DemoOptions, type DemoState } from "../../demo/fixtures";
import type { TlsDemoState } from "../../demo/fixtures";

export interface DemoApiOptions {
    join?: "live" | "expired" | "unknown";
    demo?: DemoOptions;
    tls?: TlsDemoState; // spec #233: seeds the TLS card's state on the Access composite + card stories (IDNET_UI_DEMO_TLS mirror)
}

// Same coarse validators the dev plugin and the vitest fake run — see demo/plugin.ts.
const isV4 = (v: string): boolean => /^(?:\d{1,3}\.){3}\d{1,3}$/.test(v) && v.split(".").every((p) => Number(p) <= 255);
const isIpLiteral = (v: string): boolean => isV4(v) || v.includes(":");

// One /api/settings/*|/api/downloads* mutation; every branch mirrors the real endpoint's wording (demo/plugin.ts is the
// full reference — story composites only exercise the happy paths, but the copy stays identical).
async function mutate(s: DemoState, p: string, init: RequestInit | undefined): Promise<Response | null> {
    const err = (status: number, error: string): Response =>
        new Response(JSON.stringify({ error }), { status, headers: { "Content-Type": "application/json" } });
    const ok = (body: unknown, status = 200): Response =>
        new Response(status === 204 ? null : JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
    const body = init?.method === "PUT" ? (typeof init.body === "string" ? JSON.parse(init.body) : undefined) : undefined;
    if (p === "/api/settings/bind") {
        if (!body || !("host" in body) || (body.host !== null && typeof body.host !== "string"))
            return err(400, 'bad \'host\' — expected an IP literal (e.g. "0.0.0.0") or null');
        const raw = typeof body.host === "string" ? body.host.trim() : "";
        if (raw !== "" && !isIpLiteral(raw)) return err(400, 'bad \'host\' — expected an IP literal (e.g. "0.0.0.0", "192.168.1.5", "::")');
        s.bind = raw === "" ? { host: s.bind.effectiveHost, effectiveHost: s.bind.effectiveHost, restartRequired: false } : { host: raw, effectiveHost: s.bind.effectiveHost, restartRequired: raw !== s.bind.effectiveHost };
        return ok(null, 204);
    }
    if (p === "/api/settings/trust-proxy") {
        if (!Array.isArray(body) || body.some((e) => typeof e !== "string"))
            return err(400, 'bad \'entries\' — expected a JSON array of IP/CIDR strings (e.g. ["10.0.0.0/24"])');
        const entries = (body as string[]).map((e) => String(e).trim()).filter((e) => e !== "");
        for (const e of entries) if (!isIpLiteral(e.split("/")[0] ?? "")) return err(400, `trust-proxy: '${e}' is neither an IP address nor an IP/CIDR network`);
        if (s.trustProxy.source !== "env") s.trustProxy = { entries, source: "settings" }; // env pins keep winning the view
        return ok(s.trustProxy);
    }
    if (p === "/api/settings/public-ip") {
        if (!body || !("ip" in body) || (body.ip !== null && typeof body.ip !== "string"))
            return err(400, "bad 'ip' — expected an IPv4 address string or null");
        const raw = typeof body.ip === "string" ? body.ip.trim() : "";
        if (raw === "") {
            s.publicIp = { ip: null, source: "default" };
            s.address = { ...DEMO_AUTO_ADDRESS };
        } else if (!isV4(raw)) return err(400, 'bad \'ip\' — expected an IPv4 address (e.g. "203.0.113.9")');
        else {
            s.publicIp = { ip: raw, source: "settings" };
            s.address = { host: raw, source: "pin" };
        }
        return ok(s.publicIp);
    }
    if (p === "/api/downloads/config") {
        if (!body || (body.enabled === undefined && body.dir === undefined)) return err(400, 'a JSON body with "enabled" (bool) and/or "dir" (string) is required');
        if (body.enabled !== undefined && typeof body.enabled !== "boolean") return err(400, "bad 'enabled' — expected true|false");
        if (body.dir !== undefined && (typeof body.dir !== "string" || body.dir.trim() === "")) return err(400, "bad 'dir' — expected a non-empty path string");
        s.downloads = {
            ...s.downloads,
            enabled: typeof body.enabled === "boolean" ? body.enabled : s.downloads.enabled,
            dir: typeof body.dir === "string" ? body.dir.trim() : s.downloads.dir,
        };
        return ok({ enabled: s.downloads.enabled, dir: s.downloads.dir });
    }
    return null;
}

export function installDemoApi(opts: DemoApiOptions = {}): () => void {
    const s = createDemoState({ ...opts.demo, ...(opts.tls ? { tls: opts.tls } : {}) });
    const origFetch = globalThis.fetch;
    const origEventSource = (globalThis as { EventSource?: unknown }).EventSource;
    const json = (body: unknown): Response => new Response(JSON.stringify(body), { status: 200, headers: { "Content-Type": "application/json" } });
    // spec #233: error replies must carry their status — api() throws on !res.ok with the {error} text, so a 200
    // carrying an error object would read as success.
    const httpError = (status: number, message: string): Response =>
        new Response(JSON.stringify({ error: message }), { status, headers: { "Content-Type": "application/json" } });

    globalThis.fetch = (async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = new URL(String(input), "http://storybook.local");
        const p = url.pathname;
        const bodyOf = (): Record<string, unknown> => {
            try {
                return JSON.parse(String(init?.body ?? "{}")) as Record<string, unknown>;
            } catch {
                return {};
            }
        };
        if (init?.method === "PUT") {
            const res = await mutate(s, p, init);
            if (res) return res;
        }
        if (p === "/api/auth/status") return json({ totpRequired: false, version: "2026.11.12-story", uptimeSeconds: 536_400 });
        if (p === "/api/clients") return json({ clients: s.clients });
        if (p === "/api/dashboard") return json(dashboardFor(s, url.searchParams));
        if (p === "/api/server/mesh") return json(s.mesh);
        if (p === "/api/server/address") return json(s.address);
        if (p === "/api/logs") return json({ entries: s.logs.slice(0, 100), truncated: false });
        if (p === "/api/logs/level") return json({ level: "info", source: "settings" }); // the server's source token — settings | env | default
        if (p === "/api/settings/bind") return json(s.bind);
        if (p === "/api/settings/trust-proxy") return json(s.trustProxy);
        if (p === "/api/settings/public-ip") return json(s.publicIp);
        if (p === "/api/security/status") return json(s.security);
        if (p === "/api/proxy") return json(s.proxy);
        if (p === "/api/downloads") return json(s.downloads.enabled ? s.downloads : { ...s.downloads, versions: [], staging: [] });
        if (p === "/api/downloads/config") return json({ enabled: s.downloads.enabled, dir: s.downloads.dir });
        if (p === "/api/downloads/source")
            return s.downloads.enabled
                ? json(s.downloadsSource)
                : new Response(JSON.stringify({ error: "downloads are disabled on this server" }), { status: 503, headers: { "Content-Type": "application/json" } }); // the server-verbatim 503 body (DownloadsEndpoints.cs)
        if (p === "/api/backups") return json(s.backups);
        // spec #233 — the TLS card's surface: GET answers the fixture view, PUT/renew apply the same live merge the
        // dev demo serves (validation + pin 400 + renew 409), so the Access stories' saves behave like the server.
        if (p === "/api/tls") {
            if (init?.method === "PUT") {
                const err = tlsApplyPut(s, bodyOf());
                return err ? httpError(err[0], err[1]) : json(tlsViewOf(s));
            }
            return json(tlsViewOf(s));
        }
        if (p === "/api/tls/renew") {
            const err = tlsApplyRenew(s);
            return err ? httpError(err[0], err[1]) : json(tlsViewOf(s));
        }
        if (p === "/api/downloads/source") {
            if (init?.method === "PUT") {
                const raw = String(bodyOf().publicUrl ?? "").trim();
                if (s.downloadsSource.pinned) return httpError(409, "the public update source is pinned by --public-downloads-url / IDNET_PUBLIC_DOWNLOADS_URL");
                const u = raw ? (raw.endsWith("/") ? raw : raw + "/") : null;
                s.downloadsSource = { publicUrl: u, effectiveBaseUrl: u ?? "http://10.77.0.1:8787/downloads/", pinned: false };
            }
            return json(s.downloadsSource);
        }
        // public pages
        if (p === "/downloads/manifest.json") {
            const latest = s.downloads.versions.find((v) => v.latest)?.version ?? null;
            return json({ latest, versions: s.downloads.versions.map((v) => ({ version: v.version, artifacts: v.artifacts })) });
        }
        if (p === "/status") {
            const live = opts.join !== "expired" && opts.join !== "unknown";
            return json({ live, reason: live ? null : opts.join === "expired" ? "expired" : "unknown" });
        }
        return json({});
    }) as typeof fetch;

    // The store opens one SSE connection on auth; stories do not need events, so a silent stub keeps it quiet.
    (globalThis as { EventSource?: unknown }).EventSource = class {
        onopen: (() => void) | null = null;
        onmessage: ((e: MessageEvent) => void) | null = null;
        onerror: (() => void) | null = null;
        addEventListener(): void {}
        close(): void {}
        constructor() {
            setTimeout(() => this.onopen?.(), 0);
        }
    };

    return () => {
        globalThis.fetch = origFetch;
        (globalThis as { EventSource?: unknown }).EventSource = origEventSource;
    };
}
