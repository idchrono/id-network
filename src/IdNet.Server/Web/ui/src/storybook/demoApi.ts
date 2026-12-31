// Storybook-only demo API (plan #155): the real page components render against the same fixtures the dev demo serves,
// so a story shows the shipped composition instead of a second hand-built mock. Installed per story, removed on unmount.
// Spec #236 task 04: the /api/settings/* routes answer live (PUTs mutate the state like the dev plugin does), and
// DemoApiOptions.demo passes the fixture state switches, so composite stories can show the env-pinned trust list, the
// restart-required or bind-failed bind (spec #409) and (spec #461) every Server updates card state without a server.
import { createDemoState, dashboardFor, DEMO_AUTO_ADDRESS, type DemoOptions, type DemoState } from "../../demo/fixtures";

export interface DemoApiOptions {
    join?: "live" | "expired" | "unknown";
    demo?: DemoOptions; // the IDNET_UI_DEMO_* matrix — incl. spec #334's exit: on | pending | degraded and spec #461's serverUpdate
}

// Same coarse validators the dev plugin and the vitest fake run — see demo/plugin.ts.
const isV4 = (v: string): boolean => /^(?:\d{1,3}\.){3}\d{1,3}$/.test(v) && v.split(".").every((p) => Number(p) <= 255);
const isIpLiteral = (v: string): boolean => isV4(v) || v.includes(":");

// One /api/settings/* mutation; every branch mirrors the real endpoint's wording (demo/plugin.ts is the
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
    if (p === "/api/settings/tls") {
        // spec #640: the card's toggle — PUT {enabled}, 204, restartRequired flips when saved != served.
        if (!body || !("enabled" in body) || (body.enabled !== null && typeof body.enabled !== "boolean"))
            return err(400, "bad 'enabled' — expected true, false or null");
        const enabled = body.enabled === null ? false : (body.enabled as boolean);
        s.tls = { ...s.tls, enabled, restartRequired: enabled !== s.tls.serving };
        return ok(null, 204);
    }
    return null;
}

export function installDemoApi(opts: DemoApiOptions = {}): () => void {
    const s = createDemoState(opts.demo);
    const origFetch = globalThis.fetch;
    const origEventSource = (globalThis as { EventSource?: unknown }).EventSource;
    const json = (body: unknown): Response => new Response(JSON.stringify(body), { status: 200, headers: { "Content-Type": "application/json" } });
    // Error replies must carry their status — api() throws on !res.ok with the {error} text, so a 200 carrying an
    // error object would read as success.
    const httpError = (status: number, message: string): Response =>
        new Response(JSON.stringify({ error: message }), { status, headers: { "Content-Type": "application/json" } });

    globalThis.fetch = (async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = new URL(String(input), "http://storybook.local");
        const p = url.pathname;
        if (init?.method === "PUT") {
            const res = await mutate(s, p, init);
            if (res) return res;
        }
        if (p === "/api/auth/status") return json({ totpRequired: false, version: s.version, uptimeSeconds: 536_400 });
        if (p === "/api/clients") return json({ clients: s.clients });
        if (p === "/api/dashboard") return json(dashboardFor(s, url.searchParams));
        if (p === "/api/server/mesh") return json(s.mesh);
        if (p === "/api/server/address") return json(s.address);
        if (p === "/api/logs") return json({ entries: s.logs.slice(0, 100), truncated: false });
        if (p === "/api/logs/level") return json({ level: "info", source: "settings" }); // the server's source token — settings | env | default
        if (p === "/api/settings/bind") return json(s.bind);
        if (p === "/api/settings/trust-proxy") return json(s.trustProxy);
        if (p === "/api/settings/public-ip") return json(s.publicIp);
        if (p === "/api/settings/tls") return json(s.tls);
        if (p === "/api/security/status") return json(s.security);
        if (p === "/api/backups") return json(s.backups);
        // spec #461: the Server updates card — check answers the seeded snapshot; a story press of Update answers the gate's
        // 409 wording (stories show states, they never walk a restart: the dev demo does that).
        if (p === "/api/server/update") return json(s.serverUpdate);
        if (p === "/api/server/update/check") return json(s.serverUpdate);
        if (p === "/api/server/update/run") return httpError(409, s.serverUpdate.canInstall ? "an update is already being applied" : (s.serverUpdate.installUnavailable ?? "no server update available"));
        // public pages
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
