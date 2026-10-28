// Pure helpers — ported verbatim from the old app.js (same names where they existed) so behavior can be diffed line by line.
import type { AccessRule, AppGroupDraft, CapturedDomain, ExitGroup, ExitRule, PeerInfo, PlatformInfo, RouteMode, StateFrame, WireAppGroup, WireExitRule } from "./types";
import type { ReconnectReason, Store } from "./store";

export const LOCAL_EXIT = "local"; // plan local-exit-node: client-side sentinel for "this machine's own internet", not an advertised node

// ---- formatting ---------------------------------------------------------------------------
export function fmtBytes(n: number | null | undefined): string {
  if (n == null) return "—";
  const units = ["B", "KB", "MB", "GB", "TB"];
  let i = 0;
  n = Number(n);
  while (n >= 1024 && i < units.length - 1) { n /= 1024; i++; }
  return n.toFixed(n >= 100 || i === 0 ? 0 : 1) + " " + units[i];
}

export function fmtRate(bps: number | null | undefined): string {
  if (!bps) return "0 B/s";
  return fmtBytes(bps) + "/s";
}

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

// What a vanilla <select> auto-shows when no option matches its value (""): the first ENABLED option. Gateway pickers
// list the local sentinel first, so an untouched picker reads as "this device" where supported, else the first mesh
// gateway — new rows/groups/capture-adds must default to exactly that, not to "".
export function firstEnabledGw(
  platform?: { localExit?: boolean } | null,
  gateways?: { nodeId: string }[] | null,
): string {
  return localExitSupported(platform) ? LOCAL_EXIT : (gateways?.[0]?.nodeId ?? "");
}

// The exit-node picker's #gateway-status line (ExitNodeSetting — a Connection-card setting line since plan exit-node-picker-in-connection-card; moved here verbatim so the Connection page's status hero shows the same words): the
// active pick — "this device", a mesh gateway, or an id that is not in the live list — else the auto-pick count, else "".
export function gatewayStatusLine(st: Pick<StateFrame, "activeGateway" | "gateways" | "platform">): string {
  const gateways = st.gateways || [];
  const active = st.activeGateway || null;
  if (active === LOCAL_EXIT) {
    // A stale pick from another OS / an older build cannot take effect here, so say so instead of pretending.
    return localExitSupported(st.platform)
      ? "routing via this device's own internet — only selected apps and domains sent to a mesh node enter the tunnel"
      : `“this device” exit is not available on ${st.platform?.name || "this OS"} (${(st.platform?.localExitReason || "").trim()}) — traffic follows the mesh default`;
  }
  if (active) {
    const gw = gateways.find((g) => g.nodeId === active);
    return `routing via ${gw ? (gw.name || String(gw.nodeId).slice(0, 8)) : active} (${gw?.overlayIp || "?"})`;
  }
  if (gateways.length > 0) return `auto-selecting from ${gateways.length} exit-node(s)`;
  return "";
}

// ---- route mode (plan route-mode-selector, reduced to two modes by plan full-tunnel-app-domain-rules) ----------------------
export const ROUTE_MODES: readonly { mode: RouteMode; label: string }[] = [
  { mode: "full", label: "Full tunnel" },
  { mode: "mesh", label: "Mesh only" },
];

export const routeModeLabel = (mode: RouteMode): string => ROUTE_MODES.find((m) => m.mode === mode)?.label ?? mode;

// GET /api/routing's routeMode, else (a backend that predates it) the old fullTunnel flag: false = mesh, anything else = full.
export function parseRouteMode(data: { routeMode?: string | null; fullTunnel?: boolean | null }): RouteMode {
  const m = String(data.routeMode ?? "").trim().toLowerCase();
  if (ROUTE_MODES.some((x) => x.mode === m)) return m as RouteMode;
  return data.fullTunnel === false ? "mesh" : "full";
}

// The mode a connect starting now would run with — DesktopApp.ConnectRouteMode mirrored: on a host without per-destination
// routing (Android: platform.localExit !== true) the "this device" target with NO tunnel app (RoutingSettings.TunnelApps: the apps of
// app groups whose gateway is not "this device") leaves nothing for the VPN to carry, so that connect runs mesh only; an exit-node
// session keeps the stored mode (it ignores apps and domains either way). Plan traffic-rules-app-groups: it reads the SAVED app groups
// (exitSaved) — the next connect uses routing.json, never an unsaved draft of the Traffic rules sub-tab. Plan traffic-rules-switches: only
// the ACTIVE saved groups count (RoutingSettings.ActiveTunnelApps — App rules on AND the group on), so an off section or group carries no app.
export function nextConnectRouteMode(s: Pick<Store, "st" | "routeMode" | "exitSaved" | "exitDefault">): RouteMode {
  const mode = s.routeMode;
  if (mode === "mesh" || s.st.exitNode) return mode;
  if (s.st.platform?.localExit !== true && unmatchedTarget(s.exitDefault) === LOCAL_EXIT && tunnelApps(activeAppGroups(s.exitSaved)).length === 0) return "mesh";
  return mode;
}

