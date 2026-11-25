// Shared jsdom fakes for the App-level tests: a fetch that answers /api/* from a canned table (method-agnostic — a PUT
// gets the same body as the GET, which is all the UI reads back) and an EventSource whose frames the test pushes. POST
// /api/routing/check answers its canned row when the test table overrides one, else it mirrors the endpoint over the
// BODY's draft (first enabled row matching domain/ip/app wins; no row → the Default answer) — plan one-routing-table #283.
// Exact-table lookup wins first; unmatched GET /api/logs?<filters> requests are answered FROM the seeded entries of
// LOG_SEED_KEY by a small mirror of task-04's contract (levels/q/qnot/ci/re/from/to/sort/limit + offset-encoded cursor
// → {entries[, truncated][, nextCursor]}), so Search-console paging can be tested without a real server. The legacy
// no-param "/api/logs" row keeps answering its frozen shape untouched for every existing consumer.
// Since plan sqlite-storage-and-server-dashboard task 14 the log-management routes answer live like StatsLogApi: GET/PUT
// /api/logs/level keeps state across calls (seeded from the override row; a valid PUT moves it and flips source to "settings",
// anything else gets the endpoint's 400 wording), POST /api/logs/clean reports the seed's >7-day rows with their bounds, and
// GET /api/logs/archive?<filters> streams those matches as rendered text typed application/gzip; GET /api/logs/download?<filters> (plan #42)
// streams the same rendered text typed text/plain, like StatsLogApi's plain sibling.
// Since plan import-only-profiles (#20) profiles come only from an import: POST /api/profiles is gone (the desktop host's 405), and
// PUT /api/profiles/{id} is a rename like ProfilesApi — a JSON object whose ONLY key is a non-blank `name` (any other key, a blank name or
// a non-object body → that endpoint's 400 wording; an unknown id → 404), which the next GET /api/profiles reads back. An empty profile list is
// the override `{ "/api/profiles": NO_PROFILES }` (the host's answer with nothing imported yet); with it POST /api/connect answers TunnelApi's 400.
// Since plan single-update-source (#53) the update routes are plain table rows: GET /api/update answers its seeded row read-only (the snapshot carries the ONE
// announced source as source / sourceInsecure — no source-editing routes exist anymore; the desktop host answers the old ones with 405).
import { act, render, waitFor } from "@testing-library/react";
import { createElement } from "react";
import { expect, vi } from "vitest";
import App from "../App";
import { TOKEN_KEY } from "../store";

export const RESPONSES: Record<string, unknown> = {
  "/api/state": { state: "connected", status: "connected", peers: [{ nodeId: "aa11", name: "peer-a", overlayIp: "10.0.0.2" }], appVersion: "1.0" },
  "/api/profiles": { profiles: [{ id: "p1", name: "home", host: "h", tcpPort: 1, udpPort: 2 }], activeId: "p1" },
  "/api/logs": { lines: "first\nsecond" },
  "/api/stats": { rxBps: 0, txBps: 0, ping: null }, // the control-link RTT (plan client-web-ui-server-ping) — null while idle / before the first pong
  "/api/routing": { rules: [], observeDns: false },
  "/api/access-rules": { rules: [] },
  "/api/domains": { domains: [] },
  "/api/update": {},
};

/** GET /api/profiles with nothing imported yet: an empty list, `activeId` omitted (the host's serializer drops the null). */
export const NO_PROFILES = { profiles: [] };

/** Override key holding the WireLogEntry[] seed that paged GET /api/logs?<filters> answers are computed from ([] default). */
export const LOG_SEED_KEY = "/api/logs:paged";

interface SeedEntry {
  tsUtc?: string | null;
  level?: "debug" | "info" | "warn" | "error" | null;
  message: string;
}

const stampOf = (e: SeedEntry): number => (e.tsUtc ? Date.parse(e.tsUtc) : NaN);

