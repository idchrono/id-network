// Deterministic demo data for the server admin SPA (dev-only, see demo/plugin.ts). Shapes follow src/types.ts — the same wire
// the tests' src/__tests__/fakeServer.ts fakes — but the content is deliberately awkward for layout work: 30 devices filling
// every clients-table column (long names, exit/tcp badges, multi-exit traffic, revoked rows), a dozen backups with a long
// directory, four releases × five platforms, a selected-mode proxy and ~400 log lines with warn/error. Timestamps are
// offsets from the plugin's start, so relative times read the same each run.
import type { BackupsResponse, ClientRow, DownloadsResponse, DownloadsSource, LogEntryRow, MeshStatus, ProxySettings, ServerAddress } from "../src/types";
import type { SecurityStatus } from "../src/api";

export interface DemoState {
    clients: ClientRow[];
    backups: BackupsResponse;
    downloads: DownloadsResponse;
    downloadsSource: DownloadsSource; // GET /api/downloads/source — the pinned variant under IDNET_UI_DEMO_PINNED=1 (see demo/plugin.ts)
    proxy: ProxySettings;
    mesh: MeshStatus;
    address: ServerAddress;
    logs: LogEntryRow[];
    security: SecurityStatus; // the Security tab's whole state — the TOTP fixture routes below mutate it
    joinLinks: Map<string, string | null>; // token → dead reason (JoinLinks.cs words) or null = live; POST clients mints more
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
const rand = rng(20261026);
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
            transport: online ? (TCP.has(i) ? "tcp" : "udp") : null,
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
        if (i % 29 === 0) {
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

const PLATFORMS = ["windows-x64", "linux-x64", "linux-arm64", "osx-arm64", "android-arm64"];

// Plan #114 — the two GET /api/downloads/source answers the demo can serve. The announced one is the mesh default the real
// server falls back to (http://{overlayIp}:{web}/downloads/, publicUrl omitted while nothing is stored); the pinned one is
// what --public-downloads-url produces, deliberately with a DIFFERENT stored value the pin overrides so the precedence and
// the pin hint are visible. Tests import both variants; the demo picks the pinned one via createDemoState(true).
export const downloadsSourceDemo: DownloadsSource = { effectiveBaseUrl: "http://10.77.0.1:8787/downloads/", pinned: false };
export const downloadsSourcePinnedDemo: DownloadsSource = {
    publicUrl: "https://vpn.example.com/downloads/",
    effectiveBaseUrl: "https://downloads.example.com/downloads/",
    pinned: true,
};

export function createDemoState(pinnedSource = false): DemoState {
    const clients = makeClients();
    const versions = ["2026.10.26-9f8e7d", "2026.10.20-1a2b3c", "2026.09.30-7c1d2e", "2026.09.01-0b9a88"];
    return {
        clients,
        backups: {
            config: { enabled: true, intervalHours: 24, keep: 14, directory: "D:\\very-long-path\\to\\idnet-server-backups\\production-mesh-controller-frankfurt" },
            running: false,
            backups: Array.from({ length: 12 }, (_, i) => ({
                fileName: `idnet-backup-${new Date(T0 - i * 86400_000).toISOString().slice(0, 10).replace(/-/g, "")}-030000.zip`,
                createdAtUtc: ago(i * 86400 + 3600),
                sizeBytes: 48_000 + i * 1_337,
                sha256: hex(32),
            })),
        },
        downloads: {
            enabled: true,
            dir: "/var/lib/idnet-server/downloads/published-client-releases",
            versions: versions.map((version, vi) => ({
                version,
                latest: vi === 0 ? true : null,
                artifacts: PLATFORMS.filter((_, pi) => vi < 2 || pi < 3).map((platform, pi) => ({
                    platform,
                    file: `idnet-client-${version}-${platform}${platform.startsWith("windows") ? ".zip" : platform.startsWith("android") ? ".apk" : ".tar.gz"}`,
                    sha256: hex(32),
                    size: 18_000_000 + pi * 2_500_000 + vi * 100_000,
                })),
            })),
        },
        downloadsSource: pinnedSource ? downloadsSourcePinnedDemo : downloadsSourceDemo,
        proxy: {
            enabled: true,
            port: 1080,
            httpEnabled: true,
            httpPort: 8080,
            username: "mesh-proxy-user-with-a-rather-long-name",
            hasPassword: true,
            allowMode: "selected",
            allowedDevices: [1, 3, 9, 11].map((i) => clients[i].nodeIdHex ?? ""),
            status: {
                state: "listening",
                listeners: [
                    { protocol: "socks5", endpoint: "10.77.0.1:1080", activeConnections: 3 },
                    { protocol: "http", endpoint: "10.77.0.1:8080", activeConnections: 0 },
                ],
            },
        },
        mesh: { state: "up", overlayIp: "10.77.0.1", port: 51821 },
        address: { host: "mesh-control.example-company-infrastructure.net", source: "auto" },
        logs: makeLogs(),
        // #106: the two audit surfaces the demo could not render. Security starts off (the tab's 2FA-off state);
        // setup/confirm flip it through the other states. Join links: the seeded ones read from their URLs —
        // /join/demo-link-live (live shell) and /join/demo-link-expired (dead-link card); any other token is
        // "unknown" without a seed, mirroring JoinLinks.Status. POST /api/clients mints fresh live tokens.
        security: { enabled: false, hasPendingSetup: false },
        joinLinks: new Map<string, string | null>([
            ["demo-link-live", null],
            ["demo-link-expired", "expired"],
        ]),
    };
}