// Does the live session run a different mode than the next connect would? Compared against the EFFECTIVE next-connect mode,
// so the Android empty-list fallback (live: mesh) never reads as "pending". A backend without st.routeMode falls back to the
// mesh-only comparison (plan mesh-only-mode). Idle: never pending.
export function routeModePending(s: Pick<Store, "st" | "routeMode" | "exitSaved" | "exitDefault">): boolean {
  if (s.st.state !== "connected") return false;
  const next = nextConnectRouteMode(s);
  return s.st.routeMode ? s.st.routeMode !== next : !!s.st.meshOnly !== (next === "mesh");
}

// Full tunnel's target for traffic that neither a selected app nor a domain rule claims (plan full-tunnel-app-domain-rules):
// the persisted ExitNodes.Default — "" (missing) = auto (the first available node), "local" = this device (direct), else a node
// id. The stored value is the truth: every pick on the Connection page persists it first, and the live session's activeGateway
// is the auto-picked node, not the target.
export const AUTO_TARGET = "";
export function unmatchedTarget(exitDefault: string | null | undefined): string {
  return exitDefault || AUTO_TARGET;
}

// The words for an unmatched-traffic target: "auto", "this device (direct)" for the local sentinel, else the node's label.
export function unmatchedTargetLabel(id: string, gateways: { nodeId: string; name?: string | null }[] | null | undefined): string {
  if (id === AUTO_TARGET) return "auto";
  return id === LOCAL_EXIT ? "this device (direct)" : gatewayLabel(id, gateways);
}

// Can this host send unmatched traffic out its own internet? Per-destination routing (desktop) or a per-app VPN (Android, where
// "this device" restricts the tunnel to the selected apps) — either makes "this device (direct)" a real target.
export function localTargetOffered(platform?: PlatformInfo | null): boolean {
  return platform?.localExit === true || platform?.apps === true;
}

// The status hero's state: connected / connecting from the frame, an "error…" status while idle, else idle.
export type ConnStateKind = "connected" | "connecting" | "error" | "idle";
export function connStateKind(st: Pick<StateFrame, "state" | "status">): ConnStateKind {
  if (st.state === "connected") return "connected";
  if (st.state === "connecting") return "connecting";
  return String(st.status || "").startsWith("error") ? "error" : "idle";
}

// Client-side identity for rule groups (they have no server id — {name,gateway} only) and exit-rule rows (a new row has
// no id until saved, and ids are not unique among unsaved rows). A plain counter, NOT crypto.randomUUID: the UI can be
// opened over plain http on a LAN IP, which is not a secure context.
let uidSeq = 0;
export function nextUid(): string {
  return "g" + Date.now().toString(36) + "-" + ++uidSeq;
}

export function gatewayLabel(nodeId: string, gateways: { nodeId: string; name?: string | null }[] | null | undefined): string {
  if (nodeId === LOCAL_EXIT) return "this device (own internet)";
  const g = (gateways || []).find((x) => x.nodeId === nodeId);
  return g ? (g.name || String(nodeId).slice(0, 8)) : String(nodeId).slice(0, 12) + "…"; // unknown id: short form
}

// The option set of every exit-rule gateway picker (app.js's gwOptionsHtml): live mesh gateways PLUS already-saved row
// gateways and the persisted default, so configured picks stay renderable (and selectable) even while their node is offline.
// The "local" sentinel is NOT in this list — callers render it first, disabled with its reason where unsupported.
export function gatewayOptionIds(
  gateways: { nodeId: string }[] | null | undefined,
  rules: ExitRule[],
  exitDefault: string,
): string[] {
  const ids = [...(gateways || []).map((g) => g.nodeId)];
  for (const r of rules) if (!ids.includes(r.gateway)) ids.push(r.gateway); // keep saved rows renderable offline
  if (exitDefault && !ids.includes(exitDefault)) ids.push(exitDefault);
  return ids.filter((id) => id !== LOCAL_EXIT);
}

// ---- app groups (plan traffic-rules-app-groups) ----------------------------------------------------
// An app group sends EVERY member app's internet traffic one way, ahead of the domain rules: a node id (through that exit node — an
// offline node falls back to rules › picked target › auto), "local" (this device: direct, outside the tunnel) or "" (not chosen — a
// group migrated from the old flat app list: through the tunnel, rules › picked target › auto). An app lives in at most one group.

// The node options of an app group's gateway picker: the exit-rule picker's set (gatewayOptionIds — live gateways, saved rule
// gateways, the default) plus every node an app group already names, so a configured pick stays renderable while its node is
// offline. Neither "" (not chosen) nor "local" is in it — the picker renders those two itself, gated by the host's capabilities.
export function appGatewayOptionIds(
  gateways: { nodeId: string }[] | null | undefined,
  rules: ExitRule[],
  exitDefault: string,
  appGroups: readonly { gateway: string }[],
): string[] {
  const ids = gatewayOptionIds(gateways, rules, exitDefault).filter((id) => id !== ""); // a hand-edited rule without a gateway must not collide with "not chosen"
  for (const g of appGroups) if (g.gateway && g.gateway !== LOCAL_EXIT && !ids.includes(g.gateway)) ids.push(g.gateway);
  return ids;
}

// The apps that use the tunnel — RoutingSettings.TunnelApps mirrored: the members of every group whose gateway is not "this device"
// ("not chosen" included), in group order, each once. Android connects mesh only when the target is "this device" and this is empty.
export function tunnelApps(groups: readonly { gateway: string; apps: readonly string[] }[]): string[] {
  const out: string[] = [];
  for (const g of groups) if (g.gateway !== LOCAL_EXIT) for (const app of g.apps) if (!out.includes(app)) out.push(app);
  return out;
}

