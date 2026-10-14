// The typed store: mirrors the old app.js global `state` object (its fields kept 1:1) plus the pieces that lived in the
// DOM there (which page shows, SSE liveness, the log buffer, the gate error). One reducer, no extra libraries — SSE-driven
// updates dispatch here and every page re-renders from it, replacing the imperative render*() calls.
import type {
  AccessRule,
  CapturedDomain,
  ExitGroup,
  ExitRule,
  PageName,
  PeerInfo,
  Profile,
  StateFrame,
  StatsFrame,
} from "./types";
import { appendRulesToGroups, canonicalizeExitRules, firstEnabledGw } from "./utils";

export const TOKEN_KEY = "idnet.client.token"; // localStorage key — unchanged from app.js, a token saved by the old UI still works

export interface Store {
  token: string | null;
  authed: boolean; // gate passed — the app shell is visible (vanilla: #app without .hidden)
  gateError: string; // the gate's <p class="error"> — kept across logout like vanilla (showGate() without an arg leaves it)
  page: PageName;
  connLive: "init" | "live" | "down"; // header indicator; empty text until the first SSE event, exactly like vanilla's #conn

  profiles: Profile[];
  activeId: string | null;
  st: StateFrame;
  stats: StatsFrame | null;
  logLines: string[]; // SSE tail, capped at LOG_CAP (vanilla's appendLog cap)

  // routing settings (routing.json, machine-wide) — these double as the working set of the Routing page's editor:
  localSubnets: string[];
  advertisedSubnets: string[]; // plan exit-node-lan-access
  exitEnabled: boolean; // master switch; a pre-toggle file reads as on
  observeDns: boolean; // capture flag (plan exit-node-domain-capture)
  dnsMode: string; // machine-wide DNS egress (plan client-dns-modes)
  dohProvider: string; // preset name or custom https URL
  fullTunnel: boolean; // the Connection page's "Full tunnel" checkbox (plan mesh-only-mode) — off = mesh only; a pre-feature file reads as on
  exitDefault: string; // persisted default exit-node (the Routing page's readonly mirror follows the live pick first)
  exitGroups: ExitGroup[]; // {uid,name,gateway} in file order — one label + ONE gateway per group
  exitRules: ExitRule[]; // {id,pattern,gateway,group?} — canonical layout: each group's block then ungrouped last
  routingRev: number; // bumped when the routing fields were re-fetched from the server (refresh / profile ops, exactly the
  // moments app.js called renderLocalSubnets+renderDnsSettings+renderAdvertisedSubnets) — page drafts re-sync on it

  capturedDomains: CapturedDomain[]; // live session's capture registry, newest first
  captureSelected: Record<string, true>; // domain → checked; survives the ~2 s poll re-render
  captureGroupSelected: Record<string, true>; // registrable-domain family → checked, kept apart from member keys

  accessRules: AccessRule[];
}

export const LOG_CAP = 400; // app.js kept the last 400 lines

export function initStore(): Store {
  return {
    token: new URLSearchParams(location.search).get("token") || localStorage.getItem(TOKEN_KEY) || null,
    authed: false,
    gateError: "",
    page: "connection",
    connLive: "init",
    profiles: [],
    activeId: null,
    st: { state: "idle", status: "idle", peers: [] },
    stats: null,
    logLines: [],
    localSubnets: [],
    advertisedSubnets: [],
    exitEnabled: true,
    observeDns: false,
    dnsMode: "direct-doh",
    dohProvider: "cloudflare",
    fullTunnel: true, // full tunnel is the historical behavior — the default until /api/routing says otherwise
    exitDefault: "",
    exitGroups: [],
    exitRules: [],
    routingRev: 0,
    capturedDomains: [],
    captureSelected: {},
    captureGroupSelected: {},
    accessRules: [],
  };
}

export type Action =
  // auth / shell
  | { type: "set-token"; token: string }
  | { type: "auth-ok" }
  | { type: "auth-fail"; message: string } // enter() failed: token forgotten, gate shows the reason
  | { type: "gate"; message: string } // 401 mid-session: back to the gate, token kept (exactly vanilla's showGate("token rejected …"))
  | { type: "logout" }
  | { type: "clear-gate-error" }
  | { type: "page"; page: PageName }
  | { type: "conn-live"; live: boolean }
  // live state / stats / log
  | { type: "state-frame"; st: StateFrame }
  | { type: "peers"; peers: PeerInfo[] }
  | { type: "stats"; stats: StatsFrame }
  | { type: "logs-set"; text: string } // the initial /api/logs blob — NOT capped until the next line arrives, like app.js
  | { type: "log-line"; line: string }
  // profiles
  | { type: "profiles"; profiles: Profile[]; activeId: string | null }
  | { type: "active-id"; id: string | null }
  // routing settings
  | { type: "routing-settings"; settings: Pick<Store, "localSubnets" | "advertisedSubnets" | "exitEnabled" | "observeDns" | "dnsMode" | "dohProvider" | "fullTunnel" | "exitDefault" | "exitGroups" | "exitRules"> }
  | { type: "routing-patch"; patch: Partial<Pick<Store, "localSubnets" | "advertisedSubnets" | "exitEnabled" | "observeDns" | "dnsMode" | "dohProvider" | "fullTunnel">> }
  // exit-rules editor (working set — nothing persists until save)
  | { type: "add-exit-rule" } // "+ add rule": ungrouped row prefilled with the active pick
  | { type: "update-exit-rule"; i: number; patch: Partial<Pick<ExitRule, "pattern" | "gateway">> }
  | { type: "delete-exit-rule"; i: number }
  | { type: "add-group"; uid: string; name: string; gateway: string }
  | { type: "rename-group"; uid: string; to: string } // members follow the rename (refs are names, matched case-insensitively)
  | { type: "set-group-gateway"; uid: string; gateway: string }
  | { type: "delete-group"; uid: string } // demotes members to ungrouped rules keeping their effective gateway
  | { type: "add-rules"; rules: ExitRule[] } // group-header "+ pattern" and the capture section's "add selected to rules"
  // captured domains
  | { type: "captured-domains"; domains: CapturedDomain[] }
  | { type: "capture-toggle"; domain?: string; familyKey?: string; on: boolean }
  | { type: "capture-set-families"; keys: string[]; on: boolean }
  | { type: "capture-uncheck"; domains: string[]; familyKeys: string[] }
  | { type: "capture-clear" }
  // access rules
  | { type: "access-rules"; rules: AccessRule[] };

