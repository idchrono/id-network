// Client composite stories (plan #144 AC): the real page compositions rendered with a fixture store and a no-op
// client context, so the Storybook review covers the shapes the pages actually render — not a second mock markup.
import type { Meta, StoryObj } from "@storybook/react-vite";
import { useEffect } from "react";
import type { ReactNode } from "react";
import { AppHeader, ConfirmProvider, TokenGate } from "@idnet/ui";
import { createStore, initStore, reducer, StoreContext, type ClientStore, type DiagSub } from "../store";
import { ClientContext, type ClientCtx } from "../client";
import type { Profile, RouteTrace, StateFrame, TempReport, UpdateResponse } from "../types";
import ConnectionPage from "../pages/ConnectionPage";
import DevicesPage from "../pages/DevicesPage";
import RoutingPage from "../pages/RoutingPage";
import DiagnosticsPage from "../pages/DiagnosticsPage";
import TracePanel from "../pages/diagnostics/TracePanel";
import UpdatePanel from "../pages/updates/UpdatePanel";
import StaleBuildFlag from "../components/StaleBuildFlag";
import { RULES_MODE_KEY } from "../pages/routing/TrafficRulesPanel";
import "../style.css";

const PROFILES: Profile[] = [
  // #351: the device's ONE profile — the composite renders the single-profile Connection
  { id: "p1", name: "home-network-via-frankfurt-office-gateway-primary", host: "mesh-control.example-company-infrastructure.net", tcpPort: 443, udpPort: 443, serverPubHex: "ab".repeat(32), network: "corp" },
];

const STATE = {
  state: "connected",
  status: "connected",
  peers: [
    { nodeId: "aa11", name: "peer-a", overlayIp: "10.77.0.2", dnsName: "peer-a.mesh", online: true, gateway: true },
    { nodeId: "bb22", name: "peer-b", overlayIp: "10.77.0.3", dnsName: "peer-b.mesh", online: false },
  ],
  appVersion: "2026.10.26",
  overlayIp: "10.77.0.1",
  profile: "home-network-via-frankfurt-office-gateway-primary",
  gateways: [{ nodeId: "gw1", name: "frankfurt", overlayIp: "10.77.0.2" }],
  activeGateway: "gw1",
  platform: { name: "Linux", apps: true, localExit: true, routeTrace: true, networkReset: true }, // spec #300/#337: a desktop host — Diagnostics carries Route trace and the Network settings card
} satisfies StateFrame & Record<string, unknown>;

