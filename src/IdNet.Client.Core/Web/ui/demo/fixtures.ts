// Deterministic demo data for the client SPA (dev-only, see demo/plugin.ts). Shapes follow src/types.ts — the same wire
// the tests' src/__tests__/fakeServer.ts fakes — but the content is deliberately awkward for layout work: 40+ char
// names, 28 peers (online/offline), a routing table whose rows span the gateways (one row under an offline gateway), a disabled app row,
// a pending update, ~300 log lines with warn/error. Timestamps are offsets from the plugin's
// start, so relative times read the same each run. The host the demo pretends to be is picked by DEMO_PLATFORMS.
// Plan one-routing-table #283: `IDNET_UI_DEMO_TABLE=empty|blacklist|whitelist` seeds the one ordered table into the
// routing fixture (default: blacklist — the empty posture, a table of steer/block rows, and the block-by-Default
// whitelist shape with its allow rows). The row ORDER follows the store's law: direct rows lead.
import type {
  AppEntry,
  DiagCheckResult,
  DiagRunReport,
  DropEntry,
  PeerInfo,
  PlatformInfo,
  Profile,
  RouteTrace,
  RoutingResponse,
  StateFrame,
  StatsFrame,
  TempItem,
  TempReport,
  TraceHop,
  TraceTarget,
  UpdateResponse,
  WireRule,
} from "../src/types";

export interface DemoLogEntry {
  tsUtc: string;
  level: "debug" | "info" | "warn" | "error";
  message: string;
}

export interface DemoState {
  st: StateFrame;
  profiles: Profile[]; // #351: the device's ONE profile — the list carries at most one entry
  routing: RoutingResponse;
  apps: AppEntry[]; // GET /api/apps — answered only while st.platform.apps (404 elsewhere, like a host without an app inventory)
  update: UpdateResponse;
  logs: DemoLogEntry[];
  temp: TempReport; // GET /api/temp — the Diagnostics → Storage inventory; POST clean zeroes it (spec #237 S3)
  tableDemo: DemoTableState; // the IDNET_UI_DEMO_TABLE switch the routing seed was built from (statsFrame reads the saved table for the refusal counter)
}

// The hosts the demo can pretend to be (`IDNET_UI_DEMO_PLATFORM=<key> npm run dev:demo`, default linux) — the Traffic rules sub-tab's
// capability-gated states (plans traffic-rules-app-groups + static-exit-node-groups): linux (cgroup v2: per-app nodes), android (10+:
// per-app nodes, domain rules inert), android9 (apps ride the follow-target bucket), macos (plan macos-app-groups: bundle ids + CLI tools
// by path, "this device" disabled with its reason until the reflection ships), linux-v1 and windows (no app list: the section is inactive).
// Plan internet-filter #161 shipped the Android hosts with platform.filterDomains false (CIDR-only v1); #160's DNS
// observation removed it — the lock in InternetFilterCard is still the generic platform-driven thing (its vitest pins
// it), no demo host reaches it now.
// Spec #300: every desktop host answers platform.routeTrace true (Diagnostics → Route trace shows); the Android hosts answer
// false with the host's reason, so the sub-tab is absent there and POST /api/diag/trace refuses.
const TRACE_OFF = { routeTrace: false, routeTraceReason: "route trace is desktop-only" } as const;
// Spec #337: the same capability pair for the manual network-settings reset — every desktop host answers true, the Android
// hosts answer false with VpnService's reason, so the card is absent there and POST /api/diag/reset-network refuses.
const RESET_OFF = { networkReset: false, networkResetReason: "network settings reset is desktop-only — VpnService owns the tunnel routes" } as const;
// Issue #490: the leak-guard toggle is desktop-only — Android's block IS the VPN, so its platform answers leakGuard false
// with the reason (the SPA hides the toggle); every desktop host answers true (the toggle renders).
const LEAK_GUARD_OFF = { leakGuard: false, leakGuardReason: "the VPN itself is the block on this device" } as const;
export const DEMO_PLATFORMS: Record<string, PlatformInfo> = {
  // spec #370: the cgroup-v2 host answers the slot ceiling — 15 SNAT port slots (Rt.AppSlots 16 − the reserved slot 0);
  // the Traffic page's capacity band reads it, the band stays away on every host without the mechanism below.
  linux: { name: "Linux", localExit: true, apps: true, appExitNodes: true, appExitNodeSlots: 15, routeTrace: true, networkReset: true, leakGuard: true },
  "linux-v1": { name: "Linux", localExit: true, apps: false, appsReason: "per-app routing needs cgroup v2 (this host mounts cgroup v1)", appExitNodes: false, routeTrace: true, networkReset: true, leakGuard: true },
  android: {
    name: "Android",
    localExit: false,
    localExitReason: "VpnService routes are fixed at connect",
    apps: true,
    appExitNodes: true,
    ...TRACE_OFF,
    ...RESET_OFF,
    ...LEAK_GUARD_OFF,
  },
  android9: {
    name: "Android",
    localExit: false,
    localExitReason: "VpnService routes are fixed at connect",
    apps: true,
    appExitNodes: false,
    appExitNodesReason: "choosing an exit node per app needs Android 10 or newer",
    ...TRACE_OFF,
    ...RESET_OFF,
    ...LEAK_GUARD_OFF,
  },
  macos: {
    name: "macOS",
    localExit: true,
    apps: true,
    appExitNodes: true,
    appLocal: false,
    appLocalReason: "this device for app groups on macOS is awaiting verification on macOS 26",
    appPaths: true,
    routeTrace: true,
    networkReset: true,
    leakGuard: true,
  },
  windows: { name: "Windows", localExit: true, appExitNodes: false, routeTrace: true, networkReset: true, leakGuard: true },
};

