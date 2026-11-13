// The typed store: mirrors the old app.js global `state` object (its fields kept 1:1) plus the pieces that lived in the
// DOM there (which page shows, SSE liveness, the log buffer, the gate error). One reducer, no extra libraries — SSE-driven
// updates dispatch here and each component re-renders only when the slice it selects (useStore) changes, replacing the
// imperative render*() calls without re-rendering every page on every 1 Hz stats frame or log line.
import { createContext, useContext, useRef, useSyncExternalStore } from "react";
import type {
  AccessRule,
  AppAssignment,
  CapturedDomain,
  DiagStatus,
  ExitRule,
  InternetFilterBlock,
  PageName,
  PeerInfo,
  PortForward,
  Profile,
  StateFrame,
  StatsFrame,
  SystemDnsServer,
} from "./types";
import { appendAppsBySection, appendRulesBySection, appSectionIds, domainSectionIds, exitRuleKey, nextUid, pushRateSample, type RateSample } from "./utils";
import { isNativeMode } from "./transport";

// Why a reconnect is due: a next-connect setting saved while connected — DNS egress, local subnets, or the route mode
// (the last one is derived from the live session vs the stored mode, see reconnectReasons in utils.ts).
/** The data-plane transport (plan tcp-data-transport): "tcp" carries all mesh traffic over one TCP link to the server. */
export type Transport = "udp" | "tcp";

export type ReconnectReason = "dns" | "subnets" | "transport";

// Plan #74 (honest unsaved guard): the card-local text drafts a reload would silently lose — the Routing page's Local
// subnets / Advertised LANs inputs and the DNS card's mode/provider form. Each card compares its draft against the
// stored truth and dispatches "draft-dirty" with the outcome; the registry is pure UI state (never sent, never persisted),
// the drafts themselves stay card-local. The keys pick the nav tab whose dot the flag owns: localSubnets/advertisedLans
// live on Traffic (the routing id), dns on Connection — where the DNS card sits since plan #124 collapsed the tabs.
export type DraftDirtyKey = "localSubnets" | "advertisedLans" | "dns";

export const TOKEN_KEY = "idnet.client.token"; // localStorage key

export interface Store {
  token: string | null;
  authed: boolean; // gate passed — the app shell is visible (vanilla: #app without .hidden)
  gateError: string; // the gate's <p class="error"> — kept across logout like vanilla (showGate() without an arg leaves it)
  page: PageName;
  routingSub: RoutingSub; // the Routing page's visible sub-tab (view-only, mirrored as "#/routing/<sub>") — also gates the capture poll
  diagSub: DiagSub; // …and the Diagnostics page's (plan #124), mirrored as "#/diagnostics/<sub>" — gates the logs panel's lazy mount
  connLive: "init" | "live" | "down"; // header indicator; empty text until the first SSE event, exactly like vanilla's #conn

  profiles: Profile[];
  activeId: string | null;
  st: StateFrame;
  stats: StatsFrame | null;
  rateHistory: RateSample[]; // the sparkline's ring: one {rx,tx} per stats frame of a live session, RATE_HISTORY_CAP newest; [] when no session
  connectError: string | null; // the last POST /api/connect refusal (plan 72-state-to-action task 01) — the hero decodes the
  // known texts into an action; cleared by the next connect attempt and by a state frame showing connected

