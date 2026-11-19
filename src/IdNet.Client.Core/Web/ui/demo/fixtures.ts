// Deterministic demo data for the client SPA (dev-only, see demo/plugin.ts). Shapes follow src/types.ts — the same wire
// the tests' src/__tests__/fakeServer.ts fakes — but the content is deliberately awkward for layout work: 40+ char
// names, 28 peers (online/offline/blocked), 14 exit rules in the static per-gateway sections (one offline gateway switched off), 6 app assignments (one under that off gateway),
// captured-domain families, a pending update, ~300 log lines with warn/error. Timestamps are offsets from the plugin's
// start, so relative times read the same each run. The host the demo pretends to be is picked by DEMO_PLATFORMS.
// Plan internet-filter #161: `IDNET_UI_DEMO_FILTER=off|all|whitelist|blacklist|inert` seeds the Internet filter into the
// routing fixture (default: whitelist — the card and the hero line render the list states; "inert" is whitelist with
// the engine's DNS-mode-'system' inert reasons in the stats frame). Since #160 the Android hosts observe DNS too
// (the on-fd responder feeds the IP→domain map), so no demo host carries the filterDomains lock anymore.
import type {
  AccessRule,
  AppEntry,
  CapturedDomain,
  DropEntry,
  InternetFilterBlock,
  PeerInfo,
  PlatformInfo,
  PortForward,
  Profile,
  RoutingResponse,
  StateFrame,
  StatsFrame,
  TempItem,
  TempReport,
  UpdateResponse,
  WireAppAssignment,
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
  temp: TempReport; // GET /api/temp — the Diagnostics → Storage inventory; POST clean zeroes it (spec #237 S3)
  filterDemo: DemoFilterState; // the IDNET_UI_DEMO_FILTER switch the routing seed was built from (statsFrame reads it for the inert dns block)
}

