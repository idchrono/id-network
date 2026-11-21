// Pure helpers — ported verbatim from the old app.js (same names where they existed) so behavior can be diffed line by line.
import { fmtRate, type ConnStateKind, type SparklineSeries } from "@idnet/ui";
import type { AccessRule, CapturedDomain, PeerInfo, PlatformInfo, RoutingCheckMatch, RoutingCheckReq, Rule, StateFrame, WireRule } from "./types";
import type { ReconnectReason, Store } from "./store";

export const LOCAL_EXIT = "local"; // plan local-exit-node: client-side sentinel for "this machine's own internet", not a mesh node

// ---- formatting ---------------------------------------------------------------------------
// fmtBytes / fmtRate moved verbatim to @idnet/ui's format module (plan #66 P1) — call sites import them from the kit.

export function fmtDur(sec: number | null | undefined): string {
  if (sec == null) return "—";
  sec = Math.max(0, Math.round(sec));
  const h = Math.floor(sec / 3600), m = Math.floor((sec % 3600) / 60), s = sec % 60;
  if (h) return h + "h " + m + "m";
  if (m) return m + "m " + s + "s";
  return s + "s";
}

export const fmtTime = (iso: string | null | undefined): string => (iso ? new Date(iso).toLocaleString() : "—");

// ---- exit-node routing --------------------------------------------------------------------
// Plan local-exit-node: the SPA asks, never assumes — Windows explains itself via platform.localExitReason.
export function localExitSupported(platform?: { localExit?: boolean } | null): boolean {
  return platform?.localExit === true;
}

// The exit-node picker's #gateway-status line (ExitNodeSetting — a Connection-card setting line since plan exit-node-picker-in-connection-card; moved here verbatim so the Connection page's status hero shows the same words): the
// active pick — "this device", a mesh gateway, or an id that is not in the live list — else the auto-pick count, else "".
export function gatewayStatusLine(st: Pick<StateFrame, "activeGateway" | "gateways" | "platform">): string {
  const gateways = st.gateways || [];
  const active = st.activeGateway || null;
  if (active === LOCAL_EXIT) {
    // A pick the host cannot honour (e.g. a settings file carried over from another OS) cannot take effect here, so say so instead of pretending.
    return localExitSupported(st.platform)
      ? "routing via this device's own internet — only selected apps and domains sent to a mesh node enter the tunnel"
      : `“this device” exit is not available on ${st.platform?.name || "this OS"} (${(st.platform?.localExitReason || "").trim()}) — traffic follows the mesh default`;
  }
  if (active) {
    const gw = gateways.find((g) => g.nodeId === active);
    // an id not in the live list gets gatewayLabel's short form (plan #92 dedupe): the hero/status lines never emit a raw 64-char token
    const label = gw ? gw.name || String(gw.nodeId).slice(0, 8) : String(active).slice(0, 12) + "…";
    return `routing via ${label} (${gw?.overlayIp || "?"})`;
  }
  if (gateways.length > 0) return `auto-selecting from ${gateways.length} exit-node(s)`;
  return "";
}

// The tunnel's target for traffic that neither a selected app nor a domain rule claims (plan full-tunnel-app-domain-rules):
// the persisted ExitNodes.Default — "" (missing) = auto (the first available node), "local" = this device (direct), else a node
// id. The stored value is the truth: every pick on the Connection page persists it first, and the live session's activeGateway
// is the auto-picked node, not the target.
export const AUTO_TARGET = "";
export function unmatchedTarget(exitDefault: string | null | undefined): string {
  return exitDefault || AUTO_TARGET;
}

// The canonical option labels of the exit-node pickers (plan #74 glossary sweep): defined ONCE here and shared by every picker,
// mirror, mirror column and status line — grep-anchored by __tests__/glossary-sweep.test.tsx, which also pins the retired forms
// ("this device (own internet)", bare "auto" / "auto-pick" as option words) out of the rendered pages.
export const AUTO_OPTION_LABEL = "auto (first available)"; // the unset target: the engine picks the first available exit-node
export const LOCAL_OPTION_LABEL = "this device (direct)"; // the LOCAL_EXIT sentinel in every picker and mirror

// The words for an unmatched-traffic target: AUTO_OPTION_LABEL, LOCAL_OPTION_LABEL for the local sentinel, else the node's label.
export function unmatchedTargetLabel(id: string, gateways: { nodeId: string; name?: string | null }[] | null | undefined): string {
  if (id === AUTO_TARGET) return AUTO_OPTION_LABEL;
  if (id === "block") return "block — refuse"; // the table's Default block (plan one-routing-table #283)
  return id === LOCAL_EXIT ? LOCAL_OPTION_LABEL : gatewayLabel(id, gateways);
}

