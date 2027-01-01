// Wire shapes of the local REST/SSE surface (/api/*) as consumed by this UI. Ported 1:1 from what app.js read;
// the server (C# anonymous objects) is the source of truth and none of these fields may be renamed here without a reason.

// The four pages of the shell (plan #144, minus Profiles with #351 and minus DNS with #352 — DNS egress is fixed, the
// page is retired): the ids and the "#/routing" / "#/devices" hashes — #361 renamed the Devices page's id from
// "firewall" to "devices" (the page is a pure peer list now; an old "#/firewall" bookmark lands on it through
// store.ts's LEGACY_PAGES); the labels are Traffic and Devices; Statistics/Logs are Diagnostics sub-tabs. "#/dns" is
// a retired bookmark that lands on Connection (store.ts LEGACY_PAGES), "#/profiles" likewise (#351).
export type PageName = "connection" | "routing" | "devices" | "diagnostics";

export interface Profile {
  id: string;
  name: string;
  host: string;
  tcpPort: number;
  udpPort: number;
  serverPubHex?: string | null; // the server's public key from the imported config; empty = an outdated config (re-import). The device's private key is never sent back
  network?: string | null;
  clientId?: string | null; // the server's id for this device (revocation target) — from the imported config, read-only
  deviceName?: string | null; // the device's DNS label from the config; empty = the OS hostname
}

export interface ProfileListResponse {
  profiles: Profile[]; // #351: the store holds ONE profile — the array carries at most one entry (the shape stayed a list)
  activeId?: string | null; // the stored profile's id (#351: the selection route is gone — the server always answers the one profile's id; the UI no longer picks)
}

export interface PeerInfo {
  nodeId: string;
  name?: string | null;
  overlayIp?: string | null;
  dnsName?: string | null;
  sameSubnet?: boolean; // a LAN endpoint on one of this host's subnets (plan lan-direct #178) — the LAN badge
  directActive?: boolean; // frames to this peer currently bypass the server over the direct path (tooltip wording)
  directEligible?: boolean; // a direct path is possible at all — both sides UDP (plan tcp-badge #186); false greys the badge ("direct needs UDP on both sides"), absent reads as eligible
  online?: boolean;
  lastSeenUtc?: string | null;
  gateway?: boolean; // this peer runs as an exit node
  version?: string | null;
}

export interface GatewayInfo {
  nodeId: string;
  name?: string | null;
  overlayIp?: string | null;
}

export interface PlatformInfo {
  name?: string | null;
  localExit?: boolean; // plan local-exit-node: can this OS do per-destination routing to "this device"
  localExitReason?: string | null;
  filterDomains?: boolean; // plan internet-filter #161: can this OS match DNS names at all (GET /api/state.platform.filterDomains)? false (Android v1) locks the Internet filter's domain side — CIDR entries stay usable
  filterDomainsReason?: string | null; // why not (mirrors the platform's FilterDomainsUnsupported) — the sentence shown while the domain side is locked
  apps?: boolean; // plan linux-per-app-split-tunnel: GET /api/apps answers on this host (Android; Linux on cgroup v2) — the app groups section's gate
  appsReason?: string | null; // why the app list is unavailable (Linux without cgroup v2) — absent elsewhere, the SPA then says "not supported on this platform"
  appExitNodes?: boolean; // plan traffic-rules-app-groups: an app group can name its OWN exit node here (Linux cgroup v2, Android 10+) — gates the node options
  appExitNodesReason?: string | null; // why not while the app list itself works (Android 8–9); null otherwise
  appExitNodeSlots?: number | null; // spec #370: how many SNAT port slots this host's data path gives one app session (Linux cgroup v2: 15) — the capacity advisory's ceiling; absent/null = no slot mechanism (Android/Windows/macOS, cgroup v1), the band stays away
  appLocal?: boolean; // plan macos-app-groups: can an app group take "this device" (false on macOS until the reflection ships)
  appLocalReason?: string | null; // why not while the app list itself works (macOS phase 1); null otherwise
  appPaths?: boolean; // plan macos-app-groups: an app id may be an absolute executable path (macOS CLI tools) — gates the "add by path" row
  routeTrace?: boolean; // spec #300: POST /api/diag/trace answers on this host (the desktops) — gates Diagnostics → Route trace; absent/false hides it
  routeTraceReason?: string | null; // why not ("route trace is desktop-only" on Android); null where it works
  networkReset?: boolean; // spec #337: POST /api/diag/reset-network answers on this host (the desktops) — gates Diagnostics → Network settings; absent/false hides it
  networkResetReason?: string | null; // why not ("network settings reset is desktop-only" on Android, or missing elevation); null where it works
  leakGuard?: boolean; // issue #490: the Leak-guard toggle renders on this host (true on desktops/OpenWrt); false = the block is the VPN itself (Android) and the toggle is hidden
  leakGuardReason?: string | null; // why the toggle is absent ("the VPN itself is the block on this device"); null where it renders
}

