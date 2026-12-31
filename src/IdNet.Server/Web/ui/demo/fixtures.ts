// Deterministic demo data for the server admin SPA (dev-only, see demo/plugin.ts). Shapes follow src/types.ts — the same wire
// the tests' src/__tests__/fakeServer.ts fakes — but the content is deliberately awkward for layout work: 30 devices filling
// every clients-table column (long names, exit/tcp badges, multi-exit traffic, revoked rows), a dozen backups with a long
// directory, the Server updates card's five states (spec #461), and ~400 log lines with warn/error. Timestamps are offsets from the plugin's start, so relative
// times read the same each run.
//
// Plan #155: the state matrix of the approved mock is switchable from the environment, so every captured state is one
// command away (see the plugin header for the variables) — devices on/off, 2FA off/pending/on,
// logs on/off, backups on/off, server update current/available/error/unavailable/updating. `dashboardFor` serves the mock's Overview: host vitals plus a 12 h
// 1-minute history sliced to the requested range (and to `since` for the store's deltas).
import type {
    BackupsResponse,
    ClientRow,
    DashboardHost,
    DashboardHostPoint,
    DashboardResponse,
    LogEntryRow,
    MeshStatus,
    ServerAddress,
    ServerUpdateResponse,
    TrafficDeviceRow,
    TempReport,
} from "../src/types";
import type { BindSettings, PublicIpSettings, SecurityStatus, TlsSettings, TrustProxySettings } from "../src/api";

export interface DemoState {
    clients: ClientRow[];
    backups: BackupsResponse;
    serverUpdate: ServerUpdateResponse; // GET /api/server/update — the Server updates card (spec #461); IDNET_UI_DEMO_SERVERUPDATE picks the state
    version: string; // GET /api/auth/status's build stamp — an install flips it to the offered build once the "restart" is over
    mesh: MeshStatus;
    address: ServerAddress;
    bind: BindSettings; // GET/PUT /api/settings/bind — the restart-required variant under IDNET_UI_DEMO_BIND=restart, bindError under =failed
    trustProxy: TrustProxySettings; // GET/PUT /api/settings/trust-proxy — env-pinned under IDNET_UI_DEMO_TRUST=env
    publicIp: PublicIpSettings; // GET/PUT /api/settings/public-ip — PUT mutates it live and swaps s.address
    tls: TlsSettings; // GET/PUT /api/settings/tls — the built-in TLS card (spec #640); IDNET_UI_DEMO_TLS picks on/off/expired
    logs: LogEntryRow[];
    temp: TempReport; // GET /api/temp — the Maintenance temporary-files card (spec #237 S4); POST /api/temp/clean zeroes it; the empty machine under IDNET_UI_DEMO_TEMP=none
    security: SecurityStatus; // the Security tab's whole state — the TOTP fixture routes below mutate it
    host: DashboardHost; // GET /api/dashboard — latest vitals + the 12 h history history
    traffic: DashboardResponse["traffic"]; // the same endpoint's per-device month pair
    joinLinks: Map<string, string | null>; // token → dead reason (JoinLinks.cs words) or null = live; POST clients mints more
    deviceLinks: Map<string, string>; // clientId → its live join token, so a rotation can mark the previous one "replaced" (#197)
}

const T0 = Date.now();
const ago = (sec: number): string => new Date(T0 - sec * 1000).toISOString();

// mulberry32 — a fixed seed keeps node ids, hashes and sizes identical on every start
function rng(seed: number): () => number {
    let a = seed;
    return () => {
        a = (a + 0x6d2b79f5) | 0;
        let t = Math.imul(a ^ (a >>> 15), 1 | a);
        t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
        return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
    };
}
let rand = rng(20261026);
// every createDemoState starts the same sequence, so two starts in one process (the tests, a restart) match
const resetRand = (): void => { rand = rng(20261026); };
export const hex = (bytes: number): string => Array.from({ length: bytes }, () => Math.floor(rand() * 256).toString(16).padStart(2, "0")).join("");