// Can this host send unmatched traffic out its own internet? Per-destination routing (desktop) or a per-app tunnel (Android, where
// "this device" restricts the tunnel to the selected apps) — either makes "this device (direct)" a real target.
export function localTargetOffered(platform?: PlatformInfo | null): boolean {
  return platform?.localExit === true || platform?.apps === true;
}

// The status hero's state: connected / connecting from the frame, an "error…" status while idle, else idle — the kit
// ConnState's own vocabulary (plan #66 P3), so <ConnState kind={connStateKind(st)} /> needs no translation.
export function connStateKind(st: Pick<StateFrame, "state" | "status">): ConnStateKind {
  if (st.state === "connected") return "connected";
  if (st.state === "connecting") return "connecting";
  return String(st.status || "").startsWith("error") ? "error" : "idle";
}

// The ONE primary-action contract of the Connection toggle (#toggle) — plan #196: while Connecting the button is a live
// "Disconnect", not a dead "Connecting…" — aborting an in-flight attempt rides the same POST /api/disconnect a connected
// session uses (the engine tears a Connecting session down gracefully back to idle, guard lifted, nothing retries).
// While that abort executes (the engine's "disconnecting…" status on a still-connecting frame) the button reports it and
// locks against a second press. The connected / switch / retry / idle labels keep their established wording (the retry
// wording is passed in by the hero only — a surface that never reads the refusal passes no error flag).
export function primaryToggle(
  st: Pick<StateFrame, "state" | "status">,
  o: { busy: boolean; none: boolean; switchName?: string | null; error?: boolean },
): { label: string; disabled: boolean; action: "disconnect" | "connect" } {
  if (st.state === "connected")
    return o.switchName
      ? { label: `Connect with ${o.switchName}`, disabled: false, action: "connect" }
      : { label: "Disconnect", disabled: false, action: "disconnect" };
  if (st.state === "connecting")
    return String(st.status || "").startsWith("disconnecting")
      ? { label: "Disconnecting…", disabled: true, action: "disconnect" }
      : { label: "Disconnect", disabled: o.busy, action: "disconnect" };
  if (o.error) return { label: "Retry now", disabled: o.busy || o.none, action: "connect" };
  return { label: "Connect", disabled: o.busy || o.none, action: "connect" };
}

// Client-side identity for rule groups (they have no server id — {name,gateway} only) and exit-rule rows (a new row has
// no id until saved, and ids are not unique among unsaved rows). A plain counter, NOT crypto.randomUUID: the UI can be
// opened over plain http on a LAN IP, which is not a secure context.
let uidSeq = 0;
export function nextUid(): string {
  return "g" + Date.now().toString(36) + "-" + ++uidSeq;
}

export function gatewayLabel(nodeId: string, gateways: { nodeId: string; name?: string | null }[] | null | undefined): string {
  if (nodeId === LOCAL_EXIT) return LOCAL_OPTION_LABEL;
  const g = (gateways || []).find((x) => x.nodeId === nodeId);
  return g ? (g.name || String(nodeId).slice(0, 8)) : String(nodeId).slice(0, 12) + "…"; // unknown id: short form
}

// ---- the routing table (plan one-routing-table #283) -----------------------------------------------------
// One ordered table replaces app assignments, the internet filter, domain rules, the target and the LAN list.
// The client draft mirrors the server's laws so what you edit is what the PUT will send: local rows lead the
// flow rows (they are applied by the OS before the tunnel), an ip row never sends to a node (its actions are
// local and block — the gateway action is not in this cut).

// A stable client-side identity for id-minting merges (the capture add-only save): what a row IS, minus its id.
export function ruleKey(r: Pick<Rule, "kind" | "match" | "action" | "nodeId">): string {
  return `${r.kind}\u0000${r.match.trim()}\u0000${r.action}\u0000${r.nodeId ?? ""}`;
}

// Where the Direct group ends: the length of the leading run of `local` rows.
export function localEnd(rules: readonly Rule[]): number {
  let i = 0;
  while (i < rules.length && rules[i].action === "local") i++;
  return i;
}

// The store's order law as a pure function (the server 400s the same shape): local rows first, each group keeping
// its relative order. Only called when a mutation could cross the boundary — plain edits and in-group moves stay as-is.
export function normalizeRules(rules: readonly Rule[]): Rule[] {
  const direct = rules.filter((r) => r.action === "local");
  if (direct.length === 0 || direct.length === rules.length) return [...rules];
  return [...direct, ...rules.filter((r) => r.action !== "local")];
}

export const RULE_KIND_LABEL: Record<Rule["kind"], string> = { app: "app", domain: "domain", ip: "ip" };
export const RULE_ACTION_LABEL: Record<Rule["action"], string> = { gateway: "exit node", local: "this device", block: "block" };