  // routing settings (routing.json, machine-wide) — these double as the working set of the Routing page's editor:
  localSubnets: string[];
  advertisedSubnets: string[]; // plan exit-node-lan-access
  observeDns: boolean; // capture flag (plan exit-node-domain-capture)
  dnsMode: string; // machine-wide DNS egress (plan dns-two-mode-unification)
  dnsProviders: string[]; // plan dns-doh-failover-cache: ordered DoH provider chain (preset names / custom https URLs) — tried in order
  systemDns: SystemDnsServer[]; // plan system-dns #167: this machine's detected DNS servers — a read-only display of the DNS page (like advertisedSubnets: server truth), never a working set, never PUT
  transport: Transport; // the Connection page's UDP | TCP selector (plan tcp-data-transport) — a pre-feature file reads as udp
  exitDefault: string; // persisted default exit-node (the Routing page's readonly mirror follows the live pick first)
  exitRules: ExitRule[]; // {uid,id,pattern,gateway} — canonical layout (plan static-exit-node-groups): each gateway's static section block in section order
  apps: AppAssignment[]; // {uid,app,gateway} flat assignments — the Traffic rules sub-tab's app part (a draft until save, like the rules); gateway "" = follow the target
  domainOff: string[]; // plan static-exit-node-groups: the gateways whose Domain rules section is switched off (draft) — rules kept, not applied
  appOff: string[]; // …and for App rules; may hold "" (the follow-target bucket)
  // Plan traffic-rules-switches: the two section switches of the Traffic rules sub-tab — drafts like the lists above: off keeps
  // everything stored and editable, but none of it applies once saved. Default on.
  appRulesEnabled: boolean;
  domainRulesEnabled: boolean;
  // Plan internet-filter #161: the server truth of the internetFilter block (GET /api/routing, always present). The
  // Internet filter card keeps its OWN entry draft (the CidrListCard/DnsCard pattern) and re-syncs it on routingRev;
  // this field is what a save patches (useRoutingPut's body keys ARE store fields) and what the Connection hero reads
  // for the mode-"all" status line — the APPLIED truth, never an unsaved draft.
  internetFilter: InternetFilterBlock;
  routingRev: number; // bumped when the routing fields were re-fetched from the server (refresh / profile ops, exactly the
  // moments app.js called renderLocalSubnets+renderDnsSettings+renderAdvertisedSubnets) — page drafts re-sync on it
  // Plan #74: the three card-local drafts' "differs from the stored truth" flags (see DraftDirtyKey). The unsaved guard
  // (UnsavedDot: nav dot + the one beforeunload registration) reads them together with isTrafficDirty; the cards keep
  // them exact on every edit / re-sync / save, so nothing here can go stale on its own.
  draftDirty: Record<DraftDirtyKey, boolean>;
  // The last server truth of the Traffic rules sub-tab (rules + app assignments + both off-lists + the section switches) — isTrafficDirty
  // compares against it, discard restores it, and everything that predicts the NEXT connect (the reconnect banner)
  // or reads what is APPLIED (the DNS-observation rule count) uses it, never the draft. The two switches are optional only so a snapshot
  // built by hand (tests) may leave them out — absent reads as on; the reducer always sets them.
  exitSaved: { rules: ExitRule[]; apps: AppAssignment[]; domainOff: string[]; appOff: string[]; appRulesEnabled?: boolean; domainRulesEnabled?: boolean };
  pendingReconnect: ReconnectReason[]; // next-connect settings saved during the live session; cleared when a session connects

  capturedDomains: CapturedDomain[]; // live session's capture registry, newest first
  captureSelected: Record<string, true>; // domain → checked; survives the ~2 s poll re-render
  captureGroupSelected: Record<string, true>; // registrable-domain family → checked, kept apart from member keys

  accessRules: AccessRule[];

  portForwards: PortForward[]; // listen→target relay rules (plan port-forwarding) — like accessRules, file-backed + hot-reloaded

  // The self-update restart (POST /api/update/run succeeded): the version being restarted into while the shell shows its
  // overlay, and whether the SSE link has dropped since — the overlay ends when it comes back live after that drop.
  restarting: string | null;
  restartSawDown: boolean;

  updateRev: number; // bumped on every SSE "update" frame (plan update-push-on-publish) — the Updates card refetches /api/update
  // on it instead of waiting for its 10 s poll (the routingRev counter precedent, kept apart because updates are machine-wide, not per-profile)
  updateAvailable: boolean; // the latest GET /api/update offer says "update-available" (plan 71-silent-state-traps task 05) — the
  // UpdatesCard dispatches it on every fetched snapshot; the nav badge (UpdateBadge) and the collapsed card's summary CTA read it

  // Diagnostics (plan diagnostics-doctor-page task 08): a "diag-progress" SSE frame marks a doctor run active wherever it was
  // started (this tab's button or the CLI), and diagLive accumulates each check's latest terminal status so the page flips rows
  // live while POST /api/diag/run is still in flight. The page clears both via "diag-idle" once a completed report lands.
  diagRunning: boolean;
  diagLive: Record<string, DiagStatus>; // checkId → latest progress status since the run start ("diag-idle" resets it)
  diagRunRequested: boolean; // plan 72-state-to-action task 01: the hero's one-shot "start a doctor run" hand-off — DiagnosticsPage
  // consumes (clears) it in an effect when it becomes visible and calls its own run() right away
}

export const PAGES: readonly PageName[] = ["connection", "profiles", "dns", "routing", "firewall", "diagnostics"]; // nav order — plan #144: six first-level views; Traffic keeps the "routing" id, Devices the "firewall" one, Statistics/Logs remain Diagnostics sub-tabs

// The Diagnostics page's sub-tabs (plan #124): the doctor checklist (the page's body since plan diagnostics-doctor-page —
// "checks" is the default), plus the retired Statistics and Logs tabs as panels. Mirrored as "#/diagnostics/<sub>",
// the bare form meaning checks — so an old doctor bookmark lands untouched.
export type DiagSub = "checks" | "stats" | "logs";

export const DIAG_SUBS: readonly DiagSub[] = ["checks", "stats", "logs"];

// Retired page ids that still parse, so old bookmarks keep landing: "#/updates" moved onto the Connection page,
// "#/statistics" and "#/logs" became Diagnostics sub-tabs; "#/dns" is its own page again (plan #144). A Map, not an object literal: the
// hash segment is user input and "constructor" must not resolve through the prototype.
const LEGACY_PAGES: ReadonlyMap<string, PageName> = new Map([
  ["updates", "connection"],
  ["statistics", "diagnostics"],
  ["logs", "diagnostics"],
]);

