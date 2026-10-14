// The app shell + the wiring that used to be app.js's bottom half: the token gate flow (enter/logout), the SSE
// connection (connectSse ported onto an effect — EventSource's native reconnect is the "reconnecting…" logic), the two
// polls (access rules every 10 s; captured domains every ~2 s while the Routing page is visible), and the shared thunks
// every page calls through the ClientContext. All pages stay mounted and switch via the .hidden class, exactly like the
// old DOM — so page-local drafts and the log buffer survive navigation.
import { useCallback, useEffect, useMemo, useReducer, useRef, useState } from "react";
import { createApi } from "./api";
import { ClientContext, type ClientCtx } from "./client";
import Gate from "./pages/Gate";
import ConnectionPage from "./pages/ConnectionPage";
import RoutingPage from "./pages/RoutingPage";
import FirewallPage from "./pages/FirewallPage";
import StatisticsPage from "./pages/StatisticsPage";
import LogsPage from "./pages/LogsPage";
import Toasts, { type ToastItem } from "./components/Toasts";
import { TOKEN_KEY, initStore, reducer } from "./store";
import type {
  AccessRule,
  CapturedDomain,
  ExitRule,
  PageName,
  PeerInfo,
  ProfileListResponse,
  RoutingResponse,
  StateFrame,
  StatsFrame,
} from "./types";
import { ALL_NODES, LOCAL_EXIT, appendRulesToGroups, canonicalizeExitRules, capturedFamilies, firstEnabledGw, nextUid, peerDefaultAction } from "./utils";

let toastId = 0;

const NAV: { page: PageName; label: string }[] = [
  { page: "connection", label: "Connection" },
  { page: "routing", label: "Routing" },
  { page: "firewall", label: "Firewall" },
  { page: "statistics", label: "Statistics" },
  { page: "logs", label: "Logs" },
];

