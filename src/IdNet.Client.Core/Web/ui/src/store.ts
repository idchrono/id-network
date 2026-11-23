// The typed store: mirrors the old app.js global `state` object (its fields kept 1:1) plus the pieces that lived in the
// DOM there (which page shows, SSE liveness, the log buffer, the gate error). One reducer, no extra libraries — SSE-driven
// updates dispatch here and each component re-renders only when the slice it selects (useStore) changes, replacing the
// imperative render*() calls without re-rendering every page on every 1 Hz stats frame or log line.
import { createContext, useContext, useRef, useSyncExternalStore } from "react";
import type {
  AccessRule,
  CapturedDomain,
  DiagStatus,
  PageName,
  PeerInfo,
  PortForward,
  Profile,
  Rule,
  RuleAction,
  RuleKind,
  StateFrame,
  StatsFrame,
  SystemDnsServer,
  TraceProgressStatus,
  TraceProgressStep,
} from "./types";
import { nextUid, normalizeRules, pushRateSample, ruleKey, type RateSample } from "./utils";
import { isNativeMode } from "./transport";

// Why a reconnect is due: a next-connect setting saved while connected — DNS egress or the route mode
// (the last one is derived from the live session vs the stored mode, see reconnectReasons in utils.ts).
/** The data-plane transport (plan tcp-data-transport): "tcp" carries all mesh traffic over one TCP link to the server. */
export type Transport = "udp" | "tcp";

export type ReconnectReason = "dns" | "transport"; // plan one-routing-table #283: "subnets" retired with the LAN list

// Plan #74 (honest unsaved guard): the card-local text drafts a reload would silently lose — the DNS card's
// mode/provider form. Each card compares its draft against the
// stored truth and dispatches "draft-dirty" with the outcome; the registry is pure UI state (never sent, never persisted),
// the drafts themselves stay card-local. The keys pick the nav tab whose dot the flag owns; plan one-routing-table
// #283 retired the Local subnets draft with the card itself (an "ip → local" row is the LAN bypass now).
export type DraftDirtyKey = "dns";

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
  observeDns: boolean; // capture flag (plan exit-node-domain-capture) — the table's DNS observation switch
  dnsMode: string; // machine-wide DNS egress (plan dns-two-mode-unification)
  dnsProviders: string[]; // plan dns-doh-failover-cache: ordered DoH provider chain (preset names / custom https URLs) — tried in order
  systemDns: SystemDnsServer[]; // plan system-dns #167: this machine's detected DNS servers — a read-only display of the DNS page (server truth), never a working set, never PUT
  appBlockReason: string | null; // plan refuse-app-block-on-linux #285: why an `app → block` row is refused HERE (server truth, never PUT) — the rules editor disables the action with it as the hint; null = accepted
  transport: Transport; // the Connection page's UDP | TCP selector (plan tcp-data-transport) — a pre-feature file reads as udp
  exitDefault: string; // the table's Default ("" = auto): the Connection page's picker and the table toolbar write the same slot
  // Plan one-routing-table #283: the ONE ordered table — every routing mechanism is a row here. {uid,id,kind,match,action,nodeId,enabled};
  // a draft until the table's Save writes it; local rows lead the flow rows (normalizeRules keeps the draft legal while editing).
  rules: Rule[];
  routingRev: number; // bumped when the routing fields were re-fetched from the server (refresh / profile ops, exactly the
  // moments app.js re-rendered the routing / DNS / LAN cards) — page drafts re-sync on it
  // Plan #74: the three card-local drafts' "differs from the stored truth" flags (see DraftDirtyKey). The unsaved guard
  // (UnsavedDot: nav dot + the one beforeunload registration) reads them together with isTrafficDirty; the cards keep
  // them exact on every edit / re-sync / save, so nothing here can go stale on its own.
  draftDirty: Record<DraftDirtyKey, boolean>;
  // The last server truth of the routing table AND its Default (the Save fold of plan one-routing-table #283 carries both on
  // one PUT) — isTrafficDirty compares against it, discard restores both, and everything that predicts the NEXT connect (the
  // reconnect banner) or reads what is APPLIED (the DNS-observation row count) uses it, never the draft.
  exitSaved: { rules: Rule[]; default: string };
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
  // Route trace (spec #300): each SSE "trace-progress" frame records its step's latest status while POST /api/diag/trace
  // runs, so the trace panel's step list flips live; the panel resets it ("trace-reset") when it starts a trace.
  traceLive: Partial<Record<TraceProgressStep, TraceProgressStatus>>;
}