const NAMES = [
    "office-gateway-frankfurt-primary-exit-node-01",
    "alice-phone",
    "bob-laptop",
    "conference-room-display-building-b-floor-3-east-wing",
    "build-agent-07",
    "backup-exit-amsterdam-datacenter-rack-12-unit-4",
    "pixel-8-pro",
    "raspberry-pi-garage-door-controller-with-camera",
    "media-center",
    "dev-vm-ubuntu-24-04",
    "kiosk-lobby",
    "thinkpad-x1-carbon-gen-11-marketing-department",
    "printer-bridge",
    "ipad-kitchen",
    "exit-warsaw-residential-fiber",
    "ci-runner-arm64",
    "test-phone-android-15",
    "mac-mini-studio-recording-booth-left-rack",
    "sensor-hub",
    "lab-tester",
    "old-desktop-to-decommission-after-the-move-2026",
    "camera-front",
    "camera-back",
    "router-parents",
    "steam-deck",
    "workstation-gpu-render-node-a100-cluster-member-2",
    "tablet-warehouse",
    "smart-tv",
    "contractor-laptop-q3",
    "lost-phone-carol",
];
const GATEWAYS = new Set([0, 5, 14]);
// plan #213: the approval half — the seeded gateways carry the approval (device 14 shows it offline, revoke still
// offered); device 3 CLAIMS the role (gatewayClaimed) WITHOUT approval — the "gateway pending" row the toggle exists for.
const GATEWAY_PENDING = new Set([3]);
const OFFLINE = new Set([2, 7, 11, 14, 17, 20, 22, 26]);
const TCP = new Set([3, 9, 15, 24]);
const REVOKED = new Set([20, 28, 29]);

function makeClients(): ClientRow[] {
    const ids = NAMES.map(() => hex(16));
    return NAMES.map((name, i) => {
        const online = !OFFLINE.has(i) && !REVOKED.has(i);
        // several devices route through one or two exits; one entry keys an exit that is no longer a known device (short-id label)
        const exitTraffic =
            i % 3 === 1 ? { [ids[0]]: { txBytes: 1_234_567 * (i + 1), rxBytes: 98_765_432 * (i + 1) }, ...(i % 2 ? { [ids[5]]: { txBytes: 45_000 * i, rxBytes: 3_100_000 * i } } : {}) }
            : i === 6 ? { [hex(16)]: { txBytes: 512, rxBytes: 2048 } }
            : null;
        return {
            clientId: "c" + String(i + 1).padStart(3, "0"),
            name,
            nodeIdHex: ids[i],
            online,
            overlayIp: `10.77.0.${i + 2}`,
            lastSeenUtc: online ? ago(i % 5) : ago(900 + i * 5521),
            createdAtUtc: ago(86400 * (3 + i * 4)),
            revoked: REVOKED.has(i),
            clientVersion: i === 12 ? null : i % 5 === 3 ? "2026.09.30-7c1d2e" : "2026.10.20-1a2b3c",
            gateway: GATEWAYS.has(i),
            approvedGateway: GATEWAYS.has(i), // plan #213: the effective exit badge means claim && approval — seed both halves
            gatewayClaimed: GATEWAYS.has(i) || GATEWAY_PENDING.has(i), // #213: the claim the approval was given to, and the one awaiting it
            transport: online ? (TCP.has(i) ? "tcp" : "udp") : null,
            everConnected: true, // every seeded device joined at some point (#197)
            exitTraffic,
        };
    });
}

function makeLogs(): LogEntryRow[] {
    const out: LogEntryRow[] = [];
    for (let i = 0; i < 400; i++) {
        const name = NAMES[i % NAMES.length];
        let level: LogEntryRow["level"] = "info";
        let message = `presence: ${name} joined from 198.51.100.${i % 250} (udp, rtt ${10 + (i % 60)} ms)`;
        if (i === 398) {
            // plan #230: a >1 000-char sentence — wrapped continuations must align under the message column (word-wrap proof).
            // Top of the newest-first list (i near the newest) so the default capture view shows the wrap without scrolling.
            level = "warn";
            message = `route audit: ${"the exit path through the european gateway cluster crossed a reevaluated latency budget while the mesh recomputed preferred peers and the failover ranking stayed stable across the whole window ".repeat(6)}(word-wrap proof, plan #230)`;
        } else if (i === 397) {
            // plan #230: a 4 000-char whitespace-free token — the run must hard-break at the console edge, never x-scroll.
            message = `server key : ${"0123456789abcdef".repeat(250)}  (public half of the session handshake static key; hard-break proof, plan #230)`;
        } else if (i % 29 === 0) {
            level = "error";
            message = `backup: snapshot failed — IOException: The process cannot access the file 'D:\\idnet-server-data\\clients.json' because it is being used by another process`;
        } else if (i % 11 === 0) {
            level = "warn";
            message = `handshake from unknown node key ${hex(8)}… rejected (revoked or never issued) — remote 203.0.113.${i % 200}:51820`;
        }
        out.push({ tsUtc: ago((400 - i) * 9), level, message });
    }
    return out;
}