// The dim line under a switched-off Traffic rules section (#app-rules-off / #domain-rules-off, plan traffic-rules-switches): the section's
// groups stay stored and editable, nothing of it applies until it is switched on and saved.
export const SECTION_OFF_NOTE = "off — kept, not applied; switch on and save to apply";

// The app groups that APPLY (plan traffic-rules-switches — RoutingSettings.ActiveAppGroups mirrored): the App rules section on AND the
// group's own switch on; an off section leaves none. Takes either the draft (the Store: appGroups + appRulesEnabled) or the saved snapshot
// (exitSaved, whose flag may be absent = on). Every "any app in any group" phrasing goes through it — the toast, the next-connect mode,
// the Android "only the mesh" warning — and callers that need "has apps" ask tunnelApps / apps.length of the result.
export function activeAppGroups<T extends { enabled?: boolean }>(s: { appGroups: readonly T[]; appRulesEnabled?: boolean }): T[] {
  return s.appRulesEnabled === false ? [] : s.appGroups.filter((g) => g.enabled !== false);
}

// The app groups as the server takes them (PUT exitNodes.appGroups): names trimmed, the client uid never sent; `enabled: false` only on a
// switched-off group (plan traffic-rules-switches — absent = on, so an on group keeps the old wire shape).
export function wireAppGroups(groups: readonly AppGroupDraft[]): WireAppGroup[] {
  return groups.map((g) => ({ name: g.name.trim(), gateway: g.gateway, apps: [...g.apps], ...(g.enabled === false ? { enabled: false } : {}) }));
}

// The gateway a NEW app group starts with. A host that picks a node per app (platform.appExitNodes) starts on the live pick when it
// is a node, else the first node option, else this device — never "not chosen", which a save would refuse there. Elsewhere (Android
// 8–9) a group cannot name a node, so it starts on "" (follow the Connection page target): the one way to put apps INTO the tunnel there.
// Never on "this device" while the host disables it for app groups (platform.appLocal === false — macOS phase 1): with no node to
// offer either, it starts on "" and the modal's select shows the (disabled) "follow the target" until a node comes online.
export function defaultAppGateway(platform: PlatformInfo | null | undefined, nodeIds: readonly string[], activeGateway?: string | null): string {
  if (platform?.appExitNodes !== true) return "";
  if (activeGateway && activeGateway !== LOCAL_EXIT && nodeIds.includes(activeGateway)) return activeGateway;
  return nodeIds[0] ?? (platform.appLocal === false ? "" : LOCAL_EXIT);
}

// Canonical layout: each group's members form ONE contiguous block (groups in file order), ungrouped rules last — so the
// table top-to-bottom IS the match priority (first matching rule wins). A hand-edited file may interleave blocks; normalize
// in memory on load and after membership changes, and a save writes back exactly this order. Dangling refs from a hand edit
// are ungrouped rather than misplaced (the store rejects them at save time anyway). Returns the sorted rules + groups with dangling refs nulled.
export function canonicalizeExitRules(rules: ExitRule[], groups: ExitGroup[]): { rules: ExitRule[]; groups: ExitGroup[] } {
  const out = rules.map((r) => ({ ...r, group: r.group ?? null })); // work on copies — the store keeps its own arrays untouched until dispatch
  const gIndex = new Map(groups.map((g, i) => [String(g.name || "").toLowerCase(), i]));
  for (const r of out) if (!r.group || !gIndex.has(String(r.group).toLowerCase())) r.group = null;
  const rank = (r: ExitRule): number => { const i = gIndex.get(String(r.group || "").toLowerCase()); return i == null ? Infinity : i; };
  out.sort((a, b) => rank(a) - rank(b)); // stable — file order is kept within each block
  return { rules: out, groups: groups.map((g) => ({ ...g })) };
}

// A new member lands at the END of its group's block: before any later group's first rule AND before the ungrouped section, so
// table order stays == match priority even when this group has no members yet. Returns a NEW array (the store dispatches it).
export function appendRulesToGroups(existing: ExitRule[], groups: ExitGroup[], toAdd: ExitRule[]): ExitRule[] {
  const out = existing.map((r) => ({ ...r }));
  for (const rule of toAdd) {
    const gIdx = groups.findIndex((g) => String(g.name || "").toLowerCase() === String(rule.group || "").toLowerCase());
    if (gIdx < 0) { out.push({ ...rule }); continue; } // ungrouped: the end of everything, as before
    let posLaterGroup = -1, posUngrouped = -1;
    for (let i = 0; i < out.length; i++) {
      const gi = groups.findIndex((g) => String(g.name || "").toLowerCase() === String(out[i].group || "").toLowerCase());
      if (gi > gIdx && posLaterGroup < 0) posLaterGroup = i; // first rule of a LATER group — insert before it…
      else if ((out[i].group ?? null) == null && posUngrouped < 0) posUngrouped = i; // …or the ungrouped section, whichever comes first
    }
    let pos = out.length;
    if (posLaterGroup >= 0) pos = Math.min(pos, posLaterGroup);
    if (posUngrouped >= 0) pos = Math.min(pos, posUngrouped);
    out.splice(pos, 0, { ...rule });
  }
  return out;
}