// Mirror of StatsLogEndpoints' filter/sort/page semantics over the in-memory seed (task-04 contract): inclusive UTC ISO
// from/to (stamp-less rows drop when a bound is set), explicit levels set (a row without one counts as info), q substring
// or regex under ci/re, qnot exclusion under ci, sort newest|oldest (default oldest), limit clamped to [1,5000] (default
// 5000), cursor = base64 "<tag>:<offset>" honored only with sort=newest. Returns either an error marker or the page body.
function servePagedLogs(q: URLSearchParams, seed: SeedEntry[]): { status: number; error?: string; body?: Record<string, unknown> } {
  let rows = [...seed];
  const levels = q.get("levels");
  if (levels) {
    const set = new Set(levels.split(",").map((s) => s.trim().toLowerCase()));
    rows = rows.filter((e) => set.has(String(e.level ?? "info")));
  }
  const from = q.get("from");
  if (from) rows = rows.filter((e) => !Number.isNaN(stampOf(e)) && stampOf(e) >= Date.parse(from));
  const to = q.get("to");
  if (to) rows = rows.filter((e) => !Number.isNaN(stampOf(e)) && stampOf(e) <= Date.parse(to));

  const ci = q.get("ci") === "1";
  const sub = (text: string, needle: string): boolean => (ci ? text.toLowerCase().includes(needle.toLowerCase()) : text.includes(needle));
  const qText = q.get("q");
  if (qText) {
    if (q.get("re") === "1") {
      try {
        const re = new RegExp(qText, ci ? "i" : "");
        rows = rows.filter((e) => re.test(e.message));
      } catch {
        return { status: 400, error: "bad 're' — invalid pattern" }; // api() surfaces this text verbatim, like the endpoint does
      }
    } else {
      rows = rows.filter((e) => sub(e.message, qText));
    }
  }
  const qnot = q.get("qnot");
  if (qnot) rows = rows.filter((e) => !sub(e.message, qnot));

  const newest = q.get("sort") === "newest";
  rows.sort((a, b) => ((Number.isNaN(stampOf(a)) ? -Infinity : stampOf(a)) - (Number.isNaN(stampOf(b)) ? -Infinity : stampOf(b))) * (newest ? -1 : 1));

  let offset = 0;
  const cursor = q.get("cursor");
  if (cursor && newest) {
    let decoded = "";
    try {
      decoded = atob(cursor);
    } catch {
      /* falls through to the bad-cursor marker below */
    }
    const n = Number.parseInt(decoded.split(":")[1] ?? "", 10);
    if (!Number.isFinite(n) || n < 0) return { status: 400, error: "bad 'cursor'" };
    offset = n;
  }
  const limit = Math.min(Math.max(Number.parseInt(q.get("limit") ?? "5000", 10) || 5000, 1), 5000);
  const page = rows.slice(offset, offset + limit);
  const hasMore = rows.length > offset + page.length;
  return {
    status: 200,
    body: { entries: page, ...(hasMore && { truncated: true }), ...(hasMore && newest && { nextCursor: btoa(`n:${offset + page.length}`) }) },
  };
}

export class FakeEventSource {
  static last: FakeEventSource | null = null;
  static constructed = 0; // total constructions since the last stubServer() — proves tab switches never re-subscribe SSE
  onopen: (() => void) | null = null;
  onerror: (() => void) | null = null;
  private listeners: Record<string, ((e: MessageEvent) => void)[]> = {};
  constructor(public url: string) {
    FakeEventSource.last = this;
    FakeEventSource.constructed += 1;
  }
  addEventListener(type: string, fn: (e: MessageEvent) => void) {
    (this.listeners[type] ||= []).push(fn);
  }
  close() {}
  emit(type: string, data: unknown) {
    for (const fn of this.listeners[type] || []) fn({ data: JSON.stringify(data) } as MessageEvent);
  }
}

