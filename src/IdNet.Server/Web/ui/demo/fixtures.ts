// Deterministic demo data for the server admin SPA (dev-only, see demo/plugin.ts). Shapes follow src/types.ts — the same wire
// the tests' src/__tests__/fakeServer.ts fakes — but the content is deliberately awkward for layout work: 30 devices filling
// every clients-table column (long names, exit/tcp badges, multi-exit traffic, revoked rows), a dozen backups with a long
// directory, four releases × five platforms (the latest also carrying the two server-* artifacts of spec #234), a
// selected-mode proxy and ~400 log lines with warn/error. Timestamps are offsets from the plugin's start, so relative
// times read the same each run.
//
// Plan #155: the state matrix of the approved mock is switchable from the environment, so every captured state is one
// command away (see the plugin header for the variables) — devices on/off, 2FA off/pending/on, proxies off/socks/both,
// logs on/off, releases on/off, backups on/off. `dashboardFor` serves the mock's Overview: host vitals plus a 12 h
// 1-minute history sliced to the requested range (and to `since` for the store's deltas).
import type {
    BackupsResponse,
    ClientRow,
    DashboardHost,
    DashboardHostPoint,
    DashboardResponse,
    DownloadsResponse,
    DownloadsSource,
    LogEntryRow,
    MeshStatus,
    ProxySettings,
    ServerAddress,
    TlsStatus,
    TrafficDeviceRow,
} from "../src/types";
import type { BindSettings, PublicIpSettings, SecurityStatus, TrustProxySettings } from "../src/api";
import { isContactEmail, normalizeTlsDomain, TLS_DOMAIN_HINT, TLS_EMAIL_HINT } from "../src/tls";

export interface DemoState {
    clients: ClientRow[];
    backups: BackupsResponse;
    downloads: DownloadsResponse;
    downloadsSource: DownloadsSource; // GET /api/downloads/source — the pinned variant under IDNET_UI_DEMO_PINNED=1 (see demo/plugin.ts)
    proxy: ProxySettings;
    mesh: MeshStatus;
    address: ServerAddress;
    bind: BindSettings; // GET/PUT /api/settings/bind — the restart-required variant under IDNET_UI_DEMO_BIND=restart
    trustProxy: TrustProxySettings; // GET/PUT /api/settings/trust-proxy — env-pinned under IDNET_UI_DEMO_TRUST=env
    publicIp: PublicIpSettings; // GET/PUT /api/settings/public-ip — PUT mutates it live and swaps s.address
    logs: LogEntryRow[];
    security: SecurityStatus; // the Security tab's whole state — the TOTP fixture routes below mutate it
    tls: TlsSeed; // spec #233 — the TLS card's state; the GET view embeds the downloads block live (tlsViewOf)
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
        } else if (i % 7 === 0) {
            message = `proxy: socks5 ${name} → video-edge-cache-eu-west.streaming-provider-example.com:443 closed after ${i * 3} s`;
        }
        out.push({ tsUtc: ago((400 - i) * 9), level, message });
    }
    return out;
}

// The REAL wire keys — the platform values ReleasePublisher.PlatformOf writes into manifest.json (win-x64/android, not
// invented ones), so the demo tables, the "your device" chip matching and the spec #234 server-* rows all read like production.
const PLATFORMS = ["win-x64", "linux-x64", "linux-arm64", "osx-arm64", "android"];

// Spec #234 — the server binaries ride the SAME release train under the `server-*` platform keys, with the canonical
// names ReleasePublisher.ArtifactNames accepts. Only the latest release carries them (older ones stayed client-only), so
// the public downloads page renders the server rows inside the lead release and the admin table shows the names too.
const SERVER_ARTIFACTS = [
    { platform: "server-linux-x64", file: "idnet-server-linux-x64", size: 64_500_000 },
    { platform: "server-linux-arm64", file: "idnet-server-linux-arm64", size: 61_200_000 },
];

// Plan #114 — the two GET /api/downloads/source answers the demo can serve. The announced one is the mesh default the real
// server falls back to (http://{overlayIp}:{web}/downloads/, publicUrl omitted while nothing is stored); the pinned one is
// what --public-url produces, deliberately with a DIFFERENT stored value the pin overrides so the precedence and
// the pin hint are visible. Tests import both variants; the demo picks the pinned one via createDemoState(true).
export const downloadsSourceDemo: DownloadsSource = { effectiveBaseUrl: "http://10.77.0.1:8787/downloads/", pinned: false };
export const downloadsSourcePinnedDemo: DownloadsSource = {
    publicUrl: "https://vpn.example.com/downloads/",
    effectiveBaseUrl: "https://downloads.example.com/downloads/",
    pinned: true,
};