// Whether a rule's group ref names one of the given groups (case-insensitive; trimmed on the GROUP side — same resolution as
// wireExitNodes' name map). The single test behind both that mapping's drop and useRoutingCheck's index → uid error mapping.
export function groupRefResolves(ref: string | null | undefined, groups: ExitGroup[]): boolean {
  const key = String(ref ?? "").toLowerCase();
  return groups.some((g) => g.name.trim().toLowerCase() === key);
}

// The rules as the server sees them, in table order (== match priority, see canonicalizeExitRules): patterns trimmed,
// grouped members carrying their group's gateway (first header wins for a duplicate name — the store rejects those with
// a message anyway), the client uid never sent. Ungrouped and dangling-ref rows are DROPPED outright: they would be rejected by
// server validation now that membership is mandatory, so keeping them out of every save/check body also keeps legacy file lines inert.
// The ONE mapping behind both the save PUT and the dry-run check (which inherits this drop). Plan traffic-rules-switches: a switched-off
// group carries `enabled: false` (an on group keeps the old {name, gateway} shape); its members are written like any other — kept, not applied.
export type WireExitGroup = { name: string; gateway: string; enabled?: false };
export function wireExitNodes(rules: ExitRule[], groups: ExitGroup[]): { groups: WireExitGroup[]; rules: WireExitRule[] } {
  const wireGroups: WireExitGroup[] = groups.map((g) => ({ name: g.name.trim(), gateway: g.gateway, ...(g.enabled === false ? { enabled: false as const } : {}) }));
  const nameToGw = new Map<string, WireExitGroup>();
  for (const g of wireGroups) if (!nameToGw.has(g.name.toLowerCase())) nameToGw.set(g.name.toLowerCase(), g);
  const wireRules: WireExitRule[] = [];
  for (const r of rules) {
    const ref = nameToGw.get(String(r.group || "").toLowerCase());
    if (!ref) continue; // ungrouped / dangling-ref rows never leave the browser — see groupRefResolves
    wireRules.push({
      id: r.id || "", // new rows carry no id — the store mints one on save
      pattern: r.pattern.trim(),
      gateway: ref.gateway, // grouped members inherit their group's pick (the row's own field is stale by design)
      group: ref.name,
    });
  }
  return { groups: wireGroups, rules: wireRules };
}

// ---- dry-run check (POST /api/routing/check) -------------------------------------------------
// Plan traffic-rules-switches: each rule names its group, `groups` lists the draft's switched-off groups (the server never matches their
// rules, still validates them), and `domainRulesEnabled: false` while the draft's Domain rules switch is off (the answer then says rulesOff).
export interface RoutingCheckBody {
  rules: { pattern: string; gateway: string; group: string }[];
  groups?: { name: string; enabled: false }[];
  domainRulesEnabled?: false;
  default?: string;
  domain?: string;
}

export interface RoutingCheckMatch {
  ruleIndex: number | null; // index into the request's rules; null = no rule matched
  gateway: string | null;
  candidates: string[];
}

export interface RoutingCheckResponse {
  errors?: { index: number; message: string }[] | null;
  match?: RoutingCheckMatch | null;
  rulesOff?: boolean | null; // plan traffic-rules-switches: the body switched Domain rules off — the match is computed anyway, the UI says "not applied"
}

// The check body for the editor's working set: the effective {pattern, gateway, group} list in table order (the save mapping),
// the draft's switched-off groups and Domain rules switch (plan traffic-rules-switches — only when off, so an all-on body keeps its old
// shape plus the group names), the default the save would store (the live Connection-page pick first), and the test domain when there is one.
export function routingCheckBody(
  s: Pick<Store, "exitRules" | "exitGroups" | "exitDefault"> & { activeGateway?: string | null; domainRulesEnabled?: boolean },
  domain = "",
): RoutingCheckBody {
  const wire = wireExitNodes(s.exitRules, s.exitGroups);
  const body: RoutingCheckBody = { rules: wire.rules.map((r) => ({ pattern: r.pattern, gateway: r.gateway, group: r.group ?? "" })) };
  const off = wire.groups.filter((g) => g.enabled === false).map((g) => ({ name: g.name, enabled: false as const }));
  if (off.length) body.groups = off;
  if (s.domainRulesEnabled === false) body.domainRulesEnabled = false;
  const def = s.activeGateway || s.exitDefault;
  if (def) body.default = def;
  if (domain.trim()) body.domain = domain.trim();
  return body;
}

// The "test domain" result line: which rule (1-based, like the server's "rule #N" messages) wins and where it sends the
// name, or the fallback — the default when one is set, else the engine's auto-pick. `rules` is the snapshot that was sent.
export function checkResultLine(
  match: RoutingCheckMatch,
  rules: Pick<ExitRule, "group">[],
  def: string,
  gateways: { nodeId: string; name?: string | null }[] | null | undefined,
): string {
  if (match.ruleIndex != null) {
    const group = rules[match.ruleIndex]?.group;
    return `rule #${match.ruleIndex + 1}${group ? ` (group ${group})` : ""} → ${match.gateway ? gatewayLabel(match.gateway, gateways) : "?"}`;
  }
  return def ? `no rule → default ${gatewayLabel(def, gateways)}` : "no rule → auto-pick";
}

