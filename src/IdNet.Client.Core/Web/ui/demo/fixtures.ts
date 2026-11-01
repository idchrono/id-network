// Deterministic demo data for the client SPA (dev-only, see demo/plugin.ts). Shapes follow src/types.ts — the same wire
// the tests' src/__tests__/fakeServer.ts fakes — but the content is deliberately awkward for layout work: 40+ char
// names, 28 peers (online/offline/blocked), 3 exit-rule groups with 13 rules, 3 app groups (one "not chosen"),
// captured-domain families, a pending update, ~300 log lines with warn/error. Timestamps are offsets from the plugin's
// start, so relative times read the same each run. The host the demo pretends to be is picked by DEMO_PLATFORMS.
import type {
  AccessRule,
  AppEntry,
  CapturedDomain,
  DropEntry,
  PeerInfo,
  PlatformInfo,
  PortForward,
  Profile,
  RoutingResponse,
  StateFrame,
  StatsFrame,
  UpdateResponse,
  WireAppGroup,
} from "../src/types";

export interface DemoLogEntry {
  tsUtc: string;
  level: "debug" | "info" | "warn" | "error";
  message: string;
}

export interface DemoState {
  st: StateFrame;
  profiles: Profile[];
  activeId: string | null;
  routing: RoutingResponse;
  apps: AppEntry[]; // GET /api/apps — answered only while st.platform.apps (404 elsewhere, like a host without an app inventory)
  accessRules: AccessRule[];
  portForwards: PortForward[];
  domains: CapturedDomain[];
  update: UpdateResponse;
  logs: DemoLogEntry[];
}

// The hosts the demo can pretend to be (`IDNET_UI_DEMO_PLATFORM=<key> npm run dev:demo`, default linux) — the Traffic rules sub-tab's
// capability-gated states (plan traffic-rules-app-groups): linux (cgroup v2: app groups + a node per group), android (10+: app groups +
// nodes, domain rules inert), android9 (app groups without nodes), macos (plan macos-app-groups: bundle ids + CLI tools by path, nodes per
// group, "this device" disabled with its reason until the reflection ships), linux-v1 and windows (no app list: the section is inactive).
export const DEMO_PLATFORMS: Record<string, PlatformInfo> = {
  linux: { name: "Linux", localExit: true, apps: true, appExitNodes: true },
  "linux-v1": { name: "Linux", localExit: true, apps: false, appsReason: "per-app routing needs cgroup v2 (this host mounts cgroup v1)", appExitNodes: false },
  android: { name: "Android", localExit: false, localExitReason: "VpnService routes are fixed at connect", apps: true, appExitNodes: true },
  android9: {
    name: "Android",
    localExit: false,
    localExitReason: "VpnService routes are fixed at connect",
    apps: true,
    appExitNodes: false,
    appExitNodesReason: "choosing an exit node per app needs Android 10 or newer",
  },
  macos: {
    name: "macOS",
    localExit: true,
    apps: true,
    appExitNodes: true,
    appLocal: false,
    appLocalReason: "this device for app groups on macOS is awaiting verification on macOS 26",
    appPaths: true,
  },
  windows: { name: "Windows", localExit: true, appExitNodes: false },
};

// The app inventory per kind of host: Linux application-menu entries (.desktop ids), Android launchable packages or macOS .app bundles
// (bundle ids) — long labels on purpose.
const LINUX_APPS: AppEntry[] = [
  ["Firefox Web Browser", "firefox.desktop"],
  ["Chromium", "chromium.desktop"],
  ["Telegram Desktop", "org.telegram.desktop.desktop"],
  ["Steam", "steam.desktop"],
  ["Visual Studio Code — Insiders Edition with a very long application name", "code-insiders.desktop"],
  ["Thunderbird Mail", "thunderbird.desktop"],
  ["VLC media player", "vlc.desktop"],
  ["Spotify", "com.spotify.Client.desktop"],
].map(([label, pkg]) => ({ label, package: pkg }));
const ANDROID_APPS: AppEntry[] = [
  ["Chrome", "com.android.chrome"],
  ["Firefox", "org.mozilla.firefox"],
  ["Telegram", "org.telegram.messenger"],
  ["YouTube", "com.google.android.youtube"],
  ["Banking app of a regional bank with a remarkably long launcher label", "pl.example.bank.mobile.retail"],
  ["Spotify", "com.spotify.music"],
].map(([label, pkg]) => ({ label, package: pkg }));
const MAC_APPS: AppEntry[] = [
  ["Safari", "com.apple.Safari"],
  ["Google Chrome", "com.google.Chrome"],
  ["Telegram", "ru.keepcoder.Telegram"],
  ["Steam", "com.valvesoftware.steam"],
  ["Visual Studio Code — Insiders Edition with a very long application name", "com.microsoft.VSCodeInsiders"],
  ["Mail", "com.apple.mail"],
  ["VLC", "org.videolan.vlc"],
  ["Spotify", "com.spotify.client"],
].map(([label, pkg]) => ({ label, package: pkg }));

