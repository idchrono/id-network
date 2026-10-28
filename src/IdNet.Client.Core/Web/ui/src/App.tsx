// The app shell + the wiring that used to be app.js's bottom half: the token gate flow (enter/logout), the SSE
// connection (connectSse ported onto an effect — EventSource's native reconnect is the "reconnecting…" logic), the two
// polls (access rules every 10 s; captured domains every ~2 s while the Routing page is visible), and the shared thunks
// every page calls through the ClientContext. All pages stay mounted and switch via the .hidden class, exactly like the
// old DOM — so page-local drafts and the log buffer survive navigation. The store lives OUTSIDE React state (createStore):
// the context carries only stable members, and each page subscribes to its own slices via useStore — so a 1 Hz stats
// frame or a log line re-renders only the components that render it, not the whole shell. The open tab is mirrored into
// location.hash ("#/routing"), so a reload, a re-entry after a 401 and Back/Forward all keep or switch the tab.
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { createApi } from "./api";
import { ClientContext, type ClientCtx } from "./client";
import Gate from "./pages/Gate";
import ConnectionPage from "./pages/ConnectionPage";
import DnsPage from "./pages/DnsPage";
import RoutingPage from "./pages/RoutingPage";
import FirewallPage from "./pages/FirewallPage";
import StatisticsPage from "./pages/StatisticsPage";
import UpdatesPage from "./pages/UpdatesPage";
import DiagnosticsPage from "./pages/DiagnosticsPage";
import LogsPage from "./pages/LogsPage";
import Toasts, { useToasts } from "./components/Toasts";
import { ConfirmProvider } from "./components/Confirm";
import ReconnectBanner from "./components/ReconnectBanner";
import RestartOverlay from "./components/RestartOverlay";
import UnsavedDot from "./components/UnsavedDot";
import PageMenu from "@shared/responsive/PageMenu";
import { runReconnect } from "./reconnect";
import { isNativeMode, openEventStream } from "./transport";
import { StoreContext, TOKEN_KEY, createStore, initStore, logsSubFromHash, pageFromHash, pageHash, reducer, routingSubFromHash, shallowEqual, useStoreOf } from "./store";
import type {
  AccessRule,
  AppGroupDraft,
  CapturedDomain,
  ExitRule,
  PageName,
  PeerInfo,
  PortForward,
  ProfileListResponse,
  RoutingResponse,
  StateFrame,
  StatsFrame,
  WireAppGroup,
  WireExitRule,
} from "./types";
import {
  ALL_NODES,
  LOCAL_EXIT,
  canonicalizeExitRules,
  capturedFamilies,
  activeAppGroups,
  appGroupsEdited,
  isAppGroupsDirty,
  isTrafficDirty,
  nextUid,
  parseRouteMode,
  peerDefaultAction,
  trafficSavedMessage,
  wireAppGroups,
  wireExitNodes,
  type WireExitGroup,
} from "./utils";

const NAV: { page: PageName; label: string }[] = [
  { page: "connection", label: "Connection" },
  { page: "dns", label: "DNS" }, // plan web-ui-dns-updates-pages: DNS and Updates moved out of Connection onto their own tabs
  { page: "routing", label: "Routing" },
  { page: "firewall", label: "Firewall" },
  { page: "statistics", label: "Statistics" },
  { page: "updates", label: "Updates" },
  { page: "diagnostics", label: "Diagnostics" }, // plan diagnostics-doctor-page: the doctor checklist next to DNS/Updates
  { page: "logs", label: "Logs" },
];
const MENU_ITEMS = NAV.map((n) => ({ id: n.page, label: n.label, badge: n.page === "routing" ? <UnsavedDot /> : undefined })); // the compact ☰ menu's items (task 05)

