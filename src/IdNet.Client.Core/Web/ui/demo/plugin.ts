// Dev-only DEMO backend for the client SPA — fixture-driven layout work without a running client (plan mobile-responsive-web-ui).
//
//   npm run dev:demo                                 → open http://localhost:5173/?token=demo
//   npm run dev:demo -- --port 5199 --strictPort     (any vite CLI args pass through)
//   IDNET_UI_DEMO_PLATFORM=android9 npm run dev:demo  (the host to pretend to be — fixtures.ts DEMO_PLATFORMS; default linux)
//   IDNET_UI_DEMO_PROFILES=none npm run dev:demo      (a fresh install: no profile imported yet, idle — plan import-only-profiles #20)
//   IDNET_UI_DEMO_TABLE=empty|blacklist|whitelist npm run dev:demo (the routing table seed — fixtures.ts, plan one-routing-table #283; default blacklist)
//   IDNET_UI_DEMO_UPDATES=available|staged|up-to-date|error|not-newer|unreachable|no-artifact npm run dev:demo (the Updates snapshot state — fixtures.ts demoUpdate, plan #183; spec #301 adds the three no-offer outcomes; default available)
//   IDNET_UI_DEMO_CONNECTING=1 npm run dev:demo (boot mid-CONNECT-ATTEMPT — plan #196: the hero toggle is a live "Disconnect"; Disconnect answers like the host and lands on idle through the engine's "disconnecting…")
//   IDNET_UI_DEMO_BOOT=unavailable npm run dev:demo (the host is restarting — issue #455: every GET /api/state answers 503 "demo: the client is restarting", so a stored token survives and the gate shows its retry line)
//   IDNET_UI_DEMO_LOST=guard|plain npm run dev:demo (the hero's lost-connection boots — issue #456: "guard" the standing OS block, the host's projected "leak guard active — internet blocked, retrying" status with leakGuard true; "plain" a guard-less host whose reconnect budget is exhausted, the engine's raw "error: … press Connect" with leakGuard false. Both answer an explicit Disconnect by lifting leakGuard, like the host; the button press in "guard" lands on a guard-lifted idle hero)
//   IDNET_UI_DEMO_AUTOUPDATE=on|off|pinned npm run dev:demo (the auto-update switch — fixtures.ts demoUpdate, issue #183; default off)
//   IDNET_UI_DEMO_LEAKGUARD=on npm run dev:demo (the leak-guard opt-in toggle — fixtures.ts demoLeakGuard, issue #490; default off)
//   IDNET_UI_DEMO_TEMP=none npm run dev:demo (the Diagnostics → Storage inventory starts empty — fixtures.ts demoTemp, spec #237 S3; default: debris in all three classes)
//   IDNET_UI_DEMO_TRACE=ok|mismatch|unreachable npm run dev:demo (what Diagnostics → Route trace answers for any URL — fixtures.ts demoTrace, spec #300; default ok; the sub-tab is absent on the android hosts)
//   IDNET_UI_DEMO_RESET=ok|leftovers npm run dev:demo (what POST /api/diag/reset-network answers on an idle host — fixtures.ts demoResetState, spec #337; default ok; the demo boots connected, so the card is blocked until IDNET_UI_DEMO_PROFILES=none)
//   IDNET_UI_DEMO_SLOTS=band|overflow npm run dev:demo (the Traffic rules slot-ceiling states — fixtures.ts demoSlots, spec #370; default off. "band": 16 app rows cross the host's 15 slots, the advisory band shows; "overflow": 18 rows with the last three slotless, the runtime banner + row markers show. Pair "band" with IDNET_UI_DEMO_PROFILES=none for the idle, band-only capture)
//   IDNET_UI_DEMO_APPROWS=on npm run dev:demo (the inert-app-rows posture — fixtures.ts demoAppRows, issue #662; default off. The table runs the "this device" default with the block rows out; the `appRowsInertReason` hint only answers where the platform refuses "this device" for app groups (`appLocal:false`), so pair it with IDNET_UI_DEMO_PLATFORM=macos to see GET /api/routing's `appRowsInertReason` and the Traffic page's one dim hint line — on the default linux host the switch reshapes the table only, no hint line)
//
// demo/dev.mjs sets IDNET_UI_DEMO=1 and starts vite; vite.config.ts imports this file ONLY then, so `npm run build` and
// `npm test` never load it (the bundle stays byte-identical, tsc's include does not reach demo/). The middleware answers
// /api/* from demo/fixtures.ts and streams /api/events: one `state` frame, then `stats` at 1 Hz; every 5 s a
// heartbeat entry lands in the log store, where the Logs page's follow poll (GET /api/logs) picks it up — no SSE `log` frame (plan #42).
// Auth: any non-empty bearer / ?token= passes (use "demo"); none → 401 like the real gate. Mutations change an in-memory
// copy that resets on restart. GET /api/apps answers only on a platform with an app list.
// Plan one-routing-table #283: PUT /api/routing speaks the table — {rules?, default?, transport?} with the
// per-key tri-state (absent keeps); the rows are validated with RoutingApi's and RoutingSettings'
// own wording (kind/action/match shape, the ip-row law, the direct-before-flow order, one row per app, the
// Default-local×block law, the platform's app rows) and a bad table is a 400 that writes nothing; new rows get ids.
// The retired slots — exitNodes, internetFilter, localSubnets, the two section switches, groups, appGroups — answer 400
// BY NAME naming their replacement, like RoutingApi. POST /api/routing/check answers {errors:[{index,message}],
// match:{rowIndex,action,nodeId}|null} for the body's draft table: the first enabled row matching the test query
// (domain regex / ip CIDR / app id, in table order), or the Default answer when none does.
// Not emulated: the Android native bridge (/__idnet/*), self-update.
import type { Connect, Plugin } from "vite";
import { createDemoState, demoDiagReport, demoResetState, demoTrace, demoTraceReport, demoTraceState, appRowsInertFor, logText, parseTraceTarget, RESET_LEFTOVERS_DETAIL, RESET_SUCCESS_DETAIL, statsFrame, type DemoLogEntry, type DemoState } from "./fixtures";
import type { DiagRunReport, PlatformInfo, Profile, RouteTrace, WireRule } from "../src/types";