// The /api/state frame (also the SSE "state"/"presence" payload shape).
export interface StateFrame {
  state: "idle" | "connecting" | "connected";
  status?: string | null;
  peers?: PeerInfo[] | null;
  appVersion?: string | null;
  serverVersion?: string | null;
  exitNode?: boolean; // plan exit-node-role honesty #181: this PROCESS is the exit node — the role stamped by --exit-node/IDNET_EXIT_NODE, true in EVERY state (idle included), NOT a per-session setting
  exitNat?: { ok: boolean; reason?: string } | null; // plan #181: the last exit-role session's platform NAT outcome ({ ok, reason? }); null/absent = no exit session has run yet (omitted on the wire)
  leakGuard?: boolean | null; // plan leak-guard-desktop: the OS block on plain internet is armed (lifecycle truth of the desktop guard) — true BEFORE the first packet of the first session and after every drop, false/absent on guard-less hosts (Android) and after Disconnect; the hero says LAN-only while it stands off a live session
  transport?: "udp" | "tcp" | null; // plan tcp-data-transport: the data plane IN USE by the live session ("tcp" only when the server offered a data-link); null while idle
  requestedTransport?: "udp" | "tcp" | null; // what this LIVE session asked for — with transport !== it means TCP fell back to UDP (server lacks data-link)
  profile?: string | null; // plan #71 task 02: the LIVE session's profile label (DesktopApp.GetState: Engine.ProfileLabel = the profile's name at connect time) — the hero names the SESSION, not the selection; null/absent while idle (the serializer drops nulls)
  platform?: PlatformInfo | null;
  gateways?: GatewayInfo[] | null;
  activeGateway?: string | null; // the Connection page's pick, incl. the "local" sentinel
  appSlotOverflow?: string[] | null; // spec #370: node ids that got no port slot in the LIVE app session (a hand-edited routing.json naming more nodes than platform.appExitNodeSlots) — null/absent when idle; the Traffic page's overflow banner + per-row markers
  overlayIp?: string | null;
  subnet?: string | null;
  stateSeq?: number | null; // plan android-notification-tap-shows-disconnected task 03: capture-time stamp from DesktopApp.GetState — frames carrying a LOWER seq than the applied one are stale and dropped
}

// GET /api/update — the client self-update state (plan client-auto-update), mirrored from UpdateService.
export interface UpdateResponse {
  currentVersion?: string | null; // this build's stamp
  latestVersion?: string | null; // newest stamp in the source's manifest — absent until one was read
  state: "up-to-date" | "update-available" | "error";
  version?: string | null; // the offer for THIS machine (announcement stamp) — survives an Error so retry stays visible
  url?: string | null; // where POST /api/update/run fetches it from
  error?: string | null; // actionable message while in Error state
  autoUpdate: boolean; // effective switch (CLI/env override > update-settings.json); the toggle writes ONLY the file via POST /api/update/settings
  autoUpdatePinned?: boolean; // plan #183: a deploy-time --auto-update / IDNET_AUTO_UPDATE pin overrides the file — rides only while it stands, so the panel disables the switch (desktop-only; Android's host omits it)
  source?: string | null; // the ONE update source this client checks — the official feed root (GitHub Releases) since spec #461; read-only
  staged?: boolean; // spec #237 S1: a verified artifact is already on disk — the desktop panel swaps Download for Install on this flip (the Android host omits it: its single Install keeps the pre-download + system prompt)
  downloading?: boolean; // spec #237 S1: a download is in flight — the button reads "downloading…"
  stagedBytes?: number; // spec #237 S1: the staged artifact's size — rides only while staged
  downloadedBytes?: number; // spec #237 S1: bytes received by the in-flight fetch — rides only while downloading
  // spec #301: the recorded outcome of the LAST check — how the panel tells "nothing newer published" apart from "the check
  // never reached the source". Optional on purpose: Android's host omits it, and it is absent until a check recorded one.
  lastCheck?: { atUtc: string; outcome: "ok" | "unreachable" | "no-artifact" | "not-newer" | "rejected"; detail?: string | null } | null;
}