// The routing wire fixture (plan one-routing-table #283): the DIRECT pair leading, a gateway domain row, an
// ip→gateway row (issue #622 — the CIDR rides the same node's band), a block row and a disabled app row —
// the shape GET /api/routing answers, Default auto (the key absent).
const TABLE_ROWS = [
  { id: "a1", kind: "ip", match: "192.168.1.0/24", action: "local", nodeId: null, enabled: true },
  { id: "a2", kind: "ip", match: "10.0.0.0/8", action: "local", nodeId: null, enabled: true },
  { id: "a3", kind: "domain", match: "mail\\.", action: "gateway", nodeId: "gw1", enabled: true },
  { id: "a6", kind: "ip", match: "203.0.113.0/24", action: "gateway", nodeId: "gw1", enabled: true },
  { id: "a4", kind: "domain", match: "(?:^|\\.)tracker\\.net$", action: "block", nodeId: null, enabled: true },
  { id: "a5", kind: "app", match: "org.mozilla.firefox", action: "gateway", nodeId: "gw1", enabled: false },
] as const;
const ROUTING = {
  rules: TABLE_ROWS.map((r) => ({ ...r })),
  transport: "udp",
} as const; // #352: the dnsMode/dnsProviders keys are gone from the contract — DNS egress is fixed, there is nothing to mirror; #353: observeDns left with the capture flag
// Spec #370: the slot-ceiling fixture — 16 enabled app→gateway rows crossing the cgroup-v2 host's 15 slots (gw1 plus
// 15 offline peers, the table's usual awkwardness). The draft-time advisory band reads it; the overflow story adds the
// live session's slotless node (the runtime banner + the per-row marker), the band story renders it idle (band alone).
const SLOTS_ROWS = Array.from({ length: 16 }, (_, i) => ({
  id: "s" + (i + 1),
  kind: "app" as const,
  match: `com.example.slotapp${String(i + 1).padStart(2, "0")}`,
  action: "gateway" as const,
  nodeId: i === 0 ? "gw1" : `node-${String(i + 1).padStart(2, "0")}`,
  enabled: true,
}));
// Spec #370: the slot-capable platform patch — the composite's Linux host answers the 15-slot ceiling (Rt.AppSlots 16
// − the reserved slot 0) with per-app exit nodes on; hosts without the mechanism keep STATE.platform as it is.
const SLOTS_PLATFORM = { ...STATE.platform, appExitNodes: true, appExitNodeSlots: 15 };
// Issue #662 — the inert-app-rows posture: a macOS-shaped host (appLocal false) whose table runs the "this device"
// default with an enabled app→gateway row (no block rows — the store's law keeps that posture legal). GET /api/routing
// answers `appRowsInertReason` and the page shows its one dim line (#routing-app-inert) under the policy strip.
const APP_INERT_ROWS = [
  { id: "a1", kind: "ip", match: "192.168.1.0/24", action: "local", nodeId: null, enabled: true },
  { id: "a3", kind: "domain", match: "mail\\.", action: "gateway", nodeId: "gw1", enabled: true },
  { id: "a5", kind: "app", match: "ru.keepcoder.Telegram", action: "gateway", nodeId: "gw1", enabled: true },
] as const;
const APP_INERT_PLATFORM = { ...STATE.platform, name: "macOS", appLocal: false, appLocalReason: "this device for app groups on macOS is awaiting verification on macOS 26" };
const APP_INERT_REASON = `under the "this device" target on macOS, an app → node row steers only traffic a domain or ip rule already routes into the tunnel — the app's own connections leave direct until app mode is verified`;
const OFFER: UpdateResponse = { state: "update-available", version: "2026.10.26-9f8e7d", latestVersion: "2026.10.26-9f8e7d", autoUpdate: false, source: "https://github.com/idchrono/id-network/releases/latest/download/" };
// The UpdatePanel states (plan #183): every variant renders the same composite with a different /api/update fixture.
const UP_TO_DATE: UpdateResponse = { state: "up-to-date", version: "2026.10.20-1a2b3c", latestVersion: "2026.10.20-1a2b3c", autoUpdate: false, source: "https://github.com/idchrono/id-network/releases/latest/download/" };
// Spec #301: the three outcomes a check records when it finds NO offer — each renders ONE #update-last-check line whose tone says
// whether the source could not be read (warn) or simply had nothing for this machine (dim). The stamp is relative to render time so
// the line reads "last check 4 min ago", exactly as the demo's fixtures do.
const CHECKED_AT = new Date(Date.now() - 4 * 60_000).toISOString();
const CHECK_SOURCE = "https://github.com/idchrono/id-network/releases/latest/download/";
const NOT_NEWER: UpdateResponse = { state: "up-to-date", currentVersion: "2026.10.20-1a2b3c", latestVersion: "2026.10.20-1a2b3c", autoUpdate: false, source: CHECK_SOURCE, lastCheck: { atUtc: CHECKED_AT, outcome: "not-newer", detail: "2026.10.20-1a2b3c" } };
const UNREACHABLE: UpdateResponse = { state: "up-to-date", currentVersion: "2026.10.20-1a2b3c", autoUpdate: false, source: CHECK_SOURCE, lastCheck: { atUtc: CHECKED_AT, outcome: "unreachable", detail: "The SSL connection could not be established: certificate verify failed" } };
const NO_ARTIFACT: UpdateResponse = { state: "up-to-date", currentVersion: "2026.10.20-1a2b3c", latestVersion: "2026.10.26-9f8e7d", autoUpdate: false, source: CHECK_SOURCE, lastCheck: { atUtc: CHECKED_AT, outcome: "no-artifact", detail: "the official feed publishes no client artifact for osx-arm64" } };
const ERRORED: UpdateResponse = { state: "error", version: "2026.10.26-9f8e7d", latestVersion: "2026.10.26-9f8e7d", error: "download failed: sha256 mismatch — the artifact was not applied", autoUpdate: false, source: "https://github.com/idchrono/id-network/releases/latest/download/" };
// Issue #183: the auto-update switch variants — off (the default, pressable), on, and a deploy pin (read-only, effective value shows).
const AUTO_UPDATE_ON: UpdateResponse = { ...OFFER, autoUpdate: true };
const AUTO_UPDATE_PINNED: UpdateResponse = { ...OFFER, autoUpdate: true, autoUpdatePinned: true };
/** The `update` fixture value meaning "the GET never answers" — the panel sits in its quiet waiting row (plan #183). */
const PENDING = "pending" as const;
const REPORT = {
  runId: "r1",
  startedUtc: "2026-01-01T00:00:00Z",
  durationMs: 3456,
  layers: [
    { layer: "server", checks: [{ id: "server-tcp", layer: "server", title: "Server reachable", status: "pass", detail: "rtt 12 ms", hint: null, durationMs: 12 }] },
    { layer: "dns", checks: [{ id: "doh", layer: "dns", title: "DNS forwarder reachable", status: "fail", detail: "timed out", hint: "provider blocked via tunnel", durationMs: 5000 }] },
  ],
};