// Spec #233 — the TLS card's fixture matrix. The seed is the TlsStatus minus the read-only `downloads` block, which
// tlsViewOf embeds LIVE from s.downloads + s.downloadsSource (so after the follow flow moves the source, the card's
// block moves with it, like the real endpoint). IDNET_UI_DEMO_TLS switches the seeded state; PUT /api/tls and
// POST /api/tls/renew walk the LIVE state through the transitions the plugin scripts (issuing → issued after 4 s),
// mirroring TlsEndpoints' merge + validation so a demo save behaves like the server.
export type TlsDemoState = "off" | "issuing" | "issued" | "error" | "pinned";

export interface TlsSeed {
    enabled: boolean;
    domain: string;
    email: string | null;
    pinnedByFlag: boolean;
    state: TlsStatus["state"];
    issuer?: string | null;
    notAfter?: string | null;
    error?: string | null;
    remediation?: string | null;
}

export const TLS_DOMAIN = "vpn.example.com"; // deliberately the same host the downloads pin demo names, so the follow copy reads naturally
export const TLS_ISSUER = "R13 (Let's Encrypt)";
const TLS_ERROR = `order for ${TLS_DOMAIN} failed: the CA could not reach this server on :80 to answer the HTTP-01 challenge — the domain must resolve to the public address and :80 must be reachable through the firewall`;
const TLS_REMEDIATION = "point the domain at this server's public address and open :80 and :443 (ufw: allow 80,443/tcp); the admin ui on loopback keeps serving either way — press retry once fixed";

function makeTls(tls: TlsDemoState): TlsSeed {
    switch (tls) {
        case "off":
            return { enabled: false, domain: "", email: null, pinnedByFlag: false, state: "disabled" };
        case "issuing":
            return { enabled: true, domain: TLS_DOMAIN, email: "ops@example.com", pinnedByFlag: false, state: "issuing" };
        case "error":
            return { enabled: true, domain: TLS_DOMAIN, email: "ops@example.com", pinnedByFlag: false, state: "error", error: TLS_ERROR, remediation: TLS_REMEDIATION };
        case "pinned":
            return { enabled: true, domain: "tls.pinned.example.com", email: "ops@example.com", pinnedByFlag: true, state: "issued", issuer: TLS_ISSUER, notAfter: new Date(T0 + 61 * 86_400_000).toISOString() };
        default:
            return { enabled: true, domain: TLS_DOMAIN, email: "ops@example.com", pinnedByFlag: false, state: "issued", issuer: TLS_ISSUER, notAfter: new Date(T0 + 61 * 86_400_000).toISOString() };
    }
}

// The GET /api/tls body: the seed plus the live downloads block (enabled, pinned, effective root) the endpoint embeds
// for the card's follow/disable warnings — derived, so PUT /api/downloads/source moves both together.
export function tlsViewOf(s: DemoState): TlsStatus {
    return {
        ...s.tls,
        downloads: {
            enabled: s.downloads.enabled,
            pinned: s.downloadsSource.pinned,
            ...(s.downloadsSource.effectiveBaseUrl ? { effectiveBaseUrl: s.downloadsSource.effectiveBaseUrl } : {}),
        },
    };
}

// The SSE `tls` payload for the seed's current state — exactly TlsEndpoints.StatePayload (state's half, nulls omitted).
export function tlsEventOf(tls: TlsSeed): Record<string, unknown> {
    return {
        state: tls.state,
        ...(tls.state === "issuing" && { domain: tls.domain }),
        ...(tls.state === "issued" && { domain: tls.domain, issuer: tls.issuer, notAfter: tls.notAfter }),
        ...(tls.state === "error" && { error: tls.error, remediation: tls.remediation }),
    };
}

