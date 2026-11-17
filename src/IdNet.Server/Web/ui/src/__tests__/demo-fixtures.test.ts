// Plan #155 — the demo is the review surface for every server view (like the client SPA's), so its fixtures must satisfy
// the wire shapes the routes answer with (src/types.ts) and the IDNET_UI_DEMO_* switches must reach the mock's states.
// This suite fails when a fixture drifts from the contract, when the seed stops being deterministic, or when a switch
// stops producing the state the mock captures rely on.
import { describe, expect, it } from "vitest";
import { createDemoState, dashboardFor, type DemoState } from "../../demo/fixtures";
import { route } from "../../demo/plugin";

const query = (s: string): URLSearchParams => new URLSearchParams(s);

describe("demo fixtures follow the wire shapes", () => {
    const s = createDemoState();

    it("GET /api/clients: 30 joined devices plus one never-connected row, with the fields the table renders", () => {
        expect(s.clients).toHaveLength(31);
        for (const c of s.clients) {
            expect(c.clientId).toMatch(/^c\d{3}$/);
            expect(typeof c.name).toBe("string");
            expect(typeof c.everConnected).toBe("boolean");
        }
        // #197: the joined rows keep an address and the joined bit; the never-connected row carries neither.
        for (const c of s.clients.filter((c) => c.everConnected !== false)) {
            expect(typeof c.overlayIp).toBe("string");
            expect(c.everConnected).toBe(true);
        }
        const waiting = s.clients.filter((c) => c.everConnected === false);
        expect(waiting).toHaveLength(1);
        expect(waiting[0].overlayIp).toBeUndefined();
        expect(waiting[0].lastSeenUtc).toBeUndefined();
        expect(s.clients.some((c) => c.online)).toBe(true);
        expect(s.clients.some((c) => c.revoked)).toBe(true);
        expect(s.clients.some((c) => c.gateway)).toBe(true);
    });

    it("GET /api/backups and /api/downloads: the archives and the release catalog", () => {
        expect(s.backups.backups).toHaveLength(12);
        expect(s.backups.config.intervalHours).toBeGreaterThan(0);
        expect(s.backups.backups[0].fileName).toMatch(/^idnet-backup-\d{8}-\d{6}\.zip$/);

        expect(s.downloads.versions).toHaveLength(4);
        expect(s.downloads.versions[0].latest).toBe(true);
        expect(s.downloads.versions[0].artifacts.length).toBeGreaterThanOrEqual(5);
        for (const a of s.downloads.versions[0].artifacts) {
            expect(a.platform).not.toBe("");
            expect(a.file).toContain(a.platform);
            expect(a.sha256).toMatch(/^[0-9a-f]{64}$/);
            expect(a.size).toBeGreaterThan(0);
        }
        expect(s.downloads.staging).toHaveLength(1); // the mock's "staging leftovers" notice
    });

    it("GET /api/proxy, /api/security/status, /api/logs", () => {
        expect(s.proxy.status.state).toBe("listening");
        expect(s.proxy.status.listeners.map((l) => l.protocol)).toEqual(["socks5", "http"]);
        expect(s.security).toEqual({ enabled: false, hasPendingSetup: false });
        expect(s.logs).toHaveLength(400);
        expect(s.logs.every((l) => ["debug", "info", "warn", "error"].includes(l.level))).toBe(true);
    });

    it("GET /api/dashboard: host vitals, a 12 h 1-minute history and the traffic pairs", () => {
        expect(s.host.rangeHours).toBe(12);
        expect(s.host.bucketSeconds).toBe(60);
        expect(s.host.history).toHaveLength(720);
        expect(Number.isNaN(Date.parse(s.host.history[0].tsUtc))).toBe(false);
        expect(s.host.ramTotalBytes).toBe(16 * 1024 ** 3);
        expect(s.host.swapTotalBytes).toBe(0);
        expect(s.traffic.rows.length).toBe(6);
        for (const row of s.traffic.rows) {
            expect(s.clients.some((c) => c.nodeIdHex === row.nodeIdHex)).toBe(true);
            expect(row.current.rxBytes).toBeGreaterThan(row.previous.rxBytes);
        }
    });

    it("the fixed seed keeps the content identical between two starts", () => {
        const a = createDemoState();
        const b = createDemoState();
        expect(a.clients.map((c) => c.nodeIdHex)).toEqual(b.clients.map((c) => c.nodeIdHex));
        expect(a.backups.backups[3].sha256).toBe(b.backups.backups[3].sha256);
        expect(a.host.history[100]).toEqual(b.host.history[100]);
    });
});