// Spec #237 S3: the Diagnostics → Storage fixture — the same three debris classes the demo seeds, so the composite and
// the demo captures show one and the same machine.
const TEMP: TempReport = {
  totalBytes: 148_812_544,
  totalCount: 6,
  items: [
    { id: "update-downloads", label: "downloaded updates", root: "/tmp", bytes: 111_042_304, count: 2 },
    { id: "exe-leftovers", label: "crashed-update binaries", root: "/usr/local/bin", bytes: 37_748_736, count: 1 },
    { id: "settings-tmp", label: "abandoned settings writes", root: "/home/alice/.config/idnet", bytes: 21_504, count: 3 },
  ],
};

// Spec #300: the Diagnostics → Route trace fixtures — the shape POST /api/diag/trace answers (the backend golden's hop and
// problem wording): ok (the row's exit node carried the flow, the site answered) and problem (the engine sent the flow via
// another node than predicted, and the site never answered).
const TRACE_OK: RouteTrace = {
  traceId: "t1",
  startedUtc: "2026-01-01T00:00:00Z",
  durationMs: 214,
  target: { scheme: "https", host: "mail.example.com", port: 443, path: "/", display: "https://mail.example.com:443/" },
  session: { dnsMode: "dns-forwarding", transport: "udp", policyFingerprintBefore: "0123456789abcdef", policyFingerprintAfter: "0123456789abcdef" },
  dns: { resolver: "forwarder", answeredBy: "https://cloudflare-dns.com/dns-query", fromCache: false, durationMs: 23, addresses: ["203.0.113.10"], probedAddress: "203.0.113.10", observedDomains: ["mail.example.com"] },
  predicted: {
    layer: "tunnel",
    action: "gateway",
    source: "row",
    rowIndex: 2,
    nodeId: "gw1",
    nodeName: "frankfurt",
    steps: [
      { rowIndex: 0, what: "ip 192.168.1.0/24 → local", outcome: "no match" },
      { rowIndex: 1, what: "ip 10.0.0.0/8 → local", outcome: "no match" },
      { rowIndex: 2, what: "domain mail\\. → gateway frankfurt", outcome: "gateway frankfurt chosen" },
    ],
  },
  observed: { seenByEngine: true, verdict: "peer", nodeId: "gw1", nodeName: "frankfurt", packetsOut: 14, packetsIn: 11 },
  probe: { connectMs: 38, tlsMs: 71, httpStatus: 200, totalMs: 182 },
  hops: [
    { kind: "device", label: "this device", status: "pass", detail: "udp transport · dns dns-forwarding" },
    { kind: "dns", label: "forwarder https://cloudflare-dns.com/dns-query", status: "pass", detail: "mail.example.com → 203.0.113.10" },
    { kind: "layer", label: "tunnel", status: "pass", detail: "engine saw 14 out / 11 in" },
    { kind: "rule", label: "row #3 → frankfurt", status: "pass" },
    { kind: "exit", label: "frankfurt", status: "pass", detail: "frankfurt (row #3)" },
    { kind: "destination", label: "mail.example.com:443", status: "pass", detail: "HTTP 200 in 182 ms" },
  ],
  verdict: { status: "ok", problems: [] },
};
const TRACE_PROBLEM: RouteTrace = {
  ...TRACE_OK,
  traceId: "t2",
  durationMs: 10_046,
  observed: { seenByEngine: true, verdict: "peer", nodeId: "aa11", nodeName: "peer-a", packetsOut: 3, packetsIn: 0 },
  probe: { totalMs: 10_000, error: "connect timed out after 10000 ms" },
  hops: [
    ...TRACE_OK.hops.slice(0, 4),
    { kind: "exit", label: "peer-a", status: "fail", detail: "predicted frankfurt, engine sent via peer-a" },
    { kind: "destination", label: "mail.example.com:443", status: "fail", detail: "connect timed out after 10000 ms" },
  ],
  verdict: { status: "problem", problems: ["predicted frankfurt (row #3), engine sent via peer-a (tail: anchor or first available)", "no answer: connect timed out after 10000 ms"] },
};