// The routing-table seeds per IDNET_UI_DEMO_TABLE state (plan one-routing-table #283): the three postures the demo
// walks — "empty" (no rows, everything leaves through the Default), "blacklist" (the working default: DIRECT rows
// leading, per-gateway domain rows, block rows, a disabled app row) and "whitelist" (Default block with the allowed
// names as gateway rows — the saved shape the hero's "internet blocked" line rides on).
export type DemoTableState = "empty" | "blacklist" | "whitelist";

const demoTable = (): DemoTableState => {
  const k = typeof process !== "undefined" && process.env ? process.env.IDNET_UI_DEMO_TABLE : undefined;
  return k === "empty" || k === "whitelist" ? k : "blacklist";
};

// The slot-ceiling switch (`IDNET_UI_DEMO_SLOTS=band|overflow npm run dev:demo`, spec #370): the two moments the host's
// slot ceiling surfaces — "band" seeds 16 enabled app→gateway rows (the draft crosses the cgroup-v2 host's 15 slots:
// the advisory band shows; the connected session's 16th node rides appSlotOverflow as the one slotless node), "overflow"
// seeds 18 rows with the last three slotless (the runtime banner + the per-row markers). Idle (PROFILES=none) answers
// the field null, like the real host. Default off keeps the committed captures byte-for-byte comparable.
const demoSlots = (): "off" | "band" | "overflow" => {
  const k = typeof process !== "undefined" && process.env ? process.env.IDNET_UI_DEMO_SLOTS : undefined;
  return k === "band" || k === "overflow" ? k : "off";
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

// The Updates snapshot per state (`IDNET_UI_DEMO_UPDATES=available|staged|up-to-date|error|not-newer|unreachable|no-artifact npm run
// dev:demo`, default `available` — the committed #146 captures stay comparable; plan #183): the shapes UpdateService projects — live
// offer, a spec #237 S1 staged offer (the desktop panel's Install half), up-to-date, and an Error row that keeps the offer's
// version/url (they survive an Error so the card still names what was being applied). Spec #301 adds the three outcomes a check that
// finds NO offer records — `not-newer` (the source publishes nothing newer for this machine), `unreachable` (the source could not be
// read) and `no-artifact` (the release has no client artifact for this machine's platform) — as up-to-date snapshots carrying
// `lastCheck`, so the panel's ONE reason line is reviewable in every tone. Issue #183 adds the auto-update switch state:
// `IDNET_UI_DEMO_AUTOUPDATE=on|off|pinned` (default `off`), `pinned` raising autoUpdatePinned so the disabled read-only state is
// reviewable too.
const demoUpdate = (): UpdateResponse => {
  const env = typeof process !== "undefined" && process.env ? process.env : undefined;
  const k = env?.IDNET_UI_DEMO_UPDATES;
  const auto = env?.IDNET_UI_DEMO_AUTOUPDATE;
  const autoFields = { autoUpdate: auto === "on" || auto === "pinned", ...(auto === "pinned" ? { autoUpdatePinned: true } : {}) };
  const url = "https://github.com/idchrono/id-network/releases/download/2026.10.26-9f8e7d/idnet-client-windows-x64.zip";
  const version = "2026.10.26-9f8e7d";
  // Spec #461: every snapshot names the ONE source — the official feed root (GitHub Releases), read-only on the card.
  const source = "https://github.com/idchrono/id-network/releases/latest/download/";
  // Spec #301: the recorded check stamp rides the same offset-from-start convention as every other demo timestamp, so "last check
  // 4 min ago" reads the same on every start and captures compare.
  const lastCheckAt = ago(240);
  if (k === "up-to-date") return { currentVersion: "2026.10.20-1a2b3c", latestVersion: "2026.10.20-1a2b3c", state: "up-to-date", source, staged: false, downloading: false, ...autoFields };
  if (k === "not-newer")
    // spec #301: the check reached the source and it publishes nothing newer — currentVersion is the newest, named in the detail
    return { currentVersion: "2026.10.20-1a2b3c", latestVersion: "2026.10.20-1a2b3c", state: "up-to-date", source, staged: false, downloading: false, lastCheck: { atUtc: lastCheckAt, outcome: "not-newer", detail: "2026.10.20-1a2b3c" }, ...autoFields };
  if (k === "unreachable")
    // spec #301: the check never read the source (a TLS failure) — no offer, no latestVersion: nothing was read
    return { currentVersion: "2026.10.20-1a2b3c", state: "up-to-date", source, staged: false, downloading: false, lastCheck: { atUtc: lastCheckAt, outcome: "unreachable", detail: "The SSL connection could not be established: certificate verify failed" }, ...autoFields };
  if (k === "no-artifact")
    // spec #301: the release is newer, but it publishes no client artifact for this machine's platform — latestVersion names it
    return { currentVersion: "2026.10.20-1a2b3c", latestVersion: version, state: "up-to-date", source, staged: false, downloading: false, lastCheck: { atUtc: lastCheckAt, outcome: "no-artifact", detail: "the official feed publishes no client artifact for osx-arm64" }, ...autoFields };
  if (k === "error")
    return { currentVersion: "2026.10.20-1a2b3c", latestVersion: version, state: "error", version, url, source, error: "download failed: sha256 mismatch — the artifact was not applied", staged: false, downloading: false, ...autoFields };
  if (k === "staged")
    // spec #237 S1: the artifact is verified and on disk — the desktop panel shows Install + "vX downloaded (…) — install to apply and restart"
    return { currentVersion: "2026.10.20-1a2b3c", latestVersion: version, state: "update-available", version, url, source, staged: true, downloading: false, stagedBytes: 47_312_896, ...autoFields };
  return { currentVersion: "2026.10.20-1a2b3c", latestVersion: version, state: "update-available", version, url, source, staged: false, downloading: false, ...autoFields };
};

// The leak-guard opt-in (`IDNET_UI_DEMO_LEAKGUARD=on npm run dev:demo`, issue #490): the routing.json `leakGuard` value the
// Connection settings toggle reads/writes. Default off keeps the committed captures byte-for-byte comparable.
const demoLeakGuard = (): boolean => {
  const k = typeof process !== "undefined" && process.env ? process.env.IDNET_UI_DEMO_LEAKGUARD : undefined;
  return k === "on";
};

// Issue #662: the inert-app-rows switch (`IDNET_UI_DEMO_APPROWS=on npm run dev:demo`): the routing table runs the
// "this device" default with the enabled block rows out (the posture the store's own law keeps legal — a block row
// needs the tunnel as default); the hint only renders on a host whose platform answers `appLocal:false` (macOS), so
// pair it with IDNET_UI_DEMO_PLATFORM=macos to see GET /api/routing's `appRowsInertReason` and the Traffic page's
// one dim line — on the default linux host the switch reshapes the table only, no hint. Default off keeps the
// committed captures byte-for-byte comparable.
const demoAppRows = (): boolean => {
  const k = typeof process !== "undefined" && process.env ? process.env.IDNET_UI_DEMO_APPROWS : undefined;
  return k === "on";
};

/** Issue #662: the one posture sentence — the demo twin of the host's (Engine.AppRowsInertSentence): the connect-time
 * Warn and GET /api/routing's `appRowsInertReason` speak it verbatim, the platform name through the seam. */
export const appRowsInertSentence = (platformName: string): string =>
  `under the "this device" target on ${platformName}, an app → node row steers only traffic a domain or ip rule already routes into the tunnel — the app's own connections leave direct until app mode is verified`;

/** Issue #662: the posture's answer for a (platform, table) pair — present ⟺ the platform refuses "this device" for
 * app groups (appLocal false), the table's default is this device and an enabled `app → gateway` row stands;
 * null = not applicable. The host computes the same from its own surfaces (DesktopApp.AppRowsInertReason). */
export const appRowsInertFor = (platform: PlatformInfo | null | undefined, rules: WireRule[], def: string): string | null =>
  platform?.appLocal === false && def === "local" && rules.some((r) => r.kind === "app" && r.action === "gateway" && r.enabled !== false)
    ? appRowsInertSentence(platform.name || "this device")
    : null;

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
      message = `routing table: ${p.dnsName} matched no row, the default carries it`;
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
  const tableKey = demoTable();
  const inventory = android ? ANDROID_APPS : macos ? MAC_APPS : LINUX_APPS;
  const app = (i: number) => inventory[i].package;
  // Plan one-routing-table #283: ONE ordered table, the store's law kept in the seed — every direct (`local`) row
  // leads the flow rows. id(14) is a gateway the mesh still remembers but that is offline: its rows stay stored, dimmed.
  const directRows: WireRule[] = [
    { id: "d1", kind: "ip", match: "192.168.1.0/24", action: "local", nodeId: null, enabled: true },
    { id: "d2", kind: "ip", match: "10.20.0.0/16", action: "local", nodeId: null, enabled: true },
    { id: "d3", kind: "domain", match: pat("local-media-server.example"), action: "local", nodeId: null, enabled: true },
  ];
  const streamRows = ["netflix.com", "nflxvideo.net", "youtube.com", "googlevideo.com", "disneyplus.com", "primevideo.com"].map(
    (d, i) => ({ id: "f" + (i + 1), kind: "domain" as const, match: pat(d), action: "gateway" as const, nodeId: id(0), enabled: true }),
  );
  const workRows = ["intranet.example-company-infrastructure.net", "atlassian.net", "slack.com", "zoom.us"].map(
    (d, i) => ({ id: "g" + (i + 1), kind: "domain" as const, match: pat(d), action: "gateway" as const, nodeId: id(8), enabled: true }),
  );
  const offlineRows = ["pkobp.pl", "gov.pl", "mbank.pl"].map(
    (d, i) => ({ id: "o" + (i + 1), kind: "domain" as const, match: pat(d), action: "gateway" as const, nodeId: id(14), enabled: true }),
  );
  // app rows only where the host carries per-flow app identity (macOS by bundle id, CLI tools by path; android9 and
  // cgroup-v1 hosts have none — the table renders without them, like the platform does)
  const appRows: WireRule[] = platform.appExitNodes === true && platform.apps
    ? macos
      ? [
          { id: "a1", kind: "app", match: "com.google.Chrome", action: "gateway", nodeId: id(0), enabled: true },
          { id: "a2", kind: "app", match: "/opt/homebrew/bin/yt-dlp", action: "gateway", nodeId: id(8), enabled: false },
        ]
      : [
          { id: "a1", kind: "app", match: app(0), action: "gateway", nodeId: id(0), enabled: true },
          { id: "a2", kind: "app", match: app(2), action: "gateway", nodeId: id(8), enabled: false },
        ]
    : [];
  // Spec #370: the slot-ceiling states replace the app rows with a table that crosses the host's slot count — "band"
  // 16 enabled app→gateway rows, "overflow" 18. The nodes name id(0)…id(17): the mesh's gateways (id(0), id(8)) and
  // offline peers besides — the table's usual awkwardness, on purpose for layout. Hosts without the slot mechanism
  // answer the switch off, like the real ones.
  const slotKey = platform.appExitNodeSlots != null ? demoSlots() : "off";
  const slotRows: WireRule[] = Array.from({ length: slotKey === "band" ? 16 : slotKey === "overflow" ? 18 : 0 }, (_, i) => ({
    id: "s" + (i + 1),
    kind: "app",
    match: `com.example.slotapp${String(i + 1).padStart(2, "0")}`,
    action: "gateway",
    nodeId: id(i),
    enabled: true,
  }));
  const rules: WireRule[] =
    tableKey === "empty"
      ? []
      : tableKey === "whitelist"
        ? [
            ...directRows,
            { id: "w1", kind: "domain", match: pat("intranet.example-company-infrastructure.net"), action: "gateway", nodeId: id(0), enabled: true },
            { id: "w2", kind: "domain", match: pat("atlassian.net"), action: "gateway", nodeId: id(0), enabled: true },
            { id: "w3", kind: "domain", match: pat("zoom.us"), action: "gateway", nodeId: id(8), enabled: true },
            ...appRows.slice(0, 1),
          ]
        : [...directRows, ...streamRows, { id: "ip1", kind: "ip", match: "198.51.100.0/24", action: "gateway", nodeId: id(0), enabled: true }, ...workRows, ...offlineRows, { id: "x1", kind: "domain", match: "(?:^|\\.)doubleclick\\.net$", action: "block", nodeId: null, enabled: true }, { id: "x2", kind: "ip", match: "203.0.113.0/24", action: "block", nodeId: null, enabled: true }, ...(slotRows.length > 0 ? slotRows : appRows)];
  // Issue #662: the APPROWS=on posture — the "this device" default with the enabled block rows out (the store's law:
  // a block row needs the tunnel as default; a seed the real host could never store would be dishonest fixture data).
  const appRowsOn = demoAppRows();
  const inertRules = appRowsOn ? rules.filter((r) => !(r.enabled !== false && r.action === "block")) : rules;
  const routingDefault = appRowsOn ? "local" : tableKey === "whitelist" ? "block" : "";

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
      // spec #370: the live session's slotless nodes — connected and within the ceiling: the empty list (the field is
      // present, empty, like the real host's); the slot states list their overflow (band: the 16th node; overflow: the
      // last three). Idle/connecting hosts answer null — the plugin's overrides below.
      appSlotOverflow: slotRows.slice(15).map((r) => r.nodeId!),
      overlayIp: "10.77.0.1",
      subnet: "10.77.0.0/16",
      profile: "home-network-via-frankfurt-office-gateway-primary", // the live session's label (DesktopApp.GetState) — the demo boots connected, so the hero and the ProfileCard's "In use" badge render it
    },
    profiles: [
      // #351: the device's ONE profile — import (or re-import) replaces it; there is nothing to pick beside it
      { id: "p-home", name: "home-network-via-frankfurt-office-gateway-primary", host: "mesh-control.example-company-infrastructure.net", tcpPort: 443, udpPort: 51820, network: "corp", serverPubHex: hex(32), clientId: "c-4f2a9e1b", deviceName: "work-laptop" },
    ],
    routing: {
      rules: inertRules,
      default: routingDefault, // the whitelist posture refuses everything unmatched; auto (= absent on the wire) otherwise; issue #662: APPROWS=on runs "this device"
      // #352: dnsMode/dnsProviders/systemDns are gone from the contract — DNS egress is fixed (every non-exit
      // session forwards through this device's detected resolver); nothing to mirror, nothing to display.
      // #353: observeDns is gone too — the capture flag retired; observation rides domain-row presence only.
      transport: "udp",
      // issue #490: the leak-guard opt-in the Connection settings toggle reads/writes — off unless IDNET_UI_DEMO_LEAKGUARD=on.
      leakGuard: demoLeakGuard(),
      // plan refuse-app-block-on-linux #285: every demo host answers GET /api/routing's `appBlockReason` with exactly what its real
      // platform gate answers — Linux cgroup-v2 names the kernel split, cgroup v1/hybrid keeps its no-app-list gate reason, Android 8–9
      // and Windows ride the interface default (the host's no-app-exit-node reason + the block tail); Android 10+ and macOS accept the
      // row (null — the android/macos hosts above). The rules editor shows the block option disabled with this reason (the state
      // switch changes the platform).
      appBlockReason: platformKey === "linux-v1"
        ? "per-app tunnel selection needs the unified cgroup v2 hierarchy (/sys/fs/cgroup/cgroup.controllers is missing — cgroup v1/hybrid host)"
        : platformKey === "android9"
          ? "choosing an exit node per app needs Android 10 or newer — and a “block” row for an app needs exactly that flow identity"
          : platformKey === "windows"
            ? "choosing an exit node per app is not available on this platform — and a “block” row for an app needs exactly that flow identity"
            : platform.name === "Linux"
              ? "the kernel split carries no per-flow identity, so an app “block” row cannot be enforced here"
              : null,
      // issue #662: the read-only posture key — computed exactly like the host answers it (appRowsInertFor): present
      // only on a host whose platform refuses "this device" for app groups (macOS), under the "this device" default
      // with an enabled `app → gateway` row; null = not applicable. The Traffic page renders it as its one dim line.
      appRowsInertReason: appRowsInertFor(platform, inertRules, routingDefault),
    },
    apps: inventory,
    update: demoUpdate(),
    logs: makeLogs(peers),
    temp: demoTemp(),
    tableDemo: tableKey,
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
  // Plan one-routing-table #283: refusals grow only while block rows judge — the Default-block posture refuses at the
  // widest cadence, any block row at the narrower one, an empty table refuses nothing. Deterministic per demo state.
  const blocked = (s.routing.rules ?? []).filter((r) => r.enabled !== false && r.action === "block").length;
  const refusedFilter = s.routing.default === "block" ? 4_812 + t : blocked > 0 ? 486 + Math.floor(t / 4) : 0;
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
      drops: { noPeer: 12, noExit: 3, unroutable: 41, queueOverflow: 0, rxAuthFailed: 2, staleSessions: 5, spoofedSource: 1, refusedFilter },
    },
    drops: DROPS,
    dns: {
      mode: "doh",
      port: 53,
      redirectInstalled: true,
      forwardedQueries: 18_211 + t,
      failedForwards: 14,
      mappedNames: 1_204,
      // #353: capturedDomainCount / recent left with the capture surface — the wire frame still carries them (the engine's
      // observation status keeps the count for the doctor/RouteTrace evidence), but no UI reads them any more.
      upstreams: ["https://cloudflare-dns.com/dns-query", "https://dns.google/dns-query"],
      dnsMode: "dns-forwarding",
      dnsProviders: ["https://cloudflare-dns.com/dns-query", "https://dns.google/dns-query"],
      dnsPinned: [["1.1.1.1", "1.0.0.1"], ["8.8.8.8", "8.8.4.4"]],
      cacheHits: 15_882,
      staleHits: 3,
      providerForwards: [2_299, 34], // the second provider exists because the first one failed 34 times (plan dns-doh-failover-cache)
      doH: { errorCount: 2, lastErrorMessage: "HTTP 503 from https://cloudflare-dns.com/dns-query (retry-after 2 s)", lastErrorAtUtc: ago(5400) },
      observationActive: true,
    },
    ping: live ? { lastMs: 38 + (t % 9), avgMs: 41, jitterMs: 3.2, atUtc: new Date().toISOString() } : null,
    // The exit-node RTT (plan exit-node-ping #190): an exit-role PROCESS has no exit to measure — no frame, no tile.
    exitPing: live && s.st.exitNode !== true ? { lastMs: 12 + ((t * 7) % 9), avgMs: 15, jitterMs: 1.8, atUtc: new Date().toISOString(), nodeId: s.st.activeGateway ?? null } : null,
  };
}