export default function App() {
  const [store] = useState(() => createStore(reducer, initStore())); // created once — its identity never changes
  const { dispatch: d, getState } = store; // thunks read the LATEST store via getState() at every await point, like vanilla read its global `state`
  // The shell subscribes only to what it renders (+ the effect keys authed/page) — never to stats, logs or routing data.
  const s = useStoreOf(
    store,
    (x) => ({ authed: x.authed, gateError: x.gateError, page: x.page, routingSub: x.routingSub, logsSub: x.logsSub, connLive: x.connLive, appVersion: x.st.appVersion, serverVersion: x.st.serverVersion, trafficDirty: isTrafficDirty(x) }), // trafficDirty: a memoized boolean — flips, not every edit, re-render the shell
    shallowEqual,
  );
  const tokenRef = useRef<string | null>(getState().token); // twin of the store's token for api()'s Authorization header, set at the same moments (stays null in native mode → no header is ever sent)
  const native = isNativeMode(); // Android WebView shell: gate bypassed at store init, events over the JS bridge (transport.ts)

  const { toasts, toast, dismiss: dismissToast } = useToasts(); // toast is stable — sticky errors + dedup live in the hook

  const api = useMemo(
    () =>
      createApi(
        () => tokenRef.current,
        (message) => {
          if (getState().authed) d({ type: "gate", message }); // 401 mid-session → back to the gate (enter() failures report via auth-fail)
        },
      ),
    [getState, d],
  );

  // ---- thunks (app.js's async top-level functions, ported 1:1) --------------------------------

  const refreshProfiles = useCallback(async () => {
    const data = await api<ProfileListResponse>("/api/profiles");
    const profiles = data.profiles || [];
    const cur = getState().activeId;
    const valid = cur && profiles.some((p) => p.id === cur);
    // app.js: keep the current pick when it still exists, else the server's persisted selection, else the first profile
    let activeId = valid ? cur : ((data.activeId as string | null | undefined) ?? null);
    if (!activeId && profiles.length) activeId = profiles[0].id;
    d({ type: "profiles", profiles, activeId });
    return { profiles, activeId };
  }, [api, getState, d]);

  const refreshRoutingSettings = useCallback(async () => {
    try {
      const data = await api<RoutingResponse>("/api/routing");
      // [] on pre-groups files — the store omits an empty key; plan traffic-rules-switches: a group's switch, absent (older backend) = on
      const groups = ((data.exitNodes && data.exitNodes.groups) || []).map((g) => ({ uid: nextUid(), name: g.name, gateway: g.gateway, enabled: g.enabled !== false }));
      const rules = ((data.exitNodes && data.exitNodes.rules) || []).map((r) => ({ ...r, uid: nextUid() })); // a client-only row key — stripped again on save
      const canon = canonicalizeExitRules(rules, groups); // display order == match priority; dangling refs from a hand edit become ungrouped rows
      // plan traffic-rules-app-groups: the app groups are the app part's truth (the old flat list's GET mirror is ignored); [] when none,
      // a missing key (an older backend) reads as none; gateway "" = not chosen (a migrated group follows the Connection page target)
      const appGroups: AppGroupDraft[] = ((data.exitNodes && data.exitNodes.appGroups) || []).map((g) => ({ uid: nextUid(), name: g.name, gateway: g.gateway || "", apps: [...(g.apps || [])], enabled: g.enabled !== false }));
      d({
        type: "routing-settings",
        settings: {
          localSubnets: data.localSubnets || [],
          advertisedSubnets: data.advertisedSubnets || [], // plan exit-node-lan-access; [] on pre-feature files
          observeDns: data.observeDns === true, // missing key (pre-feature file) reads as off
          dnsMode: data.dnsMode || "system", // missing key (pre-move file) reads as the default
          dohProvider: data.dohProvider || "cloudflare",
          routeMode: parseRouteMode(data), // plan route-mode-selector: the stored/inferred mode; a backend without it falls back to fullTunnel (false = mesh)
          transport: data.transport === "tcp" ? "tcp" : "udp", // plan tcp-data-transport: missing key / unknown value reads as udp, like routing.json itself
          exitDefault: (data.exitNodes && data.exitNodes.default) || "",
          exitGroups: canon.groups,
          exitRules: canon.rules,
          appGroups,
          appRulesEnabled: data.appRulesEnabled !== false, // plan traffic-rules-switches: the section switches — a missing key (older backend) reads as on
          domainRulesEnabled: data.domainRulesEnabled !== false,
        },
      });
    } catch {
      /* idle / unreachable: keep what we have */
    }
  }, [api, d]);

  const refreshAccessRules = useCallback(async () => {
    try {
      const data = await api<{ rules?: AccessRule[] }>("/api/access-rules");
      d({ type: "access-rules", rules: data.rules || [] });
    } catch {
      /* silent — the poll must never toast */
    }
  }, [api, d]);

  const refreshPortForwards = useCallback(async () => {
    try {
      const data = await api<{ forwards?: PortForward[] }>("/api/port-forwards");
      d({ type: "port-forwards", forwards: data.forwards || [] });
    } catch {
      /* silent — like refreshAccessRules, the poll must never toast */
    }
  }, [api, d]);

  const refreshCapturedDomains = useCallback(async () => {
    try {
      const data = await api<{ domains?: CapturedDomain[] }>("/api/domains");
      d({ type: "captured-domains", domains: data.domains || [] }); // newest first — the server orders by last-seen desc
    } catch {
      /* idle / unreachable: keep what we have (empty when no session) */
    }
  }, [api, d]);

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
    const active = getState().activeId;
    if (!active) return;
    try {
      await api("/api/connect", { method: "POST", body: JSON.stringify({ profileId: active }) });
    } catch (e) {
      toast((e as Error).message, true);
    }
  }, [api, toast, getState]);

  // The reconnect banner's button: disconnect → wait for the drop → connect, ~20 s overall (see reconnect.ts).
  const reconnect = useCallback(() => runReconnect({ store, api, doConnect, toast }), [store, api, doConnect, toast]);

  const selectGateway = useCallback(
    async (nodeIdHex: string | null) => {
      try {
        // the server accepts the "local" sentinel without a gateway check (plan local-exit-node)
        const r = await api<{ appliesAtNextConnect?: boolean; message?: string } | null>("/api/gateway/select", { method: "POST", body: JSON.stringify({ nodeIdHex }) });
        if (r?.appliesAtNextConnect) {
          // plan full-tunnel-app-domain-rules: a host that bakes the VPN's shape at connect (Android) cannot switch this pick live — not an error
          toast(r.message || "this exit target applies at the next connect — reconnect to switch");
          return;
        }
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

  // The ONE save path of the Traffic rules sub-tab (plan traffic-rules-app-groups: its single Save bar — domain groups, rules and app
  // groups in ONE PUT /api/routing, validated atomically server-side: a 400 caused by any part writes nothing). "add selected to rules"
  // (the capture section) appends rows into the same editor and calls this, so there is no second save endpoint — and it saves pending
  // app edits with them. exitNodes.appGroups rides along ONLY when the app groups themselves changed, so a rules-only (or switch-only) save
  // never re-validates app groups the user did not touch. Plan traffic-rules-switches: each section switch (appRulesEnabled /
  // domainRulesEnabled, top level) rides along only when it differs from the snapshot (absent = keep), a group's switch through the wire
  // builders (enabled:false on an off group) — all in the SAME PUT, validated and written together. The toast reads the effective views
  // (activeAppGroups) before and after. dispatch is synchronous, so rows the caller just appended are already in getState() — no hand-off needed.
  const saveTrafficRules = useCallback(
    async (): Promise<boolean> => {
      const st = getState();
      const { groups, rules } = wireExitNodes(st.exitRules, st.exitGroups); // an explicit wire shape in table order — the client-only uid is never sent
      const appsEdited = appGroupsEdited(st);
      // A host that picks a node per app refuses an app group without a gateway (the server's 400) — say so before sending anything.
      const unchosen = appsEdited && st.st.platform?.appExitNodes === true ? st.appGroups.find((g) => !g.gateway) : undefined;
      if (unchosen) {
        toast(`app group “${unchosen.name.trim()}” needs an exit node or this device — pick one in its row, then save`, true);
        return false;
      }
      const exitNodes: { groups: WireExitGroup[]; rules: WireExitRule[]; appGroups?: WireAppGroup[] } = { groups, rules };
      if (appsEdited) exitNodes.appGroups = wireAppGroups(st.appGroups);
      const body: { exitNodes: typeof exitNodes; appRulesEnabled?: boolean; domainRulesEnabled?: boolean } = { exitNodes };
      if (st.appRulesEnabled !== (st.exitSaved.appRulesEnabled !== false)) body.appRulesEnabled = st.appRulesEnabled;
      if (st.domainRulesEnabled !== (st.exitSaved.domainRulesEnabled !== false)) body.domainRulesEnabled = st.domainRulesEnabled;
      try {
        // Plan route-mode-selector: no `default` (absent = kept) and no master switch — the unmatched-traffic target is written by
        // the Connection page's picker only, so nothing on this tab can leak into it through this save.
        await api("/api/routing", {
          method: "PUT",
          body: JSON.stringify(body),
        });
        const sentAppGroups = isAppGroupsDirty(st) ? activeAppGroups(st) : null; // the app part (groups or switch) changed — the toast speaks of it
        toast(trafficSavedMessage({ platform: st.st.platform, exitDefault: st.exitDefault, savedAppGroups: activeAppGroups(st.exitSaved), sentAppGroups }));
        await refreshRoutingSettings(); // re-fetch so new rows carry their minted ids (and the snapshot becomes the server truth)
        return true;
      } catch (e) {
        toast((e as Error).message, true); // the drafts stay as they are — nothing was written
        return false;
      }
    },
    [api, toast, refreshRoutingSettings, getState],
  );

  const addSelectedToRules = useCallback(
    async (target: { groupName: string }) => {
      // Group membership is mandatory now — the capture picker offers existing groups only, so a name that resolves to no group means there are none yet.
      const st0 = getState();
      if (!st0.exitGroups.some((g) => g.name === target.groupName)) { toast("create a group first", true); return; }
      // the picked group implies its own gateway — the separate picker for ungrouped targets is gone with that path
      const gateway = st0.exitGroups.find((g) => g.name === target.groupName)!.gateway;
      if (!gateway) { toast("the group has no exit-node yet — pick one in its row first", true); return; }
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
        toAdd.push({ uid: nextUid(), id: "", pattern, gateway, group: target.groupName }); // end of its block — table order stays == match priority; rows are always grouped now (the empty-name branch went with ungrouped rules)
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
      const ok = await saveTrafficRules(); // …and saved through its ONE path (hot-applied without reconnect) — pending app-group edits ride along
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
    [d, getState, saveTrafficRules, toast],
  );

  // The per-peer quick toggle keeps exactly one all-ports rule for the node: flip it in place, or normalize a
  // messy state (none / several wildcard rules) down to a single fresh rule. When the block comes only from an
  // all-nodes "*" rule the peer owns no wildcard — unblocking must materialize a per-peer allow exception instead.
  const togglePeerAccess = useCallback(
    async (nodeId: string) => {
      const st0 = getState();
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
    [api, toast, refreshAccessRules, getState],
  );

  const copyText = useCallback(
    async (text: string, what?: string) => {
      try {
        await navigator.clipboard.writeText(text);
        toast("copied: " + (what ?? text));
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
        toast(ok ? "copied: " + (what ?? text) : "cannot copy to clipboard", !ok);
      }
    },
    [toast],
  );

  // ---- token gate flow (app.js's enter/logout) --------------------------------------------------

  // Pull everything a signed-in session needs. Shared by enter() (desktop, after the token check) and the native
  // shell's auto-pass at mount — there is no token round-trip on Android, only this data load.
  const bootstrapSession = useCallback(async () => {
    const st = await api<StateFrame>("/api/state");
    d({ type: "state-frame", st });
    await refreshProfiles();
    d({ type: "auth-ok" }); // (re)entry keeps the current tab
    void api<{ lines?: string }>("/api/logs")
      .then((dd) => d({ type: "logs-set", text: dd.lines || "" }))
      .catch(() => {});
    void api<StatsFrame>("/api/stats")
      .then((dd) => d({ type: "stats", stats: dd }))
      .catch(() => {});
    void refreshRoutingSettings();
    void refreshAccessRules();
    void refreshPortForwards();
    // the access-rules poll + SSE start in their effects keyed on authed
  }, [api, d, refreshProfiles, refreshRoutingSettings, refreshAccessRules, refreshPortForwards]);

  const enter = useCallback(
    async (token: string) => {
      localStorage.setItem(TOKEN_KEY, token);
      tokenRef.current = token;
      d({ type: "set-token", token });
      history.replaceState(null, "", location.pathname + location.hash); // the ?token= query param is single-use — don't leave it in the URL bar (the #/tab stays)
      try {
        await bootstrapSession();
      } catch (e) {
        localStorage.removeItem(TOKEN_KEY);
        tokenRef.current = null;
        d({ type: "auth-fail", message: (e as Error)?.message || "cannot reach the client" });
      }
    },
    [bootstrapSession, d],
  );

  const logout = useCallback(() => {
    localStorage.removeItem(TOKEN_KEY);
    tokenRef.current = null;
    d({ type: "logout" }); // SSE + polls die in their effect cleanups
  }, [d]);

  const onGateSubmit = useCallback(
    (token: string) => {
      d({ type: "clear-gate-error" });
      void enter(token);
    },
    [d, enter],
  );

  // A token from the ?token= param or localStorage signs in on load, like app.js's last two lines. In native mode there
  // is no token at all: authed starts true (store init) and this same hook loads the session data; a failure means the
  // in-process host itself is broken, so it surfaces as an auth-fail message instead of a retry loop.
  useEffect(() => {
    if (isNativeMode()) void bootstrapSession().catch((e) => d({ type: "auth-fail", message: (e as Error)?.message || "cannot reach the client" }));
    else if (tokenRef.current) void enter(tokenRef.current);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  // Toasts the shell hands over from OUTSIDE the page load: the document-start __IDNET_STARTUP_TOAST__ var on cold
  // starts (JoinActivity deep link), and "idnet-shell-message" DOM events when a live shell instance is re-entered.
  // The event detail is a plain string or { message, refreshProfiles } — importing through a deep link while the app
  // runs changes profiles.json natively, so the page must refetch what its own thunks own.
  useEffect(() => {
    const w = window as unknown as { __IDNET_STARTUP_TOAST__?: string };
    const msg = w.__IDNET_STARTUP_TOAST__;
    if (msg) {
      delete w.__IDNET_STARTUP_TOAST__;
      console.log("idnet-native startup toast consumed at mount"); // the shell's console mirror is the device evidence channel
      toast(msg);
    }
    const onShellMessage = (e: Event) => {
      const d = (e as CustomEvent<unknown>).detail as string | { message?: string; refreshProfiles?: boolean } | undefined;
      const text = typeof d === "string" ? d : d?.message;
      if (text) toast(text);
      if (typeof d === "object" && d?.refreshProfiles) void refreshProfiles().catch(() => {});
    };
    window.addEventListener("idnet-shell-message", onShellMessage);
    return () => window.removeEventListener("idnet-shell-message", onShellMessage);
  }, [toast, refreshProfiles]);

  // ---- tab (+ Routing sub-tab) <-> location.hash ---------------------------------------------------
  // A tab switch writes "#/<page>" (or "#/routing/<sub>") as a new history entry, so Back returns to the previous view;
  // the very first write replaces instead, so a bare URL doesn't leave a hash-less entry behind. The default sub keeps
  // the bare "#/routing" form — rules never rewrites it into "#/routing/rules".
  useEffect(() => {
    const h = pageHash(s.page, s.routingSub, s.logsSub);
    // A "?…" tail is the console's committed query on this exact view — leave such a hash alone (never strip a live
    // search); every other mismatch writes the canonical form.
    if (location.hash === h || location.hash.split("?")[0] === h) return;
    // Another spelling of THIS view (a retired "#/routing/apps" bookmark — plan traffic-rules-app-groups —, an explicit
    // "#/routing/rules") is rewritten in place: a push would leave a dead Back step landing on the same view.
    const parsed = pageFromHash(location.hash);
    const sameView = parsed !== null && pageHash(parsed, routingSubFromHash(location.hash), logsSubFromHash(location.hash)) === h;
    if (parsed && !sameView) location.hash = h;
    else history.replaceState(null, "", location.pathname + location.search + h);
  }, [s.page, s.routingSub, s.logsSub]);

  // Back/Forward (or a hand-edited hash) switches the tab and Routing's or Logs' sub-tab; an unknown hash — including an
  // unknown sub — falls back to connection like any other unknown page.
  useEffect(() => {
    const onHash = () => d({ type: "page", page: pageFromHash(location.hash) ?? "connection", routingSub: routingSubFromHash(location.hash), logsSub: logsSubFromHash(location.hash) });
    window.addEventListener("hashchange", onHash);
    return () => window.removeEventListener("hashchange", onHash);
  }, [d]);

  // ---- SSE (app.js's connectSse; EventSource's native auto-reconnect IS the retry logic) --------
  // openEventStream picks the transport by environment: real EventSource on desktop (untouched behavior), the JS bridge
  // in the native shell where intercepted streams cannot deliver frames incrementally (transport.ts + task-04 findings).
  useEffect(() => {
    if (!s.authed) return;
    const es = openEventStream(isNativeMode() ? "/api/events" : "/api/events?token=" + encodeURIComponent(tokenRef.current || ""));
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
    es.addEventListener("log", (e) => {
      // the frame is additive: `line` always, `level` + `tsUtc` when the entry carries them (plan file-logging-incident-analysis)
      const f = JSON.parse((e as MessageEvent).data);
      d({ type: "log-line", line: f.line, tsUtc: typeof f.tsUtc === "string" ? f.tsUtc : null, level: f.level === "debug" || f.level === "info" || f.level === "warn" || f.level === "error" ? f.level : null });
    });
    es.addEventListener("update", () => d({ type: "update-changed" })); // plan update-push-on-publish: offer/error/reset landed — UpdatesCard refetches /api/update now instead of waiting for its 10 s poll
    es.addEventListener("diag-progress", (e) => {
      // one doctor check reached a terminal status (plan diagnostics-doctor-page task 08): the frame is the tiny {checkId,status};
      // it marks a run active wherever it started and flips the Diagnostics page's rows live. Unknown statuses are ignored.
      const f = JSON.parse((e as MessageEvent).data);
      if (typeof f?.checkId === "string" && (f.status === "pass" || f.status === "warn" || f.status === "fail" || f.status === "skip"))
        d({ type: "diag-progress", checkId: f.checkId, status: f.status });
    });
    es.onopen = () => d({ type: "conn-live", live: true });
    es.onerror = () => d({ type: "conn-live", live: false });
    return () => es.close();
  }, [s.authed, api, d]);

  // Access rules can change out-of-band (the CLI edits the same file) — keep the view fresh (app.js's 10 s poll).
  useEffect(() => {
    if (!s.authed) return;
    const t = setInterval(() => void refreshAccessRules(), 10000);
    return () => clearInterval(t);
  }, [s.authed, refreshAccessRules]);

  // The capture table polls only while its sub-tab is visible (plan exit-node-domain-capture) — ~every 2 s. Routing's
  // Rules/DNS tabs don't render the table, so they no longer pay for it; drafts survive in the mounted component either way.
  useEffect(() => {
    if (!s.authed || s.page !== "routing" || s.routingSub !== "capture") return;
    void refreshCapturedDomains();
    const t = setInterval(() => void refreshCapturedDomains(), 2000);
    return () => clearInterval(t);
  }, [s.authed, s.page, s.routingSub, refreshCapturedDomains]);

  // Built only from stable members (the store's methods, the api/toast singletons, thunks whose deps are all stable) — the
  // value never changes after mount, so no context consumer re-renders through it.
  const ctx = useMemo<ClientCtx>(
    () => ({
      d,
      getState,
      api,
      toast,
      refreshProfiles,
      refreshRoutingSettings,
      refreshAccessRules,
      refreshPortForwards,
      refreshCapturedDomains,
      pushSelection,
      doConnect,
      reconnect,
      selectGateway,
      saveTrafficRules,
      addSelectedToRules,
      togglePeerAccess,
      copyText,
    }),
    [
      d,
      getState,
      api,
      toast,
      refreshProfiles,
      refreshRoutingSettings,
      refreshAccessRules,
      refreshPortForwards,
      refreshCapturedDomains,
      pushSelection,
      doConnect,
      reconnect,
      selectGateway,
      saveTrafficRules,
      addSelectedToRules,
      togglePeerAccess,
      copyText,
    ],
  );

  const version = "v" + (s.appVersion || "?") + (s.serverVersion ? " · server v" + s.serverVersion : ""); // #ver in medium/wide, the ☰ menu footer in compact

  return (
    <StoreContext.Provider value={store}>
      <ClientContext.Provider value={ctx}>
        <ConfirmProvider>
          {!s.authed && <Gate error={s.gateError} onSubmit={onGateSubmit} />}
          {s.authed && (
            <div id="app">
              <header>
                <PageMenu
                  items={MENU_ITEMS}
                  current={s.page}
                  onSelect={(p) => d({ type: "page", page: p as PageName })}
                  dirty={s.trafficDirty && s.page !== "routing"} // on Routing itself the Traffic rules bar shows the state; the dot warns from elsewhere
                  footer={
                    <>
                      <span>{version}</span>
                      {!native && (
                        <button className="ghost" title="forget the token and sign in again" onClick={logout}>
                          change token
                        </button>
                      )}
                    </>
                  }
                />
                <h1>
                  idnet <span className="dim">client</span>
                </h1>
                <div className="header-right">
                  <span id="conn" className={"conn" + (s.connLive === "live" ? " ok" : s.connLive === "down" ? " bad" : "")}>
                    {s.connLive === "live" ? "live" : s.connLive === "down" ? "reconnecting…" : ""}
                  </span>
                  <span id="ver" className="dim">
                    {version}
                  </span>
                  {!native && (
                    <button id="logout" className="ghost" title="forget the token and sign in again" onClick={logout}>
                      change token
                    </button>
                  )}
                </div>
              </header>

              <nav id="navbar">
                {NAV.map((n) => (
                  <button
                    key={n.page}
                    data-page={n.page}
                    className={s.page === n.page ? "active" : undefined}
                    aria-current={s.page === n.page ? "page" : undefined}
                    onClick={() => d({ type: "page", page: n.page })}
                  >
                    {n.label}
                    {n.page === "routing" && <UnsavedDot />}
                  </button>
                ))}
              </nav>

              <ReconnectBanner />

              <ConnectionPage hidden={s.page !== "connection"} />
              <DnsPage hidden={s.page !== "dns"} />
              <RoutingPage hidden={s.page !== "routing"} />
              <FirewallPage hidden={s.page !== "firewall"} />
              <StatisticsPage hidden={s.page !== "statistics"} />
              <UpdatesPage hidden={s.page !== "updates"} />
              <DiagnosticsPage hidden={s.page !== "diagnostics"} />
              <LogsPage hidden={s.page !== "logs"} />

              <Toasts toasts={toasts} onDismiss={dismissToast} />
              <RestartOverlay />
            </div>
          )}
        </ConfirmProvider>
      </ClientContext.Provider>
    </StoreContext.Provider>
  );
}