// PUT /api/tls over the live seed, request-for-request like TlsEndpoints: pinned answers 400 and changes nothing;
// the merged result is validated before anything is stored; enabling starts the order (issuing), disabling stops it.
// Returns the error to answer with, or null once the seed moved (the caller answers tlsViewOf + emits the SSE frame).
export function tlsApplyPut(s: DemoState, body: Record<string, unknown>): [status: number, error: string] | null {
    if (s.tls.pinnedByFlag) {
        return [400, `the built-in TLS is pinned by --tls-domain / IDNET_TLS_DOMAIN (domain ${s.tls.domain}) — it is read-only while pinned; drop the pin to manage TLS here`];
    }
    const rawDomain = body.domain != null ? String(body.domain).trim() : null;
    const rawEmail = body.email != null ? String(body.email).trim() : null;
    if (rawDomain !== null && rawDomain !== "" && normalizeTlsDomain(rawDomain) === null) return [400, `domain must be ${TLS_DOMAIN_HINT}, got "${rawDomain}"`];
    if (rawEmail !== null && rawEmail !== "" && !isContactEmail(rawEmail)) return [400, `email must be ${TLS_EMAIL_HINT}, got "${rawEmail}"`];
    const domain = rawDomain !== null ? normalizeTlsDomain(rawDomain) ?? "" : s.tls.domain;
    const email = rawEmail !== null ? rawEmail : s.tls.email;
    const enabled = body.enabled != null ? body.enabled === true : s.tls.enabled;
    if (enabled && !domain) return [400, `domain is required to enable TLS — it must be ${TLS_DOMAIN_HINT}`];
    if (enabled && !isContactEmail(email)) return [400, `email is required to enable TLS — Let's Encrypt uses it as the account contact (${TLS_EMAIL_HINT})`];
    const restarts = enabled && (!s.tls.enabled || domain !== s.tls.domain);
    s.tls = enabled
        ? restarts
            ? { enabled: true, domain, email, pinnedByFlag: false, state: "issuing" }
            : { ...s.tls, enabled: true, domain, email }
        : { enabled: false, domain, email, pinnedByFlag: false, state: "disabled" };
    return null;
}

// POST /api/tls/renew — 409 while off (the endpoint's own wording), otherwise the loop restarts now: issuing, then
// the plugin's scripted transition to issued.
export function tlsApplyRenew(s: DemoState): [status: number, error: string] | null {
    if (s.tls.state === "disabled") return [409, "the built-in TLS is off — enable it first (the TLS card, or --tls-domain DOMAIN --tls-email EMAIL)"];
    if (!s.tls.domain) return [409, "the built-in TLS has no domain to renew — save one in the TLS card first"];
    s.tls = { ...s.tls, enabled: true, state: "issuing", issuer: null, notAfter: null, error: null, remediation: null };
    return null;
}

// The scripted issue completion (the plugin schedules this 4 s after an order started): a fresh 61-day certificate,
// relative to the moment the order started, so every scripted demo reads the same.
export function tlsFinishOrder(s: DemoState): void {
    if (s.tls.state !== "issuing") return;
    s.tls = { ...s.tls, state: "issued", issuer: TLS_ISSUER, notAfter: new Date(Date.now() + 61 * 86_400_000).toISOString(), error: null, remediation: null };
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
    pinnedSource?: boolean;
    devices?: "full" | "none";
    security?: "off" | "pending" | "on";
    proxy?: "off" | "socks" | "both";
    logs?: "full" | "none";
    releases?: "full" | "none";
    backups?: "full" | "none";
    bind?: "clean" | "restart"; // spec #236: the server-access card's bind section — "restart" seeds a saved 0.0.0.0 under a loopback socket
    trustProxy?: "settings" | "env"; // spec #236: "env" seeds IDNET_WEB_TRUST_PROXY pinning (the card disables its controls)
    downloads?: "on" | "off"; // spec #236: "off" starts with the endpoint switch off — empty card, 503 source route
    tls?: TlsDemoState; // spec #233 — IDNET_UI_DEMO_TLS=off|issuing|issued|error|pinned
}

// What clearing the public-IP pin falls back to — the auto-detected address the demo starts with (source token from
// PublicAddress.cs: pin | http | observed | none — "observed" is the UDP-source answer a running server reports).
export const DEMO_AUTO_ADDRESS: ServerAddress = { host: "mesh-control.example-company-infrastructure.net", source: "observed" };

// spec #236 task 02: the undeleted report — paths a best-effort delete could not remove, seeded deliberately long so
// the DownloadsPage warn line is layout-proven at both widths.
export const DEMO_UNDELETED = [
    "/var/lib/idnet-server/downloads/published-client-releases/2026.08.14-5c4d3e/idnet-client-2026.08.14-5c4d3e-linux-arm64.tar.gz",
    "/var/lib/idnet-server/downloads/published-client-releases/.staging-2026.09.01-0b9a88/partial-upload",
];