// ---- Network settings reset (spec #337) ---------------------------------------------------------------------------------
// `IDNET_UI_DEMO_RESET=ok|leftovers npm run dev:demo` (default ok) picks what POST /api/diag/reset-network answers on an
// idle, reset-capable host: ok — the drain ran and the leftover probe found nothing; leftovers — the probe still found
// idnet's markers (the teardown was not permitted). The two detail sentences are NetworkReset.SuccessDetail /
// LeftoversDetail verbatim, and the leftovers one names the administrator-rights remedy — the SPA shows them as they are.
// The demo boots connected, so the card is blocked; review the enabled path with IDNET_UI_DEMO_PROFILES=none (idle).
export type DemoResetState = "ok" | "leftovers";

export const demoResetState = (): DemoResetState => {
  const k = typeof process !== "undefined" && process.env ? process.env.IDNET_UI_DEMO_RESET : undefined;
  return k === "leftovers" ? k : "ok";
};

export const RESET_SUCCESS_DETAIL = "network settings reset — routes, firewall rules, the exit-node NAT and the DNS override were removed.";
export const RESET_LEFTOVERS_DETAIL = "idnet network state is still present — the reset was not permitted (run the client with administrator rights).";

// ---- Doctor run (issue #459) ------------------------------------------------------------------------------------------
// The fixture POST /api/diag/run answers (and caches for GET /api/diag/last): a healthy run of the real suite — same check
// ids/titles/layers as Diagnostics/Checks, grouped exactly like a real report — with one warn row (its hint must NOT render:
// hints belong to failures only) and the 812 ms total the GET /api/diag/report markdown already quotes. Like the real host
// (DiagRunner mints a fresh Guid per run), each call mints a fresh run id — a monotonic suffix, so repeat runs in one demo
// session stay distinct and the SPA's late-frame drop (#459), which keys off the run id, still fires per run. Shapes follow
// the C# records (Diagnostics/DiagModels.cs): camelCase layer/status strings on the wire, `hint` present (null on non-failures).
let demoDiagRunSeq = 0;