// The rows as the server sees them, in table order (== match priority): match trimmed, nodeId only for gateway rows;
// `enabled` is sent only when false (the server's shape). The client uid is never sent.
export function wireRules(rules: readonly Rule[]): WireRule[] {
  return rules.map((r) => ({
    id: r.id || "",
    kind: r.kind,
    match: r.match.trim(),
    action: r.action,
    nodeId: r.action === "gateway" ? r.nodeId : null,
    enabled: r.enabled,
  }));
}

// ---- dry-run check (POST /api/routing/check) -------------------------------------------------
// The draft table + the draft Default asked about one query — the store's Save bar and the toolbar's test box
// share the shape. default is omitted while auto; app/domain/ip compose (the editor sends domain and/or ip).

export type { RoutingCheckReq, RoutingCheckMatch };

export function routingCheckBody(
  s: Pick<Store, "rules" | "exitDefault">,
  q: { app?: string; domain?: string; ip?: string },
): RoutingCheckReq {
  const body: RoutingCheckReq = { rules: wireRules(s.rules) };
  if (s.exitDefault) body.default = s.exitDefault;
  if (q.app?.trim()) body.app = q.app.trim();
  if (q.domain?.trim()) body.domain = q.domain.trim();
  if (q.ip?.trim()) body.ip = q.ip.trim();
  return body;
}

// The test result line: which row (1-based, like the server's "row #N" messages) wins and where it sends the query,
// or the fall-through — the Default's own label, else the engine's auto-pick.
export function checkResultLine(
  match: RoutingCheckMatch,
  exitDefault: string,
  gateways: { nodeId: string; name?: string | null }[] | null | undefined,
): string {
  if (match.rowIndex != null) {
    const where = match.action === "gateway" ? (match.nodeId ? gatewayLabel(match.nodeId, gateways) : "?") : match.action === "local" ? LOCAL_OPTION_LABEL : match.action === "block" ? "blocked" : match.action;
    return `row #${match.rowIndex + 1} → ${where}`;
  }
  return `no row → ${unmatchedTargetLabel(exitDefault, gateways)}`;
}

// ---- apply semantics -------------------------------------------------------------------------

// Is the table's working set different from the last saved snapshot? Client uids never count (a discard or a
// re-fetch mints fresh ones); rows compare by id + kind + match + action + nodeId + enabled + ORDER (table order
// IS match priority). Memoized on the two references, so the 1 Hz stats frame costs one pointer comparison.
type TrafficDirtyInput = Pick<Store, "rules" | "exitDefault" | "exitSaved">;
let dirtyMemo: { rules: Rule[]; def: string; saved: Store["exitSaved"]; v: boolean } | null = null;

const sameRules = (a: readonly Rule[], b: readonly Rule[]): boolean =>
  a.length === b.length &&
  a.every((r, i) => r.id === b[i].id && r.kind === b[i].kind && r.match === b[i].match && r.action === b[i].action && (r.nodeId ?? "") === (b[i].nodeId ?? "") && r.enabled === b[i].enabled);

// The folded Save of plan one-routing-table #283: the Default select belongs to the working set — a moved select dirties
// the bar, Discard reverts it, and Save carries `default` only when it differs from the snapshot.
export function isTrafficDirty(s: TrafficDirtyInput): boolean {
  const m = dirtyMemo;
  if (m && m.rules === s.rules && m.def === s.exitDefault && m.saved === s.exitSaved) return m.v;
  const v = !sameRules(s.rules, s.exitSaved.rules) || (s.exitDefault ?? "") !== (s.exitSaved.default ?? "");
  dirtyMemo = { rules: s.rules, def: s.exitDefault, saved: s.exitSaved, v };
  return v;
}

// The honest unsaved guard (plan #74): the table working set OR the one card-local text draft the DNS card tracks
// in store.draftDirty differs from the stored truth. A reload silently loses both — the nav dots and the one
// beforeunload registration (UnsavedDot) key off this.
export function isAnyRoutingDraftDirty(s: TrafficDirtyInput & Pick<Store, "draftDirty">): boolean {
  return isTrafficDirty(s) || s.draftDirty.dns;
}

// The SAVED rows the engine observes DNS names for (plan one-routing-table #283: observation is DERIVED — a live
// session only runs the capture while an enabled domain row exists). Feeds the DNS-observation panel's count.
export function observedRowCount(saved: { rules: readonly Rule[] }): number {
  return saved.rules.filter((r) => r.enabled && r.kind === "domain").length;
}

// The ONE toast after a table save (plan one-routing-table #283). Rows apply to the live session at once — except
// on a host without per-destination routing (localExit false: Android, Windows without WFP), where the table rides
// the NEXT connect (Android bakes the apps-only tunnel at Establish).
export function trafficSavedMessage(platform?: PlatformInfo | null): string {
  return platform?.localExit === false ? "routing table saved — applies at the next connect" : "routing table saved — rows apply live";
}

