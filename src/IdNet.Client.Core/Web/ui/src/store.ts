// The typed store: mirrors the old app.js global `state` object (its fields kept 1:1) plus the pieces that lived in the
// DOM there (which page shows, SSE liveness, the log buffer, the gate error). One reducer, no extra libraries — SSE-driven
// updates dispatch here and each component re-renders only when the slice it selects (useStore) changes, replacing the
// imperative render*() calls without re-rendering every page on every 1 Hz stats frame or log line.
import { createContext, useContext, useRef, useSyncExternalStore } from "react";
import type {
  DiagStatus,
  PageName,
  PeerInfo,
  Profile,
  Rule,
  RuleAction,
  RuleKind,
  StateFrame,
  StatsFrame,
  TraceProgressStatus,
  TraceProgressStep,
} from "./types";
import { nextUid, normalizeRules, pushRateSample, type RateSample } from "./utils";
import { isNativeMode } from "./transport";

// Why a reconnect is due: a next-connect setting saved while connected — the table's Default, the LAN-bypass rows or
// the data-plane transport (see reconnectReasons in utils.ts).
/** The data-plane transport (plan tcp-data-transport): "tcp" carries all mesh traffic over one TCP link to the server. */
export type Transport = "udp" | "tcp";

export type ReconnectReason = "dns" | "exit-node" | "subnets" | "transport" | "leak-guard"; // "exit-node" is spec #347 (the target freezes at connect); "subnets" the rules table's `ip → local` rows (spec #345's LAN bypass — the card that raised it was retired by #358, the table's save inherited the signal: the kernel carve-out freezes at connect); "transport" is plan tcp-data-transport; "leak-guard" is issue #490 (the opt-in freezes at connect); "dns" stays as vocabulary — DNS egress is FIXED since #352, nothing saves a DNS change any more

export const TOKEN_KEY = "idnet.client.token"; // localStorage key

export interface Store {
  token: string | null;
  authed: boolean; // gate passed — the app shell is visible (vanilla: #app without .hidden)
  gateError: string; // the gate's <p class="error"> — kept across logout like vanilla (showGate() without an arg leaves it)
  page: PageName;
  diagSub: DiagSub; // the Diagnostics page's visible sub-tab (plan #124), mirrored as "#/diagnostics/<sub>" — gates the logs panel's lazy mount
  connLive: "init" | "live" | "down"; // header indicator; empty text until the first SSE event, exactly like vanilla's #conn

  profiles: Profile[]; // #351: the device's ONE profile (the server answers a list of at most one) — no selection any more
  st: StateFrame;
  stats: StatsFrame | null;
  rateHistory: RateSample[]; // the sparkline's ring: one {rx,tx} per stats frame of a live session, RATE_HISTORY_CAP newest; [] when no session
  connectError: string | null; // the last POST /api/connect refusal (plan 72-state-to-action task 01) — the hero decodes the
  // known texts into an action; cleared by the next connect attempt and by a state frame showing connected

  // routing settings (routing.json, machine-wide) — these double as the working set of the Routing page's editor:
  // #352: dnsMode/dnsProviders/systemDns are gone — DNS egress is FIXED (every non-exit session forwards foreign names
  // through this device's detected resolver); there is no stored choice to mirror and no display left for it.
  // #353: observeDns is gone — the capture flag retired; observation rides domain-row presence only.
  appBlockReason: string | null; // plan refuse-app-block-on-linux #285: why an `app → block` row is refused HERE (server truth, never PUT) — the rules editor disables the action with it as the hint; null = accepted
  appRowsInertReason: string | null; // issue #662: why an `app → node` row steers nothing of the app's OWN traffic under the "this device" target on a platform without app mode (server truth, never PUT) — the Traffic page shows it as its one dim hint line; null = not applicable
  transport: Transport; // the Connection page's UDP | TCP selector (plan tcp-data-transport) — a pre-feature file reads as udp
  leakGuard: boolean; // issue #490: the leak-guard opt-in (routing.json) — off by default, arms at the next connect when on
  exitDefault: string; // the table's Default ("" = auto): the Connection page's picker and the table toolbar write the same slot
  // Plan one-routing-table #283: the ONE ordered table — every routing mechanism is a row here. {uid,id,kind,match,action,nodeId,enabled};
  // a draft until the table's Save writes it; local rows lead the flow rows (normalizeRules keeps the draft legal while editing).
  rules: Rule[];
  // The last server truth of the routing table AND its Default (the Save fold of plan one-routing-table #283 carries both on
  // one PUT) — isTrafficDirty compares against it, discard restores both, and everything that predicts the NEXT connect
  // (the reconnect banner) uses it, never the draft.
  exitSaved: { rules: Rule[]; default: string };
  pendingReconnect: ReconnectReason[]; // next-connect settings saved during the live session; cleared when a session connects