export function demoDiagReport(): DiagRunReport {
  const check = (id: string, layer: string, title: string, status: DiagCheckResult["status"], detail: string, durationMs: number, hint: string | null = null): DiagCheckResult =>
    ({ id, layer, title, status, detail, hint, durationMs });
  return {
    runId: `demo-diag-run-${++demoDiagRunSeq}`,
    startedUtc: new Date().toISOString(),
    durationMs: 812,
    layers: [
      {
        layer: "leakGuard",
        checks: [
          check("leak-guard", "leakGuard", "Leak guard matches the connect intent", "pass", "5 rules installed, deny in force — the guard blocks exactly what the connect desire wants", 45),
          check("internet-filter", "leakGuard", "Routing block rows enforce as configured", "pass", "4 block rows (3 domain, 1 ip) — no session applies rows while idle", 12),
        ],
      },
      { layer: "server", checks: [check("server-tcp", "server", "Server control port reachable", "pass", "demo.mesh.local:443 answered in 38 ms", 38)] },
      {
        layer: "controlPlane",
        checks: [
          check("control-session", "controlPlane", "Control session registered and alive", "pass", "registered and acknowledged — last pong 210 ms ago", 210),
          check("gateway-approval", "controlPlane", "Gateway role approved by the server", "pass", "gateway role effective — the server approved this device", 95),
        ],
      },
      {
        layer: "dns",
        checks: [
          check("mesh-dns", "dns", "Mesh names resolve via the local resolver", "warn", "peer name stale", 8, "peer camera-back resolves to an old overlay address — re-import the profile"),
          check("system-dns-path", "dns", "System DNS reaches the internet through the session resolver", "pass", "resolver answered NXDOMAIN at 127.0.0.1:15353; REDIRECT → :15353, OUTPUT jump ok, guard-allow ok", 64),
          check("doh-reachability", "dns", "DNS forwarder reachable", "pass", "https://cloudflare-dns.com/doh answered in 121 ms", 121),
        ],
      },
      {
        layer: "tunRouting",
        checks: [
          check("tun-routing", "tunRouting", "TUN device and policy routing intact", "pass", "tun0 up with 100.64.0.9/24 — fwmark 0x64 policy routes the overlay", 55),
          check("exit-nat", "tunRouting", "Exit-node NAT: ip_forward + IDNET/IDFWD chains stand", "pass", "ip_forward = 1; IDNET/IDFWD chains stand — this device is not an exit", 18),
        ],
      },
      { layer: "dataPlane", checks: [check("peer-path", "dataPlane", "Peer paths and drop counters", "pass", "2/2 peers direct — no drops in the last window", 120)] },
      { layer: "gatewayEgress", checks: [check("gateway-egress", "gatewayEgress", "Internet egress through active gateway", "pass", "egress via this device — public answer in 92 ms", 92)] },
      { layer: "health", checks: [check("data-plane-health", "health", "Receive path alive (FM1 heuristic)", "pass", "rx growing — no frozen-receive signature", 53)] },
    ],
  };
}