// ---- apply semantics -------------------------------------------------------------------------

// Is the Traffic rules working set different from the last saved snapshot (plan traffic-rules-app-groups: domain groups, rules AND
// app groups — one Save covers all three)? Client uids never count (a discard or a re-fetch mints fresh ones); groups of both kinds
// compare by name + gateway + order, rules by id + pattern + gateway + group + order, an app group's members as a SET (the order apps
// were added in means nothing). Plan traffic-rules-switches: a group's `enabled` counts (absent = on) and so do the two section switches.
// Memoized on the four references plus the two switch values, so the 1 Hz stats frame (which leaves them alone) costs one comparison of
// pointers.
type TrafficDirtyInput = Pick<Store, "exitGroups" | "exitRules" | "appGroups" | "exitSaved" | "appRulesEnabled" | "domainRulesEnabled">;
let dirtyMemo: { groups: ExitGroup[]; rules: ExitRule[]; appGroups: AppGroupDraft[]; saved: Store["exitSaved"]; appOn: boolean; domainOn: boolean; v: boolean } | null = null;

const isOn = (g: { enabled?: boolean }): boolean => g.enabled !== false;

const sameAppSet = (a: readonly string[], b: readonly string[]): boolean => {
  const sb = new Set(b);
  const sa = new Set(a);
  return sa.size === sb.size && [...sa].every((x) => sb.has(x));
};

const sameAppGroups = (a: readonly AppGroupDraft[], b: readonly AppGroupDraft[]): boolean =>
  a.length === b.length && a.every((g, i) => g.name === b[i].name && g.gateway === b[i].gateway && isOn(g) === isOn(b[i]) && sameAppSet(g.apps, b[i].apps));

export function isTrafficDirty(s: TrafficDirtyInput): boolean {
  const m = dirtyMemo;
  if (
    m && m.groups === s.exitGroups && m.rules === s.exitRules && m.appGroups === s.appGroups && m.saved === s.exitSaved &&
    m.appOn === s.appRulesEnabled && m.domainOn === s.domainRulesEnabled
  ) return m.v;
  const sameGroups = (a: ExitGroup[], b: ExitGroup[]) => a.length === b.length && a.every((g, i) => g.name === b[i].name && g.gateway === b[i].gateway && isOn(g) === isOn(b[i]));
  const sameRules = (a: ExitRule[], b: ExitRule[]) =>
    a.length === b.length &&
    a.every((r, i) => r.id === b[i].id && r.pattern === b[i].pattern && r.gateway === b[i].gateway && (r.group ?? null) === (b[i].group ?? null));
  const v =
    !sameGroups(s.exitGroups, s.exitSaved.groups) || !sameRules(s.exitRules, s.exitSaved.rules) || isAppGroupsDirty(s) ||
    s.domainRulesEnabled !== (s.exitSaved.domainRulesEnabled !== false);
  dirtyMemo = { groups: s.exitGroups, rules: s.exitRules, appGroups: s.appGroups, saved: s.exitSaved, appOn: s.appRulesEnabled, domainOn: s.domainRulesEnabled, v };
  return v;
}

// The app part alone (the groups OR the App rules switch — plan traffic-rules-switches): decides whether the save's toast speaks of app
// rules. Its groups half (appGroupsEdited) decides whether exitNodes.appGroups rides along — a domain-rules save, or a save that only
// flips the App rules switch, never re-validates (or rewrites) app groups the user did not touch (e.g. a migrated "not chosen" group on a
// host that would now refuse it).
export function isAppGroupsDirty(s: Pick<Store, "appGroups" | "exitSaved" | "appRulesEnabled">): boolean {
  return appGroupsEdited(s) || s.appRulesEnabled !== (s.exitSaved.appRulesEnabled !== false);
}

export function appGroupsEdited(s: Pick<Store, "appGroups" | "exitSaved">): boolean {
  return !sameAppGroups(s.appGroups, s.exitSaved.appGroups);
}

// The SAVED domain rules that apply (plan traffic-rules-switches — RoutingSettings.AppliedRules mirrored): none while the saved Domain
// rules switch is off, else the rules whose group ref resolves (case-insensitive, like groupRefResolves) to a group that is on. Feeds the
// DNS-observation panel's "active rules" count — the engine observes for applied rules, not for kept ones.
export function appliedRuleCount(saved: { groups: ExitGroup[]; rules: ExitRule[]; domainRulesEnabled?: boolean }): number {
  if (saved.domainRulesEnabled === false) return 0;
  const on = new Set(saved.groups.filter(isOn).map((g) => g.name.trim().toLowerCase()));
  return saved.rules.filter((r) => on.has(String(r.group ?? "").toLowerCase())).length;
}