const T0 = Date.now();
const ago = (sec: number): string => new Date(T0 - sec * 1000).toISOString();

// mulberry32 — a fixed seed keeps node ids, sizes and counters identical on every start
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
const hex = (bytes: number): string => Array.from({ length: bytes }, () => Math.floor(rand() * 256).toString(16).padStart(2, "0")).join("");

// The engine's suggested-pattern form: the name itself + any subdomain.
export const pat = (domain: string): string => "(?:^|\\.)" + domain.replace(/\./g, "\\.") + "$";

const PEER_NAMES = [
  "office-gateway-frankfurt-primary-exit-node-01",
  "home-nas",
  "laptop-dmitry",
  "conference-room-display-building-b-floor-3-east-wing",
  "build-agent-07",
  "pixel-8-pro",
  "raspberry-pi-garage-door-controller-with-camera-and-sensors",
  "media-center",
  "backup-exit-amsterdam-datacenter-rack-12-unit-4",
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
];
const GATEWAYS: Record<number, string[]> = { 0: ["192.168.10.0/24", "10.200.0.0/16"], 8: ["172.20.0.0/14"], 14: ["192.168.88.0/24"] };
const OFFLINE = new Set([2, 5, 11, 14, 17, 20, 22, 26]); // incl. the Warsaw exit — rules keep pointing at it while it is away

function makePeers(): PeerInfo[] {
  return PEER_NAMES.map((name, i) => ({
    nodeId: hex(16),
    name,
    overlayIp: `10.77.0.${i + 2}`,
    dnsName: `${name}.mesh.idnet`,
    lanSubnets: GATEWAYS[i] ?? null,
    online: !OFFLINE.has(i),
    lastSeenUtc: OFFLINE.has(i) ? ago(600 + i * 2377) : ago(i % 4),
    gateway: i in GATEWAYS,
    version: i % 5 === 3 ? "2026.09.30-7c1d2e" : "2026.10.20-1a2b3c",
  }));
}

function makeCaptured(): CapturedDomain[] {
  const fam: [string, string[]][] = [
    ["googlevideo.com", ["rr1---sn-4g5e6nzz.googlevideo.com", "rr4---sn-ab5l6nrz.googlevideo.com", "rr2---sn-q4fl6n6s.googlevideo.com"]],
    [
      "example-content-delivery-network-provider.net",
      ["assets-eu-west-1-production.static.example-content-delivery-network-provider.net", "img-cache-07.example-content-delivery-network-provider.net"],
    ],
    ["github.com", ["github.com", "api.github.com", "codeload.github.com", "objects-origin.githubusercontent-mirror.github.com"]],
    ["some-vendor-telemetry.io", ["telemetry.some-vendor-telemetry.io"]],
    ["bbc.co.uk", ["www.bbc.co.uk", "session.bbc.co.uk"]],
  ];
  const out: CapturedDomain[] = [];
  let n = 0;
  for (const [group, members] of fam)
    for (const domain of members) {
      n++;
      out.push({
        domain,
        count: 3 + ((n * 37) % 410),
        firstSeenUtc: ago(3600 + n * 611),
        lastSeenUtc: ago(n * 13),
        suggestedPattern: pat(domain),
        domainGroup: group,
        groupSuggestedPattern: pat(group),
      });
    }
  return out.sort((a, b) => (a.lastSeenUtc < b.lastSeenUtc ? 1 : -1)); // newest first, like the server
}

function makeLogs(peers: PeerInfo[]): DemoLogEntry[] {
  const out: DemoLogEntry[] = [];
  for (let i = 0; i < 300; i++) {
    const p = peers[i % peers.length];
    let level: DemoLogEntry["level"] = "info";
    let message = `peer ${p.name} (${p.overlayIp}) handshake ok, rtt ${12 + (i % 40)} ms`;
    if (i % 23 === 0) {
      level = "error";
      message = `session to ${p.name} failed: control link timeout after 15000 ms (attempt ${1 + (i % 4)}), reconnecting with backoff 4 s — udp 203.0.113.77:51820 unreachable`;
    } else if (i % 9 === 0) {
      level = "warn";
      message = `dns: upstream https://cloudflare-dns.com/dns-query slow (${800 + i} ms) for assets-eu-west-1-production.static.example-content-delivery-network-provider.net`;
    } else if (i % 6 === 0) {
      level = "debug";
      message = `exit-rules: ${p.dnsName} matched no rule, default gateway kept`;
    } else if (i % 4 === 0) {
      message = `captured domain rr${i % 9}---sn-4g5e6nzz.googlevideo.com → ${PEER_NAMES[0]}`;
    }
    out.push({ tsUtc: ago((300 - i) * 7), level, message });
  }
  return out;
}