// ---- Route trace (spec #300) ------------------------------------------------------------------------------------------
// `IDNET_UI_DEMO_TRACE=ok|mismatch|unreachable npm run dev:demo` (default ok) picks what POST /api/diag/trace answers for
// ANY entered URL: ok — the row's exit node carried the flow and the site answered; mismatch — the prediction named the
// Frankfurt row but the engine sent the flow via Amsterdam (a problem); unreachable — the path matched but the destination
// never answered (a problem). The shapes follow the C# records (Diagnostics/Trace/RouteTrace.cs) and the backend's hop
// and problem wording, nulls omitted like the host's serializer.
export type DemoTraceState = "ok" | "mismatch" | "unreachable";

export const demoTraceState = (): DemoTraceState => {
  const k = typeof process !== "undefined" && process.env ? process.env.IDNET_UI_DEMO_TRACE : undefined;
  return k === "mismatch" || k === "unreachable" ? k : "ok";
};

/** RouteTraceTarget.TryParse's demo twin: an absolute http(s) URL with a host, no user:pass@ — else the host's 400 text. */
export function parseTraceTarget(raw: unknown): TraceTarget | string {
  const text = typeof raw === "string" ? raw.trim() : "";
  let u: URL;
  try {
    u = new URL(text);
  } catch {
    return "enter an http(s) URL";
  }
  if (u.protocol !== "http:" && u.protocol !== "https:") return "enter an http(s) URL";
  if (u.username || u.password) return "user:pass@ is not accepted";
  if (u.hostname.startsWith("[")) return "an IPv6 address cannot be traced — the data plane is IPv4";
  const scheme = u.protocol.slice(0, -1);
  const port = u.port ? Number(u.port) : scheme === "https" ? 443 : 80;
  const host = u.hostname.replace(/\.$/, "").toLowerCase();
  if (!host) return "enter an http(s) URL";
  const path = u.pathname || "/";
  const query = u.search.replace(/^\?/, "");
  const elided = query ? "?" + query.split("&").filter(Boolean).map((p) => (p.includes("=") ? p.slice(0, p.indexOf("=")) + "=…" : "…")).join("&") : "";
  return { scheme, host, port, path, display: `${scheme}://${host}:${port}${path}${elided}` };
}