type Role = "off" | "exit" | "exit-degraded";

// Plan exit-node-role honesty (#181): the exit ROLE patch for the same fixtures — st.exitNode is the process role (true in
// every state), exitNat carries the last setup outcome the banners fold in.
function rolePatch(role: Role): Partial<StateFrame> {
  if (role === "off") return {};
  return role === "exit"
    ? { exitNode: true, exitNat: { ok: true } }
    : { exitNode: true, exitNat: { ok: false, reason: "iptables -t nat -A IDNET failed: Permission denied — the exit role needs root" } };
}

function makeStore(page: "connection" | "routing" | "devices" | "diagnostics", role: Role = "off", stPatch: Partial<StateFrame> = {}, diagSub?: DiagSub, table: "full" | "empty" | "slots" | "appInert" = "full"): ClientStore {
  const appInert = table === "appInert"; // issue #662: the inert-app-rows posture — the "this device" default + the reason on the store
  const rows = (table === "empty" ? [] : table === "slots" ? SLOTS_ROWS : appInert ? APP_INERT_ROWS : TABLE_ROWS).map((r, i) => ({ uid: `u${i}`, ...r }));
  return createStore(reducer, {
    ...initStore(),
    page,
    ...(diagSub !== undefined && { diagSub }),
    profiles: PROFILES,
    st: { ...STATE, ...rolePatch(role), ...stPatch } as never,
    // plan one-routing-table #283: the composite renders the table with the fixture rows — saved, no draft; the strip's
    // Refused tile reads the same stats refusal counter (stats drops.refusedFilter) the block rows drive.
    rules: rows,
    exitSaved: { rules: rows, default: appInert ? "local" : "" },
    exitDefault: appInert ? "local" : "",
    appRowsInertReason: appInert ? APP_INERT_REASON : null,
    stats: { rxBps: 120_000, txBps: 15_000, session: { uptimeSec: 3600, rxBytes: 9e8, txBytes: 8e7, rxPackets: 1e6, txPackets: 9e5 }, cumulative: { drops: { refusedFilter: 486 } } },
  });
}