  // The self-update restart (POST /api/update/run succeeded): the version being restarted into while the shell shows its
  // overlay, and whether the SSE link has dropped since — the overlay ends when it comes back live after that drop.
  restarting: string | null;
  restartSawDown: boolean;

  updateRev: number; // bumped on every SSE "update" frame (plan update-push-on-publish) — the Updates panel refetches /api/update
  // on it instead of waiting for its 10 s poll (kept apart, because an update is machine-wide — not a per-profile thing)

  // Diagnostics (plan diagnostics-doctor-page task 08): a "diag-progress" SSE frame marks a doctor run active wherever it was
  // started (this tab's button or the CLI), and diagLive accumulates each check's latest terminal status so the page flips rows
  // live while POST /api/diag/run is still in flight. The page clears both via "diag-idle" once a completed report lands.
  // Issue #459: diagDoneRunId remembers the runId of the report this page has rendered — a progress frame of THAT run arrived
  // after its answer (the host pushes frames fire-and-forget) and must not re-arm the running state.
  diagRunning: boolean;
  diagLive: Record<string, DiagStatus>; // checkId → latest progress status since the run start ("diag-idle" resets it)
  diagDoneRunId: string | null; // the rendered report's runId — "diag-progress" frames carrying it are dropped (null: none rendered yet)
  diagRunRequested: boolean; // plan 72-state-to-action task 01: the hero's one-shot "start a doctor run" hand-off — DiagnosticsPage
  // consumes (clears) it in an effect when it becomes visible and calls its own run() right away
  // Route trace (spec #300): each SSE "trace-progress" frame records its step's latest status while POST /api/diag/trace
  // runs, so the trace panel's step list flips live; the panel resets it ("trace-reset") when it starts a trace.
  traceLive: Partial<Record<TraceProgressStep, TraceProgressStatus>>;
}

export const PAGES: readonly PageName[] = ["connection", "routing", "devices", "diagnostics"]; // nav order — plan #144's views minus Profiles (#351) and minus DNS (#352 — DNS egress is fixed, the page is retired); Traffic keeps the "routing" id, Devices the "devices" one (#361 renamed it from "firewall" — the page is a pure peer list now), Statistics/Logs remain Diagnostics sub-tabs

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
// "#/statistics" and "#/logs" became Diagnostics sub-tabs; "#/dns" retired with the DNS page (#352 — DNS egress is
// fixed, nothing to choose) onto Connection; "#/profiles" retired with the multi-profile surface (#351) onto
// Connection; "#/firewall" renamed onto the pure-peer Devices page (#361 — the access rules and port forwards left
// with the rename). A Map, not an object literal: the hash segment is user input and "constructor" must not resolve
// through the prototype.
const LEGACY_PAGES: ReadonlyMap<string, PageName> = new Map([
  ["updates", "connection"],
  ["profiles", "connection"],
  ["dns", "connection"],
  ["statistics", "diagnostics"],
  ["logs", "diagnostics"],
  ["firewall", "devices"],
]);

// The Routing page's sub-tabs are RETIRED with #353 (the DNS observation panel left — the page is the rules table), but
// the hash still parses their names so old bookmarks keep landing on the page: "#/routing/rules" (the bare form's explicit
// spelling), "#/routing/apps" and "#/routing/capture" (retired earlier, plan traffic-rules-app-groups) and "#/routing/dns"
// (retired with the panel). Any other second segment under "#/routing" is invalid like an unknown page.
const RETIRED_ROUTING_SUBS: ReadonlySet<string> = new Set(["rules", "apps", "capture", "dns"]);