// The Routing page's sub-tabs (plan dashboard redesign): view-only, mirrored into the hash as "#/routing/<sub>".
// A bare "#/routing" means rules — the Traffic rules sub-tab (plan traffic-rules-app-groups merged the old Rules and Apps sub-tabs
// into it); an unknown sub is invalid like an unknown page.
export type RoutingSub = "rules" | "dns";

export const ROUTING_SUBS: readonly RoutingSub[] = ["rules", "dns"];

// Retired sub-tab names that still parse, so an old bookmark keeps landing (plan traffic-rules-app-groups: "#/routing/apps" → Traffic
// rules). A Map, not an object literal: the hash segment is user input and "constructor" must not resolve through the prototype.
const ROUTING_SUB_ALIASES: ReadonlyMap<string, RoutingSub> = new Map([["apps", "rules"], ["capture", "rules"]]);

// A "#/routing/<sub>" segment → its sub-tab (a current name or a retired alias), else null = not a routing sub at all.
const routingSubOf = (sub: string): RoutingSub | null =>
  (ROUTING_SUBS as readonly string[]).includes(sub) ? (sub as RoutingSub) : (ROUTING_SUB_ALIASES.get(sub) ?? null);

// The Logs page has no sub-tabs any more (plan #42 merged Live and Search into one console), but the retired "#/logs/search"
// segment still parses so an old bookmark or pasted link keeps landing on Logs. LogConsole serializes its committed query
// after the route ("#/logs?q=…") via replaceState, so the matchers below strip a "?…" tail before matching.
const LEGACY_LOGS_SUB = "search";