// The ONE toast after a Traffic rules save (plan traffic-rules-app-groups; plan traffic-rules-switches: the app part speaks of "app rules",
// the section's name). Domain rules apply to the live session at once — except on
// a host without per-destination routing (localExit false: Android, Windows without WFP), where they are kept, not applied. The app
// part — said only when it was sent (`sentAppGroups`) — keeps the old Apps panel's per-OS words: a per-app VPN (apps, no per-destination
// routing: Android) bakes which apps are inside at connect, while a group's node switch reaches new connections at once where the host
// picks nodes per app (Android 10+), and "this device" as the target with no tunnel app left means the next connect reaches only the
// mesh; Linux (and macOS — plan macos-app-groups: per-flow owner lookup, localExit true, so the same branch) re-reads the app groups
// while app mode is on (any app in any group), so edits reach NEW connections within seconds and
// only turning app mode on or off waits for the next connect. `savedAppGroups` is the snapshot BEFORE this save. Plan traffic-rules-switches:
// both lists are the EFFECTIVE views (activeAppGroups — section on AND group on), so switching App rules or a group off reads as removing
// its apps; `sentAppGroups` is null when the app part (groups and switch) was not touched.
export function trafficSavedMessage(o: {
  platform?: PlatformInfo | null;
  exitDefault: string;
  savedAppGroups: readonly { gateway: string; apps: readonly string[] }[];
  sentAppGroups: readonly { gateway: string; apps: readonly string[] }[] | null;
}): string {
  const p = o.platform;
  const head = p?.localExit === false ? "traffic rules saved" : "traffic rules saved — rules apply live";
  const sent = o.sentAppGroups;
  if (!sent) return head;
  let apps: string;
  if (p?.apps === true && p.localExit !== true) {
    if (unmatchedTarget(o.exitDefault) === LOCAL_EXIT && tunnelApps(sent).length === 0) apps = "no app group uses the tunnel — the next connect reaches only the mesh, internet goes direct";
    else apps = "app rules apply at the next connect" + (p.appExitNodes === true ? " (a group's exit-node change switches new connections live)" : "");
  } else {
    const before = o.savedAppGroups.some((g) => g.apps.length > 0);
    const after = sent.some((g) => g.apps.length > 0);
    if (before && after) apps = "app rules: new connections switch within a few seconds (open ones stay where they are)";
    else if (after) apps = "app rules turn on at the next connect";
    else if (before) apps = "app rules turn off at the next connect";
    else return head; // no app in any group before or after (an empty group was added, renamed…) — nothing changes for any connection
  }
  return `${head}; ${apps}`;
}

export const RECONNECT_REASON_LABEL: Record<ReconnectReason, string> = { dns: "DNS", subnets: "local subnets", mode: "routing mode", transport: "transport" };

// What the reconnect banner lists, in a fixed order: the stored reasons (DNS / local subnets saved mid-session) plus
// "mode" while the live session's mode disagrees with the stored route mode (routeModePending, plan route-mode-selector) —
// derived, so picking the live mode back clears it. Empty unless connected: an idle client applies everything at its next connect anyway.
// The mode half reads the SAVED app groups (exitSaved) — an unsaved app edit never raises the banner (plan traffic-rules-app-groups).
export function reconnectReasons(s: Pick<Store, "st" | "routeMode" | "exitSaved" | "exitDefault" | "pendingReconnect">): ReconnectReason[] {
  if (s.st.state !== "connected") return [];
  const modePending = routeModePending(s);
  return (["dns", "subnets", "mode", "transport"] as const).filter((r) => (r === "mode" ? modePending : s.pendingReconnect.includes(r)));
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

// ---- advertised-LAN overlap warning (plan exit-node-lan-access) ------------------------------
// Parse an advertised CIDR the way the server's LanCidr does (/8..32, host bits masked).
export function parseAdvertised(s: string | null | undefined): { ip: number; p: number } | null {
  const m = /^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})\/(\d{1,2})$/.exec(String(s || "").trim());
  if (!m) return null;
  const o = [+m[1], +m[2], +m[3], +m[4]];
  if (o.some((x) => x > 255)) return null;
  const p = +m[5];
  if (p < 8 || p > 32) return null; // same policy as the server: /0../7 and bare IPs are not acceptable advertisements
  const ip = ((o[0] << 24) | (o[1] << 16) | (o[2] << 8) | o[3]) >>> 0;
  const mask = p >= 32 ? 0xFFFFFFFF : (0xFFFFFFFF << (32 - p)) >>> 0; // JS shifts mod 32 — /32 needs the explicit branch
  return { ip: (ip & mask) >>> 0, p };
}

// Two CIDRs overlap iff their network addresses agree at the SHORTER prefix.
export function cidrsOverlap(a: { ip: number; p: number }, b: { ip: number; p: number }): boolean {
  const m = Math.min(a.p, b.p);
  const mk = m >= 32 ? 0xFFFFFFFF : (0xFFFFFFFF << (32 - m)) >>> 0;
  return ((a.ip & mk) >>> 0) === ((b.ip & mk) >>> 0);
}

