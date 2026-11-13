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
import { ClientContext, useClient, type ClientCtx } from "./client";
import ConnectionPage from "./pages/ConnectionPage";
import ProfilesPage from "./pages/ProfilesPage";
import DnsPage from "./pages/DnsPage";
import RoutingPage from "./pages/RoutingPage";
import FirewallPage from "./pages/FirewallPage";
import DiagnosticsPage from "./pages/DiagnosticsPage";
import UnsavedDot, { DnsUnsavedDot } from "./components/UnsavedDot";
import { AppHeader, Banner, Button, ConfirmProvider, copyText as copyToClipboard, ModalFooter, NavBar, Overlay, Toasts, TokenGate, type NavBarItem, useToasts } from "@idnet/ui";
import { runReconnect } from "./reconnect";
import { isNativeMode, openEventStream } from "./transport";
import { StoreContext, TOKEN_KEY, createStore, diagSubFromHash, initStore, pageFromHash, pageHash, reducer, routingSubFromHash, shallowEqual, useStore, useStoreOf, type RoutingSettings } from "./store";
import type {
  AccessRule,
  AppAssignment,
  CapturedDomain,
  ExitRule,
  InternetFilterBlock,
  InternetFilterMode,
  PageName,
  PeerInfo,
  PortForward,
  ProfileListResponse,
  RoutingResponse,
  StateFrame,
  StatsFrame,
  SystemDnsServer,
} from "./types";
import {
  ALL_NODES,
  LOCAL_EXIT,
  appendRulesBySection,
  capturedFamilies,
  activeAppSections,
  appsEdited,
  appOffEdited,
  canonicalizeRules,
  domainOffEdited,
  domainSectionIds,
  isAnyRoutingDraftDirty,
  isAppsPartDirty,
  nextUid,
  peerDefaultAction,
  trafficSavedMessage,
  wireApps,
  wireRules,
  RECONNECT_REASON_LABEL,
  reconnectReasons,
} from "./utils";

// ONE items array feeds both NavBar representations (plan #60): the strip buttons get the data-page hook, the compact ☰ sheet renders
// label + badge and never the attrs. Plan #144 rebuilt the shell into six first-level views — Connection, Profiles, DNS,
// Traffic, Devices, Diagnostics — keeping the routing/firewall ids for deep links. The unsaved-changes dots ride their
// cards' page: DNS carries the DNS draft dot, Traffic the routing drafts' dot — in both forms. Each badge is its own store
// subscriber (UnsavedDot / DnsUnsavedDot), so the shell and its selectors never touch those slices.
const NAV: NavBarItem[] = [
  { id: "connection", label: "Connection" }, // plan #124: the DNS and Updates cards moved back onto Connection — their badges warn from every page
  { id: "profiles", label: "Profiles" }, // plan #144: management only; the active profile is picked on Connection
  { id: "dns", label: "DNS", badge: <DnsUnsavedDot /> }, // plan #144: the DNS form moved off Connection; its draft badge follows
  { id: "routing", label: "Traffic", badge: <UnsavedDot /> }, // the traffic rules + Local subnets drafts (plan #74/#144)
  { id: "firewall", label: "Devices" },
  { id: "diagnostics", label: "Diagnostics" }, // checks · stats · logs as its sub-tabs (plan #124)
].map((n) => ({ ...n, attrs: { "data-page": n.id } }));

// GET /api/routing → the working-set shape "routing-settings" carries: rules and app assignments get their client uids, the rules
// are canonicalized into per-gateway static-section blocks (plan static-exit-node-groups). Shared by refreshRoutingSettings and the
// capture add-only merge — both must read a freshly fetched doc exactly the same way for the snapshot and the dirty comparison to agree.
// `gateways` is the live state frame's advertisement — it fixes the section order; the off-lists count as naming their gateway too,
// so a switched-off section never loses its header (and its way back on) while its rules or assignments are still stored.
// Plan internet-filter #161: normalize the GET /api/routing internetFilter block into the store shape — an unknown or
// missing mode reads as "off" (the tolerance routing.json itself applies), list items are kept as trimmed strings,
// non-strings dropped. The Internet filter card splits the two classified halves back into ONE entry list.
const FILTER_MODES: InternetFilterMode[] = ["off", "all", "whitelist", "blacklist"];
const filterList = (v: string[] | null | undefined): string[] =>
  (Array.isArray(v) ? v : []).filter((x): x is string => typeof x === "string").map((x) => x.trim()).filter((x) => x !== "");