export function reducer(s: Store, a: Action): Store {
  switch (a.type) {
    case "set-token":
      return { ...s, token: a.token };
    case "auth-ok":
      return { ...s, authed: true, gateError: "", page: "connection", connLive: "init" }; // every (re)entry lands on the connection page
    case "auth-fail":
      return { ...s, token: null, authed: false, gateError: a.message };
    case "gate":
      return { ...s, authed: false, gateError: a.message };
    case "logout":
      return { ...s, token: null, authed: false, connLive: "init" }; // timers + SSE die in their effects; the gate error text is kept, exactly like vanilla's showGate() without an arg
    case "clear-gate-error":
      return { ...s, gateError: "" };
    case "page":
      return { ...s, page: a.page };
    case "conn-live":
      return { ...s, connLive: a.live ? "live" : "down" };

    case "state-frame":
      return { ...s, st: a.st };
    case "peers":
      return { ...s, st: { ...s.st, peers: a.peers } };
    case "stats":
      return { ...s, stats: a.stats };
    case "logs-set":
      return { ...s, logLines: a.text ? a.text.split("\n") : [] };
    case "log-line": {
      const lines = [...s.logLines, a.line];
      return { ...s, logLines: lines.length > LOG_CAP ? lines.slice(-LOG_CAP) : lines };
    }

    case "profiles":
      return { ...s, profiles: a.profiles, activeId: a.activeId, routingRev: s.routingRev + 1 }; // app.js's refreshProfiles re-rendered the routing page too
    case "active-id":
      return { ...s, activeId: a.id };

    case "routing-settings":
      return { ...s, ...a.settings, routingRev: s.routingRev + 1 };
    case "routing-patch":
      return { ...s, ...a.patch };

    case "add-exit-rule": {
      // Prefill with the active pick when there is one; else the default the old DOM select auto-showed for a fresh row
      // (first ENABLED option: the local sentinel where supported, otherwise the first mesh gateway) — see firstEnabledGw.
      const gw = s.st.activeGateway || firstEnabledGw(s.st.platform, s.st.gateways);
      return { ...s, exitRules: appendRulesToGroups(s.exitRules, s.exitGroups, [{ id: "", pattern: "", gateway: gw, group: null }]) };
    }
    case "update-exit-rule": {
      const exitRules = s.exitRules.map((r, i) => (i === a.i ? { ...r, ...a.patch } : r));
      return { ...s, exitRules };
    }
    case "delete-exit-rule":
      return { ...s, exitRules: s.exitRules.filter((_, i) => i !== a.i) }; // unsaved edit — no confirm, nothing persisted yet

    case "add-group":
      // empty for now — its block renders with no rows until patterns land in it
      return { ...s, exitGroups: [...s.exitGroups, { uid: a.uid, name: a.name, gateway: a.gateway }] };
    case "rename-group": {
      const g = s.exitGroups.find((x) => x.uid === a.uid);
      if (!g) return s;
      const from = g.name.toLowerCase();
      return {
        ...s,
        exitGroups: s.exitGroups.map((x) => (x.uid === a.uid ? { ...x, name: a.to } : x)),
        exitRules: s.exitRules.map((r) => ((r.group || "").toLowerCase() === from ? { ...r, group: a.to } : r)), // the rename carries its members along
      };
    }
    case "set-group-gateway":
      return { ...s, exitGroups: s.exitGroups.map((x) => (x.uid === a.uid ? { ...x, gateway: a.gateway } : x)) };
    case "delete-group": {
      const g = s.exitGroups.find((x) => x.uid === a.uid);
      if (!g) return s;
      const groups = s.exitGroups.filter((x) => x.uid !== a.uid);
      const rules = s.exitRules.map((r) => (r.group === g.name ? { ...r, gateway: g.gateway, group: null } : r)); // keep the effective gateway — only the membership goes away
      const canon = canonicalizeExitRules(rules, groups); // demoted rules move to the ungrouped section at the bottom
      return { ...s, exitGroups: canon.groups, exitRules: canon.rules };
    }
    case "add-rules":
      return { ...s, exitRules: appendRulesToGroups(s.exitRules, s.exitGroups, a.rules) };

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
  }
}