// The Logs page has no sub-tabs any more (plan #42 merged Live and Search into one console), but the retired "#/logs/search"
// segment still parses so an old bookmark or pasted link keeps landing on Logs. LogConsole serializes its committed query
// after the route ("#/logs?q=…") via replaceState, so the matchers below strip a "?…" tail before matching.
const LEGACY_LOGS_SUB = "search";

// The tab lives in the URL hash as "#/<page>" (so a reload or Back/Forward lands on it); Diagnostics carries its sub-tab as
// "#/diagnostics/<sub>". Routing's sub-tabs are retired with #353, but their old names still parse ("#/routing/<sub>" —
// RETIRED_ROUTING_SUBS) so a bookmark lands on the rules view. The retired "#/dns" (#352), "#/updates", "#/profiles",
// "#/statistics", "#/logs" and "#/firewall" (#361) bookmarks still parse — to their new home pages (LEGACY_PAGES, plan #124 / #351).
// Anything else — no hash, a typo, a bad or misplaced sub — is null and the caller falls back to the connection
// page. A trailing "?…" (the console's committed params) is ignored for routing purposes.
export function pageFromHash(hash: string): PageName | null {
  const cut = hash.indexOf("?"); // "#/diagnostics/logs?q=err" routes exactly like "#/diagnostics/logs"
  const m = /^(#\/[a-z]+)(?:\/([a-z]+))?$/.exec(cut >= 0 ? hash.slice(0, cut) : hash);
  if (!m) return null;
  const seg = m[1].slice(2);
  const page = (PAGES as readonly string[]).includes(seg) ? (seg as PageName) : LEGACY_PAGES.get(seg) ?? null;
  if (!page) return null;
  const subsOk =
    m[2] === undefined ||
    (m[1] === "#/routing" && RETIRED_ROUTING_SUBS.has(m[2])) ||
    (m[1] === "#/diagnostics" && (DIAG_SUBS as readonly string[]).includes(m[2])) ||
    (m[1] === "#/logs" && m[2] === LEGACY_LOGS_SUB); // only the pages that carry (or carried) subs parse, and only the known ones
  return subsOk ? page : null;
}

// The sub-tab a hash selects for Diagnostics: its explicit "#/diagnostics/<sub>" value when valid, the retired
// "#/statistics" → "stats" and "#/logs" (or "#/logs/search") → "logs" — and "checks" for everything else, including
// a bare "#/diagnostics", so an old doctor bookmark lands on the checklist. Callers pair this with pageFromHash, which
// already rejected any invalid second segment.
export function diagSubFromHash(hash: string): DiagSub {
  const cut = hash.indexOf("?");
  const m = /^#\/([a-z]+)(?:\/([a-z]+))?$/.exec(cut >= 0 ? hash.slice(0, cut) : hash);
  if (!m) return "checks";
  if (m[1] === "diagnostics") return (DIAG_SUBS as readonly string[]).includes(m[2] ?? "") ? (m[2] as DiagSub) : "checks";
  if (m[1] === "statistics") return "stats";
  if (m[1] === "logs") return "logs";
  return "checks";
}

// The canonical hash for a view: a sub is written only when it differs from its default, so "#/diagnostics/checks" vs
// bare "#/diagnostics" round-trips to the same URL instead of rewriting itself. Routing has no sub any more (#353) —
// its canonical form is bare "#/routing"; the retired sub names only ever arrive from an old bookmark (pageFromHash
// accepts them, this never writes them).
export const pageHash = (page: PageName, diagSub?: DiagSub): string =>
  page === "diagnostics" && diagSub && diagSub !== "checks" ? `#/diagnostics/${diagSub}` : "#/" + page;

export function initStore(): Store {
  return {
    token: new URLSearchParams(location.search).get("token") || localStorage.getItem(TOKEN_KEY) || null,
    // The native shell (Android WebView, plan android-web-ui-parity task 08) has no token gate — the API is in-process
    // and trusted — so it starts signed in; App bootstraps the session data at mount. Desktop keeps starting at the gate.
    authed: isNativeMode(),
    gateError: "",
    page: pageFromHash(location.hash) ?? "connection", // a reload of "#/routing" (or a retired "#/routing/<sub>" bookmark) reopens Routing
    diagSub: diagSubFromHash(location.hash), // …"#/diagnostics/logs" and the retired "#/logs" its logs panel (plan #124)
    connLive: "init",
    profiles: [],
    st: { state: "idle", status: "idle", peers: [] },
    stats: null,
    rateHistory: [],
    connectError: null,
    // #352: no dnsMode/dnsProviders/systemDns — DNS egress is fixed, there is nothing to mirror from GET /api/routing.
    // #353: no observeDns either — the capture flag is retired; observation rides domain-row presence only.
    appBlockReason: null, // plan refuse-app-block-on-linux #285: nothing refused until GET /api/routing says otherwise
    appRowsInertReason: null, // issue #662: nothing to say until GET /api/routing carries a reason
    transport: "udp", // udp is the historical data plane — the default until /api/routing says otherwise
    leakGuard: false, // issue #490: off by default — the absent routing.json key; the toggle arms it at the next connect
    exitDefault: "", // auto until routing.json names a Default
    rules: [], // plan one-routing-table #283: an empty table — everything falls to the Default
    exitSaved: { rules: [], default: "" },
    pendingReconnect: [],
    restarting: null,
    restartSawDown: false,
    updateRev: 0,
    diagRunning: false,
    diagLive: {},
    diagDoneRunId: null,
    diagRunRequested: false,
    traceLive: {},
  };
}

// The routing working set a fresh GET /api/routing maps into — the payload of "routing-settings".
export type RoutingSettings = Pick<Store, "transport" | "exitDefault" | "rules" | "leakGuard"> & {
  // plan refuse-app-block-on-linux #285: the host's block gate reason — optional for the same hand-built-snapshot
  // reason (snapshots built by hand may leave it out), an absent key keeping the stored view.
  appBlockReason?: string | null;
  // issue #662: the inert-app-rows posture reason — the same optional shape for the same reason.
  appRowsInertReason?: string | null;
};

export type Action =
  // auth / shell
  | { type: "set-token"; token: string }
  | { type: "auth-ok" }
  | { type: "auth-fail"; message: string } // enter() failed: gate shows the reason, the in-memory token is dropped — the STORED copy survives unless the host answered 401 (issue #455: App.tsx forgets it there)
  | { type: "gate"; message: string } // 401 mid-session: back to the gate, token kept (exactly vanilla's showGate("token rejected …"))
  | { type: "logout" }
  | { type: "clear-gate-error" }
  | { type: "page"; page: PageName; diagSub?: DiagSub } // the hash sync passes the parsed sub explicitly; a nav click omits it and keeps the last pick
  | { type: "conn-live"; live: boolean }
  // live state / stats
  | { type: "state-frame"; st: StateFrame }
  | { type: "peers"; peers: PeerInfo[] }
  | { type: "stats"; stats: StatsFrame }
  // profiles (#351: the list carries the device's ONE profile — no selection action any more)
  | { type: "profiles"; profiles: Profile[] }
  // routing settings — the working set GET /api/routing re-reads, as the "routing-settings" action carries it
  | { type: "routing-settings"; settings: RoutingSettings }
  | { type: "routing-patch"; patch: Partial<Pick<Store, "transport" | "exitDefault" | "leakGuard">> }
  | { type: "routing-default-persisted"; value: string } // a Default that landed by its own immediate PUT (the Connection page): working set and snapshot move together, so the table draft never sees it as drift (plan one-routing-table #283)
  // the routing table editor (plan one-routing-table #283 — working set; nothing persists until the table's Save).
  // Rows are addressed by their client uid, never by position. The local-prefix law (local rows lead) is kept by
  // normalizeRules on every mutation, so the draft is always something the server would accept.
  | { type: "rule-add"; kind: RuleKind; match?: string } // a fresh row: an app/domain row opens as "gateway" (auto node), an ip row as "local" (the LAN bypass stays the common case — issue #622 lifted the ip→gateway ban, the row may switch to a node); match comes from the inventory picker when there is one
  | { type: "rule-update"; uid: string; patch: Partial<Pick<Rule, "kind" | "match" | "action" | "nodeId" | "enabled">> } // kind/action flips re-place the row across the Direct boundary
  | { type: "rule-remove"; uid: string }
  | { type: "rule-move"; uid: string; dir: -1 | 1 } // swap with the neighbour inside the SAME group only; a no-op at the Direct boundary and at the ends
  | { type: "rules-replace"; rules: Omit<Rule, "uid">[]; exitDefault: string } // text mode (issue #366): a valid parse lands WHOLESALE in the draft — fresh uids, the Default moves with it; normalizeRules is insurance (the grammar already keeps the local-prefix law)
  | { type: "discard-exit-edits" } // back to the last saved snapshot (exitSaved.rules) — the other routing drafts are untouched
  // apply semantics
  | { type: "reconnect-pending"; reason: ReconnectReason } // a next-connect setting was saved — counts only while connected
  // self-update restart overlay
  | { type: "restart-begin"; version: string }
  | { type: "restart-dismiss" }
  // SSE "update" frame (plan update-push-on-publish): the service's observable state moved — bump updateRev so UpdatePanel refetches now
  | { type: "update-changed" }
  // SSE "diag-progress" frame (plan diagnostics-doctor-page task 08): one doctor check reached a terminal status — mark a run active
  // (even when this tab didn't start it) and remember the flip for live row coloring; "diag-idle" resets both once the report lands.
  // The optional runId (issue #459) is the run's identity — a frame of the run whose report already rendered is dropped; a frame
  // without it (an older host) keeps the pre-#459 handling.
  | { type: "diag-progress"; checkId: string; status: DiagStatus; runId?: string }
  | { type: "diag-done"; runId: string } // the page rendered a report — remember its runId so late frames of THAT run are dropped (#459)
  | { type: "diag-idle" }
  // SSE "trace-progress" frame (spec #300): one route-trace step changed status — the panel's live step list reads it;
  // "trace-reset" clears it when the panel starts a new trace.
  | { type: "trace-progress"; step: TraceProgressStep; status: TraceProgressStatus }
  | { type: "trace-reset" }
  // The Connection hero's action slot (plan 72-state-to-action task 01): the refused connect's message (null = cleared — the
  // next connect attempt, or a state frame showing connected), and the one-shot doctor-run hand-off (hero sets, page clears).
  | { type: "connect-error"; message: string | null }
  | { type: "diag-run-requested"; on: boolean };

// F1 (issue #366): the id a text-mode compile hands a parsed row back. Parsed rows carry NO id (the grammar does
// not represent it — routingText.ts), so an edit→revert would dispatch content-equal rows with id "" and
// isTrafficDirty's sameRules (which compares ids) would keep the dirty bar lit for ever. For each incoming row this
// returns the saved snapshot's id of the FIRST snapshot row with the same content (kind, match, action, nodeId,
// enabled — the very fields sameRules compares, nodeId coalesced like there) that no earlier incoming row has taken
// yet, so a revert regains the snapshot ids and the bar goes quiet — matching table mode, which keeps ids across
// edit-and-revert. Each snapshot row is used at most once; "" when nothing matches (a genuinely new row). The content
// test is deliberately the SAME equality sameRules uses, so the id carry-over and the dirty verdict never disagree.
function savedIdFor(saved: readonly Rule[], row: Pick<Rule, "kind" | "match" | "action" | "nodeId" | "enabled">, taken: Set<number>): string {
  for (let i = 0; i < saved.length; i++) {
    if (taken.has(i)) continue;
    const r = saved[i]!;
    if (r.kind === row.kind && r.match === row.match && r.action === row.action && (r.nodeId ?? "") === (row.nodeId ?? "") && r.enabled === row.enabled) {
      taken.add(i);
      return r.id;
    }
  }
  return "";
}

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
      // same tab AND sub (e.g. the hashchange echo of our own write) is silent; a nav click without an explicit sub keeps the last pick
      const diagSub = a.diagSub ?? s.diagSub;
      return a.page === s.page && diagSub === s.diagSub ? s : { ...s, page: a.page, diagSub };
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
      return { ...s, profiles: a.profiles };

    case "routing-settings":
      return {
        ...s,
        ...a.settings,
        // working set + snapshot share the array until the first edit replaces it; the Default snapshot rides the same truth
        exitSaved: { rules: a.settings.rules, default: a.settings.exitDefault },
      };
    case "routing-patch":
      return { ...s, ...a.patch };

    case "routing-default-persisted": // already server truth: the folded Save must not count it as an unsaved Default
      return { ...s, exitDefault: a.value, exitSaved: { rules: s.exitSaved.rules, default: a.value } };

    case "rule-add": {
      // "+ add row": an ip row opens as "local" (the Direct group — the LAN bypass stays the common case; issue #622
      // lifted the ip→gateway ban, so the row's action may switch to a node), an app/domain row as a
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
      if ((cur.action === "local") !== (next.action === "local")) {
        return { ...s, rules: normalizeRules([...s.rules.filter((r) => r.uid !== a.uid), next]) };
      }
      return { ...s, rules: s.rules.map((r) => (r.uid === a.uid ? next : r)) };
    }
    case "rule-remove":
      return { ...s, rules: s.rules.filter((r) => r.uid !== a.uid) }; // unsaved edit — no confirm, nothing persisted yet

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

    case "rules-replace": {
      // The text-mode compile (issue #366): one valid parse becomes the whole working set — the rows get fresh uids
      // (no row of the dropped draft keeps its DOM, exactly like a discard), the Default moves with them, and
      // normalizeRules runs as INSURANCE only: the grammar refuses every shape that would need re-placing.
      // F1 (issue #366): parsed rows carry no id — carry the saved snapshot's id back for each row whose content
      // equals an unused snapshot row, so an edit→revert regains the snapshot ids and the dirty bar goes quiet
      // (table mode keeps ids across edit-and-revert; this restores that parity — sameRules/isTrafficDirty untouched).
      const taken = new Set<number>();
      const rules = normalizeRules(a.rules.map((r) => ({ ...r, id: r.id || savedIdFor(s.exitSaved.rules, r, taken), uid: nextUid() })));
      return { ...s, rules, exitDefault: a.exitDefault };
    }

    case "discard-exit-edits":
      // rows AND the Default go back to the last saved table (the Save fold of plan one-routing-table #283); fresh uids so no row
      // of the dropped working set keeps its DOM; the saved snapshot itself stays untouched
      return { ...s, exitDefault: s.exitSaved.default, rules: s.exitSaved.rules.map((r) => ({ ...r, uid: nextUid() })) };

    case "reconnect-pending":
      if (s.st.state !== "connected" || s.pendingReconnect.includes(a.reason)) return s; // idle: the next connect applies it anyway
      return { ...s, pendingReconnect: [...s.pendingReconnect, a.reason] };

    case "restart-begin":
      return { ...s, restarting: a.version, restartSawDown: false };
    case "restart-dismiss":
      return s.restarting ? { ...s, restarting: null, restartSawDown: false } : s;

    case "update-changed": // SSE "update" frame — the card's fetch effect refetches /api/update on the rev bump
      return { ...s, updateRev: s.updateRev + 1 };

    case "diag-progress": {
      // tiny {runId,checkId,status} frame — merge the flip; any frame means SOME run is in flight until its report lands.
      // Issue #459: a frame of the run whose report this page already rendered is the late-arrival race (the host writes frames
      // fire-and-forget behind a per-connection lock) — drop it instead of locking Run; a frame without runId keeps today's handling.
      if (a.runId && a.runId === s.diagDoneRunId) return s;
      return { ...s, diagRunning: true, diagLive: { ...s.diagLive, [a.checkId]: a.status } };
    }
    case "diag-done": // the page rendered a report (its own POST or a poll) — remember its runId so late frames of THAT run are dropped (#459)
      return s.diagDoneRunId === a.runId ? s : { ...s, diagDoneRunId: a.runId };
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