export const PAGES: readonly PageName[] = ["connection", "profiles", "dns", "routing", "firewall", "diagnostics"]; // nav order — plan #144: six first-level views; Traffic keeps the "routing" id, Devices the "firewall" one, Statistics/Logs remain Diagnostics sub-tabs

// The Diagnostics page's sub-tabs (plan #124): the doctor checklist (the page's body since plan diagnostics-doctor-page —
// "checks" is the default), Route trace (spec #300: a URL really requested through the live session, desktop-only — the
// page hides it where /api/state.platform.routeTrace is not true), plus the retired Statistics and Logs tabs as panels,
// plus Storage (spec #237 S3): the temporary-files card. Mirrored as "#/diagnostics/<sub>", the bare form meaning
// checks — so an old doctor bookmark lands untouched.
export type DiagSub = "checks" | "trace" | "stats" | "logs" | "storage";

export const DIAG_SUBS: readonly DiagSub[] = ["checks", "trace", "stats", "logs", "storage"];

// The route trace's SSE progress vocabulary (spec #300): the steps in the order the tracer runs them, and the statuses a
// "trace-progress" frame may carry — App drops any frame outside them.
export const TRACE_STEPS: readonly TraceProgressStep[] = ["dns", "route", "probe", "verdict"];
export const TRACE_STATUSES: readonly TraceProgressStatus[] = ["running", "pass", "warn", "fail", "skip"];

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
    observeDns: false,
    dnsMode: "system",
    dnsProviders: ["cloudflare", "google", "adguard"], // the never-configured chain, mirrored from the server default
    systemDns: [], // plan system-dns #167: nothing detected until GET /api/routing says otherwise
    appBlockReason: null, // plan refuse-app-block-on-linux #285: nothing refused until GET /api/routing says otherwise
    transport: "udp", // udp is the historical data plane — the default until /api/routing says otherwise
    exitDefault: "", // auto until routing.json names a Default
    rules: [], // plan one-routing-table #283: an empty table — everything falls to the Default
    routingRev: 0,
    draftDirty: { dns: false },
    exitSaved: { rules: [], default: "" },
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
    traceLive: {},
  };
}