function internetFilterFrom(wire: RoutingResponse["internetFilter"]): InternetFilterBlock {
  const mode = wire && typeof wire.mode === "string" && FILTER_MODES.includes(wire.mode as InternetFilterMode) ? (wire.mode as InternetFilterMode) : "off";
  return { mode, domains: filterList(wire?.domains), cidrs: filterList(wire?.cidrs) };
}

function routingSettingsFrom(data: RoutingResponse, gateways?: { nodeId: string }[] | null): RoutingSettings {
  const rules = ((data.exitNodes && data.exitNodes.rules) || []).map((r) => ({ id: r.id || "", pattern: r.pattern, gateway: r.gateway, uid: nextUid() })); // uid is client-only — stripped again on save
  const domainOff = [...((data.exitNodes && data.exitNodes.domainOff) || [])];
  const appOff = [...((data.exitNodes && data.exitNodes.appOff) || [])];
  const rulesCanonical = canonicalizeRules(rules, domainSectionIds(gateways, rules, domainOff)); // display order == match priority
  // plan traffic-rules-app-groups: the flat assignments are the app part's truth; [] when none; gateway "" = not chosen (follows the Connection page target)
  const apps: AppAssignment[] = ((data.exitNodes && data.exitNodes.apps) || []).map((a) => ({ app: a.app, gateway: a.gateway || "", uid: nextUid() }));
  return {
    localSubnets: data.localSubnets || [],
    advertisedSubnets: data.advertisedSubnets || [], // plan exit-node-lan-access
    observeDns: data.observeDns === true,
    dnsMode: data.dnsMode || "system",
    dnsProviders: Array.isArray(data.dnsProviders) ? data.dnsProviders.filter((x): x is string => typeof x === "string").map((x) => x.trim()).filter((x) => x !== "") : ["cloudflare", "google", "adguard"], // plan dns-doh-failover-cache: the ordered chain; a missing/garbage key reads as the defaults, like routing.json itself
    systemDns: Array.isArray(data.systemDns) ? data.systemDns.filter((x): x is SystemDnsServer => !!x && typeof x.address === "string" && typeof x.source === "string") : [], // plan system-dns #167: read-only display — a missing/garbage key reads as "not detected"
    transport: data.transport === "tcp" ? "tcp" : "udp", // plan tcp-data-transport: an unknown value reads as udp, like routing.json itself
    exitDefault: (data.exitNodes && data.exitNodes.default) || "",
    exitRules: rulesCanonical,
    apps,
    domainOff,
    appOff,
    appRulesEnabled: data.appRulesEnabled !== false, // plan traffic-rules-switches: the section switches
    domainRulesEnabled: data.domainRulesEnabled !== false,
    internetFilter: internetFilterFrom(data.internetFilter), // plan internet-filter #161: absent block = off with empty lists
  };
}