export const RECONNECT_REASON_LABEL: Record<ReconnectReason, string> = { dns: "DNS", transport: "transport" };

// What the reconnect banner lists, in a fixed order: the stored reasons (DNS / transport saved mid-session).
// Empty unless connected: an idle client applies everything at its next connect anyway.
export function reconnectReasons(s: Pick<Store, "st" | "pendingReconnect">): ReconnectReason[] {
  if (s.st.state !== "connected") return [];
  return (["dns", "transport"] as const).filter((r) => s.pendingReconnect.includes(r));
}

// ---- access rules ---------------------------------------------------------------------------
export const ALL_NODES = "*"; // sentinel nodeId meaning "every mesh peer" (plan access-rules-all-nodes) — public-key hex ids are [0-9a-f], so "*" can never collide

// Display text for an all-nodes rule target (table badge, modal).
export function allNodesLabel(): string {
  return "ALL NODES";
}

export function fmtPorts(ports: PortRangeLike[] | null | undefined): string {
  if (!ports || !ports.length) return "all";
  return ports.map((r) => (r.start === r.end ? String(r.start) : r.start + "-" + r.end)).join(", ");
}

type PortRangeLike = { start: number; end: number };

// The peer's default (all-ports) access state, mirroring PeerAccessPolicy.Evaluate for portless traffic (dstPort = null):
// an exact-node rule always outranks an all-nodes "*" one regardless of action; within equal scope Block wins ties. A range
// rule never applies to portless traffic — those are managed in the table below. No applicable rule = allowed.
export function peerDefaultAction(accessRules: AccessRule[], nodeId: string): "allow" | "block" {
  let bestScope = -1; // matcher scope priority: 0 = all-nodes "*", 1 = exact node id
  let blocked = false;
  for (const r of accessRules) {
    const rid = String(r.nodeId || "");
    let scope: number;
    if (rid.toLowerCase() === String(nodeId).toLowerCase()) scope = 1;
    else if (rid.trim() === ALL_NODES) scope = 0; // trim-tolerant, as the matcher is for hand-edited files
    else continue;
    if (r.ports && r.ports.length) continue; // portless traffic never matches a range rule
    if (scope > bestScope || (scope === bestScope && r.action === "block")) {
      blocked = r.action === "block"; // lexicographic scope, Block wins ties at equal specificity
      bestScope = scope;
    }
  }
  return blocked ? "block" : "allow";
}

// Parses the access-rule ports field ("22, 80-90"): comma-separated ports and ranges → {start,end}[]; throws with a message on bad input.
export function parsePortSpecs(raw: string): PortRangeLike[] | null {
  if (!raw) return null; // empty = all ports (wildcard rule)
  return raw.split(",").map((s) => s.trim()).filter(Boolean).map((part) => {
    const m = part.match(/^(\d+)(?:-(\d+))?$/);
    if (!m) throw new Error("bad port spec: " + part);
    const a = parseInt(m[1], 10), b =m[2] ? parseInt(m[2], 10) : a;
    if (a > 65535 || b > 65535) throw new Error("port out of range: " + part);
    return { start: Math.min(a, b), end: Math.max(a, b) };
  });
}

// ---- port forwards (plan port-forwarding) -----------------------------------------------------
// Client-side validation mirroring the API's messages exactly (PortForwardsEndpoints / PortForwardStore), so the modal
// shows the SAME words the server would have returned — and never POSTs a body it can reject.

export interface PortForwardDraft {
  listenPort: string;
  targetIp: string;
  targetPort: string;
}

// One port field: required, integer, 1..65535 — the same words the API's "listen port must be in 1-65535" /
// "target port must be in 1-65535" errors use.
export function validateForwardPort(raw: string, label: "listen port" | "target port"): string {
  const t = raw.trim();
  if (!t) return `${label} is required`;
  const n = Number(t);
  if (!Number.isInteger(n) || n < 1 || n > 65535) return `${label} must be in 1-65535`;
  return "";
}

// The target IP: required, IPv4 shape (four dotted 0..255 octets) — mirrors the API's "target IP must be IPv4".
export function validateForwardIp(raw: string): string {
  const t = raw.trim();
  if (!t) return "target ip is required";
  const m = /^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})$/.exec(t);
  if (!m || [m[1], m[2], m[3], m[4]].some((o) => +o > 255)) return "target IP must be IPv4";
  return "";
}

// All three fields at once → "" when the draft is valid, else the first error (field order: listen, ip, target port).
export function validatePortForward(d: PortForwardDraft): string {
  return validateForwardPort(d.listenPort, "listen port") || validateForwardIp(d.targetIp) || validateForwardPort(d.targetPort, "target port");
}