/** One legacy `/api/logs` text line — the level token makes the Live view's keyword heuristic colour it. */
export const logText = (e: DemoLogEntry): string => `${e.tsUtc} [${e.level}] ${e.message}`;

export function createDemoState(platformKey = "linux"): DemoState {
  const peers = makePeers();
  const id = (i: number) => peers[i].nodeId;
  const platform = DEMO_PLATFORMS[platformKey] ?? DEMO_PLATFORMS.linux;
  const android = platform.name === "Android";
  const macos = platform.name === "macOS";
  const inventory = android ? ANDROID_APPS : macos ? MAC_APPS : LINUX_APPS;
  const app = (i: number) => inventory[i].package;
  // plan traffic-rules-app-groups: a node group, a "this device" group and a group that never chose ("" = not
  // chosen — on a host that picks a node per app its row asks to "pick an exit node", and a save of the app part waits for one)
  const appGroups: WireAppGroup[] = [
    { name: "browsers-and-everything-that-should-look-like-the-frankfurt-office", gateway: id(0), apps: [app(0), app(1)] },
    // macOS cannot send an app group out this device yet (appLocal false) — its second group is CLI tools by path through a node instead
    macos ? { name: "cli-tools", gateway: id(8), apps: [app(3), "/usr/local/bin/tool", "/opt/homebrew/bin/yt-dlp"] } : { name: "direct", gateway: "local", apps: [app(3)] },
    { name: "Apps", gateway: "", apps: [app(2)] },
    { name: "paused", gateway: id(14), apps: [app(4)], enabled: false }, // plan traffic-rules-switches: a switched-off group — kept, not applied
  ];
  const groups = [
    { name: "streaming-services-and-video-on-demand-platforms", gateway: id(0) },
    { name: "work", gateway: id(8) },
    { name: "regional-banking-and-government-portals-poland", gateway: id(14), enabled: false }, // plan traffic-rules-switches: switched off — its rules are kept, not applied
  ];
  const rules = [
    ...["netflix.com", "nflxvideo.net", "youtube.com", "googlevideo.com", "disneyplus.com", "primevideo.com"].map((d) => [d, 0] as const),
    ...["intranet.example-company-infrastructure.net", "atlassian.net", "slack.com", "zoom.us"].map((d) => [d, 1] as const),
    ...["pkobp.pl", "gov.pl", "mbank.pl"].map((d) => [d, 2] as const),
  ].map(([d, g], i) => ({ id: "r" + (i + 1), pattern: pat(d), gateway: groups[g].gateway, group: groups[g].name }));

  return {
    st: {
      state: "connected",
      status: "connected",
      peers,
      appVersion: "2026.10.20-1a2b3c",
      serverVersion: "2026.10.24-55aa01",
      exitNode: false,
      meshOnly: false,
      routeMode: "full", // the live session's effective mode (plan full-tunnel-app-domain-rules: full or mesh)
      transport: "udp",
      requestedTransport: "udp",
      platform,
      gateways: peers.filter((p) => p.gateway && p.online).map((p) => ({ nodeId: p.nodeId, name: p.name, overlayIp: p.overlayIp })),
      activeGateway: id(0),
      overlayIp: "10.77.0.1",
      subnet: "10.77.0.0/16",
    },
    profiles: [
      { id: "p-home", name: "home-network-via-frankfurt-office-gateway-primary", host: "mesh-control.example-company-infrastructure.net", tcpPort: 443, udpPort: 51820, network: "corp", serverPubHex: hex(32), clientId: "c-4f2a9e1b", deviceName: "work-laptop" },
      { id: "p-lab", name: "lab", host: "10.0.0.5", tcpPort: 8443, udpPort: 41641, serverPubHex: "" }, // an outdated config: no server key → "re-import"
      { id: "p-travel", name: "travel-backup-amsterdam", host: "203.0.113.77", tcpPort: 443, udpPort: 443, network: "travel", serverPubHex: hex(32) },
    ],
    activeId: "p-home",
    routing: {
      localSubnets: ["192.168.1.0/24", "10.20.0.0/16"],
      advertisedSubnets: [],
      appRulesEnabled: true, // plan traffic-rules-switches: both sections on (the groups above carry one switched-off group of each kind)
      domainRulesEnabled: true,
      observeDns: true,
      dnsMode: "direct-doh",
      dohProvider: "cloudflare",
      routeMode: "full", // plan full-tunnel-app-domain-rules: the rule editor is live in Full tunnel
      transport: "udp",
      exitNodes: { default: id(0), groups, rules, appGroups },
    },
    apps: inventory,
    accessRules: [
      { id: "a1", nodeId: id(3), action: "block" },
      { id: "a2", nodeId: id(7), action: "block" },
      { id: "a3", nodeId: id(10), action: "block", ports: [{ start: 22, end: 22 }, { start: 3389, end: 3389 }, { start: 8000, end: 8100 }] },
      { id: "a4", nodeId: id(20), action: "allow", ports: [{ start: 443, end: 443 }] },
      { id: "a5", nodeId: id(25), action: "block" },
      { id: "a6", nodeId: "*", action: "block", ports: [{ start: 445, end: 445 }] },
    ],
    portForwards: [
      { id: "f1", listenPort: 8080, targetIp: "192.168.1.20", targetPort: 80 },
      { id: "f2", listenPort: 2222, targetIp: "192.168.1.31", targetPort: 22 },
      { id: "f3", listenPort: 5432, targetIp: "10.20.4.17", targetPort: 5432 },
      { id: "f4", listenPort: 32400, targetIp: "192.168.1.50", targetPort: 32400 },
    ],
    domains: makeCaptured(),
    update: {
      currentVersion: "2026.10.20-1a2b3c",
      latestVersion: "2026.10.26-9f8e7d",
      state: "update-available",
      version: "2026.10.26-9f8e7d",
      url: "https://mesh-control.example-company-infrastructure.net/downloads/2026.10.26-9f8e7d/idnet-client-windows-x64.zip",
      autoUpdate: false,
    },
    logs: makeLogs(peers),
  };
}