export function demoTrace(s: DemoState, kind: DemoTraceState, target: TraceTarget, startedUtc: string): RouteTrace {
  const peers = s.st.peers ?? [];
  const frankfurt = peers[0]!;
  const amsterdam = peers[8]!;
  const addr = "203.0.113.10";
  const answered = kind !== "unreachable";
  const mismatch = kind === "mismatch";
  const observedNode = mismatch ? amsterdam : frankfurt;
  const fra = frankfurt.name ?? "frankfurt";
  const ams = amsterdam.name ?? "amsterdam";
  const packetsOut = answered ? 14 : 3;
  const packetsIn = answered ? 11 : 0;
  const problems = mismatch
    ? [`predicted ${fra} (row #4), engine sent via ${ams} (tail: anchor or first available)`]
    : kind === "unreachable"
      ? ["no answer: connect timed out after 10000 ms"]
      : [];
  const dest = `${target.host}:${target.port}`;
  const hops: TraceHop[] = [
    { kind: "device", label: "this device", status: "pass", detail: "udp transport · dns dns-forwarding" },
    { kind: "dns", label: "forwarder https://cloudflare-dns.com/dns-query", status: "pass", detail: `${target.host} → ${addr} (first of 2)` },
    { kind: "layer", label: "tunnel", status: "pass", detail: `engine saw ${packetsOut} out / ${packetsIn} in` },
    { kind: "rule", label: `row #4 → ${fra}`, status: "pass" },
    mismatch
      ? { kind: "exit", label: ams, status: "fail", detail: `predicted ${fra}, engine sent via ${ams}` }
      : { kind: "exit", label: fra, status: "pass", detail: `${fra} (row #4)` },
    answered
      ? { kind: "destination", label: dest, status: "pass", detail: "HTTP 200 in 182 ms" }
      : { kind: "destination", label: dest, status: "fail", detail: "connect timed out after 10000 ms" },
  ];
  return {
    traceId: "demo-" + kind,
    startedUtc,
    durationMs: answered ? 214 : 10_046,
    target,
    session: { dnsMode: "dns-forwarding", transport: "udp", preferredGateway: frankfurt.nodeId, policyFingerprintBefore: "5f1c9a0e7b2d4c36", policyFingerprintAfter: "5f1c9a0e7b2d4c36" },
    dns: {
      resolver: "forwarder",
      answeredBy: "https://cloudflare-dns.com/dns-query",
      fromCache: false,
      durationMs: 23,
      addresses: [addr, "203.0.113.11"],
      probedAddress: addr,
      observedDomains: [target.host],
    },
    predicted: {
      layer: "tunnel",
      action: "gateway",
      source: "row",
      rowIndex: 3,
      nodeId: frankfurt.nodeId,
      nodeName: fra,
      steps: [
        { rowIndex: 0, what: "ip 192.168.1.0/24 → local", outcome: "no match" },
        { rowIndex: 1, what: "ip 10.20.0.0/16 → local", outcome: "no match" },
        { rowIndex: 2, what: "domain local-media-server.example → local", outcome: "no match" },
        { rowIndex: 3, what: `domain netflix.com → gateway ${fra}`, outcome: `matched ${target.host} — gateway ${fra} chosen` },
      ],
    },
    observed: { seenByEngine: true, verdict: "peer", nodeId: observedNode.nodeId, nodeName: mismatch ? ams : fra, packetsOut, packetsIn },
    probe: answered ? { connectMs: 38, tlsMs: 71, httpStatus: 200, totalMs: 182 } : { totalMs: 10_000, error: "connect timed out after 10000 ms" },
    hops,
    verdict: { status: problems.length ? "problem" : "ok", problems },
  };
}