export interface DropEntry {
  atUtc: string;
  reason: string;
  detail?: string | null;
  linkUptimeSec?: number | null;
  downtimeSec?: number | null; // still down when the frame was built
  reconnectAttempt?: number | null;
}

export interface DnsRecent {
  domain: string;
  firstIp: string;
  atUtc: string;
}

// The DNS-observation block of a stats frame (plan exit-node-domain-rules / client-dns-modes).
export interface DnsObsFrame {
  mode?: "doh" | string | null; // doh = the DoH resolver IS the observation path (zone-only otherwise)
  port?: number | null;
  redirectInstalled?: boolean;
  forwardedQueries?: number | null;
  failedForwards?: number | null;
  mappedNames?: number | null;
  capturedDomainCount?: number | null; // badge without a list fetch (plan exit-node-domain-capture)
  upstreams?: string[] | null;
  recent?: DnsRecent[] | null;
  dnsMode?: "dns-forwarding" | "system" | string | null; // the session's EFFECTIVE mode (a degraded one says system)
  dnsProviders?: string[] | null; // plan dns-doh-failover-cache: the live ordered provider endpoints (empty when degraded)
  dnsPinned?: string[][] | null; // per-provider pins, equal length and order with dnsProviders
  cacheHits?: number | null; // forwarder counters (plan dns-doh-failover-cache) — served from the TTL cache…
  staleHits?: number | null; // …and from serve-stale after the whole list failed
  providerForwards?: number[] | null; // forwarded queries per provider, aligned with dnsProviders
  doH?: { errorCount?: number | null; lastErrorMessage?: string | null; lastErrorAtUtc?: string | null } | null;
  // Observation health (plan windows-exit-rules-dns-observation): false while resolved names cannot reach the domain
  // rows, and — when rows want them — the engine's own reason (the same words its "routing rules inert" log line quotes).
  observationActive?: boolean;
  observationInertReason?: string | null;
}

export interface StatsSession {
  uptimeSec: number;
  rxBytes: number;
  txBytes: number;
  rxPackets: number;
  txPackets: number;
  udpRxBytes?: number | null; // wire overhead (shown in the cumulative line)
  udpTxBytes?: number | null;
}

export interface StatsFrame {
  rxBps?: number | null;
  txBps?: number | null;
  session?: StatsSession | null;
  cumulative?: {
    rxBytes?: number | null;
    txBytes?: number | null;
    rxPackets?: number | null;
    txPackets?: number | null;
    sessions?: number | null;
    controlDrops?: number | null;
    drops?: Record<string, number> | null; // noPeer / noExit / unroutable / queueOverflow / rxAuthFailed / staleSessions / spoofedSource / refusedFilter (plan internet-filter #161 — the active refusals, the Internet filter card's counter; #361: accessBlocked left with the per-peer access rules)
  } | null;
  drops?: DropEntry[] | null;
  dns?: DnsObsFrame | null;
  // The control-link heartbeat RTT (plan client-web-ui-server-ping): StatsSnapshot.Ping (Engine.ControlRttStatus) in Web
  // camelCase, nulls omitted — so `lastMs` alone before 2 samples, aggregates added once they exist, absent entirely when idle.
  ping?: { lastMs?: number | null; avgMs?: number | null; jitterMs?: number | null; atUtc?: string | null } | null;
  // The exit-node RTT (plan exit-node-ping #190): StatsSnapshot.ExitPing (Engine.ExitRttStatus) — the same shape plus
  // `nodeId` naming the measured exit. Absent while idle, on a "local" target, with no gateway, or before the first probe answer.
  exitPing?: { lastMs?: number | null; avgMs?: number | null; jitterMs?: number | null; atUtc?: string | null; nodeId?: string | null } | null;
}

// #353: the CapturedDomain wire type (GET /api/domains' rows) left with the capture surface — the registry/API is
// gone; the stats frame's dns slice keeps capturedDomainCount / recent for the doctor and RouteTrace evidence.
// #361: the PortRange / PortForward / AccessRule wire types left with the per-peer access rules and the port
// forwards — every port to every peer is open, there is nothing left to describe on the wire.

// One row of the routing table (plan one-routing-table #283): kind says WHAT the row matches by,
// match the value (app id / domain regex / CIDR), action WHERE the packet goes; a gateway action names its
// node in nodeId (null otherwise). Rows are evaluated top to bottom — the order IS the precedence, and every
// local row precedes the flow rows (the store's law, mirrored by the pinned "Direct" group in the editor).
// New rows carry id "" and get their ids minted server-side on save.
export type RuleKind = "app" | "domain" | "ip";
export type RuleAction = "gateway" | "local" | "block";