const GB = 1024 * 1024 * 1024;
const round1 = (v: number): number => Math.round(v * 10) / 10;

// The mock's Overview vitals: 34 % cpu, 6.4/16 GB RAM, no swap, 184/512 GB free, a 12 h history at 1-minute buckets.
// Anchored to T0 like every other timestamp, so the sparklines and the peaks read the same on every start.
function makeHost(): DashboardHost {
    const buckets = 12 * 60;
    const history: DashboardHostPoint[] = [];
    for (let i = buckets - 1; i >= 0; i--) {
        const wave = Math.sin(i / 9) * 7 + Math.sin(i / 23) * 4;
        const cpu = Math.max(2, 34 + wave);
        history.push({
            tsUtc: new Date(T0 - i * 60_000).toISOString(),
            cpuPct: round1(cpu),
            cpuMaxPct: round1(Math.min(99, cpu + 17)),
            ramUsedBytes: Math.round((6.4 + Math.sin(i / 17) * 0.5) * GB),
            swapUsedBytes: 0,
        });
    }
    return {
        cpuPct: 34.2,
        ramUsedBytes: Math.round(6.4 * GB),
        ramTotalBytes: 16 * GB,
        swapUsedBytes: 0,
        swapTotalBytes: 0,
        diskFreeBytes: 184 * GB,
        diskTotalBytes: 512 * GB,
        diskPath: "/var/lib/idnet",
        loadAvg: [0.42, 0.51, 0.47],
        rangeHours: 12,
        bucketSeconds: 60,
        history,
    };
}

// The device-traffic table: the mock's first devices with both month sides filled (the page shows current; the previous
// side keeps the "vs last month" numbers honest). Empty when the devices switch is off.
function makeTraffic(clients: ClientRow[]): DashboardResponse["traffic"] {
    const rows: TrafficDeviceRow[] = clients.slice(0, 6).flatMap((c, i) => {
        if (c.nodeIdHex == null) return []; // a client without a node id cannot key a traffic row
        const down = 98_000_000 + i * 240_000_000;
        const up = 12_000_000 + i * 70_000_000;
        return [{
            nodeIdHex: c.nodeIdHex,
            name: c.name,
            current: { txBytes: up, rxBytes: down, exitTxBytes: Math.round(up * 0.8), exitRxBytes: Math.round(down * 0.85) },
            previous: { txBytes: Math.round(up * 0.7), rxBytes: Math.round(down * 0.62), exitTxBytes: Math.round(up * 0.55), exitRxBytes: Math.round(down * 0.5) },
        }];
    });
    return { currentMonth: "2026-11", previousMonth: "2026-10", rows };
}

// GET /api/dashboard?range=1h|4h|12h[&since=…] — the fixture holds 12 h; slice it to the asked window and to the delta
// the store sends after its first load. Unknown ranges fall back to 12 h, like the endpoint's own clamp.
export function dashboardFor(s: DemoState, query: URLSearchParams): DashboardResponse {
    const asked = Number((query.get("range") ?? "12h").replace(/h$/, ""));
    const rangeHours = [1, 4, 12].includes(asked) ? asked : 12;
    const sinceMs = query.get("since") ? Date.parse(query.get("since") ?? "") : null;
    const cutoff = Date.now() - rangeHours * 3_600_000;
    const history = s.host.history.filter((p) => {
        const ts = Date.parse(p.tsUtc);
        return ts >= cutoff && (sinceMs == null || Number.isNaN(sinceMs) || ts > sinceMs);
    });
    return { generatedAtUtc: new Date().toISOString(), host: { ...s.host, rangeHours, history }, traffic: s.traffic };
}