// The table's "→ target" cell: host:port, the same text a row's delete confirm quotes.
export const fmtForwardTarget = (f: { targetIp: string; targetPort: number }): string => `${f.targetIp}:${f.targetPort}`;

// ---- firewall peer list (search / chips / sort, persisted client-side only) -------------------
export type PeerChip = "all" | "online" | "blocked";
export interface PeerView {
  query: string; // case-insensitive substring over name, overlay IP and dns name
  chip: PeerChip; // blocked = the peer's default (all-ports) action is block — the same verdict the row's toggle shows
  onlineFirst: boolean; // off = the server's order
}
export const PEER_VIEW_KEY = "idnet.client.peerView";
export const DEFAULT_PEER_VIEW: PeerView = { query: "", chip: "all", onlineFirst: false };

// A stored view, tolerant of a missing/garbled value (falls back field by field to the defaults).
export function parsePeerView(raw: string | null): PeerView {
  let v: Partial<PeerView> = {};
  try {
    v = (raw && JSON.parse(raw)) || {};
  } catch {
    /* garbled — defaults */
  }
  return {
    query: typeof v.query === "string" ? v.query : "",
    chip: v.chip === "online" || v.chip === "blocked" ? v.chip : "all",
    onlineFirst: v.onlineFirst === true,
  };
}

export function filterPeers(peers: PeerInfo[], accessRules: AccessRule[], view: Pick<PeerView, "query" | "chip">): PeerInfo[] {
  const q = view.query.trim().toLowerCase();
  return peers.filter((p) => {
    if (view.chip === "online" && !p.online) return false;
    if (view.chip === "blocked" && peerDefaultAction(accessRules, p.nodeId) !== "block") return false;
    return !q || [p.name, p.overlayIp, p.dnsName].some((f) => String(f || "").toLowerCase().includes(q));
  });
}

const peerSortName = (p: PeerInfo): string => (p.name || p.nodeId || "").toLowerCase();

// Online first, then by name (the row's displayed name, node id when unnamed); off returns the list untouched.
export function sortPeers(peers: PeerInfo[], onlineFirst: boolean): PeerInfo[] {
  if (!onlineFirst) return peers;
  return [...peers].sort((a, b) => Number(!!b.online) - Number(!!a.online) || peerSortName(a).localeCompare(peerSortName(b)));
}

// ---- inline CIDR / DoH draft validation (plan 72-state-to-action task 07) --------------
// Client mirrors of the server's acceptance and its EXACT refusal wordings — the shared IPv4 CIDR grammar
// (Ipv4Cidr.TryParse, quoted verbatim by the internet-filter's 400s) and SetDns (DohProviders) — so a bad draft is
// flagged under the field with the same text its 400 carried, and a save the server would refuse is never sent.
// Empty segments are skipped, like the server skips them: clearing a field stays legal.

// One comma-separated segment through the parse gate: strict 'a.b.c.d/prefix' IPv4 with prefix ≤ 32 — the same
// refusal wording the server's CIDR entries carry. No policy floors: local subnets and filter CIDRs accept any
// well-formed IPv4 CIDR.
function checkCidrSegment(raw: string): string | null {
  const bad = () => `'${raw}' is not a valid IPv4 CIDR — expected form 'a.b.c.d/prefix'`;
  const m = /^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})\/(\d{1,2})$/.exec(raw);
  if (!m) return bad(); // a bare IP or a missing/garbled prefix is no CIDR, same refusal as the server's parse step
  const o = [+m[1], +m[2], +m[3], +m[4]];
  if (o.some((x) => x > 255)) return bad();
  const p = +m[5];
  if (p > 32) return bad(); // a prefix over 32 is a parse failure server-side
  return null;
}

// A comma-separated CIDR draft (the Local subnets card): null when every typed segment parses.
export function validateCidrList(draft: string): string | null {
  for (const seg of draft.split(",")) {
    const raw = seg.trim();
    if (!raw) continue;
    const err = checkCidrSegment(raw);
    if (err) return err;
  }
  return null;
}

// The custom DoH URL draft (DnsCard): blank defers to the server (it resets to the default preset); anything else must
// be an https URL — or an http one whose host is a private destination (plan #221) — and the refusal below is SetDns's
// 400 verbatim.
// The forwarder entry gate (plan dns-forwarding #135): mirror of the server's DnsForwarderGrammar.TryParseEntry —
// preset name, the `system` alias (plan system-dns #167), https URL, http URL to a private host (plan #221), or
// IPv4[:port] (strict dotted quad, not loopback/any, port 1..65535, default 53). The
// rejection string is the server's 400 wording VERBATIM, copied from IdNet.Core/Dns/DnsForwarderGrammar.cs (task 06) —
// if that string ever changes, this one changes with it and utils.test.ts pins both.
const DNS_ENTRY_PRESETS = ["cloudflare", "google", "adguard", "system"];
const PLAIN_IP_PORT = /^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})(?::(\d+))?$/;