// Two gateways claiming overlapping prefixes — longest prefix wins, exact ties fall to directory order. Surface the collision instead of letting it silently pick one. Returns null when there is none.
export function lanCollisionWarning(peers: PeerInfo[] | null | undefined): string | null {
  const gws = (peers || [])
    .filter((p) => p.gateway && (p.lanSubnets || []).length > 0)
    .map((p) => ({ name: p.name || String(p.nodeId).slice(0, 8), subs: (p.lanSubnets || []).map(parseAdvertised).filter((x): x is { ip: number; p: number } => x != null) }));
  const hits: string[] = [];
  for (let i = 0; i < gws.length; i++)
    for (let j = i + 1; j < gws.length; j++) {
      let hit = false;
      for (const a of gws[i].subs) for (const b of gws[j].subs) if (cidrsOverlap(a, b)) { hit = true; break; } // one colliding pair per duo is enough to point at it
      if (hit) hits.push(`${gws[i].name} and ${gws[j].name}`);
    }
  return hits.length ? `overlapping advertised LANs: ${hits.join("; ")} — longest prefix wins, exact ties fall to directory order` : null;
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
export function rulePatternSet(rules: Pick<ExitRule, "pattern">[]): Set<string> {
  return new Set(rules.map((r) => r.pattern.trim()).filter(Boolean));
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
    color = "var(--warn)"; // rules are active but nothing is being observed (plan windows-exit-rules-dns-observation) — the engine's own words, so this panel and the log agree
    head = `exit-rules inert — ${d.observationInertReason}`;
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

// The Connection card's DNS line: the session's EFFECTIVE mode, the DoH provider and its pinned addresses, and the provider's error-only stats when it has failed. Ported from renderDnsModeLine.
export function dnsModeLineView(d: { dnsMode?: string | null; dohProvider?: string | null; dohPinned?: string[] | null; port?: number | null; doH?: { errorCount?: number | null; lastErrorMessage?: string | null; lastErrorAtUtc?: string | null } | null } | null | undefined): DnsModeLineView {
  if (!d || !d.dnsMode) return null; // hidden — no session / resolver not reporting its mode yet
  const label: Record<string, string> = { "direct-doh": "DoH direct (this machine's connection)", system: "system DNS (not forwarded)" };
  let text = `dns: ${label[d.dnsMode] || d.dnsMode}`;
  if (d.dnsMode === "direct-doh" && d.dohProvider) {
    // the provider suffix belongs to direct-doh only — system carries no provider
    text += ` · ${d.dohProvider}` + ((d.dohPinned || []).length ? ` (${(d.dohPinned || []).join(", ")})` : "") + ` · resolver :${d.port}`;
    if (d.doH && (d.doH.errorCount || 0) > 0)
      text += ` · ${d.doH.errorCount} DoH error(s), last: ${d.doH.lastErrorMessage || "?"}`;
  }
  const warn = !!(d.doH && (d.doH.errorCount || 0) > 0 && d.doH.lastErrorAtUtc && Date.now() - new Date(d.doH.lastErrorAtUtc).getTime() < 60000);
  return { text, warn };
}

// ---- logs page ------------------------------------------------------------------------------
// AppLog lines are "HH:mm:ss.fff <message>" with no level token, so the level is a keyword guess: an error/failure
// beats a warning, case-insensitively ("initial connect failed: …" → err, "warning: …" → warn).
export type LogLevel = "err" | "warn" | "debug" | ""; // "debug" only ever comes from an explicit token — the keyword heuristic never guesses it

export function logLevel(line: string): LogLevel {
  if (/error|fail/i.test(line)) return "err";
  if (/warn/i.test(line)) return "warn";
  return "";
}

// The substring filter (case-insensitive; blank = everything).
export function filterLogLines(lines: string[], filter: string): string[] {
  const q = filter.trim().toLowerCase();
  return q ? lines.filter((l) => l.toLowerCase().includes(q)) : lines;
}

// ---- incident window modal (plan file-logging-incident-analysis, task 05) ---------------------
// A warn/error line opens a ±INCIDENT_CONTEXT_LINES window around it. The level is the SSE frame's explicit token when
// present ("info" suppresses even a keyword hit), else logLevel()'s legacy heuristic; tsUtc drives the modal's per-row
// UTC column and the copy block, whose stamps must parse as `new Date(...)` exactly — hence isoUtcMs rather than toISOString.

export const INCIDENT_CONTEXT_LINES = 50; // n around the clicked line (the plan's constant)

/** The store's parallel metadata for one log line: SSE frames carry both fields; legacy seed lines have neither. */
export interface LogLineMeta {
  tsUtc?: string | null;
  level?: "debug" | "info" | "warn" | "error" | null;
}

/** A row of the incident view — a loaded store line (clickable when its effective level is warn/err) or fetched context. */
export interface IncidentViewRow {
  text: string; // message for copy, whole legacy rendering otherwise
  tsUtc?: string | null;
  explicitLevel?: "debug" | "info" | "warn" | "error" | null;
  incident: boolean; // clickable / counted by prev-next (fetched context rows are display-only)
}

export function effectiveLogLevel(line: string, meta?: LogLineMeta | null): LogLevel {
  if (meta?.level === "error") return "err";
  if (meta?.level === "warn") return "warn";
  if (meta?.level === "debug") return "debug"; // dim, never an incident — even when the message says "failed"
  if (meta?.level === "info") return ""; // an explicit info token beats the keyword heuristic
  return logLevel(line);
}

export function isIncidentLine(line: string, meta?: LogLineMeta | null): boolean {
  const l = effectiveLogLevel(line, meta);
  return l === "err" || l === "warn";
}

/** Indices of every warn/err line in loaded history — the prev/next rail. */
export function incidentIndices(lines: string[], metas?: (LogLineMeta | null)[] | null): number[] {
  const out: number[] = [];
  for (let i = 0; i < lines.length; i++) if (isIncidentLine(lines[i], metas?.[i])) out.push(i);
  return out;
}

/** The index in the ascending `incidents` rail just after/before `index`; null at the ends. */
export function adjacentIncident(incidents: number[], index: number, dir: -1 | 1): number | null {
  if (dir === 1) return incidents.find((i) => i > index) ?? null;
  let last: number | null = null;
  for (const i of incidents) {
    if (i >= index) break;
    last = i;
  }
  return last;
}

/** Canonical UTC millisecond stamp — identical to the server's `yyyy-MM-ddTHH:mm:ss.fffZ`. */
export function isoUtcMs(ms: number): string {
  const p = (n: number, w: number) => String(n).padStart(w, "0");
  const d = new Date(ms);
  return `${p(d.getUTCFullYear(), 4)}-${p(d.getUTCMonth() + 1, 2)}-${p(d.getUTCDate(), 2)}T${p(d.getUTCHours(), 2)}:${p(d.getUTCMinutes(), 2)}:${p(d.getUTCSeconds(), 2)}.${p(d.getUTCMilliseconds(), 3)}Z`;
}

/** The ±n window clamped to the view. nearStart/nearEnd mean the window is CLIPPED at that edge of loaded history —
 *  fewer than n lines fit there, i.e. "the clicked line sits near an edge" and deeper context may be fetched. */
export function incidentWindow(center: number, count: number, n = INCIDENT_CONTEXT_LINES): { lo: number; hi: number; nearStart: boolean; nearEnd: boolean } {
  const c = Math.max(0, Math.min(Math.trunc(center), Math.max(0, count - 1)));
  return { lo: Math.max(0, c - n), hi: Math.min(count - 1, c + n), nearStart: c < n, nearEnd: count - 1 - c < n };
}

/** The copy block: `from=<ts>` / `to=<ts>`, a blank line, then every window message (all lines always ship with the
 *  window). from/to bound the earliest/latest known timestamps among the visible window rows — pasted into task-06's server
 *  UI they re-query exactly this slice. Null only when NO timestamp is known anywhere in view: legacy seed lines alone cannot
 *  name a UTC window; fetched file-backed context counts as soon as it lands. */
export function incidentCopyText(rows: { text?: string; tsUtc?: string | null }[], center: number, n = INCIDENT_CONTEXT_LINES): string | null {
  if (!rows.length) return null;
  const c = Math.max(0, Math.min(Math.trunc(center), rows.length - 1));
  const w = incidentWindow(c, rows.length, n);
  const known: number[] = []; // parseable stamps among the visible window rows — Math.min/max over them keeps both bounds plain numbers for TS
  for (const r of rows.slice(w.lo, w.hi + 1)) {
    const t = Date.parse(String(r.tsUtc ?? ""));
    if (!Number.isNaN(t)) known.push(t);
  }
  if (!known.length) return null; // "optionally all lines" is always on: the block ships with its window
  const body = rows.slice(w.lo, w.hi + 1).map((r) => r.text ?? "");
  return `from=${isoUtcMs(Math.min(...known))}\nto=${isoUtcMs(Math.max(...known))}\n\n${body.join("\n")}`;
}

export function incidentFetchRanges(rows: { tsUtc?: string | null }[], center: number, n = INCIDENT_CONTEXT_LINES): { before: { from: null; to: number } | null; after: { from: number; to: null } | null } {
  const w = incidentWindow(center, rows.length, n);
  let minMs: number | null = null;
  let maxMs: number | null = null;
  for (const r of rows.slice(w.lo, w.hi + 1)) {
    const t = Date.parse(String(r.tsUtc ?? ""));
    if (Number.isNaN(t)) continue;
    if (minMs === null || t < minMs) minMs = t;
    if (maxMs === null || t > maxMs) maxMs = t;
  }
  return {
    before: w.nearStart && minMs !== null ? { from: null, to: minMs - 1 } : null,
    after: w.nearEnd && maxMs !== null ? { from: maxMs + 1, to: null } : null,
  };
}

export const LOG_FOLLOW_SLACK = 8; // px — "at the bottom" tolerates sub-pixel/rounding gaps

// Follow (auto-scroll) stays on only while the box is scrolled to (within LOG_FOLLOW_SLACK of) its bottom.
export function isAtBottom(el: { scrollTop: number; scrollHeight: number; clientHeight: number }): boolean {
  return el.scrollHeight - el.scrollTop - el.clientHeight <= LOG_FOLLOW_SLACK;
}

// ---- rate history (the sparkline) -----------------------------------------------------------
export const RATE_HISTORY_CAP = 60; // one sample per 1 Hz stats frame — the last minute

export type RateSample = { rx: number; tx: number };

// Appends one sample, keeping only the newest RATE_HISTORY_CAP. Returns a NEW array (the store dispatches it).
export function pushRateSample(hist: RateSample[], sample: RateSample): RateSample[] {
  const out = [...hist, sample];
  return out.length > RATE_HISTORY_CAP ? out.slice(-RATE_HISTORY_CAP) : out;
}

// SVG polyline points for `values` in a w×h box scaled to `max` (oldest left, newest at the right edge; y grows down).
export function sparkPoints(values: number[], max: number, w: number, h: number): string {
  const step = values.length > 1 ? w / (values.length - 1) : 0;
  return values.map((v, i) => `${+(i * step).toFixed(1)},${+(h - (max > 0 ? (v / max) * h : 0)).toFixed(1)}`).join(" ");
}