describe("dashboardFor slices the fixture to the asked window", () => {
    it("1 h returns one hour of buckets, 4 h four, and an unknown range falls back to 12 h", () => {
        const s = createDemoState();
        const one = dashboardFor(s, query("range=1h"));
        expect(one.host?.rangeHours).toBe(1);
        expect(one.host?.history.length).toBeGreaterThanOrEqual(58);
        expect(one.host?.history.length).toBeLessThanOrEqual(62);
        const four = dashboardFor(s, query("range=4h"));
        expect(four.host?.rangeHours).toBe(4);
        expect(four.host?.history.length).toBeGreaterThanOrEqual(238);
        expect(four.host?.history.length).toBeLessThanOrEqual(242);
        const odd = dashboardFor(s, query("range=99h"));
        expect(odd.host?.rangeHours).toBe(12);
    });

    it("a since cursor returns only the newer buckets", () => {
        const s = createDemoState();
        const since = s.host.history[700].tsUtc;
        const delta = dashboardFor(s, query(`range=12h&since=${encodeURIComponent(since)}`));
        expect(delta.host?.history).toHaveLength(19); // buckets 701…719
        expect(Date.parse(delta.host?.history[0].tsUtc ?? "")).toBeGreaterThan(Date.parse(since));
    });
});

describe("the IDNET_UI_DEMO_* switches reach the mock's states", () => {
    it("devices=none empties the device list and the traffic table", () => {
        const s = createDemoState({ devices: "none" });
        expect(s.clients).toEqual([]);
        expect(s.traffic.rows).toEqual([]);
    });

    it("security=pending seeds an unconfirmed setup; security=on enables the second factor", () => {
        expect(createDemoState({ security: "pending" }).security).toEqual({ enabled: false, hasPendingSetup: true });
        expect(createDemoState({ security: "on" }).security).toEqual({ enabled: true, hasPendingSetup: false });
    });

    it("proxy=off stops both listeners; proxy=socks leaves only the SOCKS5 one", () => {
        const off = createDemoState({ proxy: "off" });
        expect(off.proxy.enabled).toBe(false);
        expect(off.proxy.hasPassword).toBe(false);
        expect(off.proxy.status.listeners).toEqual([]);
        const socks = createDemoState({ proxy: "socks" });
        expect(socks.proxy.enabled).toBe(true);
        expect(socks.proxy.httpEnabled).toBe(false);
        expect(socks.proxy.status.listeners.map((l) => l.protocol)).toEqual(["socks5"]);
    });

    it("logs=none empties the console; releases=none and backups=none empty the catalog and the archives", () => {
        expect(createDemoState({ logs: "none" }).logs).toEqual([]);
        const none = createDemoState({ releases: "none", backups: "none" });
        expect(none.downloads.versions).toEqual([]);
        expect(none.downloads.staging).toEqual([]);
        expect(none.backups.backups).toEqual([]);
        expect(none.backups.config.intervalHours).toBeGreaterThan(0); // the settings still render
    });
});

describe("the demo answers the join-link rotate route (#197)", () => {
    const call = (s: DemoState, path: string, body: Record<string, unknown>) => route(s, "POST", new URL(`http://demo${path}`), body);
    const tokenOf = (body: unknown): string => String((body as { joinLink: string }).joinLink).split("/join/")[1]!;

    it("refuses a joined device without the explicit replacement intent", () => {
        const s = createDemoState();
        const [status, body] = call(s, "/api/clients/c003/join-link", {});
        expect(status).toBe(409);
        expect(JSON.stringify(body)).toContain("already connected");
        expect(s.clients.find((c) => c.clientId === "c003")?.everConnected).toBe(true);
        expect(s.joinLinks.get("demo-device-link")).toBeNull(); // nothing burned by a refusal
    });

    it("replaces a joined device: offline, same name/IP, previous token replaced, a fresh token live", () => {
        const s = createDemoState();
        const before = s.clients.find((c) => c.clientId === "c003")!;
        const [status, body] = call(s, "/api/clients/c003/join-link", { replace: true });
        expect(status).toBe(201);
        const after = s.clients.find((c) => c.clientId === "c003")!;
        expect(after.online).toBe(false);
        expect(after.lastSeenUtc).toBeNull();
        expect(after.everConnected).toBe(true);
        expect([after.name, after.overlayIp]).toEqual([before.name, before.overlayIp]);
        expect(s.joinLinks.get("demo-device-link")).toBe("replaced");
        expect(s.joinLinks.get(tokenOf(body))).toBeNull(); // the new link is live
    });

    it("re-mints for a never-connected row without flipping its state", () => {
        const s = createDemoState();
        const waiting = s.clients.find((c) => c.everConnected === false)!;
        const [status, body] = call(s, `/api/clients/${waiting.clientId}/join-link`, { replace: true });
        expect(status).toBe(201);
        expect(s.joinLinks.get(tokenOf(body))).toBeNull();
        expect(s.clients.find((c) => c.clientId === waiting.clientId)?.everConnected).toBe(false);
    });

    it("answers 404 for an unknown client", () => {
        const s = createDemoState();
        expect(call(s, "/api/clients/c-ghost/join-link", { replace: true })[0]).toBe(404);
    });
});