// The tab lives in the URL hash as "#/<page>" (so a reload or Back/Forward lands on it); Routing carries its sub-tab as
// "#/routing/<sub>" and Diagnostics its "#/diagnostics/<sub>". The retired "#/dns", "#/updates", "#/statistics" and
// "#/logs" bookmarks still parse — to their new home pages (LEGACY_PAGES, plan #124). Anything else — no hash, a typo,
// a bad or misplaced sub — is null and the caller falls back to the connection page. A trailing "?…" (the console's
// committed params) is ignored for routing purposes.
export function pageFromHash(hash: string): PageName | null {
  const cut = hash.indexOf("?"); // "#/diagnostics/logs?q=err" routes exactly like "#/diagnostics/logs"
  const m = /^(#\/[a-z]+)(?:\/([a-z]+))?$/.exec(cut >= 0 ? hash.slice(0, cut) : hash);
  if (!m) return null;
  const seg = m[1].slice(2);
  const page = (PAGES as readonly string[]).includes(seg) ? (seg as PageName) : LEGACY_PAGES.get(seg) ?? null;
  if (!page) return null;
  const subsOk =
    m[2] === undefined ||
    (m[1] === "#/routing" && routingSubOf(m[2]) !== null) ||
    (m[1] === "#/diagnostics" && (DIAG_SUBS as readonly string[]).includes(m[2])) ||
    (m[1] === "#/logs" && m[2] === LEGACY_LOGS_SUB); // only the four pages carry subs (plus the retired logs one), and only the known ones parse
  return subsOk ? page : null;
}

// The sub-tab a hash selects: its explicit "#/routing/<sub>" value when valid (a retired alias maps to its successor — "apps" is
// Traffic rules now), else the default "rules" (a bare or other page — callers pair this with pageFromHash, which already rejected
// any invalid second segment).
export function routingSubFromHash(hash: string): RoutingSub {
  const cut = hash.indexOf("?");
  const m = /^#\/([a-z]+)\/([a-z]+)$/.exec(cut >= 0 ? hash.slice(0, cut) : hash);
  return (m && m[1] === "routing" && routingSubOf(m[2])) || "rules";
}

// The sub-tab a hash selects for Diagnostics (the diagSubFromHash counterpart of routingSubFromHash): its explicit
// "#/diagnostics/<sub>" value when valid, the retired "#/statistics" → "stats" and "#/logs" (or "#/logs/search") →
// "logs" — and "checks" for everything else, including a bare "#/diagnostics", so an old doctor bookmark lands on the
// checklist. Callers pair this with pageFromHash, which already rejected any invalid second segment.
export function diagSubFromHash(hash: string): DiagSub {
  const cut = hash.indexOf("?");
  const m = /^#\/([a-z]+)(?:\/([a-z]+))?$/.exec(cut >= 0 ? hash.slice(0, cut) : hash);
  if (!m) return "checks";
  if (m[1] === "diagnostics") return (DIAG_SUBS as readonly string[]).includes(m[2] ?? "") ? (m[2] as DiagSub) : "checks";
  if (m[1] === "statistics") return "stats";
  if (m[1] === "logs") return "logs";
  return "checks";
}

// The canonical hash for a view: a sub is written only when it differs from its default, so "#/routing/rules", bare
// "#/routing" (and likewise "#/diagnostics/checks" vs bare "#/diagnostics") round-trip to the same URL instead of
// rewriting each other.
export const pageHash = (page: PageName, routingSub?: RoutingSub, diagSub?: DiagSub): string =>
  page === "routing" && routingSub && routingSub !== "rules"
    ? `#/routing/${routingSub}`
    : page === "diagnostics" && diagSub && diagSub !== "checks"
      ? `#/diagnostics/${diagSub}`
      : "#/" + page;

export function initStore(): Store {
  return {
    token: new URLSearchParams(location.search).get("token") || localStorage.getItem(TOKEN_KEY) || null,
    // The native shell (Android WebView, plan android-web-ui-parity task 08) has no token gate — the API is in-process
    // and trusted — so it starts signed in; App bootstraps the session data at mount. Desktop keeps starting at the gate.
    authed: isNativeMode(),
    gateError: "",
    page: pageFromHash(location.hash) ?? "connection", // a reload of "#/routing" reopens Routing
    routingSub: routingSubFromHash(location.hash), // …and "#/routing/capture" reopens its Capture sub-tab
    diagSub: diagSubFromHash(location.hash), // …"#/diagnostics/logs" and the retired "#/logs" its logs panel (plan #124)
    connLive: "init",
    profiles: [],
    activeId: null,
    st: { state: "idle", status: "idle", peers: [] },
    stats: null,
    rateHistory: [],
    connectError: null,
    localSubnets: [],
    advertisedSubnets: [],
    observeDns: false,
    dnsMode: "system",
    dnsProviders: ["cloudflare", "google", "adguard"], // the never-configured chain, mirrored from the server default
    systemDns: [], // plan system-dns #167: nothing detected until GET /api/routing says otherwise
    transport: "udp", // udp is the historical data plane — the default until /api/routing says otherwise
    exitDefault: "",
    exitRules: [],
    apps: [], // no app assignments until routing.json carries some
    domainOff: [], // every gateway section on until routing.json says otherwise (plan static-exit-node-groups)
    appOff: [],
    appRulesEnabled: true, // plan traffic-rules-switches: both sections on until /api/routing says otherwise
    domainRulesEnabled: true,
    internetFilter: { mode: "off", domains: [], cidrs: [] }, // plan internet-filter #161: no block reads as off
    routingRev: 0,
    draftDirty: { localSubnets: false, advertisedLans: false, dns: false },
    exitSaved: { rules: [], apps: [], domainOff: [], appOff: [], appRulesEnabled: true, domainRulesEnabled: true },
    pendingReconnect: [],
    capturedDomains: [],
    captureSelected: {},
    captureGroupSelected: {},
    accessRules: [],
    portForwards: [],
    restarting: null,
    restartSawDown: false,
    updateRev: 0,
    updateAvailable: false,
    diagRunning: false,
    diagLive: {},
    diagRunRequested: false,
  };
}

// The routing working set a fresh GET /api/routing maps into — the payload of "routing-settings" (and read by the
// capture add-only merge to refresh the snapshot from server truth).
export type RoutingSettings = Pick<Store, "localSubnets" | "advertisedSubnets" | "observeDns" | "dnsMode" | "dnsProviders" | "transport" | "exitDefault" | "exitRules" | "apps" | "domainOff" | "appOff" | "appRulesEnabled" | "domainRulesEnabled"> & {
  // plan internet-filter #161: App's routingSettingsFrom ALWAYS carries the normalized block (an absent wire key reads
  // as off with empty lists); optional here only so snapshots built by hand (the store tests) may leave it out — an
  // absent key keeps the stored block, the exitSaved switches' convention.
  internetFilter?: InternetFilterBlock;
  // plan system-dns #167: the detected servers — App's routingSettingsFrom ALWAYS carries them; optional for the same
  // hand-built-snapshot reason, an absent key keeping the stored view.
  systemDns?: SystemDnsServer[];
};

export type Action =
  // auth / shell
  | { type: "set-token"; token: string }
  | { type: "auth-ok" }
  | { type: "auth-fail"; message: string } // enter() failed: token forgotten, gate shows the reason
  | { type: "gate"; message: string } // 401 mid-session: back to the gate, token kept (exactly vanilla's showGate("token rejected …"))
  | { type: "logout" }
  | { type: "clear-gate-error" }
  | { type: "page"; page: PageName; routingSub?: RoutingSub; diagSub?: DiagSub } // the hash sync passes the parsed subs explicitly; a nav click omits them and keeps the last picks
  | { type: "conn-live"; live: boolean }
  // live state / stats
  | { type: "state-frame"; st: StateFrame }
  | { type: "peers"; peers: PeerInfo[] }
  | { type: "stats"; stats: StatsFrame }
  // profiles
  | { type: "profiles"; profiles: Profile[]; activeId: string | null }
  | { type: "active-id"; id: string | null }
  // routing settings — the working set GET /api/routing re-reads, as the "routing-settings" action carries it
  | { type: "routing-settings"; settings: RoutingSettings }
  | { type: "routing-patch"; patch: Partial<Pick<Store, "localSubnets" | "advertisedSubnets" | "observeDns" | "dnsMode" | "dnsProviders" | "transport" | "exitDefault" | "internetFilter">> }
  // exit-rules editor (working set — nothing persists until save; plan static-exit-node-groups: sections are static, a rule IS its gateway)
  | { type: "add-rule"; gateway: string; pattern: string } // "+ add rule" opened from a section: the row inherits its gateway and lands at the end of that block
  | { type: "update-exit-rule"; uid: string; patch: Partial<Pick<ExitRule, "pattern" | "gateway">> } // rows are addressed by their client uid, never by position
  | { type: "delete-exit-rule"; uid: string }
  | { type: "add-rules"; rules: ExitRule[] } // the capture section's "add selected to rules" — the caller names each row's gateway (the target section) and mints its uid
  // The capture add-only save (plan 71-silent-state-traps) persisted: the snapshot becomes the fresh server truth while the
  // draft keeps every pending edit — its still-idless rows that the server now has take their minted ids.
  | { type: "add-rules-saved"; exitSaved: Store["exitSaved"] }
  | { type: "move-exit-rule"; uid: string; dir: -1 | 1 } // swap with the neighbour in the SAME section only; a no-op at section edges
  | { type: "set-domain-off"; gateway: string; on: boolean } // plan static-exit-node-groups: switch one gateway's Domain rules section (its rules stay, editable)
  // app rules editor (the same working set — nothing persists until the Traffic rules save). No reorder: app order carries no
  // meaning for the user, so there is no ↑/↓ and no move action; moving an app between sections is a remove here plus an add there.
  | { type: "add-app"; gateway: string; app: string } // a no-op when the app is already in ANY section (one assignment per app)
  | { type: "remove-app"; gateway: string; app: string }
  | { type: "set-app-off"; gateway: string; on: boolean } // switch one gateway's App rules section (its assignments stay members)
  | { type: "set-app-rules-enabled"; on: boolean } // plan traffic-rules-switches: the App rules section switch (a draft)
  | { type: "set-domain-rules-enabled"; on: boolean } // plan traffic-rules-switches: the Domain rules section switch (a draft)
  | { type: "discard-exit-edits" } // back to the last saved snapshot (exitSaved: rules, app assignments, both off-lists AND both section switches) — the other routing drafts are untouched
  // Plan #74: one card-local draft's "differs from the stored truth" flag — dispatched by its card on every edit,
  // re-sync and save; the identical answer is silent (no listener wakes). The drafts themselves never move here.
  | { type: "draft-dirty"; key: DraftDirtyKey; dirty: boolean }
  // apply semantics
  | { type: "reconnect-pending"; reason: ReconnectReason } // a next-connect setting was saved — counts only while connected
  // captured domains
  | { type: "captured-domains"; domains: CapturedDomain[] }
  | { type: "capture-toggle"; domain?: string; familyKey?: string; on: boolean }
  | { type: "capture-set-families"; keys: string[]; on: boolean }
  | { type: "capture-uncheck"; domains: string[]; familyKeys: string[] }
  | { type: "capture-clear" }
  // access rules
  | { type: "access-rules"; rules: AccessRule[] }
  // port forwards (plan port-forwarding)
  | { type: "port-forwards"; forwards: PortForward[] }
  // self-update restart overlay
  | { type: "restart-begin"; version: string }
  | { type: "restart-dismiss" }
  // SSE "update" frame (plan update-push-on-publish): the service's observable state moved — bump updateRev so UpdatesCard refetches now
  | { type: "update-changed" }
  // The UpdatesCard's fetched snapshot (plan 71-silent-state-traps task 05): mirrors whether an offer stands into the store so the
  // nav badge can warn from any tab — the card is the single reader of GET /api/update, it dispatches every answer here.
  | { type: "update-offer"; available: boolean }
  // SSE "diag-progress" frame (plan diagnostics-doctor-page task 08): one doctor check reached a terminal status — mark a run active
  // (even when this tab didn't start it) and remember the flip for live row coloring; "diag-idle" resets both once the report lands.
  | { type: "diag-progress"; checkId: string; status: DiagStatus }
  | { type: "diag-idle" }
  // The Connection hero's action slot (plan 72-state-to-action task 01): the refused connect's message (null = cleared — the
  // next connect attempt, or a state frame showing connected), and the one-shot doctor-run hand-off (hero sets, page clears).
  | { type: "connect-error"; message: string | null }
  | { type: "diag-run-requested"; on: boolean };

export function reducer(s: Store, a: Action): Store {
  switch (a.type) {
    case "set-token":
      return { ...s, token: a.token };
    case "auth-ok":
      return { ...s, authed: true, gateError: "", connLive: "init" }; // (re)entry keeps the current tab — a 401 re-entry or a reload of "#/routing" stays put
    case "auth-fail":
      return { ...s, token: null, authed: false, gateError: a.message };
    case "gate":
      return { ...s, authed: false, gateError: a.message };
    case "logout":
      return { ...s, token: null, authed: false, connLive: "init", restarting: null, restartSawDown: false }; // timers + SSE die in their effects; the gate error text is kept, exactly like vanilla's showGate() without an arg
    case "clear-gate-error":
      return { ...s, gateError: "" };
    case "page": {
      // same tab AND subs (e.g. the hashchange echo of our own write) is silent; a nav click without explicit subs keeps the last picks
      const routingSub = a.routingSub ?? s.routingSub;
      const diagSub = a.diagSub ?? s.diagSub;
      return a.page === s.page && routingSub === s.routingSub && diagSub === s.diagSub ? s : { ...s, page: a.page, routingSub, diagSub };
    }
    case "conn-live":
      if (s.restarting && !a.live) return { ...s, connLive: "down", restartSawDown: true }; // the old process went away…
      if (s.restarting && s.restartSawDown && a.live) return { ...s, connLive: "live", restarting: null, restartSawDown: false }; // …and the new one answers
      return { ...s, connLive: a.live ? "live" : "down" };

    case "state-frame": {
      // Staleness guard (plan android-notification-tap-shows-disconnected task 03): both sides carry the producer's capture-time
      // seq → drop an older capture. This is what stops a slow /api/state GET (snapshotted before a transition, resolved after)
      // from clobbering the fresher live SSE/bridge frame it raced with at page boot. Equal seq is the same capture —
      // last-write-wins.
      const cur = s.st.stateSeq;
      const next = a.st.stateSeq;
      if (cur != null && next != null && next < cur) return s;
      // a session that (re)connects picked up every next-connect setting — the reconnect banner's reasons are spent
      if (a.st.state === "connected" && s.st.state !== "connected" && s.pendingReconnect.length) return { ...s, st: a.st, pendingReconnect: [], connectError: null };
      // …and a live session buries the last refused connect: the hero's decoded error names a session that no longer stands
      if (a.st.state === "connected" && s.connectError !== null) return { ...s, st: a.st, connectError: null };
      return { ...s, st: a.st };
    }
    case "peers":
      return { ...s, st: { ...s.st, peers: a.peers } };
    case "stats":
      // the sparkline samples only a live session; a frame without one (idle / just disconnected) clears the ring
      if (!a.stats.session) return { ...s, stats: a.stats, rateHistory: s.rateHistory.length ? [] : s.rateHistory };
      return { ...s, stats: a.stats, rateHistory: pushRateSample(s.rateHistory, { rx: a.stats.rxBps || 0, tx: a.stats.txBps || 0 }) };

    case "profiles":
      return { ...s, profiles: a.profiles, activeId: a.activeId, routingRev: s.routingRev + 1 }; // app.js's refreshProfiles re-rendered the routing page too
    case "active-id":
      return { ...s, activeId: a.id };

    case "routing-settings":
      return {
        ...s,
        ...a.settings,
        // working set + snapshot share the arrays until the first edit replaces one; the section switches are copied by value
        exitSaved: { rules: a.settings.exitRules, apps: a.settings.apps, domainOff: a.settings.domainOff, appOff: a.settings.appOff, appRulesEnabled: a.settings.appRulesEnabled, domainRulesEnabled: a.settings.domainRulesEnabled },
        routingRev: s.routingRev + 1,
      };
    case "add-rules-saved": {
      // The capture "add selected to rules" add-only save landed (plan 71-silent-state-traps): the snapshot is the fresh
      // server truth, the draft keeps every pending edit. Only the rows still without a server id take the minted ids the
      // re-fetch carried, so the next full save writes them as the rules they already are — never as fresh duplicates.
      // routingRev stays: the other cards' drafts are not re-synced by an add.
      const ids = new Map<string, string>();
      for (const r of a.exitSaved.rules) if (r.id) ids.set(exitRuleKey(r), r.id);
      const exitRules = s.exitRules.map((r) => {
        if (r.id) return r;
        const id = ids.get(exitRuleKey(r));
        return id ? { ...r, id } : r;
      });
      return { ...s, exitRules, exitSaved: a.exitSaved };
    }
    case "routing-patch":
      return { ...s, ...a.patch };

    case "add-rule": {
      // "+ add rule" opened from a section (the editor's header dispatches this): the row inherits that section's gateway and lands
      // at its block's end. An empty gateway is a no-op — rules never follow the target (that bucket is apps-only).
      const gateway = a.gateway.trim();
      if (!gateway) return s;
      const sections = domainSectionIds(s.st.gateways, s.exitRules, s.domainOff);
      return { ...s, exitRules: appendRulesBySection(s.exitRules, sections, [{ uid: nextUid(), id: "", pattern: a.pattern.trim(), gateway }]) };
    }
    case "update-exit-rule": {
      const exitRules = s.exitRules.map((r) => (r.uid === a.uid ? { ...r, ...a.patch } : r));
      return { ...s, exitRules };
    }
    case "delete-exit-rule":
      return { ...s, exitRules: s.exitRules.filter((r) => r.uid !== a.uid) }; // unsaved edit — no confirm, nothing persisted yet

    case "add-rules": {
      // the capture section's "add selected to rules": rows arrive with their target gateway already named; the static layout stays canonical
      const sections = domainSectionIds(s.st.gateways, s.exitRules, s.domainOff);
      return { ...s, exitRules: appendRulesBySection(s.exitRules, sections, a.rules) };
    }
    case "move-exit-rule": {
      // the layout is canonical, so a section is a contiguous run of equal gateways — the neighbour must share it
      const i = s.exitRules.findIndex((r) => r.uid === a.uid);
      const j = i + a.dir;
      if (i < 0 || j < 0 || j >= s.exitRules.length) return s;
      if (s.exitRules[i].gateway !== s.exitRules[j].gateway) return s; // the section edge: never hop into another section
      const exitRules = [...s.exitRules];
      [exitRules[i], exitRules[j]] = [exitRules[j], exitRules[i]];
      return { ...s, exitRules };
    }
    case "set-domain-off": {
      // the gateway's Domain rules section switches (plan static-exit-node-groups): its rules stay stored and editable, they just never match
      const has = s.domainOff.includes(a.gateway);
      if (has === !a.on) return s;
      return { ...s, domainOff: a.on ? s.domainOff.filter((g) => g !== a.gateway) : [...s.domainOff, a.gateway] };
    }
    case "set-app-off": {
      const has = s.appOff.includes(a.gateway);
      if (has === !a.on) return s;
      return { ...s, appOff: a.on ? s.appOff.filter((g) => g !== a.gateway) : [...s.appOff, a.gateway] };
    }
    case "add-app": {
      // ONE assignment per app — the server rejects an app naming two gateways ("app “x” is assigned to two gateways"), so the draft never builds one
      const app = a.app.trim();
      if (!app || s.apps.some((x) => x.app === app)) return s;
      const sections = appSectionIds(s.st.gateways, s.apps, s.appOff, s.st.platform?.appExitNodes !== true);
      return { ...s, apps: appendAppsBySection(s.apps, sections, [{ uid: nextUid(), app, gateway: a.gateway }]) };
    }
    case "remove-app": {
      const i = s.apps.findIndex((x) => x.gateway === a.gateway && x.app === a.app);
      if (i < 0) return s;
      return { ...s, apps: s.apps.filter((_, k) => k !== i) };
    }
    case "set-app-rules-enabled":
      return { ...s, appRulesEnabled: a.on };
    case "set-domain-rules-enabled":
      return { ...s, domainRulesEnabled: a.on };

    case "discard-exit-edits":
      // fresh uids so no row of the dropped working set keeps its DOM; routingRev stays — the other cards' drafts are not reset
      return {
        ...s,
        exitRules: s.exitSaved.rules.map((r) => ({ ...r, uid: nextUid() })),
        apps: s.exitSaved.apps.map((x) => ({ ...x, uid: nextUid() })),
        domainOff: [...s.exitSaved.domainOff], // plan static-exit-node-groups: the off-lists go back too…
        appOff: [...s.exitSaved.appOff],
        appRulesEnabled: s.exitSaved.appRulesEnabled !== false, // …like the section switches
        domainRulesEnabled: s.exitSaved.domainRulesEnabled !== false,
      };

    case "draft-dirty": // the card re-dispatches its comparison on every edit — an unchanged flag stays completely silent
      if (s.draftDirty[a.key] === a.dirty) return s;
      return { ...s, draftDirty: { ...s.draftDirty, [a.key]: a.dirty } };

    case "reconnect-pending":
      if (s.st.state !== "connected" || s.pendingReconnect.includes(a.reason)) return s; // idle: the next connect applies it anyway
      return { ...s, pendingReconnect: [...s.pendingReconnect, a.reason] };

    case "captured-domains":
      return { ...s, capturedDomains: a.domains };
    case "capture-toggle": {
      if (a.familyKey !== undefined) {
        const sel = { ...s.captureGroupSelected };
        if (a.on) sel[a.familyKey] = true; else delete sel[a.familyKey];
        return { ...s, captureGroupSelected: sel };
      }
      const sel = { ...s.captureSelected };
      if (a.domain && a.on) sel[a.domain] = true; else if (a.domain) delete sel[a.domain];
      return { ...s, captureSelected: sel };
    }
    case "capture-set-families": {
      const sel = { ...s.captureGroupSelected };
      for (const k of a.keys) if (a.on) sel[k] = true; else delete sel[k]; // the SHOWN family headers only
      return { ...s, captureGroupSelected: sel };
    }
    case "capture-uncheck": {
      const fam = { ...s.captureGroupSelected };
      for (const k of a.familyKeys) delete fam[k];
      const mem = { ...s.captureSelected };
      for (const d of a.domains) delete mem[d];
      return { ...s, captureGroupSelected: fam, captureSelected: mem };
    }
    case "capture-clear":
      return { ...s, capturedDomains: [], captureSelected: {}, captureGroupSelected: {} };

    case "access-rules":
      return { ...s, accessRules: a.rules };
    case "port-forwards":
      return { ...s, portForwards: a.forwards };

    case "restart-begin":
      return { ...s, restarting: a.version, restartSawDown: false };
    case "restart-dismiss":
      return s.restarting ? { ...s, restarting: null, restartSawDown: false } : s;

    case "update-changed": // SSE "update" frame — the card's fetch effect refetches /api/update on the rev bump (routingRev precedent)
      return { ...s, updateRev: s.updateRev + 1 };

    case "update-offer": // same answer is silent — the 10 s poll re-dispatches every offer without waking the badge's subscribers
      return s.updateAvailable === a.available ? s : { ...s, updateAvailable: a.available };

    case "diag-progress": // tiny {checkId,status} frame — merge the flip; any frame means SOME run is in flight until its report lands
      return { ...s, diagRunning: true, diagLive: { ...s.diagLive, [a.checkId]: a.status } };
    case "diag-idle": // the page saw the completed report (its own POST or a poll of GET /api/diag/last) — clear the live overlay
      return s.diagRunning || Object.keys(s.diagLive).length ? { ...s, diagRunning: false, diagLive: {} } : s;

    case "connect-error": // the identical refusal is silent — a retried connect refused the same way must not re-render the hero
      return s.connectError === a.message ? s : { ...s, connectError: a.message };

    case "diag-run-requested":
      return s.diagRunRequested === a.on ? s : { ...s, diagRunRequested: a.on };
  }
}

// ---- subscribable store + selector hook ----------------------------------------------------------

export interface StoreApi<S, A> {
  getState: () => S;
  dispatch: (a: A) => void; // synchronous: getState() reflects the action as soon as dispatch returns
  subscribe: (listener: () => void) => () => void;
}

// A minimal external store (no new dependency): the reducer runs synchronously and listeners fire only when the
// state reference actually changed — a reducer that returns `s` untouched (e.g. rename of a missing group) is silent.
export function createStore<S, A>(reduce: (s: S, a: A) => S, init: S): StoreApi<S, A> {
  let state = init;
  const listeners = new Set<() => void>();
  return {
    getState: () => state,
    dispatch: (a) => {
      const next = reduce(state, a);
      if (next === state) return;
      state = next;
      for (const l of [...listeners]) l();
    },
    subscribe: (listener) => {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
  };
}

export type ClientStore = StoreApi<Store, Action>;

export const StoreContext = createContext<ClientStore | null>(null);

// One level deep: same keys with Object.is-equal values (objects) or Object.is-equal items (arrays). Selectors that
// build a fresh object/array per call pass this so an unrelated dispatch doesn't look like a change.
export function shallowEqual<T>(a: T, b: T): boolean {
  if (Object.is(a, b)) return true;
  if (typeof a !== "object" || typeof b !== "object" || a === null || b === null) return false;
  if (Array.isArray(a) !== Array.isArray(b)) return false;
  const ka = Object.keys(a) as (keyof T)[];
  if (ka.length !== Object.keys(b).length) return false;
  return ka.every((k) => Object.prototype.hasOwnProperty.call(b, k) && Object.is(a[k], b[k]));
}

// Subscribe to exactly the slice a component renders. The selection is memoized per (state, selector) and kept by
// reference while `isEqual` says it didn't change — useSyncExternalStore then skips the re-render.
export function useStore<T>(selector: (s: Store) => T, isEqual: (a: T, b: T) => boolean = Object.is): T {
  const store = useContext(StoreContext);
  if (!store) throw new Error("useStore outside <StoreContext.Provider>");
  return useStoreOf(store, selector, isEqual);
}

// The same hook against an explicit store — for the component that owns the store (App renders the provider itself).
export function useStoreOf<T>(store: ClientStore, selector: (s: Store) => T, isEqual: (a: T, b: T) => boolean = Object.is): T {
  const memo = useRef<{ s: Store; sel: (s: Store) => T; v: T } | null>(null);
  const getSnapshot = (): T => {
    const s = store.getState();
    const m = memo.current;
    if (m && m.s === s && m.sel === selector) return m.v;
    const v = selector(s);
    const keep = m !== null && isEqual(m.v, v);
    memo.current = { s, sel: selector, v: keep ? m.v : v };
    return keep ? m.v : v;
  };
  return useSyncExternalStore(store.subscribe, getSnapshot);
}