// The mock's state matrix, switchable from the environment (the plugin reads IDNET_UI_DEMO_* and passes it here).
export interface DemoOptions {
    devices?: "full" | "none";
    security?: "off" | "pending" | "on";
    logs?: "full" | "none";
    backups?: "full" | "none" | "unavailable" | "encrypted"; // #412: "unavailable" seeds the dir-problem state — the configured dir is gone (unmounted disk), the Backups page shows the warn notice; spec #638: "encrypted" seeds the opt-in encryption-on state — the config's encryption block is on and the archives carry the sealed .tar.gz.idnetenc shape
    bind?: "clean" | "restart" | "failed"; // spec #236: the server-access card's bind section — "restart" seeds a saved 0.0.0.0 under a loopback socket; spec #409: "failed" seeds a saved unbindable address with bindError
    trustProxy?: "settings" | "env"; // spec #236: "env" seeds IDNET_WEB_TRUST_PROXY pinning (the card disables its controls)
    serverUpdate?: "current" | "available" | "error" | "unavailable" | "updating"; // spec #461: the Server updates card's state (default "current")
    temp?: "full" | "none"; // spec #237 S4: "none" starts the clean machine — the Maintenance temp card has nothing to clean
    exit?: "on" | "pending" | "degraded"; // spec #334: the card's exit line — "on" approved + NAT installed (default); "pending" claim advertised, `server` record unapproved; "degraded" approved but the NAT setup failed
    tls?: "on" | "off" | "expired"; // spec #640: the built-in TLS card — "on" serves https with a healthy cert (default "off"); "expired" seeds a past-expiry cert so the card's expiry warn renders
}

// What clearing the public-IP pin falls back to — the auto-detected address the demo starts with (source token from
// PublicAddress.cs: pin | http | none — "http" is the IP-echo answer a running server with egress reports).
export const DEMO_AUTO_ADDRESS: ServerAddress = { host: "mesh-control.example-company-infrastructure.net", source: "http" };

// Spec #640: the built-in TLS card's demo world — the <data>/tls/ convention under the mock's disk path, and a
// subject on the mock's domain. "on" seeds a healthy cert (180 days out); "expired" a cert that lapsed 2 days ago so
// the card's expiry warn renders; "off" (the default) seeds no certificate. Timestamps ride the offset-from-start
// convention, so the expiry reads the same on every start.
export const DEMO_TLS_CERT = "/var/lib/idnet/tls/cert.pem";
export const DEMO_TLS_KEY = "/var/lib/idnet/tls/key.pem";
const DEMO_TLS_SUBJECT = "CN=mesh-control.example-company-infrastructure.net";
const inDays = (days: number): string => new Date(T0 + days * 86_400_000).toISOString();