/** Signs in with a stored token against `overrides` on top of RESPONSES; returns the fetch mock (calls = [path, init]). */
export function stubServer(overrides: Record<string, unknown> = {}) {
  localStorage.clear();
  localStorage.setItem(TOKEN_KEY, "t"); // a stored token signs in on load
  history.replaceState(null, "", "/"); // no #/tab left over from a previous test — every test starts on connection
  const table = { ...RESPONSES, ...overrides };
  const seed = (table[LOG_SEED_KEY] ?? []) as SeedEntry[];
  // Live log-level state for /api/logs/level (plan sqlite-storage-and-server-dashboard task 14 tests): seeded from that override row and
  // mutated by PUT exactly like StatsLogApi — a valid token moves the level and flips source to "settings", anything else answers the
  // endpoint's own 400 wording and changes nothing. POST /api/logs/clean reports the seed's strictly-older-than-7-days rows (+bounds).
  const lvlSeed = (table["/api/logs/level"] ?? {}) as { level?: string; source?: string };
  const logLevel = { level: lvlSeed.level ?? "info", source: lvlSeed.source ?? "default" };
  FakeEventSource.last = null;
  FakeEventSource.constructed = 0;
  const fetchMock = vi.fn(async (path: string, _init?: RequestInit) => {
    if (path === "/api/logs/level") {
      if (_init?.method === "PUT") {
        let want = "";
        try {
          want = String((JSON.parse(String(_init.body)) as { level?: string }).level ?? "");
        } catch {
          /* malformed body reads like a missing level — one 400 wording, mirrors the endpoint */
        }
        if (!["debug", "info", "warn", "error"].includes(want)) return { status: 400, ok: false, statusText: "Bad Request", json: async () => ({ error: "bad 'level' — expected debug|info|warn|error" }) };
        logLevel.level = want;
        logLevel.source = "settings";
      }
      return { status: 200, ok: true, statusText: "OK", json: async () => ({ ...logLevel }) };
    }
    if (path === "/api/profiles" && _init?.method === "POST") return { status: 405, ok: false, statusText: "Method Not Allowed", json: async () => ({}) };
    if (path === "/api/connect" && _init?.method === "POST" && !((table["/api/profiles"] as { profiles?: unknown[] } | undefined)?.profiles?.length))
      return { status: 400, ok: false, statusText: "Bad Request", json: async () => ({ error: "no profile — import a config first" }) };
    const pm = /^\/api\/profiles\/([^/?]+)$/.exec(path);
    if (pm && _init?.method === "PUT") return renameProfile(table, decodeURIComponent(pm[1]), _init.body);
    if (path === "/api/logs/clean" && _init?.method === "POST") {
      const cutoff = Date.now() - 7 * 86_400_000; // the endpoint's fixed CleanOlderThanDays horizon
      const doomed = seed.map((e) => (e.tsUtc ? Date.parse(e.tsUtc) : NaN)).filter((t) => !Number.isNaN(t) && t < cutoff).sort((a, b) => a - b);
      return {
        status: 200,
        ok: true,
        statusText: "OK",
        json: async () => ({ olderThanDays: 7, deleted: doomed.length, ...(doomed.length > 0 && { oldestUtc: new Date(doomed[0]).toISOString(), newestUtc: new Date(doomed[doomed.length - 1]).toISOString() }) }),
      };
    }
    const ar = /^\/api\/logs\/(archive|download)(?:\?(.*))?$/.exec(path); // task-13's gzip sibling + the plain .log route: same filters as the paged route, rendered content
    if (ar) {
      const pq = new URLSearchParams(ar[2] ?? "");
      pq.set("limit", "5000"); // attachment routes page by nothing — serve the whole filtered set chronologically
      pq.delete("cursor");
      pq.delete("sort");
      const res = servePagedLogs(pq, seed);
      if (res.status !== 200) return { status: res.status, ok: false, statusText: "Bad Request", json: async () => ({ error: res.error }) };
      const rows = (res.body?.entries ?? []) as SeedEntry[];
      const text = rows.map((e) => `${String(e.tsUtc ?? "")} ${e.level && e.level !== "info" ? `[${e.level}] ` : ""}${e.message}`).join("\n") + "\n";
      return { status: 200, ok: true, statusText: "OK", blob: async () => new Blob([text], { type: ar[1] === "archive" ? "application/gzip" : "text/plain" }), json: async () => ({}) };
    }
    if (!(path in table)) {
      const m = /^\/api\/logs\?(.*)$/.exec(path); // filtered console requests fall through to the seeded paged responder…
      if (m) {
        const res = servePagedLogs(new URLSearchParams(m[1]), seed);
        return res.status === 200
          ? { status: 200, ok: true, statusText: "OK", json: async () => res.body ?? {} }
          : { status: res.status, ok: false, statusText: "Bad Request", json: async () => ({ error: res.error }) };
      }
    }
    if (path === "/api/routing/check") {
      // plan one-routing-table #283: a test's canned row wins; otherwise the endpoint is mirrored over the body's draft table
      const req = JSON.parse(String(_init?.body ?? "{}")) as { rules?: { kind: string; match: string; action: string; nodeId: string | null; enabled?: boolean }[]; default?: string; app?: string; domain?: string; ip?: string };
      const canned = table[path];
      if (canned !== undefined) return { status: 200, ok: true, statusText: "OK", json: async () => canned };
      return { status: 200, ok: true, statusText: "OK", json: async () => checkAnswer(req) };
    }
    return { status: 200, ok: true, statusText: "OK", json: async () => table[path] ?? {} };
  });
  vi.stubGlobal("EventSource", FakeEventSource);
  vi.stubGlobal("fetch", fetchMock);
  return fetchMock;
}