/** The demo's GET /api/diag/trace/report body — the real report's section order (Session, Routing table, DNS, Prediction,
 *  Observation, Probe, Gateways, Logs), filled from the fixture trace. */
export function demoTraceReport(s: DemoState, t: RouteTrace): string {
  const gw = (s.st.peers ?? []).filter((p) => p.gateway);
  return [
    "# idnet route trace",
    "",
    `stamp: ${t.startedUtc}`,
    `target: ${t.target.display}`,
    `verdict: ${t.verdict.status}`,
    ...t.verdict.problems.map((p) => `- problem: ${p}`),
    "",
    "## Session",
    "",
    `dns mode: ${t.session.dnsMode}`,
    `transport: ${t.session.transport}`,
    `policy fingerprint: ${t.session.policyFingerprintBefore} → ${t.session.policyFingerprintAfter}`,
    "",
    "## Routing table",
    "",
    ...(s.routing.rules ?? []).map((r, i) => `${i + 1}. ${r.enabled === false ? "(off) " : ""}${r.kind} ${r.match} → ${r.action}${r.nodeId ? " " + r.nodeId : ""}`),
    "",
    "## DNS",
    "",
    `resolver: ${t.dns.resolver} (${t.dns.answeredBy ?? "—"})${t.dns.fromCache ? " · from cache" : ""}`,
    `addresses: ${t.dns.addresses.join(", ")} (probed ${t.dns.probedAddress ?? "—"})`,
    "",
    "## Prediction",
    "",
    ...t.predicted.steps.map((st) => `- ${st.rowIndex != null ? `row #${st.rowIndex + 1}` : "tail"}: ${st.what} → ${st.outcome}`),
    "",
    "## Observation",
    "",
    `seen by engine: ${t.observed.seenByEngine} · ${t.observed.verdict ?? "—"} ${t.observed.nodeName ?? ""} · ${t.observed.packetsOut} out / ${t.observed.packetsIn} in`,
    "",
    "## Probe",
    "",
    t.probe.httpStatus != null ? `HTTP ${t.probe.httpStatus} in ${t.probe.totalMs} ms` : `no answer: ${t.probe.error ?? "—"}`,
    "",
    "## Gateways",
    "",
    ...gw.map((g) => `- ${g.name} (${g.nodeId}) · ${g.online ? "online" : "offline"}`),
    "",
    "## Logs",
    "",
    ...s.logs.slice(-5).map(logText),
    "",
  ].join("\n");
}
