// Plan #155 — the demo is the review surface for every server view (like the client SPA's), so its fixtures must satisfy
// the wire shapes the routes answer with (src/types.ts) and the IDNET_UI_DEMO_* switches must reach the mock's states.
// This suite fails when a fixture drifts from the contract, when the seed stops being deterministic, or when a switch
// stops producing the state the mock captures rely on.
import { describe, expect, it } from "vitest";
import { createDemoState, dashboardFor, type DemoState } from "../../demo/fixtures";
import { route } from "../../demo/plugin";
import type { BackupConfig, BackupEntry } from "../types";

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

    it("GET /api/backups and /api/server/update: the archives and the Server updates card", () => {
        expect(s.backups.backups).toHaveLength(12);
        expect(s.backups.config.intervalHours).toBeGreaterThan(0);
        expect(s.backups.backups[0].fileName).toMatch(/^idnet-backup-\d{8}-\d{6}\.zip$/);

        // spec #461: the default card is up to date on the running build, which /api/auth/status reports too
        expect(s.serverUpdate.state).toBe("up-to-date");
        expect(s.serverUpdate.currentVersion).toBe(s.version);
        expect(s.serverUpdate.canInstall).toBe(true);
        expect(s.serverUpdate.lastCheck?.outcome).toBe("not-newer");
    });

    it("serverUpdate=available|error|unavailable|updating seeds the card's other states (spec #461)", () => {
        const available = createDemoState({ serverUpdate: "available" }).serverUpdate;
        expect(available.state).toBe("update-available");
        expect(available.version).not.toBe(available.currentVersion);
        expect(createDemoState({ serverUpdate: "error" }).serverUpdate.state).toBe("error");
        const blocked = createDemoState({ serverUpdate: "unavailable" }).serverUpdate;
        expect(blocked.canInstall).toBe(false);
        expect(blocked.installUnavailable).toContain("runs as `idnet`");
        expect(createDemoState({ serverUpdate: "updating" }).serverUpdate.state).toBe("updating");
    });

    it("the temp report lists no release-hosting debris (spec #461)", () => {
        expect(s.temp.items.map((i) => i.id)).toEqual(["backup-part", "data-tmp"]);
        expect(s.temp.totalBytes).toBe(s.temp.items.reduce((n, i) => n + i.bytes, 0));
        expect(s.temp.totalCount).toBe(s.temp.items.reduce((n, i) => n + i.count, 0));
    });

    it("GET /api/security/status, /api/logs", () => {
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

    it("logs=none empties the console; backups=none empties the archives; backups=unavailable seeds the dir-problem notice (#412)", () => {
        expect(createDemoState({ logs: "none" }).logs).toEqual([]);
        const none = createDemoState({ backups: "none" });
        expect(none.backups.backups).toEqual([]);
        expect(none.backups.config.intervalHours).toBeGreaterThan(0); // the settings still render
        expect(none.backups.directoryProblem).toBeNull(); // a healthy dir carries no problem (the real server omits nulls)
        // #412: the unmounted-disk state — no archives offered, and the notice text names the configured dir
        const unavailable = createDemoState({ backups: "unavailable" });
        expect(unavailable.backups.backups).toEqual([]);
        expect(unavailable.backups.directoryProblem).toContain("does not exist");
        expect(unavailable.backups.directoryProblem).toContain(unavailable.backups.config.directory!);
        expect(createDemoState().backups.directoryProblem).toBeNull(); // the default full state is healthy too
    });

    it("backups=encrypted seeds the encryption-on state with the sealed archive shape (spec #638)", () => {
        const s = createDemoState({ backups: "encrypted" });
        expect(s.backups.config.encryption).toEqual({ enabled: true, iterations: 600000 });
        expect(s.backups.backups).toHaveLength(12);
        expect(s.backups.backups.every((b) => b.fileName.endsWith(".tar.gz.idnetenc") && b.encrypted === true)).toBe(true);
        // every other state carries the block off — the server always sends it (the UI reads a missing block as off)
        expect(createDemoState().backups.config.encryption).toEqual({ enabled: false, iterations: 600000 });
        expect(createDemoState({ backups: "none" }).backups.config.encryption).toEqual({ enabled: false, iterations: 600000 });
    });
});