// PUT /api/profiles/{id} as ProfilesApi answers it (plan import-only-profiles): the body is validated before the id lookup; a rename
// replaces the table's /api/profiles row with a copy (never mutating the shared RESPONSES) so the next GET reads the new name back.
function renameProfile(table: Record<string, unknown>, id: string, raw: BodyInit | null | undefined) {
  const fail = (status: number, statusText: string, error: string) => ({ status, ok: false, statusText, json: async () => ({ error }) });
  let body: unknown;
  try {
    body = JSON.parse(String(raw ?? ""));
  } catch {
    body = undefined;
  }
  if (typeof body !== "object" || body === null || Array.isArray(body)) return fail(400, "Bad Request", "a JSON object body is required");
  if (Object.keys(body).some((k) => k !== "name")) return fail(400, "Bad Request", "only 'name' can be changed — import a new config to change the server");
  const name = (body as { name?: unknown }).name;
  if (typeof name !== "string" || !name.trim()) return fail(400, "Bad Request", "'name' is required");
  const list = (table["/api/profiles"] ?? { profiles: [] }) as { profiles?: { id: string; name: string }[] };
  const prof = (list.profiles ?? []).find((p) => p.id === id);
  if (!prof) return fail(404, "Not Found", `unknown profile '${id}'`);
  const renamed = { ...prof, name: name.trim() };
  table["/api/profiles"] = { ...list, profiles: (list.profiles ?? []).map((p) => (p.id === id ? renamed : p)) };
  return { status: 200, ok: true, statusText: "OK", json: async () => ({ profile: renamed }) };
}

// POST /api/routing/check over the body's draft, mirroring the endpoint (plan one-routing-table #283): the first
// ENABLED row matching the query wins (domain rows regex, ip rows CIDR, app rows exact id, table order); no row
// answers the Default ({rowIndex: null, action, nodeId}); nothing asked answers match:null.
interface CheckRow {
  kind: string;
  match: string;
  action: string;
  nodeId: string | null;
  enabled?: boolean;
}
function checkAnswer(req: { rules?: CheckRow[]; default?: string; app?: string; domain?: string; ip?: string }): { errors: unknown[]; match: unknown } {
  const rows = req.rules ?? [];
  const dom = (req.domain ?? "").trim();
  const app = (req.app ?? "").trim();
  const ipRaw = (req.ip ?? "").trim();
  const hit = rows.findIndex((r) => {
    if (r.enabled === false) return false;
    if (r.kind === "domain" && dom !== "") {
      try {
        return new RegExp(r.match, "i").test(dom);
      } catch {
        return false;
      }
    }
    if (r.kind === "app" && app !== "") return r.match.trim().toLowerCase() === app.toLowerCase();
    if (r.kind === "ip" && ipRaw !== "" && r.match.trim().toLowerCase() === ipRaw.toLowerCase()) return true; // exact form only — the fake keeps it simple
    return false;
  });
  const def = (req.default ?? "").trim();
  const match =
    hit >= 0
      ? { rowIndex: hit, action: rows[hit]!.action, nodeId: rows[hit]!.nodeId ?? null }
      : dom !== "" || ipRaw !== "" || app !== ""
        ? def === "local" || def === "block"
          ? { rowIndex: null, action: def, nodeId: null }
          : def
            ? { rowIndex: null, action: "gateway", nodeId: def }
            : { rowIndex: null, action: "auto", nodeId: null }
        : null;
  return { errors: [], match };
}