function plainEntryValid(text: string): boolean {
  // plain = a dotted IPv4 with an optional :port — same shape rules as the server grammar (no abbreviations,
  // no loopback, no 0.0.0.0, port 1..65535, no trailing bare colon)
  const m = PLAIN_IP_PORT.exec(text);
  if (!m) return false;
  for (let g = 1; g <= 4; g++) if (Number(m[g]) > 255) return false;
  if (m[1] === "127" || text.startsWith("0.0.0.0")) return false;
  if (m[5] !== undefined) {
    const port = Number(m[5]);
    if (m[5].length > 5 || port < 1 || port > 65535) return false;
  }
  return true;
}

// The private-destination table a plain-http URL may target — the UI mirror of Core's IpPrivacy.IsPrivateHost (plan
// #221): loopback, RFC1918, link-local, CGNAT (the mesh overlay rides inside it), ::1 and the literal localhost.
// Hostnames are never resolved, so no hostname is trusted over cleartext — except that one by convention.
function privateHost(host: string): boolean {
  const h = host.toLowerCase().replace(/^\[(.*)\]$/, "$1"); // a URL's IPv6 host arrives bracketed
  if (h === "localhost") return true;
  if (h === "::1") return true;
  const m = /^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})$/.exec(h);
  if (!m) return false; // any other spelling — public literal, hostname, IPv6 — is not a private destination
  const b = [Number(m[1]), Number(m[2]), Number(m[3]), Number(m[4])];
  if (b.some((x) => x > 255)) return false;
  return b[0] === 127 || b[0] === 10 || (b[0] === 172 && b[1] >= 16 && b[1] <= 31) || (b[0] === 192 && b[1] === 168) || (b[0] === 169 && b[1] === 254) || (b[0] === 100 && b[1] >= 64 && b[1] <= 127);
}

function urlEntryValid(text: string): boolean {
  try {
    const u = new URL(text);
    if (u.protocol === "https:") return u.hostname !== ""; // encrypted: any destination
    return u.protocol === "http:" && u.hostname !== "" && privateHost(u.hostname); // cleartext: LAN/private only (plan #221)
  } catch {
    return false;
  }
}

export function dnsEntryTransport(entry: string): "DoH" | "DNS" {
  const t = String(entry || "").trim();
  if (t.toLowerCase() === "system") return "DNS"; // plan system-dns #167: the alias expands to plain servers — the row chip says DNS
  return PLAIN_IP_PORT.test(t) ? "DNS" : "DoH"; // shape-only: what the row chip shows; validity is validateDnsEntry's call
}

export function validateDnsEntry(entry: string): string | null {
  const t = String(entry || "").trim();
  if (!t) return null; // empty means "nothing entered" — the row itself never adds it
  if (DNS_ENTRY_PRESETS.includes(t.toLowerCase())) return null;
  if (plainEntryValid(t)) return null; // like the server grammar, a plain read wins before the URL read
  if (urlEntryValid(t)) return null;
  return `unknown DNS forwarder '${t}' — use cloudflare, google, adguard, system, an https URL (http only for a LAN/private address) or an IPv4 address (optionally with :port)`;
}

// ---- captured domains (plan exit-node-domain-capture / -grouping) ----------------------------
export const CAPTURE_RENDER_CAP = 1000; // a pathological round can hold up to 10k names — never build that many rows at once

export interface CapturedFamily {
  key: string; // registrable domain
  pattern: string; // the ONE parent-domain rule covering the family's whole subdomain tree
  members: CapturedDomain[];
}

// Families: every name is bucketed by its registrable domain (server-computed from the Public Suffix List). Groups come out
// newest-first by their most recently seen member — the server list is already last-seen desc, so first-appearance order IS that order — and members keep server order inside.
export function capturedFamilies(domains: CapturedDomain[]): CapturedFamily[] {
  const byKey = new Map<string, CapturedFamily>();
  for (const d of domains) {
    let fam = byKey.get(d.domainGroup);
    if (!fam) byKey.set(d.domainGroup, fam = { key: d.domainGroup, pattern: d.groupSuggestedPattern, members: [] });
    fam.members.push(d);
  }
  return [...byKey.values()];
}

// The filter matches a family key (→ all its members) OR any member name (→ just those), case-insensitive. `.all` keeps the WHOLE family for the header's aggregates.
export function visibleFamilies(domains: CapturedDomain[], filter: string): { fam: CapturedFamily; shown: CapturedDomain[] }[] {
  const f = String(filter || "").toLowerCase();
  return capturedFamilies(domains)
    .map((fam) => (f && !fam.key.includes(f) ? { fam, shown: fam.members.filter((d) => d.domain.includes(f)) } : { fam, shown: fam.members }))
    .filter(({ shown }) => shown.length > 0);
}

