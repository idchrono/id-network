// Wire shapes of the local REST/SSE surface (/api/*) as consumed by this UI. Ported 1:1 from what app.js read;
// the server (C# anonymous objects) is the source of truth and none of these fields may be renamed here without a reason.

// The six pages of the shell (plan #144): ids and the "#/routing" / "#/firewall" hashes survived — the labels are
// Traffic and Devices; Profiles/DNS are their own pages, Statistics/Logs are Diagnostics sub-tabs.
export type PageName = "connection" | "profiles" | "dns" | "routing" | "firewall" | "diagnostics";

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
  profiles: Profile[];
  activeId?: string | null; // the selection persisted by POST /api/selection (survives a reopened window)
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
  appLocal?: boolean; // plan macos-app-groups: can an app group take "this device" (false on macOS until the reflection ships)
  appLocalReason?: string | null; // why not while the app list itself works (macOS phase 1); null otherwise
  appPaths?: boolean; // plan macos-app-groups: an app id may be an absolute executable path (macOS CLI tools) — gates the "add by path" row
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
  source?: string | null; // the ONE downloads root this client checks (plan #53) — the address announced by the server it last connected to; absent until the first connect announces one
  sourceInsecure?: boolean; // true only while that root is http:// — the card's "not protected by TLS" badge; only rides with a source
  staged?: boolean; // spec #237 S1: a verified artifact is already on disk — the desktop panel swaps Download for Install on this flip (the Android host omits it: its single Install keeps the pre-download + system prompt)
  downloading?: boolean; // spec #237 S1: a download is in flight — the button reads "downloading…"
  stagedBytes?: number; // spec #237 S1: the staged artifact's size — rides only while staged
  downloadedBytes?: number; // spec #237 S1: bytes received by the in-flight fetch — rides only while downloading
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
  // Observation health (plan windows-exit-rules-dns-observation): false while resolved names cannot reach the per-domain
  // rules, and — when rules want them — the engine's own reason (the same words its "exit-rules inert" log line quotes).
  observationActive?: boolean;
  observationInertReason?: string | null;
  // Plan internet-filter #161: non-null while the Internet filter's DOMAIN entries cannot match this session (the
  // observation they want does not run — e.g. DNS mode 'system'); the IP/CIDR side keeps judging every packet. Shown
  // like the exit-rules inert note.
  filterInertReason?: string | null;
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
    drops?: Record<string, number> | null; // noPeer / noExit / unroutable / queueOverflow / rxAuthFailed / staleSessions / accessBlocked / spoofedSource / refusedFilter (plan internet-filter #161 — the active refusals, the Internet filter card's counter)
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
// Plan static-exit-node-groups: the gateway IS the rule's static section — the group entities are gone, so a rule carries no group ref.
export interface WireExitRule {
  id: string;
  pattern: string;
  gateway: string; // node id hex, or the "local" sentinel (plan local-exit-node)
}

// Working-set rows of the exit-rules editor. Nothing is persisted until save. uid is client-side only:
// the stable React key + reducer address of a row, minted with nextUid() wherever a row is created, never sent on save.
export interface ExitRule extends WireExitRule {
  uid: string;
}

// One app assignment as the server stores it (GET/PUT /api/routing exitNodes.apps, plan static-exit-node-groups): a flat pair —
// the app id (Android package, Linux .desktop id, macOS bundle/path) and the gateway its traffic leaves through: a node id, the
// "local" sentinel (this device: direct, outside the tunnel) or "" (follow the Connection page target — only on hosts that cannot
// pick a node per app). The gateway names the app's static section; an app lives in at most one section.
export interface WireAppAssignment {
  app: string;
  gateway: string;
}

// Working-set row of the app rules editor (Routing → Traffic rules). Nothing is persisted until save; uid is client-side only —
// minted with nextUid(), never sent. An app lives in at most ONE section (the store refuses a second assignment).
export interface AppAssignment extends WireAppAssignment {
  uid: string;
}

// One detected system DNS server (plan system-dns #167): the address the machine's OS uses today + a human source label.
export interface SystemDnsServer {
  address: string;
  source: string;
}

// GET /api/routing (routing.json, machine-wide). Missing keys read as their documented defaults — the
// `data.x || …` / `!== false` / `=== true` chain of App's refreshRoutingSettings.
export interface RoutingResponse {
  localSubnets?: string[] | null;
  appRulesEnabled?: boolean | null; // plan traffic-rules-switches: the App rules section switch — missing reads as on
  domainRulesEnabled?: boolean | null; // plan traffic-rules-switches: the Domain rules section switch; missing = on
  observeDns?: boolean | null; // missing key reads as off
  dnsMode?: "dns-forwarding" | "system" | string | null; // missing key reads as "system"
  dnsProviders?: string[] | null; // plan dns-doh-failover-cache: the ordered provider chain — missing / non-array reads as the defaults
  // plan system-dns #167: this machine's CURRENT DNS servers as the platform detects them — display-only (GET carries
  // it, PUT never reads it; the `system` alias itself travels inside dnsProviders). Missing key reads as [].
  systemDns?: SystemDnsServer[] | null;
  transport?: string | null; // plan tcp-data-transport: "udp" | "tcp" — missing key reads as udp
  exitNodes?: {
    default?: string | null;
    rules?: WireExitRule[] | null; // [] when none; each rule names its gateway — the static section it belongs to (plan static-exit-node-groups)
    apps?: WireAppAssignment[] | null; // flat app assignments, [] when none
    domainOff?: string[] | null; // plan static-exit-node-groups: the gateway ids whose Domain rules section is switched off (kept, not applied)
    appOff?: string[] | null; // …and the same for App rules; may name "" (the follow-the-target bucket)
  } | null;
  // Plan internet-filter #161 (spec voice "Internet filter"): the methodology + the two classified halves of the ONE
  // entry list. ALWAYS present on a current host (mode "off", empty lists when unset) — the Internet filter card
  // renders the two arrays back as one editor, classification client-side exactly like the CLI (a.b.c.d/p → CIDR,
  // else a domain regex). A PUT that carries the key REPLACES the whole block; the key absent keeps it untouched.
  internetFilter?: InternetFilterWire | null;
}

// The Internet filter block (plan internet-filter #161): the methodology + the list, split by classification —
// `a.b.c.d/p` → cidrs, anything else a domain regex (the CLI's `internet-filter add` rule). GET answers it always;
// PUT with the key present replaces the whole block ({mode, domains, cidrs}), absent keeps it (tri-state — never null).
export type InternetFilterMode = "off" | "all" | "whitelist" | "blacklist";

/** The wire shape as the host answers it — tolerant fields; App's refreshRoutingSettings normalizes into the store's {@link InternetFilterBlock}. */
export interface InternetFilterWire {
  mode?: InternetFilterMode | string | null; // an unknown string is read as "off" (older/foreign file)
  domains?: string[] | null; // domain regexes
  cidrs?: string[] | null; // "a.b.c.d/prefix" entries
}

/** The normalized store shape — mode is one of the four, the lists are always arrays of trimmed strings. */
export interface InternetFilterBlock {
  mode: InternetFilterMode;
  domains: string[];
  cidrs: string[];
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
