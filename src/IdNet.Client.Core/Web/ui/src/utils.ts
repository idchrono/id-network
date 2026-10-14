// Pure helpers — ported verbatim from the old app.js (same names where they existed) so behavior can be diffed line by line.
import type { AccessRule, CapturedDomain, ExitGroup, ExitRule, PeerInfo } from "./types";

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

// Client-side identity for rule groups (they have no server id — {name,gateway} only). A plain counter, NOT
// crypto.randomUUID: the UI can be opened over plain http on a LAN IP, which is not a secure context.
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
    let a = parseInt(m[1], 10), b = m[2] ? parseInt(m[2], 10) : a;
    if (a > 65535 || b > 65535) throw new Error("port out of range: " + part);
    return { start: Math.min(a, b), end: Math.max(a, b) };
  });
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
  const label: Record<string, string> = { "direct-doh": "DoH direct (this machine's connection)", "tunnel-doh": "DoH through the mesh", gateway: "served by the exit gateway" };
  let text = `dns: ${label[d.dnsMode] || d.dnsMode}`;
  if (d.dnsMode !== "gateway" && d.dohProvider) {
    text += ` · ${d.dohProvider}` + ((d.dohPinned || []).length ? ` (${(d.dohPinned || []).join(", ")})` : "") + ` · resolver :${d.port}`;
    if (d.doH && (d.doH.errorCount || 0) > 0)
      text += ` · ${d.doH.errorCount} DoH error(s), last: ${d.doH.lastErrorMessage || "?"}`;
  }
  const warn = !!(d.doH && (d.doH.errorCount || 0) > 0 && d.doH.lastErrorAtUtc && Date.now() - new Date(d.doH.lastErrorAtUtc).getTime() < 60000);
  return { text, warn };
}