describe("the demo answers the backups routes in the encrypted state (spec #638)", () => {
    it("PATCH merges the partial encryption block; POST creates a sealed archive and never stores the passphrase", () => {
        const s = createDemoState({ backups: "encrypted" });
        const [status, config] = route(s, "PATCH", new URL("http://demo/api/backups/config"), { encryption: { enabled: false } });
        expect(status).toBe(200);
        expect((config as BackupConfig).encryption).toEqual({ enabled: false, iterations: 600000 }); // the partial kept the iterations

        const s2 = createDemoState({ backups: "encrypted" });
        const [postStatus, body] = route(s2, "POST", new URL("http://demo/api/backups"), { passphrase: "demo-only-passphrase" });
        expect(postStatus).toBe(201);
        const backup = (body as { backup: BackupEntry }).backup;
        expect(backup.fileName).toMatch(/\.tar\.gz\.idnetenc$/); // the extension carries the format
        expect(backup.encrypted).toBe(true);
        expect(JSON.stringify(s2.backups)).not.toContain("demo-only-passphrase"); // the passphrase never rides the demo state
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

describe("the demo answers the server update routes (spec #461)", () => {
    const call = (s: DemoState, method: string, path: string) => route(s, method, new URL(`http://demo${path}`), {});

    it("GET answers the snapshot; check re-stamps it", () => {
        const s = createDemoState({ serverUpdate: "available" });
        expect(call(s, "GET", "/api/server/update")).toEqual([200, s.serverUpdate]);
        const [status, body] = call(s, "POST", "/api/server/update/check");
        expect(status).toBe(200);
        expect((body as { state: string }).state).toBe("update-available");
    });

    it("run mirrors the gate: 409 without an offer or capability, 202 + updating otherwise", () => {
        expect(call(createDemoState(), "POST", "/api/server/update/run")).toEqual([409, { error: "no server update available" }]);
        const blocked = createDemoState({ serverUpdate: "unavailable" });
        expect(call(blocked, "POST", "/api/server/update/run")[0]).toBe(409);
        const s = createDemoState({ serverUpdate: "available" });
        const [status, body] = call(s, "POST", "/api/server/update/run");
        expect(status).toBe(202);
        expect((body as { state: string }).state).toBe("updating");
        expect(call(s, "POST", "/api/server/update/run")).toEqual([409, { error: "an update is already being applied" }]);
    });
});

describe("the demo's built-in TLS card states (spec #640)", () => {
    const call = (s: DemoState, method: string, path: string, body: Record<string, unknown> = {}) =>
        route(s, method, new URL(`http://demo${path}`), body);

    it("defaults to the off posture; on/expired seed the serving + expiry states the captures rely on", () => {
        const off = createDemoState();
        expect(off.tls).toEqual({ enabled: false, serving: false, certPath: "/var/lib/idnet/tls/cert.pem", keyPath: "/var/lib/idnet/tls/key.pem", restartRequired: false });

        const on = createDemoState({ tls: "on" }).tls;
        expect(on.enabled).toBe(true);
        expect(on.serving).toBe(true);
        expect(on.subject).toContain("mesh-control.example-company-infrastructure.net");
        expect(Date.parse(on.notAfterUtc!)).toBeGreaterThan(Date.now()); // healthy — a future expiry

        const expired = createDemoState({ tls: "expired" }).tls;
        expect(expired.serving).toBe(true);
        expect(Date.parse(expired.notAfterUtc!)).toBeLessThan(Date.now()); // lapsed — the card's expiry-warn state
    });

    it("GET answers the view; PUT {enabled} flips it and recomputes restartRequired, answering 204", () => {
        const s = createDemoState(); // off — serving http
        expect(call(s, "GET", "/api/settings/tls")).toEqual([200, s.tls]);

        expect(call(s, "PUT", "/api/settings/tls", { enabled: true })).toEqual([204, null]);
        expect(s.tls.enabled).toBe(true);
        expect(s.tls.restartRequired).toBe(true); // saved on, still serving http → the restart notice

        expect(call(s, "PUT", "/api/settings/tls", { enabled: false })).toEqual([204, null]);
        expect(s.tls.enabled).toBe(false);
    });

    it("PUT rejects a non-boolean enabled with the endpoint's own wording", () => {
        const s = createDemoState();
        expect(call(s, "PUT", "/api/settings/tls", { enabled: "yes" })).toEqual([400, { error: "bad 'enabled' — expected true, false or null" }]);
    });

    it("PUT accepts the certPath/keyPath-only subsets the real endpoint persists, and 204s", () => {
        const s = createDemoState(); // off — the <data>/tls/ convention paths ride the view
        expect(call(s, "PUT", "/api/settings/tls", { certPath: "/srv/idnet/admin.crt" })).toEqual([204, null]);
        expect(s.tls.certPath).toBe("/srv/idnet/admin.crt");
        expect(s.tls.enabled).toBe(false); // the switch is untouched — only the given field moved
        expect(call(s, "PUT", "/api/settings/tls", { keyPath: "/srv/idnet/admin.key" })).toEqual([204, null]);
        expect(s.tls.keyPath).toBe("/srv/idnet/admin.key");
        // null/blank on a path clears it back to the convention the resolved-path view reports
        expect(call(s, "PUT", "/api/settings/tls", { certPath: null, keyPath: "  " })).toEqual([204, null]);
        expect(s.tls.certPath).toBe("/var/lib/idnet/tls/cert.pem");
        expect(s.tls.keyPath).toBe("/var/lib/idnet/tls/key.pem");
    });

    it("PUT answers the required-shape 400 for an empty/non-object body and each field's own wording, leaving the view untouched", () => {
        const s = createDemoState();
        const required = "a JSON body with 'enabled', 'certPath' and/or 'keyPath' is required";
        expect(call(s, "PUT", "/api/settings/tls", {})).toEqual([400, { error: required }]);
        expect(call(s, "PUT", "/api/settings/tls", { other: 1 })).toEqual([400, { error: required }]);
        expect(call(s, "PUT", "/api/settings/tls", ["enabled"] as unknown as Record<string, unknown>)).toEqual([400, { error: required }]);
        expect(call(s, "PUT", "/api/settings/tls", { certPath: 42 })).toEqual([400, { error: "bad 'certPath' — expected a file path or null" }]);
        expect(call(s, "PUT", "/api/settings/tls", { keyPath: true })).toEqual([400, { error: "bad 'keyPath' — expected a file path or null" }]);
        // the WHOLE body validates before a byte moves — the first offending field names itself, in the endpoint's order
        expect(call(s, "PUT", "/api/settings/tls", { enabled: 42, certPath: 42 })).toEqual([400, { error: "bad 'enabled' — expected true, false or null" }]);
        // every refusal left the view untouched (the store-untouched promise, in the demo's in-memory state)
        expect(s.tls).toEqual({ enabled: false, serving: false, certPath: "/var/lib/idnet/tls/cert.pem", keyPath: "/var/lib/idnet/tls/key.pem", restartRequired: false });
    });
});