function Providers({ page, update = OFFER, role = "off", st: stPatch = {}, diagSub, table = "full", children }: { page: Parameters<typeof makeStore>[0]; update?: UpdateResponse | typeof PENDING; role?: Role; st?: Partial<StateFrame>; diagSub?: DiagSub; table?: "full" | "empty" | "slots" | "appInert"; children: ReactNode }) {
  const store = makeStore(page, role, stPatch, diagSub, table);
  const api = async (path: string) => {
    const key = path.split("?")[0];
    if (key === "/api/update") return update === PENDING ? new Promise<UpdateResponse>(() => {}) : update;
    if (key === "/api/routing") return ROUTING;
    if (key === "/api/profiles") return { profiles: PROFILES, activeId: "p1" };
    if (key === "/api/diag/last") return REPORT;
    // spec #337: a reset in the composite answers the host's verified verdict, so the confirm → success line is reviewable here too
    if (key === "/api/diag/reset-network") return { ok: true, leftovers: false, detail: "network settings reset — routes, firewall rules, the exit-node NAT and the DNS override were removed." };
    if (key === "/api/temp") return TEMP; // the Storage panel's inventory (spec #237 S3)
    if (key === "/api/temp/clean") return { freedBytes: TEMP.totalBytes, removed: TEMP.totalCount, failed: [] };
    if (key === "/api/apps") return { apps: [] };
    return {};
  };
  const noop = async () => {};
  const ctx: ClientCtx = {
    d: store.dispatch,
    getState: store.getState,
    api: api as ClientCtx["api"],
    toast: () => {},
    refreshProfiles: async () => PROFILES,
    refreshRoutingSettings: noop,
    doConnect: noop,
    reconnect: async () => false,
    saveTrafficRules: async () => true,
    copyText: async () => {},
  };
  return (
    <StoreContext.Provider value={store}>
      <ClientContext.Provider value={ctx}>
        <ConfirmProvider>{children}</ConfirmProvider>
      </ClientContext.Provider>
    </StoreContext.Provider>
  );
}

const meta = { title: "Client/Composites" } satisfies Meta;
export default meta;
type Story = StoryObj<typeof meta>;

