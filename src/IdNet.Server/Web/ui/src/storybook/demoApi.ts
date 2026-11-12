// Storybook-only demo API (plan #155): the real page components render against the same fixtures the dev demo serves,
// so a story shows the shipped composition instead of a second hand-built mock. Installed per story, removed on unmount.
import { createDemoState, dashboardFor } from "../../demo/fixtures";

export interface DemoApiOptions {
    join?: "live" | "expired" | "unknown";
}

export function installDemoApi(opts: DemoApiOptions = {}): () => void {
    const s = createDemoState();
    const origFetch = globalThis.fetch;
    const origEventSource = (globalThis as { EventSource?: unknown }).EventSource;
    const json = (body: unknown): Response => new Response(JSON.stringify(body), { status: 200, headers: { "Content-Type": "application/json" } });

    globalThis.fetch = (async (input: RequestInfo | URL) => {
        const url = new URL(String(input), "http://storybook.local");
        const p = url.pathname;
        if (p === "/api/auth/status") return json({ totpRequired: false, version: "2026.11.12-story", uptimeSeconds: 536_400 });
        if (p === "/api/clients") return json({ clients: s.clients });
        if (p === "/api/dashboard") return json(dashboardFor(s, url.searchParams));
        if (p === "/api/server/mesh") return json(s.mesh);
        if (p === "/api/server/address") return json(s.address);
        if (p === "/api/logs") return json({ entries: s.logs.slice(0, 100), truncated: false });
        if (p === "/api/logs/level") return json({ level: "info", source: "config file" });
        if (p === "/api/security/status") return json(s.security);
        if (p === "/api/proxy") return json(s.proxy);
        if (p === "/api/downloads") return json(s.downloads);
        if (p === "/api/downloads/source") return json(s.downloadsSource);
        if (p === "/api/backups") return json(s.backups);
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
