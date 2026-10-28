// Wire shapes of the local REST/SSE surface (/api/*) as consumed by this UI. Ported 1:1 from what app.js read;
// the server (C# anonymous objects) is the source of truth and none of these fields may be renamed here without a reason.

export type PageName = "connection" | "dns" | "routing" | "firewall" | "statistics" | "updates" | "diagnostics" | "logs";

export interface Profile {
  id: string;
  name: string;
  host: string;
  tcpPort: number;
  udpPort: number;
  pskHex?: string | null; // present on imported profiles (device key + PSK from the server's join flow)
  nodeKeyHex?: string | null;
  network?: string | null;
}

export interface ProfileListResponse {
  profiles: Profile[];
  activeId?: string | null; // the selection persisted by POST /api/selection (survives a reopened window)
}

export interface PeerInfo {
  nodeId: string;
  name?: string | null;
  overlayIp?: string | null;
  dnsName?: string | null;
  lanSubnets?: string[] | null; // advertised LANs of an exit node (plan exit-node-lan-access)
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
  apps?: boolean; // plan linux-per-app-split-tunnel: GET /api/apps answers on this host (Android; Linux on cgroup v2) — the app groups section's gate
  appsReason?: string | null; // why the app list is unavailable (Linux without cgroup v2) — absent elsewhere, the SPA then says "not supported on this platform"
  appExitNodes?: boolean; // plan traffic-rules-app-groups: an app group can name its OWN exit node here (Linux cgroup v2, Android 10+) — gates the node options
  appExitNodesReason?: string | null; // why not while the app list itself works (Android 8–9); null otherwise
  appLocal?: boolean; // plan macos-app-groups: can an app group take "this device" (false on macOS until the reflection ships) — ABSENT (older backend) = as before: apps decides
  appLocalReason?: string | null; // why not while the app list itself works (macOS phase 1); null otherwise
  appPaths?: boolean; // plan macos-app-groups: an app id may be an absolute executable path (macOS CLI tools) — gates the "add by path" row
}

/** How this machine routes while connected (routing.json RouteMode). Plan full-tunnel-app-domain-rules: only two modes — Full tunnel applies
 *  the selected apps and the domain rules, then sends the rest to the picked target; Mesh only touches nothing outside the mesh. */
export type RouteMode = "full" | "mesh";

// The /api/state frame (also the SSE "state"/"presence" payload shape).
export interface StateFrame {
  state: "idle" | "connecting" | "connected";
  status?: string | null;
  peers?: PeerInfo[] | null;
  appVersion?: string | null;
  serverVersion?: string | null;
  exitNode?: boolean; // this device currently runs as an exit node (advertised-LANs card shows only then)
  meshOnly?: boolean | null; // plan mesh-only-mode: the LIVE session's mode (false while idle) — a mid-session checkbox flip does not change it until reconnect
  routeMode?: RouteMode | null; // plan route-mode-selector: the LIVE session's EFFECTIVE mode (after the Android "this device" + empty-app-list mesh fallback) — absent while idle; the stored one is GET /api/routing's
  transport?: "udp" | "tcp" | null; // plan tcp-data-transport: the data plane IN USE by the live session ("tcp" only when the server offered a data-link); null while idle / old backend
  requestedTransport?: "udp" | "tcp" | null; // what this LIVE session asked for — with transport !== it means TCP fell back to UDP (server lacks data-link)
  platform?: PlatformInfo | null;
  gateways?: GatewayInfo[] | null;
  activeGateway?: string | null; // the Connection page's pick, incl. the "local" sentinel
  overlayIp?: string | null;
  subnet?: string | null;
  stateSeq?: number | null; // plan android-notification-tap-shows-disconnected task 03: capture-time stamp from DesktopApp.GetState — frames carrying a LOWER seq than the applied one are stale and dropped; absent (older server) = always fresh
}

// GET /api/update — the client self-update state (plan client-auto-update), mirrored from UpdateService.
export interface UpdateResponse {
  currentVersion?: string | null; // this build's stamp
  latestVersion?: string | null; // newest stamp announced by a live session — absent until one arrives
  state: "up-to-date" | "update-available" | "error";
  version?: string | null; // the offer for THIS machine (announcement stamp) — survives an Error so retry stays visible
  url?: string | null; // where POST /api/update/run fetches it from
  error?: string | null; // actionable message while in Error state
  autoUpdate: boolean; // effective switch (CLI/env override > update-settings.json); the toggle writes ONLY the file via POST /api/update/settings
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
  dnsMode?: "direct-doh" | "system" | string | null; // the session's EFFECTIVE mode (a degraded one says system)
  dohProvider?: string | null;
  dohPinned?: string[] | null;
  doH?: { errorCount?: number | null; lastErrorMessage?: string | null; lastErrorAtUtc?: string | null } | null;
  // Observation health (plan windows-exit-rules-dns-observation): false while resolved names cannot reach the per-domain
  // rules, and — when rules want them — the engine's own reason (the same words its "exit-rules inert" log line quotes).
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
  meshOnly?: boolean | null; // plan mesh-only-mode: the session's effective mode, carried from Engine.SessionInfo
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
    drops?: Record<string, number> | null; // noPeer / noExit / unroutable / queueOverflow / rxAuthFailed / staleSessions / accessBlocked / spoofedSource
  } | null;
  drops?: DropEntry[] | null;
  dns?: DnsObsFrame | null;
  // The control-link heartbeat RTT (plan client-web-ui-server-ping): StatsSnapshot.Ping (Engine.ControlRttStatus) in Web
  // camelCase, nulls omitted — so `lastMs` alone before 2 samples, aggregates added once they exist, absent entirely when idle.
  ping?: { lastMs?: number | null; avgMs?: number | null; jitterMs?: number | null; atUtc?: string | null } | null;
}

