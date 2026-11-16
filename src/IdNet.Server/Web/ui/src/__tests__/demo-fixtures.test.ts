// Plan #155 — the demo is the review surface for every server view (like the client SPA's), so its fixtures must satisfy
// the wire shapes the routes answer with (src/types.ts) and the IDNET_UI_DEMO_* switches must reach the mock's states.
// This suite fails when a fixture drifts from the contract, when the seed stops being deterministic, or when a switch
// stops producing the state the mock captures rely on.
import { describe, expect, it } from "vitest";
import { createDemoState, dashboardFor, tlsEventOf, type DemoState } from "../../demo/fixtures";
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

describe("the TLS fixtures (spec #233)", () => {
    const call = (s: DemoState, method: string, path: string, body: Record<string, unknown> = {}) =>
        route(s, method, new URL(`http://demo${path}`), body);

    it("tls=off|issuing|issued|error|pinned seed the card's five states with the wire shape intact", () => {
        const off = createDemoState({ tls: "off" });
        expect(off.tls).toEqual({ enabled: false, domain: "", email: null, pinnedByFlag: false, state: "disabled" });
        expect(createDemoState({ tls: "issuing" }).tls.state).toBe("issuing");
        const issued = createDemoState({ tls: "issued" });
        expect(issued.tls).toMatchObject({ enabled: true, state: "issued", issuer: "R13 (Let's Encrypt)" });
        expect(Date.parse(issued.tls.notAfter ?? "")).toBeGreaterThan(Date.now());
        const error = createDemoState({ tls: "error" });
        expect(error.tls.error).toContain("HTTP-01"); // the CA sentence + remediation render verbatim in the card
        expect(error.tls.remediation).toContain("ufw");
        const pinned = createDemoState({ tls: "pinned" });
        expect(pinned.tls.pinnedByFlag).toBe(true);
        expect(pinned.tls.domain).toContain("pinned");
    });

    it("GET /api/tls embeds the downloads block live — and it moves when the source does", () => {
        const s = createDemoState({ tls: "issued" });
        const [status, body] = call(s, "GET", "/api/tls");
        expect(status).toBe(200);
        expect(body).toMatchObject({ domain: "vpn.example.com", downloads: { enabled: true, pinned: false, effectiveBaseUrl: "http://10.77.0.1:8787/downloads/" } });
        call(s, "PUT", "/api/downloads/source", { publicUrl: "https://vpn.example.com/downloads/" });
        const [, after] = call(s, "GET", "/api/tls");
        expect(after).toMatchObject({ downloads: { effectiveBaseUrl: "https://vpn.example.com/downloads/" } });
    });

    it("PUT /api/tls enables (merging + validating like the endpoint) and starts the order; disable stops it", () => {
        const s = createDemoState({ tls: "off" });
        expect(call(s, "PUT", "/api/tls", { enabled: true })[0]).toBe(400); // no domain yet — endpoint wording
        expect(JSON.stringify(call(s, "PUT", "/api/tls", { enabled: true, domain: "https://vpn.example.com" }))).toContain("no scheme, port, path or IP address");
        const [status, body] = call(s, "PUT", "/api/tls", { enabled: true, domain: "VPN.example.com", email: "ops@example.com" });
        expect(status).toBe(200);
        expect(body).toMatchObject({ domain: "vpn.example.com", state: "issuing" }); // normalized, order started
        const [, back] = call(s, "PUT", "/api/tls", { enabled: false });
        expect(back).toMatchObject({ state: "disabled" });
        expect(s.tls.domain).toBe("vpn.example.com"); // a disable keeps the form filled
    });

    it("POST /api/tls/renew 409s while off and restarts the loop otherwise; pinned PUTs answer the pin 400", () => {
        const off = createDemoState({ tls: "off" });
        expect(call(off, "POST", "/api/tls/renew")[0]).toBe(409);
        const issued = createDemoState({ tls: "issued" });
        expect(call(issued, "POST", "/api/tls/renew")[1]).toMatchObject({ state: "issuing" });
        const pinned = createDemoState({ tls: "pinned" });
        const [status, body] = call(pinned, "PUT", "/api/tls", { domain: "other.example.com" });
        expect(status).toBe(400);
        expect(JSON.stringify(body)).toContain("--tls-domain / IDNET_TLS_DOMAIN");
        expect(pinned.tls.domain).toBe("tls.pinned.example.com"); // pinned changes nothing
    });

    it("tlsEventOf answers the SSE `tls` payload shape (one state's half, nulls omitted)", () => {
        const s = createDemoState({ tls: "issued" });
        expect(tlsEventOf(s.tls)).toEqual({ state: "issued", domain: s.tls.domain, issuer: s.tls.issuer, notAfter: s.tls.notAfter });
        const error = createDemoState({ tls: "error" });
        expect(tlsEventOf(error.tls)).toEqual({ state: "error", error: error.tls.error, remediation: error.tls.remediation });
        expect(tlsEventOf(createDemoState({ tls: "off" }).tls)).toEqual({ state: "disabled" });
    });
});