// "ruled": an exact pattern match against the working set — exactly what the capture flow writes (fam.pattern /
// suggestedPattern), so it is cheap and needs no regex evaluation in JS. A hand-written regex that happens to cover the
// name does not count (regex-equivalent coverage is out of scope).
export function rulePatternSet(rules: Pick<Rule, "kind" | "match">[]): Set<string> {
  return new Set(rules.filter((r) => r.kind === "domain").map((r) => r.match.trim()).filter(Boolean));
}

export const isRuled = (pattern: string, ruled: Set<string>): boolean => !!pattern && ruled.has(pattern);

// The capture table's sort (persisted client-side only): newest first (the server's order) or busiest first.
export type CaptureSort = "last" | "count";
export const CAPTURE_SORT_KEY = "idnet.client.captureSort";

const seenMs = (iso: string): number => Date.parse(iso) || 0;

export const famLastSeen = (fam: CapturedFamily): string =>
  fam.members.reduce((m, d) => (seenMs(d.lastSeenUtc) > seenMs(m) ? d.lastSeenUtc : m), fam.members[0]?.lastSeenUtc ?? "");
export const famCount = (fam: CapturedFamily): number => fam.members.reduce((n, d) => n + d.count, 0);

// Descending comparators; Array.prototype.sort is stable, so ties keep the server's last-seen order.
export function compareMembers(sort: CaptureSort): (a: CapturedDomain, b: CapturedDomain) => number {
  return sort === "count" ? (a, b) => b.count - a.count : (a, b) => seenMs(b.lastSeenUtc) - seenMs(a.lastSeenUtc);
}

export function compareFamilies(sort: CaptureSort): (a: CapturedFamily, b: CapturedFamily) => number {
  return sort === "count" ? (a, b) => famCount(b) - famCount(a) : (a, b) => seenMs(famLastSeen(b)) - seenMs(famLastSeen(a));
}

// Applied to visibleFamilies' result: families by max last-seen / summed count, and the shown members within each.
export function sortVisibleFamilies(
  list: { fam: CapturedFamily; shown: CapturedDomain[] }[],
  sort: CaptureSort,
): { fam: CapturedFamily; shown: CapturedDomain[] }[] {
  const byMember = compareMembers(sort);
  const byFamily = compareFamilies(sort);
  return list.map(({ fam, shown }) => ({ fam, shown: [...shown].sort(byMember) })).sort((a, b) => byFamily(a.fam, b.fam));
}

// ---- DNS-observation views (plan exit-node-domain-rules / client-dns-modes) -------------------
export interface DnsObsView {
  color: string; // css var() — the dot's background, as in app.js
  head: string;
  counters: string;
}

// The "is it actually observing?" panel on the Routing page. Ported from renderDnsObs (the DOM parts became return values).
export function dnsObsView(
  d: { mode?: string | null; port?: number | null; redirectInstalled?: boolean; forwardedQueries?: number | null; failedForwards?: number | null; mappedNames?: number | null; capturedDomainCount?: number | null; upstreams?: string[] | null; observationInertReason?: string | null } | null | undefined,
  observeDns: boolean,
  ruleCount: number,
): DnsObsView | null {
  if (!d) return null; // no session / resolver not running

  let color: string, head: string;
  if (d.mode === "doh") {
    // The DoH resolver IS the observation path when rules/capture are on — one resolver, no second forwarder.
    const observing = observeDns || ruleCount > 0;
    color = d.redirectInstalled ? (observing ? "var(--accent)" : "var(--dim)") : "var(--warn)";
    head = !d.redirectInstalled ? "DoH resolver up, but system DNS is NOT redirected through it — check the log"
      : observing ? `observing — system DNS resolved over DoH via local resolver :${d.port}` + ((d.forwardedQueries || 0) > 0 ? "" : " · no answers seen yet")
      : `not observing — no active rules (DoH resolver :${d.port})`;
  } else if (d.mode === "forwarding" && d.redirectInstalled) {
    color = "var(--accent)";
    const modeNote = observeDns && ruleCount === 0 ? " · observe-only capture — no rules yet" : ""; // same plumbing, nothing routed by it
    head = `observing — system DNS captured via local resolver :${d.port}` + ((d.forwardedQueries || 0) > 0 ? "" : " · no answers seen yet") + modeNote;
  } else if (d.mode === "forwarding") {
    color = "var(--warn)"; // the plumbing half that can silently fail: forwarding up, but nothing is being sent to it
    head = "resolver forwards, but system DNS is NOT redirected through it — check the log for the IDNETDNS install step";
  } else if (d.observationInertReason) {
    color = "var(--warn)"; // domain rows are active but nothing is being observed (plan windows-exit-rules-dns-observation) — the engine's own words, so this panel and the log agree
    head = `routing rules inert — ${d.observationInertReason}`;
  } else if (observeDns) {
    color = "var(--warn)"; // capture was asked for but the resolver never went forwarding — usually no readable upstreams on this machine
    head = `observe-only capture is ON, but the local resolver is not forwarding yet (zone-only :${d.port}) — check the log`;
  } else {
    color = "var(--dim)"; // zone-only resolver: no active rules and no observe flag, so there is deliberately nothing to observe
    head = `not observing — no active rules (zone-only resolver :${d.port})`;
  }

  const ups = (d.upstreams || []).join(", ");
  const counters =
    `forwarded ${d.forwardedQueries ?? 0} · failed ${d.failedForwards ?? 0} · mapped names ${d.mappedNames ?? 0}` +
    ((d.capturedDomainCount || 0) > 0 ? ` · captured domains ${d.capturedDomainCount}` : "") // the badge without a list fetch
    + (ups ? ` · via ${ups}` : "");

  return { color, head, counters };
}