const DROPS: DropEntry[] = [
  { atUtc: ago(86400 + 1200), reason: "control-timeout", detail: "no pong for 15 s from mesh-control.example-company-infrastructure.net:443", linkUptimeSec: 51234, downtimeSec: 7, reconnectAttempt: 1 },
  { atUtc: ago(20000), reason: "network-change", detail: "default route moved from Wi-Fi to Ethernet 3", linkUptimeSec: 3200, downtimeSec: 2, reconnectAttempt: 1 },
  { atUtc: ago(7300), reason: "server-restart", detail: null, linkUptimeSec: 12900, downtimeSec: 41, reconnectAttempt: 4 },
];

/** The stats frame at `t` seconds since the plugin started (default: now): live rates wobble, counters only grow. */
export function statsFrame(s: DemoState, t = Math.floor((Date.now() - T0) / 1000)): StatsFrame {
  const live = s.st.state === "connected";
  const rxBps = live ? Math.round(1_800_000 + 1_500_000 * Math.sin(t / 5)) : 0;
  const txBps = live ? Math.round(220_000 + 180_000 * Math.cos(t / 7)) : 0;
  const up = 4 * 3600 + 17 * 60 + t;
  return {
    rxBps,
    txBps,
    session: live
      ? { uptimeSec: up, rxBytes: up * 1_650_000, txBytes: up * 210_000, rxPackets: up * 1300, txPackets: up * 410, udpRxBytes: up * 1_720_000, udpTxBytes: up * 236_000, meshOnly: false }
      : null,
    cumulative: {
      rxBytes: 912_345_678_901 + up * 1_650_000,
      txBytes: 87_654_321_098 + up * 210_000,
      rxPackets: 734_000_000 + up * 1300,
      txPackets: 120_000_000 + up * 410,
      sessions: 47,
      controlDrops: 3,
      drops: { noPeer: 12, noExit: 3, unroutable: 41, queueOverflow: 0, rxAuthFailed: 2, staleSessions: 5, accessBlocked: 318 + Math.floor(t / 10), spoofedSource: 1 },
    },
    drops: DROPS,
    dns: {
      mode: "doh",
      port: 53,
      redirectInstalled: true,
      forwardedQueries: 18_211 + t,
      failedForwards: 14,
      mappedNames: 1_204,
      capturedDomainCount: s.domains.length,
      upstreams: ["https://cloudflare-dns.com/dns-query", "https://dns.google/dns-query"],
      recent: s.domains.slice(0, 8).map((d, i) => ({ domain: d.domain, firstIp: `142.250.${74 + i}.${(i * 37) % 255}`, atUtc: d.lastSeenUtc })),
      dnsMode: "direct-doh",
      dohProvider: "cloudflare",
      dohPinned: ["1.1.1.1", "1.0.0.1", "2606:4700:4700::1111"],
      doH: { errorCount: 2, lastErrorMessage: "HTTP 503 from https://cloudflare-dns.com/dns-query (retry-after 2 s)", lastErrorAtUtc: ago(5400) },
      observationActive: true,
    },
    ping: live ? { lastMs: 38 + (t % 9), avgMs: 41, jitterMs: 3.2, atUtc: new Date().toISOString() } : null,
  };
}
