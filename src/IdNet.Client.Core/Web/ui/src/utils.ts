// Pure helpers — ported verbatim from the old app.js (same names where they existed) so behavior can be diffed line by line.
import { fmtRate, type ConnStateKind, type SparklineSeries } from "@idnet/ui";
import type { PeerInfo, PlatformInfo, RoutingCheckMatch, RoutingCheckReq, Rule, RuleAction, StateFrame, WireRule } from "./types";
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

// The hero's exit-line visibility rule, shared with the Exit-node status mirror (plan #101 C-5): the live session's
// gatewayStatusLine words while connected, "" otherwise — ConnectionHero's route chain (RouteChain #hero-exit) names
// the exit target in every connected state, so ExitNodeSetting part="status" stays silent exactly while this returns
// non-empty, and the same node never shows in the hero AND the card's #gateway-status mirror.
export function heroExitLine(st: StateFrame): string {
  return st.state === "connected" ? gatewayStatusLine(st) : "";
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

// The table's display grouping (issue #368): partition the flat draft order into contiguous sections — one band per
// contiguous run of rows sharing the same (action, nodeId). Display-only: the flat order stays the single source of
// truth (table order IS match priority) and the bands never reorder it — a node used in two separate runs renders two
// bands, exactly like text mode's sections. The leading local run is the "local" section (the normalizeRules law
// keeps local rows leading, so that run is the Direct band).
export interface RuleSection {
  key: string; // stable: "local" | `node:${nodeId ?? "auto"}` | "block"
  action: RuleAction; // "local" | "gateway" | "block"
  nodeId: string | null; // gateway rows only
  rows: Rule[]; // the contiguous run, in table order
}

export function sectionize(rules: readonly Rule[]): RuleSection[] {
  const out: RuleSection[] = [];
  for (const r of rules) {
    const nodeId = r.action === "gateway" ? r.nodeId : null;
    const key = r.action === "gateway" ? `node:${nodeId ?? "auto"}` : r.action; // a new section when (action, nodeId) differs from the previous row's
    const last = out[out.length - 1];
    if (last && last.key === key) last.rows.push(r);
    else out.push({ key, action: r.action, nodeId, rows: [r] });
  }
  return out;
}

// The store's order law as a pure function (the server 400s the same shape): local rows first, each group keeping
// its relative order. Only called when a mutation could cross the boundary — plain edits and in-group moves stay as-is.
export function normalizeRules(rules: readonly Rule[]): Rule[] {
  const direct = rules.filter((r) => r.action === "local");
  if (direct.length === 0 || direct.length === rules.length) return [...rules];
  return [...direct, ...rules.filter((r) => r.action !== "local")];
}

export const RULE_ACTION_LABEL: Record<Rule["action"], string> = { gateway: "exit node", local: "this device", block: "block" };

// spec #370: how far the DRAFT crosses this host's per-app exit-node slot count — the advisory band's verdict. A pure
// derivation (works offline, no round trip): the distinct node ids the ENABLED app→gateway rows name, mirroring the
// kernel's own law (AppGatewaySlots.NodesOf — pinned on both sides). null when the host has no slot mechanism
// (appExitNodeSlots null/absent: Android/Windows/macOS, cgroup v1) or the draft stays within the ceiling. The band it
// feeds is advisory and never gates Save — the check endpoint's philosophy ("advisory — never a gate on save").
export function capacityVerdict(rules: readonly Rule[], slots: number | null | undefined): { exceeded: number; max: number } | null {
  if (slots == null) return null;
  const nodes = new Set<string>();
  for (const r of rules) {
    if (!r.enabled || r.kind !== "app" || r.action !== "gateway") continue;
    const node = (r.nodeId ?? "").trim();
    if (node && node !== LOCAL_EXIT) nodes.add(node); // the "local" sentinel never takes a slot (NodesOf's Gateway.Local law)
  }
  return nodes.size > slots ? { exceeded: nodes.size - slots, max: slots } : null;
}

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

// The ONE toast after a table save (plan one-routing-table #283). Rows apply to the live session at once — except
// on a host without per-destination routing (localExit false: Android, Windows without WFP), where the table rides
// the NEXT connect (Android bakes the apps-only tunnel at Establish).
export function trafficSavedMessage(platform?: PlatformInfo | null): string {
  return platform?.localExit === false ? "routing table saved — applies at the next connect" : "routing table saved — rows apply live";
}

export const RECONNECT_REASON_LABEL: Record<ReconnectReason, string> = { dns: "DNS", "exit-node": "exit node", subnets: "local subnets", transport: "transport", "leak-guard": "leak guard" };

// What the reconnect banner lists, in a fixed order: the stored reasons (DNS / exit node / local subnets / transport /
// leak guard saved mid-session). Empty unless connected: an idle client applies everything at its next connect anyway.
export function reconnectReasons(s: Pick<Store, "st" | "pendingReconnect">): ReconnectReason[] {
  if (s.st.state !== "connected") return [];
  return (["dns", "exit-node", "subnets", "leak-guard", "transport"] as const).filter((r) => s.pendingReconnect.includes(r));
}

// ---- devices peer list (search / chips / sort, persisted client-side only) ----------------------
// #361: the access-rule helpers (ALL_NODES / allNodesLabel / fmtPorts / parsePortSpecs / peerDefaultAction) and the
// port-forward helpers (PortForwardDraft / validateForwardPort / validateForwardIp / validatePortForward /
// fmtForwardTarget) left with the rules and the forwards — every port to every peer is open; the chip set is
// all/online and the "blocked" chip went with them.
export type PeerChip = "all" | "online";
export interface PeerView {
  query: string; // case-insensitive substring over name, overlay IP and dns name
  chip: PeerChip;
  onlineFirst: boolean; // off = the server's order
}
export const PEER_VIEW_KEY = "idnet.client.peerView";

// A stored view, tolerant of a missing/garbled value (falls back field by field to the defaults). A stored "blocked"
// chip (retired with #361's rules) degrades to "all".
export function parsePeerView(raw: string | null): PeerView {
  let v: Partial<PeerView> = {};
  try {
    v = (raw && JSON.parse(raw)) || {};
  } catch {
    /* garbled — defaults */
  }
  return {
    query: typeof v.query === "string" ? v.query : "",
    chip: v.chip === "online" ? v.chip : "all",
    onlineFirst: v.onlineFirst === true,
  };
}

export function filterPeers(peers: PeerInfo[], view: Pick<PeerView, "query" | "chip">): PeerInfo[] {
  const q = view.query.trim().toLowerCase();
  return peers.filter((p) => {
    if (view.chip === "online" && !p.online) return false;
    return !q || [p.name, p.overlayIp, p.dnsName].some((f) => String(f || "").toLowerCase().includes(q));
  });
}

const peerSortName = (p: PeerInfo): string => (p.name || p.nodeId || "").toLowerCase();

// Online first, then by name (the row's displayed name, node id when unnamed); off returns the list untouched.
export function sortPeers(peers: PeerInfo[], onlineFirst: boolean): PeerInfo[] {
  if (!onlineFirst) return peers;
  return [...peers].sort((a, b) => Number(!!b.online) - Number(!!a.online) || peerSortName(a).localeCompare(peerSortName(b)));
}

// #352: the forwarder-entry draft validation (DNS_ENTRY_PRESETS / plainEntryValid / privateHost / urlEntryValid /
// dnsEntryTransport / validateDnsEntry) left with the DNS page — DNS egress is FIXED (a system-only chain the engine
// expands at connect), there is no entry a user edits, and the server's DnsForwarderGrammar gate no longer answers
// any UI write.
// #353: the DNS-observation view (dnsObsView / DnsObsView), the captured-domains render cap and observedRowCount left
// with the panel — the capture surface is retired; the stats frame's dns slice (capturedDomainCount included) still
// rides the wire for the doctor/RouteTrace evidence, the UI just no longer words it.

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