// The hosts the demo can pretend to be (`IDNET_UI_DEMO_PLATFORM=<key> npm run dev:demo`, default linux) — the Traffic rules sub-tab's
// capability-gated states (plans traffic-rules-app-groups + static-exit-node-groups): linux (cgroup v2: per-app nodes), android (10+:
// per-app nodes, domain rules inert), android9 (apps ride the follow-target bucket), macos (plan macos-app-groups: bundle ids + CLI tools
// by path, "this device" disabled with its reason until the reflection ships), linux-v1 and windows (no app list: the section is inactive).
// Plan internet-filter #161 shipped the Android hosts with platform.filterDomains false (CIDR-only v1); #160's DNS
// observation removed it — the lock in InternetFilterCard is still the generic platform-driven thing (its vitest pins
// it), no demo host reaches it now.
export const DEMO_PLATFORMS: Record<string, PlatformInfo> = {
  linux: { name: "Linux", localExit: true, apps: true, appExitNodes: true },
  "linux-v1": { name: "Linux", localExit: true, apps: false, appsReason: "per-app routing needs cgroup v2 (this host mounts cgroup v1)", appExitNodes: false },
  android: {
    name: "Android",
    localExit: false,
    localExitReason: "VpnService routes are fixed at connect",
    apps: true,
    appExitNodes: true,
  },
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

// The Internet filter seeds per IDNET_UI_DEMO_FILTER state (plan internet-filter #161): the methodology states the card
// walks, on the same awkward-but-plausible lists. "inert" is whitelist with the domain side inert for the session —
// statsFrame then carries the engine's own inert reasons (DNS mode 'system'), exactly what Engine quotes.
export type DemoFilterState = "off" | "all" | "whitelist" | "blacklist" | "inert";
const FILTER_DOMAINS = ["(?:^|\\.)example\\.com$", "(?:^|\\.)news\\.example\\.net$"];
const FILTER_CIDRS = ["203.0.113.0/24", "198.51.100.7/32"];
const FILTER_SEEDS: Record<DemoFilterState, InternetFilterBlock> = {
  off: { mode: "off", domains: [], cidrs: [] },
  all: { mode: "all", domains: [], cidrs: [] },
  whitelist: { mode: "whitelist", domains: FILTER_DOMAINS, cidrs: FILTER_CIDRS },
  blacklist: { mode: "blacklist", domains: FILTER_DOMAINS, cidrs: FILTER_CIDRS },
  inert: { mode: "whitelist", domains: FILTER_DOMAINS, cidrs: FILTER_CIDRS },
};
const FILTER_INERT_REASON = "DNS mode 'system' — this machine's lookups are not forwarded or observed"; // Engine.SystemModeInertReason verbatim

const demoFilter = (): DemoFilterState => {
  const k = typeof process !== "undefined" && process.env ? process.env.IDNET_UI_DEMO_FILTER : undefined;
  return k === "off" || k === "all" || k === "whitelist" || k === "blacklist" || k === "inert" ? k : "whitelist";
};

// The exit-role switch (`IDNET_UI_DEMO_EXITNODE=1 npm run dev:demo`, plan exit-node-role honesty #181): the state frame
// reports the PROCESS as the exit node — exitNode true (in every state, idle included) plus the last session's exitNat
// outcome; `=degraded` records a FAILED NAT so the banners show their degradation copy. Default off keeps the committed
// captures byte-for-byte comparable.
const demoExitNode = (): "off" | "role" | "degraded" => {
  const k = typeof process !== "undefined" && process.env ? process.env.IDNET_UI_DEMO_EXITNODE : undefined;
  return k === "1" ? "role" : k === "degraded" ? "degraded" : "off";
};

// The exitNat frame field per the switch — undefined when off, matching the wire convention (a null field is omitted).
const demoExitNat = (): { ok: boolean; reason?: string } | undefined => {
  const d = demoExitNode();
  if (d === "degraded") return { ok: false, reason: "iptables -t nat -A POSTROUTING -g IDNET failed: Permission denied — the exit role needs root" };
  return d === "role" ? { ok: true } : undefined;
};

// The Updates snapshot per state (`IDNET_UI_DEMO_UPDATES=available|staged|up-to-date|error npm run dev:demo`, default `available` — the
// committed #146 captures stay comparable; plan #183): the shapes UpdateService projects — live offer, a spec #237 S1 staged offer
// (the desktop panel's Install half), up-to-date, and an Error row that keeps the offer's version/url (they survive an Error so the
// card still names what was being applied). Issue #183 adds the auto-update switch state: `IDNET_UI_DEMO_AUTOUPDATE=on|off|pinned`
// (default `off`), `pinned` raising autoUpdatePinned so the disabled read-only state is reviewable too.
const demoUpdate = (): UpdateResponse => {
  const env = typeof process !== "undefined" && process.env ? process.env : undefined;
  const k = env?.IDNET_UI_DEMO_UPDATES;
  const auto = env?.IDNET_UI_DEMO_AUTOUPDATE;
  const autoFields = { autoUpdate: auto === "on" || auto === "pinned", ...(auto === "pinned" ? { autoUpdatePinned: true } : {}) };
  const url = "https://mesh-control.example-company-infrastructure.net/downloads/2026.10.26-9f8e7d/idnet-client-windows-x64.zip";
  const version = "2026.10.26-9f8e7d";
  // Issue #271: an offer is BORN from an announced source, so every announced row rides one; the source-less "up-to-date"
  // row below is the honest wire shape of a client whose server publishes nothing (the engine never leaves Idle without a
  // source) — the shape that makes the card's "No update source yet" warn line reviewable in the demo.
  const source = "https://mesh-control.example-company-infrastructure.net/downloads/";
  if (k === "up-to-date") return { currentVersion: "2026.10.20-1a2b3c", latestVersion: "2026.10.20-1a2b3c", state: "up-to-date", staged: false, downloading: false, ...autoFields };
  if (k === "error")
    return { currentVersion: "2026.10.20-1a2b3c", latestVersion: version, state: "error", version, url, source, error: "download failed: sha256 mismatch — the artifact was not applied", staged: false, downloading: false, ...autoFields };
  if (k === "staged")
    // spec #237 S1: the artifact is verified and on disk — the desktop panel shows Install + "vX downloaded (…) — install to apply and restart"
    return { currentVersion: "2026.10.20-1a2b3c", latestVersion: version, state: "update-available", version, url, source, staged: true, downloading: false, stagedBytes: 47_312_896, ...autoFields };
  return { currentVersion: "2026.10.20-1a2b3c", latestVersion: version, state: "update-available", version, url, source, staged: false, downloading: false, ...autoFields };
};

// The app inventory per kind of host: Linux application-menu entries (.desktop ids), Android launchable packages or macOS .app bundles
// (bundle ids) — long labels on purpose.
// The Temporary files seed for Diagnostics → Storage (spec #237 S3). Default: a machine that installed a couple of
// updates and survived one crashed replace — debris in all three classes, fixed sizes so captures compare byte-for-byte.
// `IDNET_UI_DEMO_TEMP=none npm run dev:demo` starts the clean machine: an empty panel with nothing to clean.
const demoTemp = (): TempReport => {
  const k = typeof process !== "undefined" && process.env ? process.env.IDNET_UI_DEMO_TEMP : undefined;
  const items: TempItem[] = k === "none" ? [] : [
    { id: "update-downloads", label: "downloaded updates", root: "/tmp", bytes: 111_042_304, count: 2 }, // two un-installed artifacts of past updates
    { id: "exe-leftovers", label: "crashed-update binaries", root: "/usr/local/bin", bytes: 37_748_736, count: 1 }, // the .old the crashed replace parked
    { id: "settings-tmp", label: "abandoned settings writes", root: "/home/alice/.config/idnet", bytes: 21_504, count: 3 }, // half-written saves nobody renames
  ];
  return { totalBytes: items.reduce((a, i) => a + i.bytes, 0), totalCount: items.reduce((a, i) => a + i.count, 0), items };
};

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
const GATEWAY_IDX = new Set([0, 8, 14]); // the peer indexes that act as exit gateways
const OFFLINE = new Set([2, 5, 11, 14, 17, 20, 22, 26]); // incl. the Warsaw exit — rules keep pointing at it while it is away

function makePeers(): PeerInfo[] {
  return PEER_NAMES.map((name, i) => ({
    nodeId: hex(16),
    name,
    // plan #206: one peer carries the longest IPv4 — the devices overlay-ip column must fit it whole
    overlayIp: i === 4 ? "255.255.255.255" : `10.77.0.${i + 2}`,
    dnsName: `${name}.mesh.idnet`,
    sameSubnet: i === 3 || i === 7, // plan lan-direct #178: two same-LAN devices — one with the direct path live, one only reachable-direct
    directActive: i === 3,
    directEligible: i === 7 ? false : true, // plan tcp-badge #186: the second same-LAN device runs the tcp transport — its badge goes grey, "direct needs UDP on both sides"
    online: !OFFLINE.has(i),
    lastSeenUtc: OFFLINE.has(i) ? ago(600 + i * 2377) : ago(i % 4),
    gateway: GATEWAY_IDX.has(i),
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
    if (i === 297) {
      // plan #230: a >1 000-char sentence — the wrapped continuations must align under the message column (word-wrap proof).
      // Near the newest end (the list is newest-first) so the default view shows the wrap without scrolling.
      level = "warn";
      message = `path probe ${p.name}: ${"the tunnel interface kept renegotiating routes while the dns forwarder list cycled through the mixed doh and plain upstreams and the capture table stayed empty across the whole sample window ".repeat(6)}(word-wrap proof, plan #230)`;
    } else if (i === 296) {
      // plan #230: a 4 000-char whitespace-free token — the run must hard-break at the console edge, never x-scroll.
      message = `wire key dump ${p.nodeId}: ${"0123456789abcdef".repeat(250)} (hard-break proof, plan #230)`;
    } else if (i % 23 === 0) {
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
  const filterKey = demoFilter();
  const inventory = android ? ANDROID_APPS : macos ? MAC_APPS : LINUX_APPS;
  const app = (i: number) => inventory[i].package;
  // Plan static-exit-node-groups: rules and app assignments live in the STATIC per-exit-node sections — each member
  // simply names its gateway ("local" = this device, "" = the follow-the-target bucket, only where a node per app
  // cannot be picked). id(14) is a gateway the mesh still remembers but that is offline: its sections stay stored,
  // switched off through domainOff / appOff — the dimmed, editable tail the editors fold open on demand.
  const assign = (gateway: string, ...idx: number[]): WireAppAssignment[] => idx.map((i) => ({ app: app(i), gateway }));
  const appAssignments: WireAppAssignment[] = [
    ...assign(id(0), 0, 1), // everything that should look like the Frankfurt office
    // macOS cannot send an app out this device yet (appLocal false) — CLI tools by path through a node instead
    ...(macos ? [{ app: "/usr/local/bin/tool", gateway: id(8) }, { app: "/opt/homebrew/bin/yt-dlp", gateway: id(8) }, ...assign(id(8), 3)] : [...assign("local", 3)]),
    // android9 cannot pick a node per app — its app rides the Connection page target (the "" bucket)
    ...(platform.appExitNodes === true ? assign(id(0), 2) : [{ app: app(2), gateway: "" }]),
    ...assign(id(14), 4), // under the switched-off gateway — kept, not applied
  ];
  const rules = [
    ...["netflix.com", "nflxvideo.net", "youtube.com", "googlevideo.com", "disneyplus.com", "primevideo.com"].map((d) => [d, id(0)] as const),
    ...["intranet.example-company-infrastructure.net", "atlassian.net", "slack.com", "zoom.us"].map((d) => [d, id(8)] as const),
    ...["pkobp.pl", "gov.pl", "mbank.pl"].map((d) => [d, id(14)] as const),
    ...["local-media-server.example"].map((d) => [d, "local"] as const),
  ].map(([d, gw], i) => ({ id: "r" + (i + 1), pattern: pat(d), gateway: gw }));

  return {
    st: {
      state: "connected",
      status: "connected",
      peers,
      appVersion: "2026.11.16.001945",
      serverVersion: "2026.11.18.222915", // issue #271: client strictly behind its server — the header staleness flag is the demo's default state (the support screenshot's pair)
      exitNode: demoExitNode() !== "off", // plan #181: the PROCESS role — IDNET_UI_DEMO_EXITNODE=1|degraded
      exitNat: demoExitNat(),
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
      appRulesEnabled: true, // plan traffic-rules-switches: both section switches on (id(14)'s sections are off via the lists below)
      domainRulesEnabled: true,
      observeDns: true,
      dnsMode: "dns-forwarding",
      dnsProviders: ["cloudflare", "google", "adguard", "192.168.1.1"], // a plain forwarder (plan dns-forwarding #135) — the chip renders in demo
      systemDns: [{ address: "192.168.1.1", source: "Wi-Fi" }], // plan system-dns #167 — the DNS page's detected row renders in demo
      transport: "udp",
      exitNodes: { default: id(0), rules, apps: appAssignments, domainOff: [id(14)], appOff: [id(14)] },
      internetFilter: { ...FILTER_SEEDS[filterKey] }, // plan internet-filter #161 — always present, like the real GET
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
    update: demoUpdate(),
    logs: makeLogs(peers),
    temp: demoTemp(),
    filterDemo: filterKey,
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
  // Plan internet-filter #161: refusals grow only while the filter judges — mode picks the base and the cadence, so the
  // card counter is deterministic per demo state (off: nothing refused).
  const filterMode = s.routing.internetFilter?.mode;
  const refusedFilter = filterMode === "all" ? 4_812 + t : filterMode === "whitelist" || filterMode === "blacklist" ? 486 + Math.floor(t / 4) : 0;
  const filterInert = s.filterDemo === "inert";
  return {
    rxBps,
    txBps,
    session: live
      ? { uptimeSec: up, rxBytes: up * 1_650_000, txBytes: up * 210_000, rxPackets: up * 1300, txPackets: up * 410, udpRxBytes: up * 1_720_000, udpTxBytes: up * 236_000 }
      : null,
    cumulative: {
      rxBytes: 912_345_678_901 + up * 1_650_000,
      txBytes: 87_654_321_098 + up * 210_000,
      rxPackets: 734_000_000 + up * 1300,
      txPackets: 120_000_000 + up * 410,
      sessions: 47,
      controlDrops: 3,
      drops: { noPeer: 12, noExit: 3, unroutable: 41, queueOverflow: 0, rxAuthFailed: 2, staleSessions: 5, accessBlocked: 318 + Math.floor(t / 10), spoofedSource: 1, refusedFilter },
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
      // The "inert" filter demo walks the engine's system-mode truth: nothing is forwarded or observed, so BOTH the
      // exit-rules and the internet-filter domain notes carry the same reason.
      dnsMode: filterInert ? "system" : "dns-forwarding",
      dnsProviders: ["https://cloudflare-dns.com/dns-query", "https://dns.google/dns-query"],
      dnsPinned: [["1.1.1.1", "1.0.0.1"], ["8.8.8.8", "8.8.4.4"]],
      cacheHits: 15_882,
      staleHits: 3,
      providerForwards: [2_299, 34], // the second provider exists because the first one failed 34 times (plan dns-doh-failover-cache)
      doH: { errorCount: 2, lastErrorMessage: "HTTP 503 from https://cloudflare-dns.com/dns-query (retry-after 2 s)", lastErrorAtUtc: ago(5400) },
      observationActive: !filterInert,
      observationInertReason: filterInert ? FILTER_INERT_REASON : undefined,
      filterInertReason: filterInert ? FILTER_INERT_REASON : undefined,
    },
    ping: live ? { lastMs: 38 + (t % 9), avgMs: 41, jitterMs: 3.2, atUtc: new Date().toISOString() } : null,
    // The exit-node RTT (plan exit-node-ping #190): an exit-role PROCESS has no exit to measure — no frame, no tile.
    exitPing: live && s.st.exitNode !== true ? { lastMs: 12 + ((t * 7) % 9), avgMs: 15, jitterMs: 1.8, atUtc: new Date().toISOString(), nodeId: s.st.activeGateway ?? null } : null,
  };
}