type Req = Connect.IncomingMessage;
type Res = Parameters<Connect.NextHandleFunction>[1];
type Body = Record<string, unknown>;
type Reply = [status: number, body: unknown];

function send(res: Res, [status, body]: Reply): void {
  res.statusCode = status;
  res.setHeader("Content-Type", "application/json; charset=utf-8");
  res.end(JSON.stringify(body ?? {}));
}

function readBody(req: Req): Promise<Body> {
  return new Promise((resolve) => {
    let raw = "";
    req.on("data", (c: unknown) => (raw += String(c)));
    req.on("end", () => {
      try {
        resolve(raw ? (JSON.parse(raw) as Body) : {});
      } catch {
        resolve({});
      }
    });
  });
}

function hasToken(req: Req, url: URL): boolean {
  const h = String(req.headers.authorization ?? "");
  const t = h.startsWith("Bearer ") ? h.slice(7) : (url.searchParams.get("token") ?? "");
  return t !== "" && t !== "null";
}

// GET /api/logs?<filters> — a compact mirror of the endpoint's contract (levels/q/qnot/ci/re/from/to/sort/limit/cursor).
function pagedLogs(q: URLSearchParams, logs: DemoLogEntry[]): Reply {
  let rows = [...logs];
  const levels = q.get("levels");
  if (levels) rows = rows.filter((e) => levels.split(",").includes(e.level));
  const from = q.get("from");
  if (from) rows = rows.filter((e) => e.tsUtc >= new Date(from).toISOString());
  const to = q.get("to");
  if (to) rows = rows.filter((e) => e.tsUtc <= new Date(to).toISOString());
  const ci = q.get("ci") === "1";
  const has = (text: string, needle: string) => (ci ? text.toLowerCase().includes(needle.toLowerCase()) : text.includes(needle));
  const qt = q.get("q");
  if (qt) {
    if (q.get("re") === "1") {
      let re: RegExp;
      try {
        re = new RegExp(qt, ci ? "i" : "");
      } catch {
        return [400, { error: "bad 're' — invalid pattern" }];
      }
      rows = rows.filter((e) => re.test(e.message));
    } else rows = rows.filter((e) => has(e.message, qt));
  }
  const qnot = q.get("qnot");
  if (qnot) rows = rows.filter((e) => !has(e.message, qnot));
  const newest = q.get("sort") === "newest";
  if (newest) rows.reverse();
  const offset = newest && q.get("cursor") ? Number.parseInt(atob(q.get("cursor") ?? "").split(":")[1] ?? "0", 10) || 0 : 0;
  const limit = Math.min(Math.max(Number.parseInt(q.get("limit") ?? "5000", 10) || 5000, 1), 5000);
  const page = rows.slice(offset, offset + limit);
  const more = rows.length > offset + page.length;
  return [200, { entries: page, ...(more && { truncated: true }), ...(more && newest && { nextCursor: btoa(`n:${offset + page.length}`) }) }];
}

// POST /api/routing/check (plan one-routing-table #283) — a dry run against the table carried in the BODY:
// every row is validated (errors [{index, message}], the store's own wording), then the first ENABLED row that
// matches the query wins it — domain rows regex-test `domain`, ip rows CIDR-match `ip`, app rows compare `app` —
// in table order. No row hit ⇒ match carries the Default answer ({rowIndex: null, action: "auto" | "local" |
// "block" | "gateway", nodeId}).
const CIDR_SHAPE = /^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})\/(\d{1,2})$/;