export default function App() {
  const [s, d] = useReducer(reducer, undefined, initStore);
  const sRef = useRef(s);
  sRef.current = s; // thunks read the LATEST store at every await point, like vanilla read its global `state`
  const tokenRef = useRef<string | null>(s.token); // synchronous twin of s.token for api()'s Authorization header (dispatches are async)

  const [toasts, setToasts] = useState<ToastItem[]>([]);
  const toast = useCallback((msg: string, isErr?: boolean) => {
    const id = ++toastId;
    setToasts((t) => [...t, { id, msg, isErr: !!isErr }]);
    setTimeout(() => setToasts((t) => t.filter((x) => x.id !== id)), 4200);
  }, []);

  const api = useMemo(
    () =>
      createApi(
        () => tokenRef.current,
        (message) => {
          if (sRef.current.authed) d({ type: "gate", message }); // 401 mid-session → back to the gate (enter() failures report via auth-fail)
        },
      ),
    [],
  );

  // ---- thunks (app.js's async top-level functions, ported 1:1) --------------------------------

  const refreshProfiles = useCallback(async () => {
    const data = await api<ProfileListResponse>("/api/profiles");
    const profiles = data.profiles || [];
    const cur = sRef.current.activeId;
    const valid = cur && profiles.some((p) => p.id === cur);
    // app.js: keep the current pick when it still exists, else the server's persisted selection, else the first profile
    let activeId = valid ? cur : ((data.activeId as string | null | undefined) ?? null);
    if (!activeId && profiles.length) activeId = profiles[0].id;
    d({ type: "profiles", profiles, activeId });
    return { profiles, activeId };
  }, [api]);

  const refreshRoutingSettings = useCallback(async () => {
    try {
      const data = await api<RoutingResponse>("/api/routing");
      const groups = ((data.exitNodes && data.exitNodes.groups) || []).map((g) => ({ uid: nextUid(), name: g.name, gateway: g.gateway })); // [] on pre-groups files — the store omits an empty key
      const canon = canonicalizeExitRules((data.exitNodes && data.exitNodes.rules) || [], groups); // display order == match priority; dangling refs from a hand edit become ungrouped rows
      d({
        type: "routing-settings",
        settings: {
          localSubnets: data.localSubnets || [],
          advertisedSubnets: data.advertisedSubnets || [], // plan exit-node-lan-access; [] on pre-feature files
          exitEnabled: data.exitRulesEnabled !== false, // missing key (old file) reads as on, like the store does
          observeDns: data.observeDns === true, // missing key (pre-feature file) reads as off
          dnsMode: data.dnsMode || "direct-doh", // missing key (pre-move file) reads as the default
          dohProvider: data.dohProvider || "cloudflare",
          fullTunnel: data.fullTunnel !== false, // plan mesh-only-mode: missing key (pre-feature file) reads as ON — exactly the historical behavior
          exitDefault: (data.exitNodes && data.exitNodes.default) || "",
          exitGroups: canon.groups,
          exitRules: canon.rules,
        },
      });
    } catch {
      /* idle / unreachable: keep what we have */
    }
  }, [api]);

  const refreshAccessRules = useCallback(async () => {
    try {
      const data = await api<{ rules?: AccessRule[] }>("/api/access-rules");
      d({ type: "access-rules", rules: data.rules || [] });
    } catch {
      /* silent — the poll must never toast */
    }
  }, [api]);

  const refreshCapturedDomains = useCallback(async () => {
    try {
      const data = await api<{ domains?: CapturedDomain[] }>("/api/domains");
      d({ type: "captured-domains", domains: data.domains || [] }); // newest first — the server orders by last-seen desc
    } catch {
      /* idle / unreachable: keep what we have (empty when no session) */
    }
  }, [api]);

  // Persist the selection so a reopened window restores it. Fire-and-forget: a failure just means the client couldn't
  // persist it (it toasts), the local state stays what the user picked.
  const pushSelection = useCallback(
    (profileId: string | null) => {
      api("/api/selection", { method: "POST", body: JSON.stringify({ profileId }) }).catch((e) =>
        toast((e as Error).message, true),
      );
    },
    [api, toast],
  );

  const doConnect = useCallback(async () => {
    const active = sRef.current.activeId;
    if (!active) return;
    try {
      await api("/api/connect", { method: "POST", body: JSON.stringify({ profileId: active }) });
    } catch (e) {
      toast((e as Error).message, true);
    }
  }, [api, toast]);

  const selectGateway = useCallback(
    async (nodeIdHex: string | null) => {
      try {
        // the server accepts the "local" sentinel without a gateway check (plan local-exit-node)
        await api("/api/gateway/select", { method: "POST", body: JSON.stringify({ nodeIdHex }) });
        toast(
          nodeIdHex === LOCAL_EXIT
            ? "local exit node selected — this device's own internet"
            : nodeIdHex
              ? "exit-node selected"
              : "exit-node preference cleared",
        );
      } catch (err) {
        toast((err as Error).message, true);
      }
    },
    [api, toast],
  );

  // The ONE save path for the rules table (PUT /api/routing, hot-applied without reconnect). "add selected to rules"
  // (the capture section) appends rows into the same editor and calls this, so there is no second save endpoint.
  // `extraRules` covers the capture flow: rows dispatched in the same tick are not in sRef yet, so the caller passes
  // the rules it just appended (the reducer computes the identical array via the same pure helper).
  const saveExitNodes = useCallback(
    async (extraRules?: ExitRule[]): Promise<boolean> => {
      const st = sRef.current;
      const exitRules = extraRules ? appendRulesToGroups(st.exitRules, st.exitGroups, extraRules) : st.exitRules;
      const groups = st.exitGroups.map((g) => ({ name: g.name.trim(), gateway: g.gateway }));
      const nameToGw = new Map<string, { name: string; gateway: string }>(); // first header wins for resolution — duplicate names are rejected by the store with a message anyway
      for (const g of groups) if (!nameToGw.has(g.name.toLowerCase())) nameToGw.set(g.name.toLowerCase(), g);
      const rules = exitRules.map((r) => {
        const ref = nameToGw.get(String(r.group || "").toLowerCase());
        return {
          id: r.id || "", // new rows carry no id — the store mints one on save
          pattern: r.pattern.trim(),
          gateway: ref ? ref.gateway : (r.gateway ?? ""), // grouped members inherit the group's pick; ungrouped rows keep their own
          group: ref ? ref.name : null,
        };
      });
      try {
        // the default is stored from the Connection page's pick — not editable on the Routing page
        await api("/api/routing", {
          method: "PUT",
          body: JSON.stringify({ exitRulesEnabled: st.exitEnabled, exitNodes: { default: st.st.activeGateway || st.exitDefault || null, groups, rules } }),
        });
        toast("exit-node routing saved — applies to the live session without reconnect");
        await refreshRoutingSettings(); // re-fetch so new rows carry their minted ids
        return true;
      } catch (e) {
        toast((e as Error).message, true);
        return false;
      }
    },
    [api, toast, refreshRoutingSettings],
  );

  const addSelectedToRules = useCallback(
    async (target: { groupName: string; gateway: string }) => {
      const st0 = sRef.current;
      const targetGroup = st0.exitGroups.find((g) => g.name === target.groupName); // "" = ungrouped rules for the picked gateway, exactly like before groups
      const gateway = targetGroup ? targetGroup.gateway : target.gateway || firstEnabledGw(st0.st.platform, st0.st.gateways);
      if (!gateway) {
        toast(targetGroup ? "the group has no exit-node yet — pick one in its row first" : "pick a gateway for the new rules first", true);
        return;
      }
      const families = capturedFamilies(st0.capturedDomains).filter((fam) => st0.captureGroupSelected[fam.key]); // everything selected, not just what the current filter shows
      const chosen = st0.capturedDomains.filter((dd) => st0.captureSelected[dd.domain]);
      if (families.length + chosen.length === 0) {
        toast("select at least one captured domain or family first", true);
        return;
      }

      const existing = new Set(st0.exitRules.map((r) => r.pattern));
      const familyKeys = new Set(families.map((fam) => fam.key));
      let added = 0;
      let skipped = 0;
      const toAdd: ExitRule[] = [];
      const add = (pattern: string) => {
        // every pattern comes from the ONE shared generator — exactly what lands in routing.json
        if (existing.has(pattern)) {
          skipped++; // already ruled: re-clicking is idempotent, like add-from-capture on the CLI
          return;
        }
        toAdd.push({ id: "", pattern, gateway, group: targetGroup ? target.groupName : null }); // end of its block — table order stays == match priority
        existing.add(pattern);
        added++;
      };
      for (const fam of families) add(fam.pattern); // ONE parent-domain rule covers the family's whole subdomain tree
      for (const dd of chosen) if (familyKeys.has(dd.domainGroup)) skipped++; else add(dd.suggestedPattern); // a member of a checked family is covered by its family rule
      if (added === 0) {
        toast(`all ${skipped} selected item(s) already have a rule — nothing to add`);
        return;
      }

      d({ type: "add-rules", rules: toAdd }); // the rows are now in the EXISTING editor…
      const ok = await saveExitNodes(toAdd); // …and saved through its ONE path (hot-applied without reconnect)
      if (!ok) return; // keep the selection for a retry — nothing was persisted

      // they are rules now: uncheck on the next render — the family AND every member it covers
      const famKeys: string[] = [];
      const doms: string[] = [];
      for (const fam of families) {
        famKeys.push(fam.key);
        for (const m of fam.members) doms.push(m.domain);
      }
      for (const dd of chosen) doms.push(dd.domain);
      d({ type: "capture-uncheck", domains: doms, familyKeys: famKeys });
      toast(`added ${added} rule(s)${skipped ? `, skipped ${skipped} already covered` : ""}`);
    },
    [d, saveExitNodes, toast],
  );

  // The per-peer quick toggle keeps exactly one all-ports rule for the node: flip it in place, or normalize a
  // messy state (none / several wildcard rules) down to a single fresh rule. When the block comes only from an
  // all-nodes "*" rule the peer owns no wildcard — unblocking must materialize a per-peer allow exception instead.
  const togglePeerAccess = useCallback(
    async (nodeId: string) => {
      const st0 = sRef.current;
      const eff = peerDefaultAction(st0.accessRules, nodeId);
      const want = eff === "block" ? "allow" : "block";
      try {
        const wildcards = st0.accessRules.filter((r) => r.nodeId.toLowerCase() === nodeId.toLowerCase() && !(r.ports && r.ports.length));
        if (wildcards.length === 1) {
          await api("/api/access-rules/" + encodeURIComponent(wildcards[0].id), { method: "PUT", body: JSON.stringify({ action: want }) });
        } else {
          for (const r of wildcards) await api("/api/access-rules/" + encodeURIComponent(r.id), { method: "DELETE" }).catch(() => {});
          // allow is the default — materialize a rule when blocking, or when unblocking under an all-nodes "*" wildcard that still decides this peer
          const starStillBlocks = want === "allow" && st0.accessRules.some((r) => String(r.nodeId || "").trim() === ALL_NODES && !(r.ports && r.ports.length) && r.action === "block"); // Block wins ties among "*" wildcards, so any block decides
          if (want === "block" || starStillBlocks)
            await api("/api/access-rules", { method: "POST", body: JSON.stringify({ nodeId, action: want }) }); // the allow POST is the per-peer exception under a "*" block
        }
        await refreshAccessRules();
        toast(want === "block" ? "peer blocked (direct traffic)" : "peer unblocked");
      } catch (e) {
        toast((e as Error).message, true);
      }
    },
    [api, toast, refreshAccessRules],
  );

  const copyText = useCallback(
    async (text: string) => {
      try {
        await navigator.clipboard.writeText(text);
        toast("copied: " + text);
      } catch {
        const ta = document.createElement("textarea");
        ta.value = text;
        document.body.appendChild(ta);
        ta.select();
        let ok = false;
        try {
          ok = document.execCommand("copy");
        } catch {
          /* older browsers */
        }
        ta.remove();
        toast(ok ? "copied: " + text : "cannot copy to clipboard", !ok);
      }
    },
    [toast],
  );

  // ---- token gate flow (app.js's enter/logout) --------------------------------------------------

  const enter = useCallback(
    async (token: string) => {
      localStorage.setItem(TOKEN_KEY, token);
      tokenRef.current = token;
      d({ type: "set-token", token });
      history.replaceState(null, "", location.pathname); // the ?token= query param is single-use — don't leave it in the URL bar
      try {
        const st = await api<StateFrame>("/api/state");
        d({ type: "state-frame", st });
        await refreshProfiles();
        d({ type: "auth-ok" }); // every (re)entry lands on the connection page
        void api<{ lines?: string }>("/api/logs")
          .then((dd) => d({ type: "logs-set", text: dd.lines || "" }))
          .catch(() => {});
        void api<StatsFrame>("/api/stats")
          .then((dd) => d({ type: "stats", stats: dd }))
          .catch(() => {});
        void refreshRoutingSettings();
        void refreshAccessRules();
        // the access-rules poll + SSE start in their effects keyed on authed
      } catch (e) {
        localStorage.removeItem(TOKEN_KEY);
        tokenRef.current = null;
        d({ type: "auth-fail", message: (e as Error)?.message || "cannot reach the client" });
      }
    },
    [api, refreshProfiles, refreshRoutingSettings, refreshAccessRules],
  );

  const logout = useCallback(() => {
    localStorage.removeItem(TOKEN_KEY);
    tokenRef.current = null;
    d({ type: "logout" }); // SSE + polls die in their effect cleanups
  }, []);

  const onGateSubmit = useCallback(
    (token: string) => {
      d({ type: "clear-gate-error" });
      void enter(token);
    },
    [enter],
  );

  // A token from the ?token= param or localStorage signs in on load, like app.js's last two lines.
  useEffect(() => {
    if (tokenRef.current) void enter(tokenRef.current);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  // ---- SSE (app.js's connectSse; EventSource's native auto-reconnect IS the retry logic) --------
  useEffect(() => {
    if (!s.authed) return;
    const es = new EventSource("/api/events?token=" + encodeURIComponent(tokenRef.current || ""));
    es.addEventListener("state", (e) => {
      d({ type: "state-frame", st: JSON.parse((e as MessageEvent).data) });
      api<StatsFrame>("/api/stats")
        .then((dd) => d({ type: "stats", stats: dd }))
        .catch(() => {}); // transitions (connect/disconnect) re-baseline the stats card
    });
    es.addEventListener("stats", (e) => d({ type: "stats", stats: JSON.parse((e as MessageEvent).data) })); // 1 Hz while a session is live
    es.addEventListener("peers", (e) => {
      // peers list changed — the frame carries the fresh list directly
      const peers: PeerInfo[] = JSON.parse((e as MessageEvent).data).peers || [];
      d({ type: "peers", peers });
    });
    es.addEventListener("presence", () => {
      // kept for log/summary consumers; also re-baselines connection + gateway panels
      api<StateFrame>("/api/state")
        .then((dd) => d({ type: "state-frame", st: dd }))
        .catch(() => {});
    });
    es.addEventListener("log", (e) => d({ type: "log-line", line: JSON.parse((e as MessageEvent).data).line }));
    es.onopen = () => d({ type: "conn-live", live: true });
    es.onerror = () => d({ type: "conn-live", live: false });
    return () => es.close();
  }, [s.authed, api]);

  // Access rules can change out-of-band (the CLI edits the same file) — keep the view fresh (app.js's 10 s poll).
  useEffect(() => {
    if (!s.authed) return;
    const t = setInterval(() => void refreshAccessRules(), 10000);
    return () => clearInterval(t);
  }, [s.authed, refreshAccessRules]);

  // The capture table polls only while its page is visible (plan exit-node-domain-capture) — ~every 2 s.
  useEffect(() => {
    if (!s.authed || s.page !== "routing") return;
    void refreshCapturedDomains();
    const t = setInterval(() => void refreshCapturedDomains(), 2000);
    return () => clearInterval(t);
  }, [s.authed, s.page, refreshCapturedDomains]);

  const ctx = useMemo<ClientCtx>(
    () => ({
      s,
      d,
      api,
      toast,
      refreshProfiles,
      refreshRoutingSettings,
      refreshAccessRules,
      refreshCapturedDomains,
      pushSelection,
      doConnect,
      selectGateway,
      saveExitNodes: () => saveExitNodes(),
      addSelectedToRules,
      togglePeerAccess,
      copyText,
    }),
    [
      s,
      api,
      toast,
      refreshProfiles,
      refreshRoutingSettings,
      refreshAccessRules,
      refreshCapturedDomains,
      pushSelection,
      doConnect,
      selectGateway,
      saveExitNodes,
      addSelectedToRules,
      togglePeerAccess,
      copyText,
    ],
  );

  return (
    <ClientContext.Provider value={ctx}>
      {!s.authed && <Gate error={s.gateError} onSubmit={onGateSubmit} />}
      {s.authed && (
        <div id="app">
          <header>
            <h1>
              idnet <span className="dim">client</span>
            </h1>
            <div className="header-right">
              <span id="conn" className={"conn" + (s.connLive === "live" ? " ok" : s.connLive === "down" ? " bad" : "")}>
                {s.connLive === "live" ? "live" : s.connLive === "down" ? "reconnecting…" : ""}
              </span>
              <span id="ver" className="dim">
                {"v" + (s.st.appVersion || "?") + (s.st.serverVersion ? " · server v" + s.st.serverVersion : "")}
              </span>
              <button id="logout" className="ghost" title="forget the token and sign in again" onClick={logout}>
                change token
              </button>
            </div>
          </header>

          <nav id="navbar">
            {NAV.map((n) => (
              <button
                key={n.page}
                data-page={n.page}
                className={s.page === n.page ? "active" : undefined}
                onClick={() => d({ type: "page", page: n.page })}
              >
                {n.label}
              </button>
            ))}
          </nav>

          <ConnectionPage hidden={s.page !== "connection"} />
          <RoutingPage hidden={s.page !== "routing"} />
          <FirewallPage hidden={s.page !== "firewall"} />
          <StatisticsPage hidden={s.page !== "statistics"} />
          <LogsPage hidden={s.page !== "logs"} />

          <Toasts toasts={toasts} />
        </div>
      )}
    </ClientContext.Provider>
  );
}