export function createDemoState(opts: DemoOptions = {}): DemoState {
    resetRand();
    const clients = opts.devices === "none" ? [] : makeClients();
    if (clients.length > 0)
    {
        // #197: one device that was added but never joined — the row's safe (non-destructive) regenerate state beside the
        // joined ones, so both confirmations are reviewable in the demo.
        clients.push({ clientId: "c031", name: "new-tablet", nodeIdHex: hex(16), online: false, createdAtUtc: ago(3600), everConnected: false });
    }
    const versions = ["2026.10.26-9f8e7d", "2026.10.20-1a2b3c", "2026.09.30-7c1d2e", "2026.09.01-0b9a88"];
    const proxyMode = opts.proxy ?? "both";
    const proxy: ProxySettings =
        proxyMode === "off"
            ? { enabled: false, port: 1080, httpEnabled: false, httpPort: 8080, username: null, hasPassword: false, allowMode: "all", allowedDevices: [], status: { state: "stopped", listeners: [] } }
            : {
                  enabled: true,
                  port: 1080,
                  httpEnabled: proxyMode === "both",
                  httpPort: 8080,
                  username: "mesh-proxy-user-with-a-rather-long-name",
                  hasPassword: true,
                  allowMode: proxyMode === "both" ? "selected" : "all",
                  allowedDevices: proxyMode === "both" ? [1, 3, 9, 11].map((i) => clients[i]?.nodeIdHex).filter((id): id is string => id != null) : [],
                  status: {
                      state: "listening",
                      listeners: [
                          { protocol: "socks5", endpoint: "10.77.0.1:1080", activeConnections: 3 },
                          ...(proxyMode === "both" ? [{ protocol: "http" as const, endpoint: "10.77.0.1:8080", activeConnections: 0 }] : []),
                      ],
                  },
              };
    return {
        clients,
        host: makeHost(),
        traffic: makeTraffic(clients),
        backups: {
            config: { enabled: true, intervalHours: 24, keep: 14, directory: "D:\\very-long-path\\to\\idnet-server-backups\\production-mesh-controller-frankfurt" },
            running: false,
            backups:
                opts.backups === "none"
                    ? []
                    : Array.from({ length: 12 }, (_, i) => ({
                          fileName: `idnet-backup-${new Date(T0 - i * 86400_000).toISOString().slice(0, 10).replace(/-/g, "")}-030000.zip`,
                          createdAtUtc: ago(i * 86400 + 3600),
                          sizeBytes: 48_000 + i * 1_337,
                          sha256: hex(32),
                      })),
        },
        downloads: {
            enabled: opts.downloads !== "off",
            dir: "/var/lib/idnet-server/downloads/published-client-releases",
            versions:
                opts.releases === "none" || opts.downloads === "off" // a disabled endpoint answers an empty card, like DownloadsEndpoints does
                    ? []
                    : versions.map((version, vi) => ({
                          version,
                          latest: vi === 0 ? true : null,
                          artifacts: [
                              ...PLATFORMS.filter((_, pi) => vi < 2 || pi < 3).map((platform, pi) => ({
                                  platform,
                                  file: `idnet-client-${version}-${platform}${platform === "win-x64" ? ".zip" : platform === "android" ? ".apk" : ".tar.gz"}`,
                                  sha256: hex(32),
                                  size: 18_000_000 + pi * 2_500_000 + vi * 100_000,
                              })),
                              // spec #234: the lead release also publishes the server binaries (server-* keys, canonical names)
                              ...(vi === 0 ? SERVER_ARTIFACTS.map(({ platform, file, size }) => ({ platform, file, sha256: hex(32), size })) : []),
                          ],
                      })),
            // the mock's "staging leftovers" notice: an interrupted upload that is not published
            ...(opts.releases === "none" || opts.downloads === "off" ? { staging: [] } : { staging: [{ version: versions[0], sizeBytes: 184 * 1024 * 1024 }] }),
            undeleted: DEMO_UNDELETED, // spec #236: the manual-cleanup report renders in both states — cleanup debris is not served-only
        },
        downloadsSource: opts.pinnedSource ? downloadsSourcePinnedDemo : downloadsSourceDemo,
        tls: makeTls(opts.tls ?? "issued"),
        proxy,
        mesh: { state: "up", overlayIp: "10.77.0.1", port: 51821 },
        address: { ...DEMO_AUTO_ADDRESS }, // the effective public address; PUT /api/settings/public-ip swaps it live
        // spec #236 task 04: the server-access card's three sections. Defaults: loopback bind already in effect, a
        // settings-saved trust list, no pin. IDNET_UI_DEMO_BIND=restart seeds the "0.0.0.0 saved, still on 127.0.0.1"
        // state; IDNET_UI_DEMO_TRUST=env seeds the IDNET_WEB_TRUST_PROXY pin whose list the card cannot edit.
        bind:
            opts.bind === "restart"
                ? { host: "0.0.0.0", effectiveHost: "127.0.0.1", restartRequired: true }
                : { host: "127.0.0.1", effectiveHost: "127.0.0.1", restartRequired: false },
        trustProxy:
            opts.trustProxy === "env"
                ? { entries: ["172.17.0.0/16", "172.18.0.1"], source: "env" }
                : { entries: ["10.77.0.0/24", "127.0.0.1"], source: "settings" },
        publicIp: { ip: null, source: "default" },
        logs: opts.logs === "none" ? [] : makeLogs(),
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
    };
}