export function createDemoState(opts: DemoOptions = {}): DemoState {
    resetRand();
    const clients = opts.devices === "none" ? [] : makeClients();
    if (clients.length > 0)
    {
        // #197: one device that was added but never joined — the row's safe (non-destructive) regenerate state beside the
        // joined ones, so both confirmations are reviewable in the demo.
        clients.push({ clientId: "c031", name: "new-tablet", nodeIdHex: hex(16), online: false, createdAtUtc: ago(3600), everConnected: false });
    }
    return {
        clients,
        host: makeHost(),
        traffic: makeTraffic(clients),
        backups: {
            config: {
                enabled: true,
                intervalHours: 24,
                keep: 14,
                directory: "D:\\very-long-path\\to\\idnet-server-backups\\production-mesh-controller-frankfurt",
                // spec #638: the opt-in encryption setting — the server always sends the block; the "encrypted"
                // state seeds it on (the card's toggle + the create-only passphrase field render), every other
                // state carries it off.
                encryption: opts.backups === "encrypted" ? { enabled: true, iterations: 600000 } : { enabled: false, iterations: 600000 },
            },
            running: false,
            backups:
                opts.backups === "none" || opts.backups === "unavailable"
                    ? []
                    : Array.from({ length: 12 }, (_, i) => ({
                          fileName: `idnet-backup-${new Date(T0 - i * 86400_000).toISOString().slice(0, 10).replace(/-/g, "")}-030000${opts.backups === "encrypted" ? ".tar.gz.idnetenc" : ".zip"}`,
                          createdAtUtc: ago(i * 86400 + 3600),
                          sizeBytes: 48_000 + i * 1_337,
                          sha256: hex(32),
                          // spec #638: the sealed state's rows carry the manifest's format bit (the plaintext
                          // rows keep the mock's historical shape — the optional field reads false)
                          ...(opts.backups === "encrypted" && { encrypted: true }),
                      })),
            // #412: the wire's directoryProblem — null while the dir is fine (the real server omits nulls; the type
            // keeps it optional), the operator text for "unavailable": the configured dir is gone (unmounted disk),
            // worded like BackupService.DirectoryProblemLocked's "does not exist" case.
            directoryProblem:
                opts.backups === "unavailable"
                    ? "D:\\very-long-path\\to\\idnet-server-backups\\production-mesh-controller-frankfurt does not exist — mount the disk, or save the directory again to create it"
                    : null,
        },
        // spec #334: the embedded node's exit role. Default "on" = the shipped posture once the `server` record is
        // approved in Devices; "pending" is the fresh install (claim advertised, approval outstanding — the card says
        // what to do); "degraded" keeps the approval and folds the NAT setup failure reason into the line.
        mesh:
            opts.exit === "pending"
                ? { state: "up", overlayIp: "10.77.0.1", port: 51821, gateway: false, exitNat: { ok: true } }
                : opts.exit === "degraded"
                  ? { state: "up", overlayIp: "10.77.0.1", port: 51821, gateway: true, exitNat: { ok: false, reason: "iptables not found — forwarding + MASQUERADE could not be installed" } }
                  : { state: "up", overlayIp: "10.77.0.1", port: 51821, gateway: true, exitNat: { ok: true } },
        address: { ...DEMO_AUTO_ADDRESS }, // the effective public address; PUT /api/settings/public-ip swaps it live
        // spec #236 task 04: the server-access card's three sections. Defaults: loopback bind already in effect, a
        // settings-saved trust list, no pin. IDNET_UI_DEMO_BIND=restart seeds the "0.0.0.0 saved, still on 127.0.0.1"
        // state; =failed seeds a saved address this host could not bind, loopback serving and bindError set (spec #409);
        // IDNET_UI_DEMO_TRUST=env seeds the IDNET_WEB_TRUST_PROXY pin whose list the card cannot edit.
        bind:
            opts.bind === "restart"
                ? { host: "0.0.0.0", effectiveHost: "127.0.0.1", restartRequired: true }
                : opts.bind === "failed"
                  ? { host: "192.0.2.1", effectiveHost: "127.0.0.1", restartRequired: true, bindError: "Cannot assign requested address" }
                  : { host: "127.0.0.1", effectiveHost: "127.0.0.1", restartRequired: false },
        trustProxy:
            opts.trustProxy === "env"
                ? { entries: ["172.17.0.0/16", "172.18.0.1"], source: "env" }
                : { entries: ["10.77.0.0/24", "127.0.0.1"], source: "settings" },
        publicIp: { ip: null, source: "default" },
        // spec #640: the built-in TLS card. Default "off" (the shipped posture — plain http); "on" serves https with a
        // healthy cert; "expired" seeds a past-expiry cert so the card's expiry warn renders (the real server fails
        // closed at the NEXT start over such a pair — the fixture shows the card's expired state for review).
        tls:
            opts.tls === "on"
                ? { enabled: true, serving: true, certPath: DEMO_TLS_CERT, keyPath: DEMO_TLS_KEY, subject: DEMO_TLS_SUBJECT, notAfterUtc: inDays(180), restartRequired: false }
                : opts.tls === "expired"
                  ? { enabled: true, serving: true, certPath: DEMO_TLS_CERT, keyPath: DEMO_TLS_KEY, subject: DEMO_TLS_SUBJECT, notAfterUtc: inDays(-2), restartRequired: false }
                  : { enabled: false, serving: false, certPath: DEMO_TLS_CERT, keyPath: DEMO_TLS_KEY, restartRequired: false },
        logs: opts.logs === "none" ? [] : makeLogs(),
        // spec #237 S4: the Maintenance temp card's debris classes — the two the server declares since spec #461 removed
        // release hosting. IDNET_UI_DEMO_TEMP=none starts the clean machine: an empty card with nothing to clean.
        // POST /api/temp/clean zeroes the state live (plugin.ts).
        temp:
            opts.temp === "none"
                ? { totalBytes: 0, totalCount: 0, items: [] }
                : {
                      totalBytes: 12_607_488,
                      totalCount: 3,
                      items: [
                          { id: "backup-part", label: "crashed backup writes", root: "/var/lib/idnet-server/backups", bytes: 12_582_912, count: 1 },
                          { id: "data-tmp", label: "abandoned data writes", root: "/var/lib/idnet-server", bytes: 24_576, count: 2 },
                      ],
                  },
        // #106: the two audit surfaces the demo could not render. Security starts off (the tab's 2FA-off state);
        // setup/confirm flip it through the other states, and IDNET_UI_DEMO_SECURITY=pending|on seeds the other two.
        // Join links: the seeded ones read from their URLs — /join/demo-link-live (live shell) and
        // /join/demo-link-expired (dead-link card); any other token is "unknown" without a seed, mirroring
        // JoinLinks.Status. POST /api/clients mints fresh live tokens.
        security:
            opts.security === "pending"
                ? { enabled: false, hasPendingSetup: true }
                : opts.security === "on"
                  ? { enabled: true, hasPendingSetup: false }
                  : { enabled: false, hasPendingSetup: false },
        joinLinks: new Map<string, string | null>([
            ["demo-link-live", null],
            ["demo-link-expired", "expired"],
            ["demo-device-link", null], // c003's live device link — a rotation marks it "replaced" (#197)
        ]),
        deviceLinks: new Map<string, string>([["c003", "demo-device-link"]]),
        serverUpdate: demoServerUpdate(opts.serverUpdate ?? "current"),
        version: DEMO_SERVER_VERSION,
    };
}