export const ConnectionHero: Story = { render: () => <Providers page="connection"><ConnectionPage hidden={false} /></Providers> };
// plan #196: the Connecting frame — the hero's toggle is an active "Disconnect" aborting the attempt, never a dead "Connecting…".
const CONNECTING: Partial<StateFrame> = { state: "connecting", status: "connecting to mesh-control.example-company-infrastructure.net (control :443, data udp :51820)…", overlayIp: null };
export const ConnectionConnecting: Story = { name: "Connection — connecting (active Disconnect)", render: () => <Providers page="connection" st={CONNECTING}><ConnectionPage hidden={false} /></Providers> };
// Issue #456: the hero's badge, restore button and LAN-only route key on st.leakGuard, not on the error state —
// the two lost-connection shapes the guard frame and a guard-less host each produce.
const GUARD_BLOCKING: Partial<StateFrame> = { state: "idle", status: "leak guard active — internet blocked, retrying", leakGuard: true, overlayIp: null, activeGateway: null, appSlotOverflow: null };
export const ConnectionLeakGuardBlocking: Story = { name: "Connection — leak guard blocking (idle)", render: () => <Providers page="connection" st={GUARD_BLOCKING}><ConnectionPage hidden={false} /></Providers> };
const LOST_NO_GUARD: Partial<StateFrame> = { state: "idle", status: "error: reconnect failed after 20 attempts — press Connect", leakGuard: false, overlayIp: null, activeGateway: null, appSlotOverflow: null };
export const ConnectionLostNoGuard: Story = { name: "Connection — connection lost (no guard)", render: () => <Providers page="connection" st={LOST_NO_GUARD}><ConnectionPage hidden={false} /></Providers> };
export const UpdatePanelOffer: Story = { name: "UpdatePanel — offer", render: () => <Providers page="connection"><UpdatePanel /></Providers> };
export const UpdatePanelUpToDate: Story = { name: "UpdatePanel — up to date", render: () => <Providers page="connection" update={UP_TO_DATE}><UpdatePanel /></Providers> };
export const UpdatePanelError: Story = { name: "UpdatePanel — error", render: () => <Providers page="connection" update={ERRORED}><UpdatePanel /></Providers> };
export const UpdatePanelChecking: Story = { name: "UpdatePanel — checking (no snapshot yet)", render: () => <Providers page="connection" update={PENDING}><UpdatePanel /></Providers> };
// Issue #271 AC 4: no source ever announced — the warn line says the quiet part. And the header flag (Approach 2): the same
// stale stamp pair the #271 support screenshot carries, in the #ver line exactly as the shell renders it.
// Spec #301: a check that found nothing, in each tone — dim "nothing newer" / dim "no artifact", warn "could not read the source".
export const UpdatePanelNotNewer: Story = { name: "UpdatePanel — not newer (dim)", render: () => <Providers page="connection" update={NOT_NEWER}><UpdatePanel /></Providers> };
export const UpdatePanelUnreachable: Story = { name: "UpdatePanel — source unreachable (warn)", render: () => <Providers page="connection" update={UNREACHABLE}><UpdatePanel /></Providers> };
export const UpdatePanelNoArtifact: Story = { name: "UpdatePanel — no artifact for this platform (dim)", render: () => <Providers page="connection" update={NO_ARTIFACT}><UpdatePanel /></Providers> };
const STALE_STAMPS: Partial<StateFrame> = { appVersion: "2026.11.16.001945", serverVersion: "2026.11.18.222915" };
export const HeaderStaleFlag: Story = {
  name: "Header — stale build flag",
  render: () => (
    <Providers page="connection" st={STALE_STAMPS}>
      <AppHeader product="client" version={<>{/* the shell's #ver string, built the same way App.tsx builds it */}v2026.11.16.001945 · server v2026.11.18.222915<StaleBuildFlag /></>} />
    </Providers>
  ),
};
// Issue #183: the auto-update switch states — default OFF, ON, and the deploy-pinned row (disabled, effective value, pin hint).
export const UpdatePanelAutoUpdateOff: Story = { name: "UpdatePanel — auto-update off", render: () => <Providers page="connection" update={OFFER}><UpdatePanel /></Providers> };
export const UpdatePanelAutoUpdateOn: Story = { name: "UpdatePanel — auto-update on", render: () => <Providers page="connection" update={AUTO_UPDATE_ON}><UpdatePanel /></Providers> };
export const UpdatePanelAutoUpdatePinned: Story = { name: "UpdatePanel — auto-update pinned (deploy override)", render: () => <Providers page="connection" update={AUTO_UPDATE_PINNED}><UpdatePanel /></Providers> };
export const PolicyStrip: Story = { render: () => <Providers page="routing"><RoutingPage hidden={false} /></Providers> };
// plan one-routing-table #283: the one ordered table — a populated table (direct rows pinned on top) and the empty
// posture. Spec #358 retired the Local network card that used to ride below both — the page is the rules table only,
// and RulesEmpty is the empty-table posture.
export const RulesTable: Story = { name: "Traffic — one ordered table", render: () => <Providers page="routing" table="full"><RoutingPage hidden={false} /></Providers> };
export const RulesEmpty: Story = { name: "Traffic — empty table", render: () => <Providers page="routing" table="empty"><RoutingPage hidden={false} /></Providers> };
// Issue #366 text mode: the whole table as grouped plain text — the same fixture rows the RulesTable story shows,
// rendered through the grammar. The table|text pick persists per browser, so the wrapper seeds the pick BEFORE the
// panel mounts (the panel reads it in its own mount) and removes it on unmount — the other composites keep the
// table default.
function TextMode({ children }: { children: ReactNode }) {
  localStorage.setItem(RULES_MODE_KEY, "text");
  useEffect(() => () => localStorage.removeItem(RULES_MODE_KEY), []);
  return <>{children}</>;
}
export const RulesTextMode: Story = { name: "Traffic — text mode", render: () => <Providers page="routing" table="full"><TextMode><RoutingPage hidden={false} /></TextMode></Providers> };
// Spec #370 — the two slot moments: the draft-time advisory band (an IDLE host whose 16-row draft crosses the 15-slot
// ceiling — band alone, Save stays enabled) and the runtime overflow (connected, the 16th node slotless — band + the
// kernel-worded banner + the marker on the row that names it).
const SLOTS_IDLE: Partial<StateFrame> = { state: "idle", status: "disconnected", overlayIp: null, profile: null, appSlotOverflow: null, platform: SLOTS_PLATFORM };
const SLOTS_OVERFLOW: Partial<StateFrame> = { platform: SLOTS_PLATFORM, appSlotOverflow: ["node-16"] };
export const RulesSlotBand: Story = { name: "Traffic — slot advisory (idle, draft over the ceiling)", render: () => <Providers page="routing" table="slots" st={SLOTS_IDLE}><RoutingPage hidden={false} /></Providers> };
export const RulesSlotOverflow: Story = { name: "Traffic — live slot overflow (banner + row marker)", render: () => <Providers page="routing" table="slots" st={SLOTS_OVERFLOW}><RoutingPage hidden={false} /></Providers> };
// Issue #662 — the app-rows-inert hint: the macOS-shaped host under the "this device" default with an enabled app
// row carries GET /api/routing's `appRowsInertReason`; the page shows it as its one dim line (#routing-app-inert).
export const RulesAppRowsInert: Story = { name: "Traffic — app rows inert under this device (macOS)", render: () => <Providers page="routing" table="appInert" st={{ platform: APP_INERT_PLATFORM }}><RoutingPage hidden={false} /></Providers> };
export const PeerTable: Story = { render: () => <Providers page="devices"><DevicesPage hidden={false} /></Providers> };
export const DiagnosticLayer: Story = { render: () => <Providers page="diagnostics"><DiagnosticsPage hidden={false} /></Providers> };
// Spec #337: the Network settings card under the Checklist — the default frame is CONNECTED (the button disabled with the
// "disconnect first" line; DiagnosticLayer shows exactly that) and the idle frame is the one that enables the danger action.
const IDLE: Partial<StateFrame> = { state: "idle", status: "disconnected", overlayIp: null, profile: null };
export const DiagnosticsResetIdle: Story = { name: "Diagnostics — Network settings (idle, enabled)", render: () => <Providers page="diagnostics" st={IDLE}><DiagnosticsPage hidden={false} /></Providers> };
export const DiagnosticsResetBlocked: Story = { name: "Diagnostics — Network settings (connected, blocked)", render: () => <Providers page="diagnostics"><DiagnosticsPage hidden={false} /></Providers> };
export const DiagnosticsTrace: Story = { name: "Diagnostics — Route trace (no trace yet)", render: () => <Providers page="diagnostics" diagSub="trace"><DiagnosticsPage hidden={false} /></Providers> };
export const DiagnosticsTraceOk: Story = { name: "Diagnostics — Route trace ok", render: () => <Providers page="diagnostics" diagSub="trace"><TracePanel initial={TRACE_OK} /></Providers> };
export const DiagnosticsTraceProblem: Story = { name: "Diagnostics — Route trace problem", render: () => <Providers page="diagnostics" diagSub="trace"><TracePanel initial={TRACE_PROBLEM} /></Providers> };
export const DiagnosticsStorage: Story = { name: "Diagnostics — Storage (temp files)", render: () => <Providers page="diagnostics" diagSub="storage"><DiagnosticsPage hidden={false} /></Providers> };

