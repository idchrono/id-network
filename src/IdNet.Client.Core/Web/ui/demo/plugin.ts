// Dev-only DEMO backend for the client SPA — fixture-driven layout work without a running client (plan mobile-responsive-web-ui).
//
//   npm run dev:demo                                 → open http://localhost:5173/?token=demo
//   npm run dev:demo -- --port 5199 --strictPort     (any vite CLI args pass through)
//   IDNET_UI_DEMO_PLATFORM=android9 npm run dev:demo  (the host to pretend to be — fixtures.ts DEMO_PLATFORMS; default linux)
//   IDNET_UI_DEMO_PROFILES=none npm run dev:demo      (a fresh install: no profile imported yet, idle — plan import-only-profiles #20)
//   IDNET_UI_DEMO_FILTER=off|all|whitelist|blacklist|inert npm run dev:demo (the Internet filter seed — fixtures.ts, plan internet-filter #161; default whitelist)
//   IDNET_UI_DEMO_UPDATES=available|up-to-date|error npm run dev:demo (the Updates snapshot state — fixtures.ts demoUpdate, plan #183; default available)
//   IDNET_UI_DEMO_CONNECTING=1 npm run dev:demo (boot mid-CONNECT-ATTEMPT — plan #196: the hero toggle is a live "Disconnect"; Disconnect answers like the host and lands on idle through the engine's "disconnecting…")
//   IDNET_UI_DEMO_AUTOUPDATE=on|off|pinned npm run dev:demo (the auto-update switch — fixtures.ts demoUpdate, issue #183; default off)
//   IDNET_UI_DEMO_TEMP=none npm run dev:demo (the Diagnostics → Storage inventory starts empty — fixtures.ts demoTemp, spec #237 S3; default: debris in all three classes)
//
// demo/dev.mjs sets IDNET_UI_DEMO=1 and starts vite; vite.config.ts imports this file ONLY then, so `npm run build` and
// `npm test` never load it (the bundle stays byte-identical, tsc's include does not reach demo/). The middleware answers
// /api/* from demo/fixtures.ts and streams /api/events: one `state` frame, then `stats` at 1 Hz; every 5 s a
// heartbeat entry lands in the log store, where the Logs page's follow poll (GET /api/logs) picks it up — no SSE `log` frame (plan #42).
// Auth: any non-empty bearer / ?token= passes (use "demo"); none → 401 like the real gate. Mutations change an in-memory
// copy that resets on restart. The app rules (plans traffic-rules-app-groups + static-exit-node-groups) follow RoutingApi: GET /api/apps answers only on a
// platform with an app list, PUT exitNodes.apps replaces (absent keeps) after the same validation;
// plan macos-app-groups: a "local" assignment where platform.appLocal is false and a path id without platform.appPaths are 400s too.
// Plan traffic-rules-switches: GET always answers appRulesEnabled / domainRulesEnabled as booleans (missing = on); PUT takes the section
// switches as optional booleans (absent / null keeps, another type is a 400 that writes nothing); switched-off sections are the
// domainOff / appOff gateway lists; the check skips rules under gateways listed in domainOff and answers rulesOff:true when the body
// switches Domain rules off. Plan internet-filter #161: the check mirrors the internetFilter draft validation into filterErrors, and
// PUT validates the block with RoutingApi's wording (the android host's filterDomains-lock 400 branch is still emulated —
// since #160 no demo platform carries the lock, the card's lock state is pinned in vitest).
// Not emulated: the Android native bridge (/__idnet/*), self-update.
import type { Connect, Plugin } from "vite";
import { createDemoState, logText, statsFrame, type DemoLogEntry, type DemoState } from "./fixtures";
import type { AccessRule, PlatformInfo, PortForward, Profile, WireAppAssignment, WireExitRule } from "../src/types";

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

// POST /api/routing/check — validate each pattern as a JS regex and report the first rule matching the test domain (rules under a gateway
// the body lists in domainOff are validated but never match; domainRulesEnabled:false adds rulesOff — plans traffic-rules-switches +
// static-exit-node-groups).
// Plan internet-filter #161: a body carrying internetFilter gets the save path's validation mirrored with RoutingApi's own
// wording — the check stops at the first bad entry per array (usable flips), messages prefixed domain #N / cidr #N — and
// answers filterErrors [{field, index, message}] next to the rule errors.
interface FilterDraft {
  mode?: string | null;
  domains?: string[] | null;
  cidrs?: string[] | null;
}
const FILTER_MODES = ["off", "all", "whitelist", "blacklist"];
const CIDR_SHAPE = /^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})\/(\d{1,2})$/;