export type DnsModeLineView = { text: string; warn: boolean } | null;

// The Connection card's DNS line (plan #102 dedupe): the DoH WARNING only — while the resolver reports no DoH errors there is no line,
// the DNS tab owns the mode/provider words. When errors exist: count + last message, warn always set (the retired 60 s recency gate
// hid a still-failing resolver; errorCount only resets with the session). Ported from renderDnsModeLine, halved here.
export function dnsModeLineView(d: { doH?: { errorCount?: number | null; lastErrorMessage?: string | null } | null } | null | undefined): DnsModeLineView {
  const doh = d?.doH;
  const count = (doh?.errorCount || 0) as number;
  if (!doh || count <= 0) return null;
  return { text: `dns: ${count} DoH error(s), last: ${doh.lastErrorMessage || "?"}`, warn: true };
}

// ---- rate history (the sparkline) -----------------------------------------------------------
export const RATE_HISTORY_CAP = 60; // one sample per 1 Hz stats frame — the last minute

export type RateSample = { rx: number; tx: number };

// Appends one sample, keeping only the newest RATE_HISTORY_CAP. Returns a NEW array (the store dispatches it).
export function pushRateSample(hist: RateSample[], sample: RateSample): RateSample[] {
  const out = [...hist, sample];
  return out.length > RATE_HISTORY_CAP ? out.slice(-RATE_HISTORY_CAP) : out;
}

// Kit Sparkline props for the rate ring (plan #66 P3): ↓rx and ↑tx ride ONE shared [min, max] scale (the larger peak),
// so the two lines compare at a glance; null until two samples exist — the chart has no shape yet, exactly like the
// deleted store wrapper. The old sparkPoints geometry helper is the kit's job now (its #61 Sparkline computes points).
export function rateSparkProps(hist: RateSample[]): { series: SparklineSeries[]; ariaLabel: string } | null {
  if (hist.length < 2) return null;
  const max = Math.max(...hist.map((h) => (h.rx > h.tx ? h.rx : h.tx)));
  return {
    series: [
      { data: hist.map((h) => h.rx), color: "var(--accent)" },
      { data: hist.map((h) => h.tx), color: "var(--tx)" },
    ],
    ariaLabel: `rate over the last ${hist.length} s (of ${RATE_HISTORY_CAP}) — peak ${fmtRate(max)}`,
  };
}

// ---- build stamps (issue #271) ---------------------------------------------------------------
// True only when `a` is STRICTLY older than `b`: dot-separated segments compared NUMERICALLY, prefix-wise (a stamp that
// runs out while every shared segment matched is the OLDER one — "2026.11.16" predates "2026.11.16.001945"). A missing
// or unparseable stamp — any non-numeric segment, the dev stamps included ("2026.10.26-9f8e7d") — is never comparable:
// the comparison answers false every way, so the staleness flag can miss but never lie (issue #271, accepted risk).
export function stampOlder(a: string | null | undefined, b: string | null | undefined): boolean {
  const seg = (s: string | null | undefined): number[] | null => {
    if (!s || !s.trim()) return null;
    const parts = s.trim().split(".");
    const nums: number[] = [];
    for (const p of parts) {
      if (!/^\d+$/.test(p)) return null;
      nums.push(Number(p));
    }
    return nums;
  };
  const pa = seg(a);
  const pb = seg(b);
  if (!pa || !pb) return false;
  for (let i = 0; i < Math.min(pa.length, pb.length); i++) {
    if (pa[i] !== pb[i]) return pa[i] < pb[i];
  }
  return pa.length < pb.length;
}