export interface WireRule {
  id: string;
  kind: RuleKind;
  match: string;
  action: RuleAction;
  nodeId: string | null;
  enabled: boolean; // the server omits the key for enabled rows — a fresh row reads as true
}

// Working-set row of the table editor. Nothing is persisted until save. uid is client-side only:
// the stable React key + reducer address of a row, minted with nextUid() wherever a row is created, never sent on save.
export interface Rule extends WireRule {
  uid: string;
}

// POST /api/routing/check (plan one-routing-table #283): the draft table + default asked about one query
// (app / domain / ip — any combination, they compose). match.rowIndex is null when no row hit; match.action
// carries the winning row's action, or the Default answer ("gateway" | "local" | "block" | "auto") when none did.
export interface RoutingCheckReq {
  rules: WireRule[];
  default?: string; // omitted while auto
  app?: string;
  domain?: string;
  ip?: string;
}

export interface RoutingCheckMatch {
  rowIndex: number | null;
  action: string; // a RuleAction, or "auto" when nothing matched and no Default is set
  nodeId: string | null;
}

export interface RoutingCheckRes {
  errors?: { index: number; message: string }[] | null;
  match?: RoutingCheckMatch | null;
}

// GET /api/routing (routing.json, machine-wide). Missing keys read as their documented defaults — the
// `data.x || …` / `!== false` / `=== true` chain of App's refreshRoutingSettings.
export interface RoutingResponse {
  rules?: WireRule[] | null; // plan one-routing-table #283: the ONE ordered table — a retired-shape file reads as []
  default?: string | null; // the fall-through: missing / null reads as auto; else "local" / "block" / a node id
  // #352: the dnsMode/dnsProviders/systemDns keys are GONE from the contract — DNS egress is FIXED (every non-exit
  // session forwards through this device's detected resolver); a body still bearing them is ignored, GET never carries them.
  // #353: observeDns is GONE the same way — the capture flag retired (observation rides domain-row presence); a body
  // still bearing it is ignored, GET never carries it.
  transport?: string | null; // plan tcp-data-transport: "udp" | "tcp" — missing key reads as udp
  leakGuard?: boolean; // issue #490: the leak-guard opt-in — GET always carries it (false until enabled); only true is written to routing.json
  // plan refuse-app-block-on-linux #285: why this host REFUSES an `app → block` row at save (the platform's block gate — on Linux
  // cgroup v2 the kernel split names no flow) — null/absent = accepted. Read-only display: GET carries it, PUT never
  // sends it; the rules editor disables the block action for app rows with it as the hint.
  appBlockReason?: string | null;
  // issue #662: why an `app → node` row steers nothing of the app's OWN traffic under the "this device" target on a
  // platform without app mode (macOS until its relay is verified) — the row still steers whatever a domain or ip rule
  // carves into the tunnel. null/absent = not applicable. Read-only display: GET carries it, PUT never sends it; the
  // Traffic page renders it as its one dim hint line (#routing-app-inert).
  appRowsInertReason?: string | null;
}

// Diagnostics ("doctor", plan diagnostics-doctor-page). POST /api/diag/run and GET /api/diag/last answer with a full
// DiagRunReport ({ runId, startedUtc, durationMs, layers }) — or {"never": true} before the first completed run. Enums are
// camelCase strings on the wire (ApiJson's JsonStringEnumConverter): layer "leakGuard"|"server"|"controlPlane"|"dns"|
// "tunRouting"|"dataPlane"|"gatewayEgress"|"health", status "pass"|"warn"|"fail"|"skip". `layer` stays a plain string so a
// future enum member degrades to its own label in the UI instead of breaking rendering.
export type DiagStatus = "pass" | "warn" | "fail" | "skip";

export interface DiagCheckResult {
  id: string;
  layer: string;
  title: string;
  status: DiagStatus;
  detail: string;
  hint?: string | null; // operator-facing "what to do next" line, shown under failures only
  durationMs: number;
}

export interface DiagLayerReport {
  layer: string;
  checks: DiagCheckResult[];
}

export interface DiagRunReport {
  runId: string;
  startedUtc: string;
  durationMs: number;
  layers: DiagLayerReport[];
}