function filterErrorsOf(draft: FilterDraft): { field: string; index?: number; message: string }[] {
  const out: { field: string; index?: number; message: string }[] = [];
  const mode = String(draft.mode ?? "").trim();
  if (mode && !FILTER_MODES.includes(mode)) out.push({ field: "mode", message: `unknown internet-filter mode '${mode}' — use all, whitelist, blacklist or off` });
  let usable = true;
  const domains = (draft.domains ?? []).map((v) => String(v ?? "").trim());
  for (let i = 0; i < domains.length && usable; i++) {
    const p = domains[i];
    if (p === "") {
      usable = false;
      out.push({ field: "domains", index: i, message: "domain #" + (i + 1) + ": the pattern must not be empty" });
    } else if (p.length > 512) {
      usable = false;
      out.push({ field: "domains", index: i, message: `domain #${i + 1}: the pattern is longer than 512 characters` });
    } else {
      try {
        new RegExp(p, "i");
      } catch (e) {
        usable = false;
        out.push({ field: "domains", index: i, message: `domain #${i + 1}: bad regex '${p}': ${(e as Error).message}` });
      }
    }
  }
  const cidrs = (draft.cidrs ?? []).map((v) => String(v ?? "").trim());
  for (let i = 0; i < cidrs.length && usable; i++) {
    const m = CIDR_SHAPE.exec(cidrs[i]);
    const octetsOk = m !== null && m.slice(1, 5).every((o) => Number(o) <= 255) && Number(m[5]) <= 32;
    if (!octetsOk) {
      usable = false;
      out.push({ field: "cidrs", index: i, message: `cidr #${i + 1}: '${cidrs[i]}' is not a valid IPv4 CIDR — expected form 'a.b.c.d/prefix'` });
    }
  }
  return out;
}

function routingCheck(s: DemoState, b: Body): Reply {
  const rules = (b.rules as { pattern: string; gateway: string }[] | undefined) ?? [];
  const off = new Set(((b.domainOff as string[] | undefined) ?? []).map((g) => String(g).trim()).filter(Boolean));
  const rulesOff = b.domainRulesEnabled === false ? { rulesOff: true } : {};
  const filterErrors = b.internetFilter ? filterErrorsOf(b.internetFilter as FilterDraft) : [];
  const errors: { index: number; message: string }[] = [];
  const res = rules.map((r, index) => {
    try {
      return new RegExp(r.pattern, "i");
    } catch (e) {
      errors.push({ index, message: `rule #${index + 1}: ${(e as Error).message}` });
      return null;
    }
  });
  const domain = typeof b.domain === "string" ? b.domain : "";
  if (!domain) return [200, { errors, filterErrors, ...rulesOff }];
  const hit = res.findIndex((re, i) => !off.has((rules[i].gateway ?? "").trim()) && re?.test(domain));
  const fallback = (b.default as string | undefined) ?? s.st.activeGateway ?? null;
  return [200, { errors, filterErrors, match: { ruleIndex: hit < 0 ? null : hit, gateway: hit < 0 ? fallback : rules[hit].gateway, candidates: (s.st.gateways ?? []).map((g) => g.nodeId) }, ...rulesOff }];
}

// GET /api/routing as RoutingApi answers it since plan traffic-rules-switches: the section switches are always booleans (a stored
// missing key = on); the off-lists are returned as stored.
function routingView(r: DemoState["routing"]): DemoState["routing"] {
  return { ...r, appRulesEnabled: r.appRulesEnabled !== false, domainRulesEnabled: r.domainRulesEnabled !== false };
}

// PUT exitNodes.apps — RoutingSettings' app validation mirrored with the server's words (one gateway per app; a gateway on a host
// that picks a node per app; at most 8 distinct nodes) plus RoutingApi's host checks (plans macos-app-groups + static-exit-node-groups:
// "this device" where the host refuses it, path ids where it has none). null = valid.
function appsError(apps: WireAppAssignment[], platform: PlatformInfo | null | undefined): string | null {
  const requireGateway = platform?.appExitNodes === true;
  const owners = new Map<string, string>();
  const nodes = new Set<string>();
  for (const a of apps) {
    const app = String(a.app ?? "").trim();
    const gateway = String(a.gateway ?? "").trim();
    if (gateway === "local" && platform?.appLocal === false)
      return `“this device” is not available on ${platform.name ?? "this platform"} for app rules — ${platform.appLocalReason ?? ""}`;
    if (app.startsWith("/") && platform?.appPaths !== true) return `app “${app}”: paths are not supported on this platform`;
    const first = owners.get(app);
    if (first !== undefined && first !== gateway) return `app “${app}” is assigned to two gateways: “${first}” and “${gateway}”`;
    owners.set(app, gateway);
    if (requireGateway && !gateway) return `app “${app}” needs an exit node or this device — this host picks a node per app, so there is no follow-the-target section`;
    if (gateway && gateway !== "local") nodes.add(gateway);
  }
  return nodes.size > 8 ? `app assignments can use at most 8 different exit nodes (found ${nodes.size})` : null;
}

