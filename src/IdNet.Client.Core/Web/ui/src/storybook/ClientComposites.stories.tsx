// Client composite stories (plan #144 AC): the real page compositions rendered with a fixture store and a no-op
// client context, so the Storybook review covers the shapes the pages actually render — not a second mock markup.
import type { Meta, StoryObj } from "@storybook/react-vite";
import type { ReactNode } from "react";
import { AppHeader, ConfirmProvider } from "@idnet/ui";
import { createStore, initStore, reducer, StoreContext, type ClientStore, type DiagSub } from "../store";
import { ClientContext, type ClientCtx } from "../client";
import type { Profile, RouteTrace, StateFrame, TempReport, UpdateResponse } from "../types";
import ConnectionPage from "../pages/ConnectionPage";
import DnsPage from "../pages/DnsPage";
import FirewallPage from "../pages/FirewallPage";
import ProfilesPage from "../pages/ProfilesPage";
import RoutingPage from "../pages/RoutingPage";
import DiagnosticsPage from "../pages/DiagnosticsPage";
import TracePanel from "../pages/diagnostics/TracePanel";
import UpdatePanel from "../pages/updates/UpdatePanel";
import StaleBuildFlag from "../components/StaleBuildFlag";
import "../style.css";

const PROFILES: Profile[] = [
  { id: "p1", name: "home-network-via-frankfurt-office-gateway-primary", host: "mesh-control.example-company-infrastructure.net", tcpPort: 443, udpPort: 443, serverPubHex: "ab".repeat(32), network: "corp" },
  { id: "p2", name: "lab", host: "10.0.0.5", tcpPort: 8443, udpPort: 8443 },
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

// The routing wire fixture (plan one-routing-table #283): the DIRECT pair leading, a gateway domain row, a block row
// and a disabled app row — the shape GET /api/routing answers, Default auto (the key absent).
const TABLE_ROWS = [
  { id: "a1", kind: "ip", match: "192.168.1.0/24", action: "local", nodeId: null, enabled: true },
  { id: "a2", kind: "ip", match: "10.0.0.0/8", action: "local", nodeId: null, enabled: true },
  { id: "a3", kind: "domain", match: "mail\\.", action: "gateway", nodeId: "gw1", enabled: true },
  { id: "a4", kind: "domain", match: "(?:^|\\.)tracker\\.net$", action: "block", nodeId: null, enabled: true },
  { id: "a5", kind: "app", match: "org.mozilla.firefox", action: "gateway", nodeId: "gw1", enabled: false },
] as const;
const ROUTING = {
  rules: TABLE_ROWS.map((r) => ({ ...r })),
  observeDns: true,
  transport: "udp",
  dnsMode: "dns-forwarding",
  dnsProviders: ["cloudflare", "google"],
} as const;
const OFFER: UpdateResponse = { state: "update-available", version: "2026.10.26-9f8e7d", latestVersion: "2026.10.26-9f8e7d", autoUpdate: false, source: "https://mesh-control.example-company-infrastructure.net/downloads/" };
// The UpdatePanel states (plan #183): every variant renders the same composite with a different /api/update fixture.
const UP_TO_DATE: UpdateResponse = { state: "up-to-date", version: "2026.10.20-1a2b3c", latestVersion: "2026.10.20-1a2b3c", autoUpdate: false, source: "https://mesh-control.example-company-infrastructure.net/downloads/" };
// Issue #271 AC 4: connected, nothing ever announced — the shape UpdateService really answers with (no source ⇒ no check ever ran).
const NO_SOURCE: UpdateResponse = { state: "up-to-date", autoUpdate: false };
// Spec #301: the three outcomes a check records when it finds NO offer — each renders ONE #update-last-check line whose tone says
// whether the source could not be read (warn) or simply had nothing for this machine (dim). The stamp is relative to render time so
// the line reads "last check 4 min ago", exactly as the demo's fixtures do.
const CHECKED_AT = new Date(Date.now() - 4 * 60_000).toISOString();
const CHECK_SOURCE = "https://mesh-control.example-company-infrastructure.net/downloads/";
const NOT_NEWER: UpdateResponse = { state: "up-to-date", currentVersion: "2026.10.20-1a2b3c", latestVersion: "2026.10.20-1a2b3c", autoUpdate: false, source: CHECK_SOURCE, lastCheck: { atUtc: CHECKED_AT, outcome: "not-newer", detail: "2026.10.20-1a2b3c" } };
const UNREACHABLE: UpdateResponse = { state: "up-to-date", currentVersion: "2026.10.20-1a2b3c", autoUpdate: false, source: CHECK_SOURCE, lastCheck: { atUtc: CHECKED_AT, outcome: "unreachable", detail: "The SSL connection could not be established: certificate verify failed" } };
const NO_ARTIFACT: UpdateResponse = { state: "up-to-date", currentVersion: "2026.10.20-1a2b3c", latestVersion: "2026.10.26-9f8e7d", autoUpdate: false, source: CHECK_SOURCE, lastCheck: { atUtc: CHECKED_AT, outcome: "no-artifact", detail: "the selected source publishes no client artifact for osx-arm64" } };
const ERRORED: UpdateResponse = { state: "error", version: "2026.10.26-9f8e7d", latestVersion: "2026.10.26-9f8e7d", error: "download failed: sha256 mismatch — the artifact was not applied", autoUpdate: false, source: "https://mesh-control.example-company-infrastructure.net/downloads/" };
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

function makeStore(page: "connection" | "profiles" | "dns" | "routing" | "firewall" | "diagnostics", role: Role = "off", stPatch: Partial<StateFrame> = {}, diagSub?: DiagSub, table: "full" | "empty" = "full"): ClientStore {
  const rows = table === "empty" ? [] : TABLE_ROWS.map((r, i) => ({ uid: `u${i}`, ...r }));
  return createStore(reducer, {
    ...initStore(),
    page,
    ...(diagSub !== undefined && { diagSub }),
    profiles: PROFILES,
    activeId: "p1",
    st: { ...STATE, ...rolePatch(role), ...stPatch } as never,
    dnsMode: "dns-forwarding",
    dnsProviders: ["cloudflare", "google"],
    systemDns: [{ address: "192.168.1.1", source: "Wi-Fi" }], // plan system-dns #167 — the Dns page story shows the detected row
    accessRules: [{ id: "ar1", nodeId: "aa11", action: "block", ports: [{ start: 22, end: 22 }] }],
    portForwards: [{ id: "pf1", listenPort: 8080, targetIp: "10.0.0.2", targetPort: 80 }],
    // plan one-routing-table #283: the composite renders the table with the fixture rows — saved, no draft; the strip's
    // Refused tile reads the same stats refusal counter (stats drops.refusedFilter) the block rows drive.
    rules: rows,
    exitSaved: { rules: rows, default: "" },
    exitDefault: "",
    stats: { rxBps: 120_000, txBps: 15_000, session: { uptimeSec: 3600, rxBytes: 9e8, txBytes: 8e7, rxPackets: 1e6, txPackets: 9e5 }, cumulative: { drops: { accessBlocked: 3, refusedFilter: 486 } } },
  });
}

function Providers({ page, update = OFFER, role = "off", st: stPatch = {}, diagSub, table = "full", children }: { page: Parameters<typeof makeStore>[0]; update?: UpdateResponse | typeof PENDING; role?: Role; st?: Partial<StateFrame>; diagSub?: DiagSub; table?: "full" | "empty"; children: ReactNode }) {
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
    if (key === "/api/access-rules") return { rules: store.getState().accessRules };
    if (key === "/api/port-forwards") return { forwards: store.getState().portForwards };
    if (key === "/api/apps") return { apps: [] };
    return {};
  };
  const noop = async () => {};
  const ctx: ClientCtx = {
    d: store.dispatch,
    getState: store.getState,
    api: api as ClientCtx["api"],
    toast: () => {},
    refreshProfiles: async () => ({ profiles: PROFILES, activeId: "p1" }),
    refreshRoutingSettings: noop,
    refreshAccessRules: noop,
    refreshPortForwards: noop,
    pushSelection: () => {},
    doConnect: noop,
    reconnect: async () => false,
    selectGateway: noop,
    saveTrafficRules: async () => true,
    togglePeerAccess: noop,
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
export const UpdatePanelOffer: Story = { name: "UpdatePanel — offer", render: () => <Providers page="connection"><UpdatePanel /></Providers> };
export const UpdatePanelUpToDate: Story = { name: "UpdatePanel — up to date", render: () => <Providers page="connection" update={UP_TO_DATE}><UpdatePanel /></Providers> };
export const UpdatePanelError: Story = { name: "UpdatePanel — error", render: () => <Providers page="connection" update={ERRORED}><UpdatePanel /></Providers> };
export const UpdatePanelChecking: Story = { name: "UpdatePanel — checking (no snapshot yet)", render: () => <Providers page="connection" update={PENDING}><UpdatePanel /></Providers> };
// Issue #271 AC 4: no source ever announced — the warn line says the quiet part. And the header flag (Approach 2): the same
// stale stamp pair the #271 support screenshot carries, in the #ver line exactly as the shell renders it.
export const UpdatePanelNoSource: Story = { name: "UpdatePanel — no update source (warn)", render: () => <Providers page="connection" update={NO_SOURCE}><UpdatePanel /></Providers> };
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
// plan one-routing-table #283: the one ordered table — a populated table (direct rows pinned on top) and the empty posture.
export const RulesTable: Story = { name: "Traffic — one ordered table", render: () => <Providers page="routing" table="full"><RoutingPage hidden={false} /></Providers> };
export const RulesEmpty: Story = { name: "Traffic — empty table", render: () => <Providers page="routing" table="empty"><RoutingPage hidden={false} /></Providers> };
export const PeerTable: Story = { render: () => <Providers page="firewall"><FirewallPage hidden={false} /></Providers> };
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
export const DnsSummary: Story = { render: () => <Providers page="connection"><ConnectionPage hidden={false} /></Providers> };
export const ProfilesManagement: Story = { render: () => <Providers page="profiles"><ProfilesPage hidden={false} /></Providers> };
export const DnsSettings: Story = { render: () => <Providers page="dns"><DnsPage hidden={false} /></Providers> };
// Spec #345: the Local network card below the DNS card — DnsSettings shows it populated (the fixture table leads with
// the `ip → local` rows), this one the empty-table posture with its warn line.
export const DnsLocalNetworkEmpty: Story = { name: "DNS — Local network (empty table)", render: () => <Providers page="dns" table="empty"><DnsPage hidden={false} /></Providers> };

// Plan #181: the same three surfaces under the exit ROLE — Traffic/DNS whole-page-disabled with banners, Connection with
// no exit-target picker, forced-system DnsSummary and the accent EXIT NODE hero chip (Traffic in the degraded-NAT shape).
export const ExitRoleConnection: Story = { name: "Exit role — Connection", render: () => <Providers page="connection" role="exit"><ConnectionPage hidden={false} /></Providers> };
export const ExitRoleTraffic: Story = { name: "Exit role — Traffic (NAT degraded)", render: () => <Providers page="routing" role="exit-degraded"><RoutingPage hidden={false} /></Providers> };
export const ExitRoleDns: Story = { name: "Exit role — DNS", render: () => <Providers page="dns" role="exit"><DnsPage hidden={false} /></Providers> };