// Live session's capture registry (plan exit-node-domain-capture), newest first.
export interface CapturedDomain {
  domain: string;
  count: number;
  firstSeenUtc: string;
  lastSeenUtc: string;
  suggestedPattern: string; // narrow rule for just this name + its subdomains
  domainGroup: string; // registrable-domain family key (Public Suffix List, server-computed)
  groupSuggestedPattern: string; // ONE parent-domain rule covering the whole family
}

export interface PortRange {
  start: number;
  end: number;
}

// GET/POST/PUT /api/port-forwards (plan port-forwarding) — one listen→target relay rule, exactly PortForwardRule on the wire.
export interface PortForward {
  id: string;
  listenPort: number;
  targetIp: string;
  targetPort: number;
}

export interface AccessRule {
  id: string;
  nodeId: string;
  action: "allow" | "block";
  ports?: PortRange[] | null; // empty/absent = all ports (wildcard)
}

// One exit rule as the server stores it (GET/PUT /api/routing). New rows carry id "" and get their ids minted server-side.
export interface WireExitRule {
  id: string;
  pattern: string;
  gateway: string; // node id hex, or the "local" sentinel (plan local-exit-node)
  group?: string | null; // group NAME ref (matched case-insensitively by the store); canonical layout = each group's block then ungrouped last
}

// Working-set rows of the exit-rules editor. Nothing is persisted until save. uid is client-side only (like ExitGroup's):
// the stable React key + reducer address of a row, minted with nextUid() wherever a row is created, never sent on save.
export interface ExitRule extends WireExitRule {
  uid: string;
}

// A named rule group: one label + ONE gateway for a set of patterns (plan exit-node-rule-groups). uid is client-side only.
// enabled (plan traffic-rules-switches): the group's own on/off switch — false keeps the group and its rules (stored, editable) but none
// of them match; absent (a group built before the field, a pre-feature backend) reads as on, a load sets it explicitly.
export interface ExitGroup {
  uid: string;
  name: string;
  gateway: string;
  enabled?: boolean;
}

// One app group as the server stores it (GET/PUT /api/routing exitNodes.appGroups, plan traffic-rules-app-groups): a name, ONE gateway
// for every member app — a node id, the "local" sentinel (this device: direct, outside the tunnel) or "" (not chosen: a group migrated
// from the old flat app list follows the Connection page target) — and the member app ids (Android packages, Linux .desktop ids).
// enabled (plan traffic-rules-switches): the group's on/off switch — false keeps its apps as members (one group per app still holds)
// but they behave as if in no group; absent = on (GET always sends a boolean, PUT sends only `false`).
export interface WireAppGroup {
  name: string;
  gateway: string;
  apps: string[];
  enabled?: boolean;
}

// Working-set row of the app-groups editor (Routing → Traffic rules). Nothing is persisted until save; uid is client-side only (like
// ExitGroup's) — minted with nextUid(), never sent. An app lives in at most ONE group (the store refuses a second membership).
export interface AppGroupDraft extends WireAppGroup {
  uid: string;
}

// GET /api/routing (routing.json, machine-wide). Missing keys read as their documented defaults — exactly the
// `data.x || …` / `!== false` / `=== true` chain of app.js's refreshRoutingSettings (pre-feature files).
export interface RoutingResponse {
  localSubnets?: string[] | null;
  advertisedSubnets?: string[] | null; // plan exit-node-lan-access; [] on pre-feature files
  exitRulesEnabled?: boolean | null; // the retired master switch (plan route-mode-selector replaced it with routeMode) — read by nothing here, never written
  appRulesEnabled?: boolean | null; // plan traffic-rules-switches: the App rules section switch — missing (older backend) reads as on
  domainRulesEnabled?: boolean | null; // plan traffic-rules-switches: the Domain rules section switch (a NEW key — never the retired one above); missing = on
  observeDns?: boolean | null; // missing key (pre-feature file) reads as off
  dnsMode?: "direct-doh" | "system" | string | null; // missing key (pre-move file) reads as "system"
  dohProvider?: string | null;
  fullTunnel?: boolean | null; // plan mesh-only-mode: since plan route-mode-selector DERIVED server-side (routeMode != mesh) — only the fallback for a backend without routeMode
  routeMode?: RouteMode | string | null; // plan route-mode-selector: the stored (or once-inferred) mode for the next connect
  transport?: string | null; // plan tcp-data-transport: "udp" | "tcp" — missing key (pre-feature server) reads as udp
  // Compatibility note (plan traffic-rules-app-groups): GET still carries the old flat `allowedApps` list as a READ-ONLY mirror of the
  // tunnel apps for older clients — this UI never reads it (exitNodes.appGroups is the truth) and PUT answers 400 to the key.
  exitNodes?: {
    default?: string | null;
    groups?: { name: string; gateway: string; enabled?: boolean | null }[] | null; // [] on pre-groups files; enabled: plan traffic-rules-switches (missing = on)
    rules?: WireExitRule[] | null;
    appGroups?: WireAppGroup[] | null; // plan traffic-rules-app-groups: [] when none; missing on an older backend (read as none)
  } | null;
}

// Diagnostics ("doctor", plan diagnostics-doctor-page). POST /api/diag/run and GET /api/diag/last answer with a full
// DiagRunReport ({ runId, startedUtc, durationMs, layers }) — or {"never": true} before the first completed run. Enums are
// camelCase strings on the wire (ApiJson's JsonStringEnumConverter): layer "server"|"controlPlane"|"dns"|"tunRouting"|
// "dataPlane"|"gatewayEgress"|"health", status "pass"|"warn"|"fail"|"skip". `layer` stays a plain string so a future enum
// member degrades to its own label in the UI instead of breaking rendering.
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