// Spec #461 — the Server updates card's states, one per IDNET_UI_DEMO_SERVERUPDATE value. Stamps are the release shape
// (YYYY.MM.DD.HHMM); the check time rides the offset-from-start convention so "last check 4 min ago" reads the same on
// every start. "unavailable" is an offer the process cannot install (the pre-#461 `idnet` unit), with the reason the
// server words; "updating" is the moment after the press — the demo flips the build stamp a few seconds later (plugin.ts).
export const DEMO_SERVER_VERSION = "2026.11.12.0930";
export const DEMO_SERVER_OFFER = "2026.12.01.1415";
export const DEMO_IDNET_REASON = "the service runs as `idnet` — re-run `install-service --force` with your install flags (it now runs as root by default) to enable updates from this page";

export function demoServerUpdate(state: NonNullable<DemoOptions["serverUpdate"]>): ServerUpdateResponse {
    const checked = { atUtc: ago(240) };
    const base = { currentVersion: DEMO_SERVER_VERSION, canInstall: true };
    switch (state) {
        case "available":
            return { ...base, latestVersion: DEMO_SERVER_OFFER, state: "update-available", version: DEMO_SERVER_OFFER, lastCheck: { ...checked, outcome: "ok", detail: DEMO_SERVER_OFFER } };
        case "error":
            return {
                ...base,
                latestVersion: DEMO_SERVER_OFFER,
                state: "error",
                error: `download failed: sha256 mismatch — expected 9f2c4e1a… (from the signed manifest) but got 0b7d33e5…; the file was discarded — the installed server was not changed`,
                version: DEMO_SERVER_OFFER,
                lastCheck: { ...checked, outcome: "ok", detail: DEMO_SERVER_OFFER },
            };
        case "unavailable":
            return { ...base, canInstall: false, installUnavailable: DEMO_IDNET_REASON, latestVersion: DEMO_SERVER_OFFER, state: "update-available", version: DEMO_SERVER_OFFER, lastCheck: { ...checked, outcome: "ok", detail: DEMO_SERVER_OFFER } };
        case "updating":
            return { ...base, latestVersion: DEMO_SERVER_OFFER, state: "updating", lastCheck: { ...checked, outcome: "ok", detail: DEMO_SERVER_OFFER } };
        default:
            return { ...base, latestVersion: DEMO_SERVER_VERSION, state: "up-to-date", lastCheck: { ...checked, outcome: "not-newer", detail: DEMO_SERVER_VERSION } };
    }
}