// Route trace (spec #300): POST /api/diag/trace {url} answers one RouteTrace (the C# records in
// Diagnostics/Trace/RouteTrace.cs, camelCase, nulls omitted) — or {error} with 400 (bad URL) / 409 (not connected, exit node,
// a trace already running, desktop-only). GET /api/diag/trace/report downloads the last trace as Markdown. The enum-like
// fields stay plain strings beyond their documented values so a future member degrades to its own text.
export type TraceHopStatus = "pass" | "warn" | "fail" | "skip";
export type TraceVerdictStatus = "ok" | "blocked" | "problem";

export interface TraceTarget {
  scheme: string;
  host: string;
  port: number;
  path: string;
  display: string; // scheme://host:port/path with query values elided — the form the report prints
}

export interface TraceSession {
  dnsMode: string;
  transport: string;
  preferredGateway?: string | null;
  default?: string | null;
  policyFingerprintBefore: string;
  policyFingerprintAfter: string;
}

export interface TraceDns {
  resolver: "mesh-directory" | "forwarder" | "os" | "literal" | (string & {});
  answeredBy?: string | null;
  fromCache: boolean;
  durationMs: number;
  addresses: string[];
  probedAddress?: string | null;
  observedDomains: string[];
  // spec #312: whether the probed address already had a live observed name BEFORE the trace's own lookup. The wire always
  // carries it; optional here so fixtures/stories written before the field need not restate it. false = the trace observed
  // the name itself, so the matched row is not proof ordinary app traffic takes it (the rule/exit hops warn).
  mappedBefore?: boolean;
  error?: string | null;
}

export interface TraceStep {
  rowIndex?: number | null; // 0-based table row; null/absent for a tail step
  what: string;
  outcome: string;
}

export interface TracePrediction {
  layer: "kernel-local" | "tunnel" | "mesh" | "none" | (string & {});
  action: string; // gateway | local | block | none
  source: string; // row | preferred | default | anchor | first-available | none
  rowIndex?: number | null;
  nodeId?: string | null;
  nodeName?: string | null;
  steps: TraceStep[];
}

export interface TraceObservation {
  seenByEngine: boolean;
  verdict?: string | null; // peer | reflected | refused | no-route
  nodeId?: string | null;
  nodeName?: string | null;
  packetsOut: number;
  packetsIn: number;
}

export interface TraceProbe {
  connectMs?: number | null;
  tlsMs?: number | null;
  httpStatus?: number | null;
  location?: string | null; // a 3xx is not followed — its Location header rides here
  totalMs: number;
  error?: string | null;
}

export interface TraceHop {
  kind: string; // device | dns | layer | rule | exit | destination
  label: string;
  status: TraceHopStatus;
  detail?: string | null;
}

export interface TraceVerdict {
  status: TraceVerdictStatus;
  problems: string[];
}

export interface RouteTrace {
  traceId: string;
  startedUtc: string;
  durationMs: number;
  target: TraceTarget;
  session: TraceSession;
  dns: TraceDns;
  predicted: TracePrediction;
  observed: TraceObservation;
  probe: TraceProbe;
  hops: TraceHop[];
  verdict: TraceVerdict;
}

/** The SSE "trace-progress" frame's step names, in the order the tracer runs them. */
export type TraceProgressStep = "dns" | "route" | "probe" | "verdict";
export type TraceProgressStatus = "running" | TraceHopStatus;

// GET /api/temp + POST /api/temp/clean (spec #237 S3): the temporary-files inventory — one row per debris class with
// matches (bytes and file counts already skip live work), and the clean answer: what went, plus the per-entry failures
// that stayed (another user's file under a shared temp, the parked running image).
export interface TempItem {
  id: string;
  label: string;
  root: string;
  bytes: number;
  count: number;
}

export interface TempReport {
  totalBytes: number;
  totalCount: number;
  items: TempItem[];
}

export interface TempFailure {
  path: string;
  error: string;
}

export interface TempCleanResult {
  freedBytes: number;
  removed: number;
  failed: TempFailure[];
}

// GET /api/apps (plan android-web-ui-parity task 09, linux-per-app-split-tunnel): the apps a host offers for its app groups (plan
// traffic-rules-app-groups) — Android launchable packages, Linux application-menu entries (`package` carries the .desktop id there).
// The route answers 404 wherever no inventory capability is registered, and the app groups editor fetches it only when
// /api/state.platform.apps === true, so such hosts never fetch it.
export interface AppEntry {
  label: string;
  package: string;
}

export interface AppsResponse {
  apps?: AppEntry[] | null;
}