function ipToInt(v: string): number | null {
  const m = v.trim().match(/^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})$/);
  if (!m || !m.slice(1, 5).every((o) => Number(o) <= 255)) return null;
  return (((+m[1]! << 24) | (+m[2]! << 16) | (+m[3]! << 8) | +m[4]!) >>> 0);
}

function rowMatches(r: WireRule, q: { app: string; domain: string; ip: number | null }): boolean {
  if (r.enabled === false) return false;
  if (r.kind === "domain" && q.domain !== "") {
    try {
      return new RegExp(r.match, "i").test(q.domain);
    } catch {
      return false; // a bad row never matches — it reports through errors instead
    }
  }
  if (r.kind === "app" && q.app !== "") return r.match.trim().toLowerCase() === q.app.trim().toLowerCase();
  if (r.kind === "ip" && q.ip !== null) {
    const m = CIDR_SHAPE.exec(r.match.trim());
    if (!m) return false;
    const base = ipToInt(m.slice(1, 5).join("."));
    const bits = Number(m[5]);
    if (base === null || bits > 32) return false;
    const mask = bits === 0 ? 0 : (0xffffffff << (32 - bits)) >>> 0;
    return (base & mask) === (q.ip & mask);
  }
  return false;
}

// The save-path validation mirrored with RoutingApi's and RoutingSettings' wording — first error wins, like the server.
// null = the table saves.
function tableError(rules: WireRule[], def: string, platform: PlatformInfo | null | undefined): string | null {
  const seen = new Set<string>();
  for (let i = 0; i < rules.length; i++) {
    const r = rules[i] as Partial<WireRule> | undefined;
    const kind = String(r?.kind ?? "").trim();
    const action = String(r?.action ?? "").trim();
    const match = String(r?.match ?? "").trim();
    const nodeId = String(r?.nodeId ?? "").trim();
    if (!["app", "domain", "ip"].includes(kind)) return `rule #${i + 1}: kind must be app, domain or ip — “${kind}” is not one`;
    if (!["gateway", "local", "block"].includes(action)) return `rule #${i + 1}: action must be gateway, local or block — “${action}” is not one`;
    if (match === "") return `rule #${i + 1}: the match must not be empty`;
    if (action === "gateway" && nodeId === "") return `rule #${i + 1}: a gateway row must name a node id`;
    if (action !== "gateway" && nodeId !== "") return `rule #${i + 1}: only a gateway row carries a node id`;
    if (kind === "domain") {
      try {
        new RegExp(match, "i");
      } catch (e) {
        return `rule #${i + 1}: “${match}” is not a valid regex — ${(e as Error).message}`;
      }
    }
    if (kind === "ip") {
      const m = CIDR_SHAPE.exec(match);
      if (!m || !m.slice(1, 5).every((o) => Number(o) <= 255) || Number(m[5]) > 32) return `rule #${i + 1}: “${match}” is not a valid IPv4 CIDR — expected form 'a.b.c.d/prefix'`;
    }
    if (kind === "app") {
      if (match.startsWith("/") && platform?.appPaths !== true) return `rule #${i + 1}: app “${match}”: paths are not supported on this platform`;
      if (action === "local" && platform?.appLocal === false) return `rule #${i + 1}: “this device” is not available on ${platform.name ?? "this platform"} for app rules — ${platform.appLocalReason ?? ""}`;
      if (action === "block" && platform?.appExitNodes !== true) return `rule #${i + 1}: this host cannot carry per-app flow identity — and a “block” row for an app needs exactly that flow identity`;
      const key = match.toLowerCase();
      if (seen.has(key)) return `rule #${i + 1}: app “${match}” is already assigned — one row per app`;
      seen.add(key);
    }
  }
  const firstFlow = rules.findIndex((r) => r.action !== "local");
  const lastLocal = rules.map((r) => r.action).lastIndexOf("local");
  if (firstFlow >= 0 && lastLocal > firstFlow)
    return `rule #${lastLocal + 1}: a “local” row must come before every flow row (the first flow row is #${firstFlow + 1}) — “off the tunnel” is applied by the OS before any of this runs`;
  if (def === "local" && rules.some((r) => r.enabled !== false && r.action === "block"))
    return "a “block” row needs the tunnel as default — the refusal rides it; move the default off “local” or the block row out";
  return null;
}

function defaultAnswer(def: string): { rowIndex: null; action: string; nodeId: string | null } {
  if (def === "local") return { rowIndex: null, action: "local", nodeId: null };
  if (def === "block") return { rowIndex: null, action: "block", nodeId: null };
  if (def) return { rowIndex: null, action: "gateway", nodeId: def };
  return { rowIndex: null, action: "auto", nodeId: null };
}