// Plan #181: the same surfaces under the exit ROLE — Traffic whole-page-disabled with banners (NAT degraded shape) and
// Connection with no exit-target picker and the accent EXIT NODE hero chip. (#352: the DNS page and its exit-role
// story left with the page — the exit role's DNS forcing is an engine fact the hero banner already names.)
export const ExitRoleConnection: Story = { name: "Exit role — Connection", render: () => <Providers page="connection" role="exit"><ConnectionPage hidden={false} /></Providers> };
export const ExitRoleTraffic: Story = { name: "Exit role — Traffic (NAT degraded)", render: () => <Providers page="routing" role="exit-degraded"><RoutingPage hidden={false} /></Providers> };

// Issue #455: the sign-in gate while the host is unreachable — the shell keeps the stored token and renders the retry
// line on the gate's error slot while its backoff ladder climbs (the live stream's own 1 s → 30 s steps). The reason is
// the host's failure text; here the restarting-host case the demo switch (IDNET_UI_DEMO_BOOT=unavailable) models.
export const SignInHostUnreachable: Story = {
  name: "Sign-in — host unreachable (retrying)",
  render: () => (
    <TokenGate
      product="client"
      subtitle="Enter the token printed at startup."
      error="cannot reach the client — retrying (the client is restarting)"
      onSubmit={() => undefined}
    />
  ),
};