// The routing working set a fresh GET /api/routing maps into — the payload of "routing-settings" (and read by the
// capture add-only merge to refresh the snapshot from server truth).
export type RoutingSettings = Pick<Store, "observeDns" | "dnsMode" | "dnsProviders" | "transport" | "exitDefault" | "rules"> & {
  // plan system-dns #167: the detected servers — App's routingSettingsFrom ALWAYS carries them; optional for the same
  // hand-built-snapshot reason (snapshots built by hand may leave it out), an absent key keeping the stored view.
  systemDns?: SystemDnsServer[];
  // plan refuse-app-block-on-linux #285: the host's block gate reason — same optional-snapshot discipline as systemDns above.
  appBlockReason?: string | null;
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
  | { type: "routing-patch"; patch: Partial<Pick<Store, "observeDns" | "dnsMode" | "dnsProviders" | "transport" | "exitDefault">> }
  | { type: "routing-default-persisted"; value: string } // a Default that landed by its own immediate PUT (the Connection page): working set and snapshot move together, so the table draft never sees it as drift (plan one-routing-table #283)
  // the routing table editor (plan one-routing-table #283 — working set; nothing persists until the table's Save).
  // Rows are addressed by their client uid, never by position. The local-prefix law (local rows lead) is kept by
  // normalizeRules on every mutation, so the draft is always something the server would accept.
  | { type: "rule-add"; kind: RuleKind; match?: string } // a fresh row: an app/domain row opens as "gateway" (auto node), an ip row as "local" — the ip→gateway combo is out of this cut; match comes from the inventory picker when there is one
  | { type: "rule-update"; uid: string; patch: Partial<Pick<Rule, "kind" | "match" | "action" | "nodeId" | "enabled">> } // kind/action flips re-place the row across the Direct boundary
  | { type: "rule-remove"; uid: string }
  | { type: "rules-add"; rules: Rule[] } // the capture panel's "add selected to the table" — rows arrive whole (kind domain, node named), uids minted by the caller
  // The capture add-only save (plan 71-silent-state-traps) persisted: the snapshot becomes the fresh server truth while the
  // draft keeps every pending edit — its still-idless rows that the server now has take their minted ids.
  | { type: "rules-add-saved"; exitSaved: Store["exitSaved"] }
  | { type: "rule-move"; uid: string; dir: -1 | 1 } // swap with the neighbour inside the SAME group only; a no-op at the Direct boundary and at the ends
  | { type: "discard-exit-edits" } // back to the last saved snapshot (exitSaved.rules) — the other routing drafts are untouched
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
  // SSE "trace-progress" frame (spec #300): one route-trace step changed status — the panel's live step list reads it;
  // "trace-reset" clears it when the panel starts a new trace.
  | { type: "trace-progress"; step: TraceProgressStep; status: TraceProgressStatus }
  | { type: "trace-reset" }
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
        // working set + snapshot share the array until the first edit replaces it; the Default snapshot rides the same truth
        exitSaved: { rules: a.settings.rules, default: a.settings.exitDefault },
        routingRev: s.routingRev + 1,
      };
    case "rules-add-saved": {
      // The capture "add selected to the table" add-only save landed (plan 71-silent-state-traps): the snapshot is the fresh
      // server truth, the draft keeps every pending edit. Only the rows still without a server id take the minted ids the
      // re-fetch carried, so the next full save writes them as the rows they already are — never as fresh duplicates.
      // routingRev stays: the other cards' drafts are not re-synced by an add.
      const ids = new Map<string, string>();
      for (const r of a.exitSaved.rules) if (r.id) ids.set(ruleKey(r), r.id);
      const rules = s.rules.map((r) => {
        if (r.id) return r;
        const id = ids.get(ruleKey(r));
        return id ? { ...r, id } : r;
      });
      return { ...s, rules, exitSaved: a.exitSaved };
    }
    case "routing-patch":
      return { ...s, ...a.patch };

    case "routing-default-persisted": // already server truth: the folded Save must not count it as an unsaved Default
      return { ...s, exitDefault: a.value, exitSaved: { rules: s.exitSaved.rules, default: a.value } };

    case "rule-add": {
      // "+ add row": an ip row opens as "local" (the Direct group — ip→gateway is out of this cut), an app/domain row as a
      // gateway row with no node picked yet (auto). The row lands inside its group's end: local rows at the end of the
      // Direct prefix, everything else at the very end — normalizeRules makes that true for any draft anyway.
      const action: RuleAction = a.kind === "ip" ? "local" : "gateway";
      const rules = normalizeRules([...s.rules, { uid: nextUid(), id: "", kind: a.kind, match: a.match ?? "", action, nodeId: null, enabled: true }]);
      return { ...s, rules };
    }
    case "rule-update": {
      // an action flip across the Direct boundary re-places the row (normalizeRules); a plain field edit keeps the order
      const cur = s.rules.find((r) => r.uid === a.uid);
      if (!cur) return s;
      const next = { ...cur, ...a.patch };
      if (next.action === "gateway" && next.kind === "ip") {
        next.action = "local"; // the law: an ip row never sends to a node — the editor's Select never offers it either
        next.nodeId = null; // …and it never keeps a node it cannot use
      }
      if ((cur.action === "local") !== (next.action === "local")) {
        return { ...s, rules: normalizeRules([...s.rules.filter((r) => r.uid !== a.uid), next]) };
      }
      return { ...s, rules: s.rules.map((r) => (r.uid === a.uid ? next : r)) };
    }
    case "rule-remove":
      return { ...s, rules: s.rules.filter((r) => r.uid !== a.uid) }; // unsaved edit — no confirm, nothing persisted yet

    case "rules-add": {
      // the capture panel's "add selected to the table": domain rows arrive whole; they join the flow rows at the end
      return { ...s, rules: normalizeRules([...s.rules, ...a.rules]) };
    }
    case "rule-move": {
      // the Direct prefix is a contiguous run of local rows — a move never crosses it, matching the pinned group in the editor
      const i = s.rules.findIndex((r) => r.uid === a.uid);
      const j = i + a.dir;
      if (i < 0 || j < 0 || j >= s.rules.length) return s;
      if ((s.rules[i].action === "local") !== (s.rules[j].action === "local")) return s; // the group edge
      const rules = [...s.rules];
      [rules[i], rules[j]] = [rules[j], rules[i]];
      return { ...s, rules };
    }

    case "discard-exit-edits":
      // rows AND the Default go back to the last saved table (the Save fold of plan one-routing-table #283; the observation
      // switch is not part of the working set); fresh uids so no row of the dropped working set keeps its DOM; routingRev stays
      return { ...s, exitDefault: s.exitSaved.default, rules: s.exitSaved.rules.map((r) => ({ ...r, uid: nextUid() })) };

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

    case "trace-progress": // tiny {step,status} frame — the identical status is silent
      return s.traceLive[a.step] === a.status ? s : { ...s, traceLive: { ...s.traceLive, [a.step]: a.status } };
    case "trace-reset":
      return Object.keys(s.traceLive).length ? { ...s, traceLive: {} } : s;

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