function routingCheck(s: DemoState, b: Body): Reply {
  void s;
  const rules = (Array.isArray(b.rules) ? b.rules : []) as WireRule[];
  const errors: { index: number; message: string }[] = [];
  rules.forEach((r, index) => {
    const kind = String(r?.kind ?? "").trim();
    const match = String(r?.match ?? "").trim();
    if (kind === "domain" && match !== "") {
      try {
        new RegExp(match, "i");
      } catch (e) {
        errors.push({ index, message: `rule #${index + 1}: “${match}” is not a valid regex — ${(e as Error).message}` });
      }
    }
  });
  const app = typeof b.app === "string" ? b.app.trim() : "";
  const domain = typeof b.domain === "string" ? b.domain.trim() : "";
  const askedIp = typeof b.ip === "string" ? b.ip.trim() : "";
  const ip = askedIp === "" ? null : ipToInt(askedIp);
  if (app === "" && domain === "" && askedIp === "") return [200, { errors, match: null }];
  const hit = rules.findIndex((r) => rowMatches(r, { app, domain, ip }));
  const def = typeof b.default === "string" ? b.default.trim() : "";
  const match = hit < 0 ? defaultAnswer(def) : { rowIndex: hit, action: rules[hit]!.action, nodeId: rules[hit]!.nodeId ?? null };
  return [200, { errors, match }];
}

// GET /api/routing as RoutingApi answers it (plan one-routing-table #283): `default` is written only when set —
// auto reads back as the key absent. Issue #662: `appRowsInertReason` rides recomputed from the ANSWERED table +
// platform — a PUT that moves the default or the rows answers the new posture immediately, like the host's GET.
function routingView(r: DemoState["routing"], platform: PlatformInfo | null | undefined): DemoState["routing"] {
  const { default: d, ...rest } = r;
  return { ...rest, ...(d ? { default: d } : {}), appRowsInertReason: appRowsInertFor(platform, r.rules ?? [], d ?? "") };
}

let seq = 100;
const mint = (prefix: string) => prefix + ++seq;