let seq = 100;
const mint = (prefix: string) => prefix + ++seq;

function route(s: DemoState, method: string, path: string, url: URL, b: Body, broadcastState: () => void): Reply {
  const [, , res, id] = path.split("/"); // "", "api", resource, optional id
  const key = `${method} /api/${res}${id ? "/:id" : ""}`;
  switch (key) {
    case "GET /api/state":
      return [200, s.st];
    case "GET /api/stats":
      return [200, statsFrame(s)];
    case "POST /api/stats/:id": // /api/stats/clear
      return [200, {}];
    case "GET /api/profiles":
      return [200, { profiles: s.profiles, ...(s.activeId && { activeId: s.activeId }) }]; // a null activeId is omitted, like the host's serializer
    // plan import-only-profiles (#20): no POST /api/profiles (profiles come only from an import — it falls to the 404 below); a PUT is a
    // rename like ProfilesApi: the body's only key is a non-blank name, checked before the id lookup
    case "PUT /api/profiles/:id": {
      if (Object.keys(b).some((k) => k !== "name")) return [400, { error: "only 'name' can be changed — import a new config to change the server" }];
      const name = typeof b.name === "string" ? b.name.trim() : "";
      if (!name) return [400, { error: "'name' is required" }];
      const i = s.profiles.findIndex((p) => p.id === id);
      if (i < 0) return [404, { error: `unknown profile '${id}'` }];
      s.profiles[i] = { ...s.profiles[i], name };
      return [200, { profile: s.profiles[i] }];
    }
    case "DELETE /api/profiles/:id":
      s.profiles = s.profiles.filter((p) => p.id !== id);
      return [200, {}];
    case "POST /api/import":
    case "POST /api/import-link": {
      const profile: Profile = { id: mint("p-"), name: "imported-device-from-one-time-join-link-" + seq, host: "mesh-control.example-company-infrastructure.net", tcpPort: 443, udpPort: 51820, serverPubHex: "5e".repeat(32) };
      s.profiles.push(profile);
      return [200, { profile }];
    }
    case "POST /api/selection":
      s.activeId = (b.profileId as string | null) ?? null;
      return [200, {}];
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
      s.st = { ...s.st, state: res === "connect" ? "connected" : "idle", status: res === "connect" ? "connected" : "idle" };
      broadcastState();
      return [200, {}];
    }
    case "POST /api/gateway/:id": // /api/gateway/select
      s.st = { ...s.st, activeGateway: (b.nodeIdHex as string | null) ?? null };
      broadcastState();
      return [200, {}];
    case "GET /api/routing":
      return [200, routingView(s.routing)];
    case "PUT /api/routing": {
      const en = b.exitNodes as { apps?: WireAppAssignment[] | null; domainOff?: string[] | null; appOff?: string[] | null } | undefined;
      const apps = en?.apps;
      if (apps !== undefined && apps !== null && !Array.isArray(apps)) return [400, { error: "exitNodes.apps must be an array" }];
      const appErr = apps ? appsError(apps, s.st.platform) : null;
      if (appErr) return [400, { error: appErr }];
      for (const key of ["domainOff", "appOff"] as const) {
        const v = en?.[key];
        if (v !== undefined && v !== null && (!Array.isArray(v) || v.some((x) => typeof x !== "string"))) return [400, { error: `exitNodes.${key} must be an array of gateway ids` }];
      }
      // plan traffic-rules-switches: the section switches are optional booleans — absent / null keeps, any other type writes nothing
      for (const key of ["appRulesEnabled", "domainRulesEnabled"] as const) {
        if (b[key] === null) delete b[key];
        else if (key in b && typeof b[key] !== "boolean") return [400, { error: `${key} must be true or false` }];
      }
      // plan internet-filter #161: a present internetFilter key replaces the whole block (RoutingApi's tri-state); null
      // keeps like an absent one. Mode + per-entry validation mirror RoutingApi's exact 400 wording, and a platform
      // without DNS-name visibility refuses a request that would carry domain entries (generic since #160 — Android
      // observes too, the branch survives for any future lock-carrying platform).
      if (b.internetFilter === null) delete b.internetFilter;
      if (b.internetFilter !== undefined) {
        if (typeof b.internetFilter !== "object" || Array.isArray(b.internetFilter)) return [400, { error: "internetFilter must be an object of mode, domains and cidrs" }];
        const draft = b.internetFilter as FilterDraft;
        const fmode = draft.mode === undefined || draft.mode === null ? "" : String(draft.mode).trim();
        if (fmode && !FILTER_MODES.includes(fmode)) return [400, { error: `unknown internet-filter mode '${fmode}' — use all, whitelist, blacklist or off` }];
        const ferr = filterErrorsOf(draft);
        if (ferr.length > 0) return [400, { error: ferr[0]!.message }];
        const fdomains = (draft.domains ?? []).map((v) => String(v ?? "").trim()).filter((v) => v !== "");
        if (fdomains.length > 0 && s.st.platform?.filterDomains === false)
          return [400, { error: `domain filtering is not available on ${s.st.platform.name ?? "this platform"} — ${(s.st.platform.filterDomainsReason ?? "").trim()}` }];
      }
      // per-key like RoutingApi: the exit block merges (an absent default/rules/apps/domainOff/appOff keeps the stored one)
      const next = { ...s.routing, ...b, exitNodes: b.exitNodes ? { ...s.routing.exitNodes, ...(b.exitNodes as object) } : s.routing.exitNodes };
      const rules = (next.exitNodes?.rules ?? []) as WireExitRule[];
      if (next.exitNodes) next.exitNodes = { ...next.exitNodes, rules: rules.map((r) => ({ ...r, id: r.id || mint("r") })) }; // new rows get ids, like the store
      s.routing = next;
      return [200, routingView(s.routing)];
    }
    case "POST /api/routing/:id": // /api/routing/check
      return routingCheck(s, b);
    case "GET /api/apps": // the app inventory — only where the platform has one (the real route is not registered elsewhere)
      return s.st.platform?.apps === true ? [200, { apps: s.apps }] : [404, { error: "demo: this platform has no app list" }];
    case "GET /api/access-rules":
      return [200, { rules: s.accessRules }];
    case "POST /api/access-rules": {
      const rule = { ...(b as unknown as AccessRule), id: mint("a") };
      s.accessRules.push(rule);
      return [200, { rule }];
    }
    case "PUT /api/access-rules/:id":
      s.accessRules = s.accessRules.map((r) => (r.id === id ? { ...r, ...(b as Partial<AccessRule>), id } : r));
      return [200, {}];
    case "DELETE /api/access-rules/:id":
      s.accessRules = s.accessRules.filter((r) => r.id !== id);
      return [200, {}];
    case "GET /api/port-forwards":
      return [200, { forwards: s.portForwards }];
    case "POST /api/port-forwards": {
      const forward = { ...(b as unknown as PortForward), id: mint("f") };
      s.portForwards.push(forward);
      return [200, { forward }];
    }
    case "PUT /api/port-forwards/:id":
      s.portForwards = s.portForwards.map((f) => (f.id === id ? { ...f, ...(b as Partial<PortForward>), id } : f));
      return [200, {}];
    case "DELETE /api/port-forwards/:id":
      s.portForwards = s.portForwards.filter((f) => f.id !== id);
      return [200, {}];
    case "GET /api/domains":
      return [200, { domains: s.domains }];
    case "POST /api/domains/:id": // /api/domains/clear
      s.domains = [];
      return [200, {}];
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
    s.activeId = null;
    s.st = { ...s.st, state: "idle", status: "idle", overlayIp: null, activeGateway: null };
  }
  if (process.env.IDNET_UI_DEMO_CONNECTING === "1") {
    // plan #196: boot mid-attempt — the desktop truth while the dial is in flight: the press already armed the leak guard,
    // no overlay IP yet, and the hero toggle is the live abort ("Disconnect"), never a dead "Connecting…".
    const host = s.profiles[0]?.host ?? "mesh-control.example";
    s.st = { ...s.st, state: "connecting", status: `connecting to ${host} (control :443, data udp :51820)…`, overlayIp: null, activeGateway: null, leakGuard: true };
  }
  const streams = new Set<Res>();
  const frame = (res: Res, event: string, data: unknown) => res.write(`event: ${event}\ndata: ${JSON.stringify(data)}\n\n`);
  const broadcastState = () => streams.forEach((r) => frame(r, "state", s.st));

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

    void readBody(req).then((b) => send(res, route(s, req.method ?? "GET", url.pathname, url, b, broadcastState)));
  };

  return {
    name: "idnet-client-demo",
    apply: "serve",
    configureServer(server) {
      server.middlewares.use(handler);
    },
  };
}