export default function App() {
  const [store] = useState(() => createStore(reducer, initStore())); // created once — its identity never changes
  const [headerEl, setHeaderEl] = useState<HTMLElement | null>(null); // NavBar's portal target (plan #60): the ☰ compact form renders into the header, byte-identical to the old PageMenu position
  const { dispatch: d, getState } = store; // thunks read the LATEST store via getState() at every await point, like vanilla read its global `state`
  // The shell subscribes only to what it renders (+ the effect keys authed/page) — never to stats, logs or routing data.
  const s = useStoreOf(
    store,
    (x) => ({ authed: x.authed, gateError: x.gateError, page: x.page, routingSub: x.routingSub, diagSub: x.diagSub, connLive: x.connLive, appVersion: x.st.appVersion, serverVersion: x.st.serverVersion, anyDraftDirty: isAnyRoutingDraftDirty(x) }), // anyDraftDirty: a memoized boolean — flips, not every edit, re-render the shell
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
      d({ type: "routing-settings", settings: routingSettingsFrom(data, getState().st.gateways) });
    } catch {
      /* idle / unreachable: keep what we have */
    }
  }, [api, d, getState]);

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
    d({ type: "connect-error", message: null }); // a fresh attempt supersedes the last refusal the hero may be showing
    try {
      await api("/api/connect", { method: "POST", body: JSON.stringify({ profileId: active }) });
    } catch (e) {
      d({ type: "connect-error", message: (e as Error).message }); // the hero decodes the known refusals into actions (plan 72-state-to-action task 01)
      toast((e as Error).message, true); // …and the toast stays exactly as before
    }
  }, [api, toast, getState, d]);

  // The reconnect banner's button: disconnect → wait for the drop → connect, ~20 s overall (see reconnect.ts).
  const reconnect = useCallback(() => runReconnect({ store, api, doConnect, toast }), [store, api, doConnect, toast]);

  const selectGateway = useCallback(
    async (nodeIdHex: string | null) => {
      try {
        // the server accepts the "local" sentinel without a gateway check (plan local-exit-node)
        const r = await api<{ appliesAtNextConnect?: boolean; message?: string } | null>("/api/gateway/select", { method: "POST", body: JSON.stringify({ nodeIdHex }) });
        if (r?.appliesAtNextConnect) {
          // plan full-tunnel-app-domain-rules: a host that bakes the tunnel's shape at connect (Android) cannot switch this pick live — not an error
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

  // The Traffic rules sub-tab's WHOLE-DRAFT save (plan static-exit-node-groups: its single Save bar — domain rules, app assignments,
  // both off-lists and the two section switches in ONE PUT /api/routing, validated atomically server-side: a 400 caused by any part
  // writes nothing). Since plan 71-silent-state-traps the Capture section's "add selected to rules" has its own add-only path (see
  // addSelectedToRules) — only this bar persists the draft. The PUT is built slot by slot: rules always (they are what this tab IS),
  // apps / domainOff / appOff ONLY when that slot differs from the snapshot — an untouched slot stays absent, which RoutingApi keeps
  // server-side, so a rules-only save never re-validates app assignments the user did not touch. Plan traffic-rules-switches: each
  // section switch (appRulesEnabled / domainRulesEnabled, top level) rides along only when it differs from the snapshot (absent = keep).
  // The toast reads the effective views (activeAppSections) before and after.
  const saveTrafficRules = useCallback(
    async (): Promise<boolean> => {
      const st = getState();
      const editedApps = appsEdited(st);
      // A host that picks a node per app refuses an app without a gateway (the server's 400) — say so before sending anything.
      const unchosen = editedApps && st.st.platform?.appExitNodes === true ? st.apps.find((a) => !a.gateway) : undefined;
      if (unchosen) {
        toast(`app “${unchosen.app.trim()}” needs an exit node or this device — open its section and add it there, then save`, true);
        return false;
      }
      const exitNodes: { rules: ReturnType<typeof wireRules>; apps?: ReturnType<typeof wireApps>; domainOff?: string[]; appOff?: string[] } = { rules: wireRules(st.exitRules) }; // explicit wire shapes in table order — the client-only uids are never sent
      if (editedApps) exitNodes.apps = wireApps(st.apps);
      if (domainOffEdited(st)) exitNodes.domainOff = st.domainOff;
      if (appOffEdited(st)) exitNodes.appOff = st.appOff;
      const body: { exitNodes: typeof exitNodes; appRulesEnabled?: boolean; domainRulesEnabled?: boolean } = { exitNodes };
      if (st.appRulesEnabled !== (st.exitSaved.appRulesEnabled !== false)) body.appRulesEnabled = st.appRulesEnabled;
      if (st.domainRulesEnabled !== (st.exitSaved.domainRulesEnabled !== false)) body.domainRulesEnabled = st.domainRulesEnabled;
      try {
        // No `default` (absent = kept) and no master switch — the unmatched-traffic target is written by
        // the Connection page's picker only, so nothing on this tab can leak into it through this save.
        await api("/api/routing", {
          method: "PUT",
          body: JSON.stringify(body),
        });
        const sentAppSections = isAppsPartDirty(st) ? activeAppSections(st) : null; // the app part (assignments, off-list or switch) changed — the toast speaks of it
        toast(trafficSavedMessage({ platform: st.st.platform, exitDefault: st.exitDefault, savedAppSections: activeAppSections(st.exitSaved), sentAppSections }));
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
    async (target: { gateway: string }) => {
      // The target is a STATIC section (plan static-exit-node-groups): the picked gateway names where the new rules route, and the
      // section exists for every gateway whether or not it has rules yet — nothing to create, nothing to resolve.
      const st0 = getState();
      const gateway = target.gateway.trim();
      if (!gateway) { toast("pick the exit node the new rules should route through", true); return; }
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
        toAdd.push({ uid: nextUid(), id: "", pattern, gateway }); // end of its section block — table order stays == match priority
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
      // …and persisted ADD-ONLY (plan 71-silent-state-traps): the PUT is built from the SAVED snapshot plus the new
      // patterns — never from the pending draft, so an edited app assignment or switch can no longer ride along. apps, both
      // off-lists and the section switches stay absent, which RoutingApi keeps server-side (the same wire half as the draft
      // save, minus the draft).
      const sections = domainSectionIds(st0.st.gateways, st0.exitSaved.rules, st0.exitSaved.domainOff);
      const wire = wireRules(appendRulesBySection(st0.exitSaved.rules, sections, toAdd));
      try {
        await api("/api/routing", { method: "PUT", body: JSON.stringify({ exitNodes: { rules: wire } }) }); // hot-applied without reconnect
      } catch (e) {
        toast((e as Error).message, true); // nothing was written: the selection stays for a retry, the rows stay an unsaved draft edit
        return;
      }
      // The added rows are rules now: re-read the server truth so they carry their minted ids (the same re-fetch the draft
      // save does), merged into the snapshot WITHOUT wiping the still-dirty draft — the plain refreshRoutingSettings would.
      try {
        const saved = routingSettingsFrom(await api<RoutingResponse>("/api/routing"), getState().st.gateways);
        d({ type: "add-rules-saved", exitSaved: { rules: saved.exitRules, apps: saved.apps, domainOff: saved.domainOff, appOff: saved.appOff, appRulesEnabled: saved.appRulesEnabled, domainRulesEnabled: saved.domainRulesEnabled } });
      } catch {
        /* keep what we have: the rows stay an unsaved draft edit — the next save or refresh re-keys them */
      }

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
    [api, d, getState, toast],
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

  // the clipboard mechanics live in @idnet/ui's copyText (plan #66 P1: clipboard API + off-screen textarea/execCommand
  // fallback for plain-http contexts); this thunk keeps only the toast either way.
  const copyText = useCallback(
    async (text: string, what?: string) => {
      const ok = await copyToClipboard(text);
      toast(ok ? "copied: " + (what ?? text) : "cannot copy to clipboard", !ok);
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

  // ---- tab (+ Routing/Diagnostics sub-tab) <-> location.hash ---------------------------------------------------
  // A tab switch writes "#/<page>" (or "#/routing/<sub>", "#/diagnostics/<sub>") as a new history entry, so Back returns to
  // the previous view; the very first write replaces instead, so a bare URL doesn't leave a hash-less entry behind. The
  // default subs keep the bare forms — rules never rewrites "#/routing" and checks never rewrites "#/diagnostics".
  useEffect(() => {
    const h = pageHash(s.page, s.routingSub, s.diagSub);
    // A "?…" tail is the console's committed query on this exact view — leave such a hash alone (never strip a live
    // search); every other mismatch writes the canonical form.
    if (location.hash === h || location.hash.split("?")[0] === h) return;
    // Another spelling of THIS view (a retired "#/routing/apps" or "#/logs/search" bookmark — plans traffic-rules-app-groups,
    // #42 —, an explicit "#/routing/rules", or since plan #124 the collapsed tabs' old "#/dns", "#/updates", "#/statistics"
    // and "#/logs" bookmarks) is rewritten in place: a push would leave a dead Back step landing on the same view. Its "?…"
    // tail (a legacy "#/logs?q=…" link's query) is kept, so the console's committed search survives the rewrite.
    const parsed = pageFromHash(location.hash);
    const sameView = parsed !== null && pageHash(parsed, routingSubFromHash(location.hash), diagSubFromHash(location.hash)) === h;
    const cut = location.hash.indexOf("?");
    if (parsed && !sameView) location.hash = h;
    else history.replaceState(null, "", location.pathname + location.search + h + (sameView && cut >= 0 ? location.hash.slice(cut) : ""));
  }, [s.page, s.routingSub, s.diagSub]);

  // Back/Forward (or a hand-edited hash) switches the tab and the Routing/Diagnostics sub-tabs; an unknown hash — including
  // an unknown sub — falls back to connection like any other unknown page.
  useEffect(() => {
    const onHash = () =>
      d({ type: "page", page: pageFromHash(location.hash) ?? "connection", routingSub: routingSubFromHash(location.hash), diagSub: diagSubFromHash(location.hash) });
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
          {!s.authed && (
            <TokenGate
              product="client"
              subtitle="Enter the token printed at startup."
              error={s.gateError}
              onSubmit={onGateSubmit}
            />
          )}
          {s.authed && (
            <div id="app">
              <AppHeader
                ref={setHeaderEl}
                product="client"
                conn={{ kind: s.connLive === "live" ? "connected" : s.connLive === "down" ? "connecting" : "idle", label: s.connLive === "live" ? "live" : s.connLive === "down" ? "reconnecting…" : null }}
                version={version}
                onLogout={native ? undefined : logout}
              />

              <NavBar
                items={NAV}
                current={s.page}
                onSelect={(id) => d({ type: "page", page: id as PageName })}
                ariaLabel="pages"
                menu={{
                  dirty: s.anyDraftDirty && s.page !== "routing", // on Routing itself the Traffic rules bar shows the state; the dot warns from elsewhere (plan #74: any draft, not just the traffic rules)
                  footer: (
                    <>
                      <span>{version}</span>
                      {!native && (
                        <Button variant="ghost" title="forget the token and sign in again" onClick={logout}>
                          change token
                        </Button>
                      )}
                    </>
                  ),
                }}
                menuInto={headerEl}
              />

              <ReconnectBanner />

              <ConnectionPage hidden={s.page !== "connection"} />
              <ProfilesPage hidden={s.page !== "profiles"} />
              <DnsPage hidden={s.page !== "dns"} />
              <RoutingPage hidden={s.page !== "routing"} />
              <FirewallPage hidden={s.page !== "firewall"} />
              <DiagnosticsPage hidden={s.page !== "diagnostics"} />

              <Toasts toasts={toasts} onDismiss={dismissToast} />
              <RestartOverlay />
            </div>
          )}
        </ConfirmProvider>
      </ClientContext.Provider>
    </StoreContext.Provider>
  );
}

// The shell's "reconnect to apply" banner, under the nav on every page: shown while connected and a next-connect setting
// changed during the session (DNS, local subnets — stored as pendingReconnect) or the "Full tunnel" box disagrees with the
// live session's mode. Subscribes to just its reason list, so stats frames and log lines never re-render it. The strip's
// shape is the kit Banner (plan #66 P5) — only the reasons and the Reconnect action live here.
function ReconnectBanner() {
  const { reconnect } = useClient();
  const reasons = useStore(reconnectReasons, shallowEqual);
  const [busy, setBusy] = useState(false);

  if (!reasons.length) return null;
  const run = async () => {
    setBusy(true);
    try {
      await reconnect();
    } finally {
      setBusy(false);
    }
  };

  return (
    <Banner
      id="reconnect-banner"
      action={
        <Button id="reconnect-now" variant="primary" disabled={busy} onClick={() => void run()}>
          {busy ? "reconnecting…" : "Reconnect"}
        </Button>
      }
    >
      settings changed — reconnect to apply ({reasons.map((r) => RECONNECT_REASON_LABEL[r]).join(", ")})
    </Banner>
  );
}

// The self-update restart overlay: after POST /api/update/run succeeds the store holds the version being restarted into;
// the shell covers the app until the SSE link has gone down and come back live (the reducer clears `restarting` on that
// edge). Past RESTART_FALLBACK_MS without it the text turns into a fallback with a dismiss. Subscribes to just
// `restarting`, so stats frames and log lines never re-render it. The blocking strip is the kit Overlay (plan #66 P5) —
// the stale-timer decision (when the message becomes the fallback) is the app-side half kept here.
export const RESTART_FALLBACK_MS = 60000;

export function RestartOverlay() {
  const restarting = useStore((x) => x.restarting);
  // keyed on the version: a new run starts with a fresh timer
  return restarting ? <RestartOverlayBody key={restarting} version={restarting} /> : null;
}

function RestartOverlayBody({ version }: { version: string }) {
  const { d } = useClient();
  const [stale, setStale] = useState(false);
  useEffect(() => {
    const t = setTimeout(() => setStale(true), RESTART_FALLBACK_MS);
    return () => clearTimeout(t);
  }, []);

  return (
    <Overlay id="restart-overlay">
      {stale ? (
        <>
          <p>still restarting — reload the page if this persists</p>
          <ModalFooter>
            <Button id="restart-dismiss" variant="ghost" onClick={() => d({ type: "restart-dismiss" })}>
              dismiss
            </Button>
          </ModalFooter>
        </>
      ) : (
        <p>restarting into v{version}…</p>
      )}
    </Overlay>
  );
}