// `bootUnavailable` (IDNET_UI_DEMO_BOOT=unavailable, issue #455) is read per plugin at creation and rides in as a
// parameter — `route` is module-level, and the flag must not outlive the plugin instance that read it.
function route(s: DemoState, method: string, path: string, url: URL, b: Body, broadcastState: () => void, bootUnavailable: boolean): Reply {
  const [, , res, id] = path.split("/"); // "", "api", resource, optional id
  const key = `${method} /api/${res}${id ? "/:id" : ""}`;
  switch (key) {
    case "GET /api/state":
      if (bootUnavailable) return [503, { error: "demo: the client is restarting" }]; // issue #455: the restarting host — the sign-in's first call, so the gate keeps its token and retries
      return [200, s.st];
    case "GET /api/stats":
      return [200, statsFrame(s)];
    case "POST /api/stats/:id": // /api/stats/clear
      return [200, {}];
    case "GET /api/profiles":
      // #351: the store holds the device's ONE profile — the list carries at most one entry and activeId is its id
      // (omitted while empty, like the host's serializer); the selection/rename/delete routes are retired below.
      return [200, { profiles: s.profiles, ...(s.profiles[0] && { activeId: s.profiles[0].id }) }];
    // #351: no PUT /api/profiles/:id (rename) and no DELETE /api/profiles/:id — the multi-profile management is retired,
    // and POST /api/selection and POST /api/profiles went with it. The DESKTOP host answers those retired routes with
    // 405 and an empty body (the vitest fakeServer, src/__tests__/fakeServer.ts, is what pins the host's 405); Android's
    // dispatcher answers 404 `no route <method> <path>`. This demo simplifies to its 404 default below: #351 left no UI
    // caller. An import REPLACES the stored profile:
    case "POST /api/import":
    case "POST /api/import-link": {
      const profile: Profile = { id: mint("p-"), name: "imported-device-from-one-time-join-link-" + seq, host: "mesh-control.example-company-infrastructure.net", tcpPort: 443, udpPort: 51820, serverPubHex: "5e".repeat(32) };
      s.profiles = [profile];
      return [200, { profile }];
    }
    case "POST /api/connect":
    case "POST /api/disconnect": {
      if (res === "connect" && s.profiles.length === 0) return [400, { error: "no profile — import a config first" }]; // TunnelApi's answer
      if (res === "disconnect" && s.st.state === "connecting") {
        // plan #196: aborting an in-flight attempt — the host accepts (202) and the teardown rides the async path: the engine
        // broadcasts its "disconnecting…" line over the still-connecting frame, then settles the plain idle baseline.
        s.st = { ...s.st, status: "disconnecting…" };
        broadcastState();
        setTimeout(() => {
          // an explicit abort IS the intent (plan leak-guard-desktop): the host lifts the guard as it settles — the demo's idle frame matches
          s.st = { ...s.st, state: "idle", status: "disconnected", leakGuard: false };
          broadcastState();
        }, 400);
        return [202, { ok: true }];
      }
      s.st = { ...s.st, state: res === "connect" ? "connected" : "idle", status: res === "connect" ? "connected" : "idle", ...(res === "disconnect" && { leakGuard: false }) }; // issue #456: an explicit Disconnect lifts the guard, as the host does — the idle frames below never claim a block the press just removed
      broadcastState();
      return [200, {}];
    }
    // #347: no POST /api/gateway/:id — the live-switch route is gone with the client's live-select path; the exit target
    // saves through PUT /api/routing (below) and applies at the next connect.
    case "GET /api/routing":
      return [200, routingView(s.routing, s.st.platform)];
    case "PUT /api/routing": {
      // The retired slots answer BY NAME naming their replacement — RoutingApi's exact wording (plan one-routing-table #283).
      if ("localSubnets" in b) return [400, { error: "localSubnets is retired — an “ip → local” row in the rules table is the LAN bypass now" }];
      if ("exitNodes" in b) return [400, { error: "exitNodes is retired — the rules table (rows + default) is the routing policy now" }];
      if ("internetFilter" in b) return [400, { error: "internetFilter is retired — a “block” row in the rules table is the refusal now" }];
      if ("appRulesEnabled" in b || "domainRulesEnabled" in b) return [400, { error: "the section switches are retired — each rules row carries its own enabled flag" }];
      if ("groups" in b) return [400, { error: "groups are retired — rows are ordered and name their gateway directly" }];
      if ("appGroups" in b) return [400, { error: "appGroups is retired — an “app” row in the rules table is the app assignment now" }];
      if ("dohProvider" in b) return [400, { error: "dohProvider is retired — send dnsProviders instead (a one-element chain resets it to one provider)" }];
      if ("dohProviders" in b) return [400, { error: "dohProviders is retired — send dnsProviders (the chain kept its meaning, only the name moved)" }];
      // `rules` present → wholesale replace after validation; `default` present sets (null / "" clears to auto) — per-key tri-state like RoutingApi.
      if (b.rules !== undefined && b.rules !== null && !Array.isArray(b.rules)) return [400, { error: "rules must be an array of {id?, kind, match, action, nodeId?} rows" }];
      // issue #490: the leak-guard opt-in — a present non-boolean is a 400 (RoutingApi's wording), null/absent keeps the stored value.
      if (b.leakGuard !== undefined && b.leakGuard !== null && typeof b.leakGuard !== "boolean") return [400, { error: "leakGuard must be a boolean" }];
      const rules = Array.isArray(b.rules) ? (b.rules as WireRule[]) : null;
      const def = "default" in b ? String((b as { default?: unknown }).default ?? "").trim() : null;
      if (rules !== null) {
        const err = tableError(rules, def ?? s.routing.default ?? "", s.st.platform);
        if (err) return [400, { error: err }];
      }
      const next = {
        ...s.routing,
        ...(rules !== null ? { rules: rules.map((r) => ({ ...r, id: String(r.id ?? "").trim() || mint("r") })) } : {}), // new rows get minted ids, like the store
        ...(def !== null ? { default: def } : {}),
        ...(typeof b.leakGuard === "boolean" ? { leakGuard: b.leakGuard } : {}),
      };
      s.routing = next;
      return [200, routingView(s.routing, s.st.platform)];
    }
    case "POST /api/routing/:id": // /api/routing/check
      return routingCheck(s, b);
    // Spec #337: the manual network-settings reset. Refusals mirror DesktopApp.ResetNetworkSettings — the tunnel must be down
    // (409 "disconnect first") and only the desktops reset at all (409 with the platform's own reason, e.g. Android). A run
    // answers the verified verdict; on ok the leak guard goes with it, exactly like the host's RemoveLeakGuard, and the state
    // frame is broadcast so the hero stops claiming it stands.
    case "POST /api/diag/:id": {
      if (id !== "reset-network") return [404, { error: `demo: no fixture for ${method} ${path}` }];
      if (s.st.state !== "idle") return [409, { error: "disconnect first — network settings are reset only while the tunnel is down" }];
      if (s.st.platform?.networkReset !== true) return [409, { error: s.st.platform?.networkResetReason ?? "network settings reset is not available on this host" }];
      const leftovers = demoResetState() === "leftovers";
      if (!leftovers) {
        s.st = { ...s.st, leakGuard: false };
        broadcastState();
      }
      return [200, { ok: !leftovers, leftovers, detail: leftovers ? RESET_LEFTOVERS_DETAIL : RESET_SUCCESS_DETAIL }];
    }
    case "GET /api/apps": // the app inventory — only where the platform has one (the real route is not registered elsewhere)
      return s.st.platform?.apps === true ? [200, { apps: s.apps }] : [404, { error: "demo: this platform has no app list" }];
    // #353: GET /api/domains and POST /api/domains/clear are gone with the capture surface — they fall through to the
    // 404 default below, the fixture's unreachable-area answer. The real host without DomainsApi is not one answer: GET 404
    // from the SPA catch-all, POST 405 empty-body — its documented unknown-route answer for non-GETs (#351 ProfilesApi precedent).
    // #361: GET/POST/PUT/DELETE /api/access-rules and /api/port-forwards are gone with the per-peer access rules
    // and the port forwards — every port to every peer is open, there is no rule file left to edit. They fall
    // through to the 404 default below, exactly like the real host's unregistered routes.
    case "GET /api/logs":
      return url.search ? pagedLogs(url.searchParams, s.logs) : [200, { lines: s.logs.map(logText).join("\n") }];
    case "GET /api/update":
      return [200, s.update];
    case "POST /api/update/:id":
      if (id === "settings") {
        s.update = { ...s.update, autoUpdate: b.autoUpdate === true };
        return [200, { autoUpdate: s.update.autoUpdate }]; // the real endpoint answers the stored FILE value (issue #183)
      }
      if (id === "check") return [200, s.update]; // the panel's "check" (plan #183): like the real endpoint, a demo check fetches nothing and answers the fresh snapshot
      return [409, { error: "demo mode — updates are not downloaded or installed" }]; // /api/update/run
    case "GET /api/temp": // the Diagnostics → Storage inventory (spec #237 S3)
      return [200, s.temp];
    case "POST /api/temp/:id": // /api/temp/clean
      if (id === "clean") {
        // like the real sweep: everything listed goes in one pass — the demo has no live paths, so nothing can refuse —
        // and the report after it is the zero one the panel reloads into its empty state
        const [freedBytes, removed] = [s.temp.totalBytes, s.temp.totalCount];
        s.temp = { totalBytes: 0, totalCount: 0, items: [] };
        return [200, { freedBytes, removed, failed: [] }];
      }
      return [404, { error: `demo: no fixture for ${method} ${path}` }];
    default:
      return [404, { error: `demo: no fixture for ${method} ${path}` }];
  }
}