/** Makes PUT /api/routing stateful the way RoutingApi merges it (plan one-routing-table #283): `rules` present replaces
 *  the whole table (rows with an empty id get a minted one, like the store), `default` present sets — null / "" clears
 *  to auto —, any other present non-null key replaces its slot; absent and null keep. The retired slots answer 400 BY
 *  NAME, the next GET reads back the doc with `default` written only when set. Install it AFTER stubServer (it wraps
 *  the table-backed implementation). Returns a getter for the stored routing document. */
export function persistRoutingPuts(fetchMock: ReturnType<typeof stubServer>, initial: Record<string, unknown>): () => Record<string, unknown> {
  const clone = <T>(v: T): T => JSON.parse(JSON.stringify(v)) as T;
  let current = clone(initial);
  let minted = 0;
  const passthrough = fetchMock.getMockImplementation()!;
  fetchMock.mockImplementation(async (path: string, init?: RequestInit) => {
    if (path !== "/api/routing") return passthrough(path, init);
    if (init?.method === "PUT") {
      const body = JSON.parse(String(init.body)) as Record<string, unknown>;
      const retired = (body as Record<string, unknown>).exitNodes !== undefined ? "exitNodes" : (body as Record<string, unknown>).internetFilter !== undefined ? "internetFilter" : (body as Record<string, unknown>).localSubnets !== undefined ? "localSubnets" : (body as Record<string, unknown>).appRulesEnabled !== undefined || (body as Record<string, unknown>).domainRulesEnabled !== undefined ? "switches" : (body as Record<string, unknown>).groups !== undefined ? "groups" : (body as Record<string, unknown>).appGroups !== undefined ? "appGroups" : null;
      if (retired) {
        const msg: Record<string, string> = {
          exitNodes: "exitNodes is retired — the rules table (rows + default) is the routing policy now",
          internetFilter: "internetFilter is retired — a “block” row in the rules table is the refusal now",
          localSubnets: "localSubnets is retired — an “ip → local” row in the rules table is the LAN bypass now",
          switches: "the section switches are retired — each rules row carries its own enabled flag",
          groups: "groups are retired — rows are ordered and name their gateway directly",
          appGroups: "appGroups is retired — an “app” row in the rules table is the app assignment now",
        };
        return { status: 400, ok: false, statusText: "Bad Request", json: async () => ({ error: msg[retired] }) };
      }
      if ("rules" in body && body.rules !== null) current.rules = (body.rules as { id?: string }[]).map((r) => ({ ...r, id: r.id || `m${++minted}` }));
      if ("default" in body) current.default = String(body.default ?? "").trim();
      for (const k of Object.keys(body)) if (k !== "rules" && k !== "default" && body[k] !== null && body[k] !== undefined) current[k] = body[k];
    }
    const body = readBack(clone(current));
    return { status: 200, ok: true, statusText: "OK", json: async () => body };
  });
  return () => current;
}

// GET /api/routing as RoutingApi answers it (plan one-routing-table #283): the table is always present, `default` is
// written only when set — auto reads back as the key absent.
function readBack(doc: Record<string, unknown>): Record<string, unknown> {
  const { default: d, ...rest } = doc;
  return { rules: [], ...rest, ...(d ? { default: d } : {}) };
}

export const settle = () => act(async () => void (await new Promise((r) => setTimeout(r, 20))));

export async function renderAuthed() {
  const view = render(createElement(App));
  await waitFor(() => expect(view.container.querySelector("#app")).not.toBeNull());
  await settle(); // the post-entry fetches (stats, routing, access rules, update) land
  expect(FakeEventSource.last).not.toBeNull();
  return { view, es: FakeEventSource.last! };
}