export default function demoPlugin(): Plugin {
  const s = createDemoState(process.env.IDNET_UI_DEMO_PLATFORM || "linux");
  if (process.env.IDNET_UI_DEMO_PROFILES === "none") {
    // the zero-profiles empty state: nothing imported yet, so nothing to be connected with either
    s.profiles = [];
    // spec #370: an idle host has no app session — the slot field answers null, like the real one
    s.st = { ...s.st, state: "idle", status: "idle", overlayIp: null, activeGateway: null, appSlotOverflow: null };
  }
  if (process.env.IDNET_UI_DEMO_CONNECTING === "1") {
    // plan #196: boot mid-attempt — the desktop truth while the dial is in flight: the press already armed the leak guard,
    // no overlay IP yet, and the hero toggle is the live abort ("Disconnect"), never a dead "Connecting…".
    const host = s.profiles[0]?.host ?? "mesh-control.example";
    s.st = { ...s.st, state: "connecting", status: `connecting to ${host} (control :443, data udp :51820)…`, overlayIp: null, activeGateway: null, leakGuard: true, appSlotOverflow: null }; // spec #370: no session yet — the slot field answers null
  }
  // IDNET_UI_DEMO_BOOT=unavailable (issue #455): the self-update restart window — the host is not ready, so every
  // GET /api/state answers 503 (the route case above), the state the sign-in's retry ladder was written for. Per-plugin
  // state like the switches above, so a plugin re-created without the switch answers normally again. Sign-in is the only
  // pre-auth caller, so the gate holds the token and retries.
  const bootUnavailable = process.env.IDNET_UI_DEMO_BOOT === "unavailable";
  const lostBoot = process.env.IDNET_UI_DEMO_LOST;
  if (lostBoot === "guard" || lostBoot === "plain") {
    // issue #456: boot in the hero's lost-connection state — "guard": the OS block stands and the host projects its
    // own status line over the engine's exhausted-budget "press Connect" text; "plain": a guard-less host (or a
    // refused connect) whose raw engine error reaches the hero with no block behind it.
    s.st = {
      ...s.st,
      state: "idle",
      status: lostBoot === "guard" ? "leak guard active — internet blocked, retrying" : "error: reconnect failed after 20 attempts — press Connect",
      leakGuard: lostBoot === "guard",
      overlayIp: null,
      activeGateway: null,
      appSlotOverflow: null,
    };
  }
  const streams = new Set<Res>();
  const frame = (res: Res, event: string, data: unknown) => res.write(`event: ${event}\ndata: ${JSON.stringify(data)}\n\n`);
  const broadcastState = () => streams.forEach((r) => frame(r, "state", s.st));
  let lastTrace: RouteTrace | null = null; // spec #300: only the last trace is kept — the report route renders it
  let traceRunning = false; // single flight, like the real tracer
  let diagRunning = false; // issue #561: single flight, like the host's DiagRunner — a second concurrent POST /api/diag/run answers 409 while this stands
  let lastDiag: DiagRunReport | null = null; // issue #459: the doctor's last report — GET /api/diag/last answers it ({"never":true} before any run)

  const handler: Connect.NextHandleFunction = (req, res, next) => {
    const url = new URL(req.url ?? "/", "http://demo");
    if (!url.pathname.startsWith("/api/")) return next();
    if (!hasToken(req, url)) return send(res, [401, { error: "unauthorized" }]);

    if (url.pathname === "/api/events") {
      res.writeHead(200, { "Content-Type": "text/event-stream", "Cache-Control": "no-cache", Connection: "keep-alive" });
      streams.add(res);
      frame(res, "state", s.st);
      let tick = 0;
      const timer = setInterval(() => {
        tick++;
        frame(res, "stats", statsFrame(s));
        if (tick % 5 === 0) {
          const e: DemoLogEntry = { tsUtc: new Date().toISOString(), level: tick % 15 === 0 ? "warn" : "info", message: `demo heartbeat #${tick / 5}: ${tick % 15 === 0 ? "peer camera-back flapping (warn)" : "keepalive ok"}` };
          s.logs.push(e);
        }
      }, 1000);
      req.on("close", () => {
        clearInterval(timer);
        streams.delete(res);
      });
      return;
    }

    // GET /api/diag/report (plan #171) — a Markdown ATTACHMENT, not JSON: its own branch, mirroring the real route's
    // content-type/disposition so the download button behaves identically in the demo.
    if (url.pathname === "/api/diag/report" && (req.method ?? "GET") === "GET") {
      const iso = (d: Date) => d.toISOString().replace(/\.\d+Z$/, "Z");
      const now = new Date();
      const md = [
        "# idnet diagnostic report",
        "",
        `stamp: ${iso(now)}`,
        "version: 2026.11.13.demo (demo fixture)",
        "os: Linux 6.12 demo",
        "profile: demo",
        "server: demo.mesh.local",
        "",
        "## state",
        "",
        "state: connected",
        "status: connected — 2 peers",
        "overlayIp: 100.64.0.9",
        "leakGuard: armed",
        "",
        "## dns",
        "",
        "configured: dns-forwarding",
        "effective: dns-forwarding",
        "bindAddress: 127.0.0.1",
        "receiveErrors: 0",
        "lastForwarderError: (none recorded)",
        "",
        "## doctor",
        "",
        "run started " + iso(new Date(now.getTime() - 5 * 60_000)) + " in 812 ms",
        "",
        "- mesh-dns · pass · 'demo.demo.idnet' -> 100.64.0.9 (resolver 127.0.0.1:15353)",
        "- system-dns-path · pass · resolver answered NXDOMAIN at 127.0.0.1:15353; REDIRECT → :15353, OUTPUT jump ok, guard-allow ok",
        "",
        "## platform",
        "",
        "redirect: REDIRECT → :15353, OUTPUT jump ok, guard-allow ok",
        "guard: 5 rules, deny in force, allow-list matches",
        "",
        "## logs",
        "",
        "[2026-11-13T10:00:00.000Z] [warn] demo: peer camera-back flapping (warn)",
        "",
      ].join("\n");
      res.statusCode = 200;
      res.setHeader("Content-Type", "text/markdown; charset=utf-8");
      const fnameStamp = now.toISOString().replace(/[-:]/g, "").slice(0, 15) + "Z"; // yyyyMMddTHHmmssZ — the server route's shape
      res.setHeader("Content-Disposition", `attachment; filename="idnet-diag-${fnameStamp}.md"`);
      res.end(md);
      return;
    }

    // Spec #300 — the route trace. POST /api/diag/trace answers after a short scripted run whose steps go out as SSE
    // `trace-progress` frames ({step, status}: dns → route → probe → verdict), like the real tracer; the body is the
    // IDNET_UI_DEMO_TRACE fixture for the entered URL. Refusals carry the host's wording: 400 for a bad URL, 409 on a
    // desktop-only host (Android), a disconnected or exit-node session, or while a trace runs. GET /api/diag/trace/report
    // is the Markdown attachment of the last trace (404 before any), named idnet-trace-<stamp>.md like the real route.
    if (url.pathname === "/api/diag/trace/report" && (req.method ?? "GET") === "GET") {
      if (!lastTrace) return send(res, [404, { error: "no trace yet" }]);
      res.statusCode = 200;
      res.setHeader("Content-Type", "text/markdown; charset=utf-8");
      const fnameStamp = lastTrace.startedUtc.replace(/[-:]/g, "").replace(/\.\d+Z$/, "Z"); // yyyyMMddTHHmmssZ
      res.setHeader("Content-Disposition", `attachment; filename="idnet-trace-${fnameStamp}.md"`);
      res.end(demoTraceReport(s, lastTrace));
      return;
    }
    if (url.pathname === "/api/diag/trace" && req.method === "POST") {
      void readBody(req).then((b) => {
        const target = parseTraceTarget(b.url); // the host's order: the URL first (400), then the refusals (409)
        if (typeof target === "string") return send(res, [400, { error: target }]);
        if (s.st.platform?.routeTrace !== true) return send(res, [409, { error: s.st.platform?.routeTraceReason ?? "route trace is desktop-only" }]);
        if (s.st.state !== "connected") return send(res, [409, { error: "connect first" }]);
        if (s.st.exitNode === true) return send(res, [409, { error: "this device is an exit node" }]);
        if (traceRunning) return send(res, [409, { error: "a trace is already running" }]);
        traceRunning = true;
        const kind = demoTraceState();
        const startedUtc = new Date().toISOString();
        const progress = (step: string, status: string) => streams.forEach((r) => frame(r, "trace-progress", { step, status }));
        const ok = kind === "ok";
        const script: [number, string, string][] = [
          [0, "dns", "running"],
          [300, "dns", "pass"],
          [300, "route", "running"],
          [600, "route", "pass"],
          [600, "probe", "running"],
          [ok || kind === "mismatch" ? 1500 : 2600, "probe", kind === "unreachable" ? "fail" : "pass"],
        ];
        const end = script[script.length - 1]![0];
        script.push([end, "verdict", "running"], [end + 300, "verdict", ok ? "pass" : "fail"]);
        for (const [at, step, status] of script) setTimeout(() => progress(step, status), at);
        setTimeout(() => {
          lastTrace = demoTrace(s, kind, target, startedUtc);
          traceRunning = false;
          send(res, [200, lastTrace]);
        }, end + 350);
      });
      return;
    }

    // Issue #459 — the doctor run. POST /api/diag/run streams a "diag-progress" frame ({runId, checkId, status}) per check of
    // the fixture report while the run is in flight, then answers the report itself. The LAST frame goes out 300 ms AFTER the
    // answer ON PURPOSE — a scripted reproduction of the race #459 fixed (the real host writes frames fire-and-forget behind a
    // per-connection lock, so a late frame can reach the browser after the POST answer; the SPA drops it because the frame
    // carries the run id). Issue #561 — single flight like the host's DiagRunner: while a demo run is in flight a second
    // concurrent POST answers 409 with DiagApi.RunAsync's busy wording, and the flight ends with the run's last frame.
    // GET /api/diag/last answers the last report, or {"never": true} before any run.
    if (url.pathname === "/api/diag/run" && req.method === "POST") {
      if (diagRunning) return send(res, [409, { error: "a diagnostics run is already in progress" }]); // the host's busy answer, verbatim
      diagRunning = true;
      const report = demoDiagReport();
      const progress = (checkId: string, status: string) => streams.forEach((r) => frame(r, "diag-progress", { runId: report.runId, checkId, status }));
      const checks = report.layers.flatMap((l) => l.checks);
      const last = checks[checks.length - 1]!;
      checks.slice(0, -1).forEach((c, i) => setTimeout(() => progress(c.id, c.status), 120 * (i + 1)));
      setTimeout(() => {
        lastDiag = report;
        send(res, [200, report]);
        setTimeout(() => {
          progress(last.id, last.status); // the deliberately late frame — the drop under test (#459)
          diagRunning = false; // the flight ends with the run's last frame, like the host's runner completing
        }, 300);
      }, 120 * checks.length + 150);
      return;
    }
    if (url.pathname === "/api/diag/last" && (req.method ?? "GET") === "GET") {
      send(res, lastDiag ? [200, lastDiag] : [200, { never: true }]);
      return;
    }

    void readBody(req).then((b) => send(res, route(s, req.method ?? "GET", url.pathname, url, b, broadcastState, bootUnavailable)));
  };

  return {
    name: "idnet-client-demo",
    apply: "serve",
    configureServer(server) {
      server.middlewares.use(handler);
    },
  };
}
