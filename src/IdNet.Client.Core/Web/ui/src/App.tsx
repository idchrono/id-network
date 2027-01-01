// The app shell + the wiring that used to be app.js's bottom half: the token gate flow (enter/logout), the SSE
// connection (connectSse ported onto an effect — EventSource's native reconnect, plus a probed backoff once the browser
// gives up, is the "reconnecting…" logic), and the shared thunks
// every page calls through the ClientContext. All pages stay mounted and switch via the .hidden class, exactly like the
// old DOM — so page-local drafts and the log buffer survive navigation. The store lives OUTSIDE React state (createStore):
// the context carries only stable members, and each page subscribes to its own slices via useStore — so a 1 Hz stats
// frame or a log line re-renders only the components that render it, not the whole shell. The open tab is mirrored into
// location.hash ("#/routing"), so a reload, a re-entry after a 401 and Back/Forward all keep or switch the tab.
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { createApi, TOKEN_REJECTED, TokenRejectedError } from "./api";
import { ClientContext, useClient, type ClientCtx } from "./client";
import ConnectionPage from "./pages/ConnectionPage";
import RoutingPage from "./pages/RoutingPage";
import DevicesPage from "./pages/DevicesPage";
import DiagnosticsPage from "./pages/DiagnosticsPage";
import UnsavedDot from "./components/UnsavedDot";
import StaleBuildFlag from "./components/StaleBuildFlag";
import { AppHeader, Banner, Button, ConfirmProvider, copyText as copyToClipboard, ModalFooter, NavBar, Overlay, Toasts, TokenGate, type NavBarItem, useToasts } from "@idnet/ui";
import { runReconnect } from "./reconnect";
import { isNativeMode, openEventStream, type EventStream } from "./transport";
import { StoreContext, TOKEN_KEY, TRACE_STATUSES, TRACE_STEPS, createStore, diagSubFromHash, initStore, pageFromHash, pageHash, reducer, shallowEqual, useStore, useStoreOf, type RoutingSettings } from "./store";
import type {
  PageName,
  PeerInfo,
  ProfileListResponse,
  Rule,
  RoutingResponse,
  StateFrame,
  StatsFrame,
} from "./types";
import {
  isTrafficDirty,
  nextUid,
  normalizeRules,
  trafficSavedMessage,
  wireRules,
  RECONNECT_REASON_LABEL,
  reconnectReasons,
} from "./utils";

// ONE items array feeds both NavBar representations (plan #60): the strip buttons get the data-page hook, the compact ☰ sheet renders
// label + badge and never the attrs. Plan #144 rebuilt the shell into first-level views — Connection, Traffic, Devices,
// Diagnostics (Profiles retired with #351, DNS with #352 — DNS egress is fixed, nothing to choose) — keeping the
// routing/devices ids for deep links (#361 renamed the Devices page's id from "firewall" to "devices"; old
// "#/firewall" bookmarks land on it through store.ts's LEGACY_PAGES). The unsaved-changes dot rides the Traffic item — the rules table's draft is the
// only one left (#358 retired the Local network card that rode here too). Each badge is its own store subscriber
// (UnsavedDot), so the shell and its selectors never touch those slices.
const NAV: NavBarItem[] = [
  { id: "connection", label: "Connection" }, // plan #124: the Updates card moved back onto Connection — its badge warns from every page; #351: the device's one profile lives here too
  { id: "routing", label: "Traffic", badge: <UnsavedDot /> }, // the traffic rules draft (plan #74/#144; #358 retired the Local network card's)
  { id: "devices", label: "Devices" },
  { id: "diagnostics", label: "Diagnostics" }, // checks · route trace · stats · logs · storage as its sub-tabs (plan #124, spec #300, spec #237 S3)
].map((n) => ({ ...n, attrs: { "data-page": n.id } }));

// GET /api/routing → the working-set shape "routing-settings" carries: rules and app assignments get their client uids, the rules
// are canonicalized into per-gateway static-section blocks (plan static-exit-node-groups). refreshRoutingSettings reads every
// freshly fetched doc through it, so the snapshot and the dirty comparison always agree.
// `gateways` is the live state frame's advertisement — it fixes the section order; the off-lists count as naming their gateway too,
// so a switched-off section never loses its header (and its way back on) while its rules or assignments are still stored.
// Plan one-routing-table #283: the GET rows are whitelisted on read — a row of an unknown kind or action (a file
// written by a future build) is dropped rather than rendered with a blank editor control, exactly like the tolerant
// reads of every other routing key.
// SSE recovery once the browser gave up on the stream (spec #321 item 16 — see the SSE effect): one backoff step, then one
// authenticated probe; failures double the step up to the cap.
const EVENT_SOURCE_CLOSED = 2; // EventSource.CLOSED, spelled out — the constant is not on every EventSource implementation (tests stub it)
const SSE_RETRY_MIN_MS = 1000;
const SSE_RETRY_MAX_MS = 30_000;

const RULE_KINDS = ["app", "domain", "ip"] as const;
const RULE_ACTIONS = ["gateway", "local", "block"] as const;

function routingSettingsFrom(data: RoutingResponse): RoutingSettings {
  const rules: Rule[] = (data.rules || [])
    .filter((r) => r && (RULE_KINDS as readonly string[]).includes(r.kind) && (RULE_ACTIONS as readonly string[]).includes(r.action))
    .map((r) => ({ uid: nextUid(), id: r.id || "", kind: r.kind, match: r.match || "", action: r.action, nodeId: r.nodeId ?? null, enabled: r.enabled !== false })); // uid is client-only — stripped again on save
  return {
    // #352: dnsMode/dnsProviders/systemDns are gone from the contract — DNS egress is fixed, there is nothing to mirror.
    // #353: observeDns is gone too — the capture flag retired; observation rides domain-row presence only.
    transport: data.transport === "tcp" ? "tcp" : "udp", // plan tcp-data-transport: an unknown value reads as udp, like routing.json itself
    leakGuard: data.leakGuard === true, // issue #490: the opt-in — GET always carries it; only true is ever stored
    appBlockReason: typeof data.appBlockReason === "string" && data.appBlockReason ? data.appBlockReason : null, // plan refuse-app-block-on-linux #285: the block gate's reason, read-only — absent / empty reads as "accepted", like the server's null
    appRowsInertReason: typeof data.appRowsInertReason === "string" && data.appRowsInertReason ? data.appRowsInertReason : null, // issue #662: the inert-app-rows posture reason, read-only — absent / empty reads as "not applicable", like the server's null
    exitDefault: data.default || "", // plan one-routing-table #283: the table's Default — absent / null reads as auto
    rules: normalizeRules(rules), // a foreign-shaped file still renders with local rows leading, the law the editor keeps
  };
}

// Spec #358 (the Local network card's inherited next-connect signal): the carve-out a connect installs is the ENABLED
// `ip → local` rows' CIDRs (RoutePolicy.Plan().DirectCidrs — a disabled row cuts nothing, the kernel cannot see it), so
// a table save raises reconnect-pending "subnets" only when that EFFECTIVE set moves. Compared as a SET of matches —
// the enabled flag decides membership, position does not — so a reorder among the local rows (which moves no carve-out)
// stays silent, exactly like the #347 Default-move check it mirrors.
const effectiveLocalCidrs = (rules: readonly Rule[]): string[] =>
  [...new Set(rules.filter((r) => r.kind === "ip" && r.action === "local" && r.enabled).map((r) => r.match.trim()))].sort();

const localSetMoved = (draft: readonly Rule[], saved: readonly Rule[]): boolean => {
  const a = effectiveLocalCidrs(draft), b = effectiveLocalCidrs(saved);
  return a.length !== b.length || a.some((m, i) => m !== b[i]);
};

export default function App() {
  const [store] = useState(() => createStore(reducer, initStore())); // created once — its identity never changes
  const [headerEl, setHeaderEl] = useState<HTMLElement | null>(null); // NavBar's portal target (plan #60): the ☰ compact form renders into the header, byte-identical to the old PageMenu position
  const { dispatch: d, getState } = store; // thunks read the LATEST store via getState() at every await point, like vanilla read its global `state`
  // The shell subscribes only to what it renders (+ the effect keys authed/page) — never to stats, logs or routing data.
  const s = useStoreOf(
    store,
    (x) => ({ authed: x.authed, gateError: x.gateError, page: x.page, diagSub: x.diagSub, connLive: x.connLive, appVersion: x.st.appVersion, serverVersion: x.st.serverVersion, anyDraftDirty: isTrafficDirty(x) }), // anyDraftDirty: a memoized boolean — flips, not every edit, re-render the shell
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
    d({ type: "profiles", profiles });
    return profiles;
  }, [api, d]);

  const refreshRoutingSettings = useCallback(async () => {
    try {
      const data = await api<RoutingResponse>("/api/routing");
      d({ type: "routing-settings", settings: routingSettingsFrom(data) });
    } catch {
      /* idle / unreachable: keep what we have */
    }
  }, [api, d]); // getState is a stable store member, never read here — dropped from the deps (#559)

  const doConnect = useCallback(async () => {
    const p = getState().profiles[0]; // #351: the store holds the device's ONE profile — there is nothing to pick
    if (!p) return;
    d({ type: "connect-error", message: null }); // a fresh attempt supersedes the last refusal the hero may be showing
    try {
      await api("/api/connect", { method: "POST", body: JSON.stringify({ profileId: p.id }) });
    } catch (e) {
      d({ type: "connect-error", message: (e as Error).message }); // the hero decodes the known refusals into actions (plan 72-state-to-action task 01)
      toast((e as Error).message, true); // …and the toast stays exactly as before
    }
  }, [api, toast, getState, d]);

  // The reconnect banner's button: disconnect → wait for the drop → connect, ~20 s overall (see reconnect.ts).
  const reconnect = useCallback(() => runReconnect({ store, api, doConnect, toast }), [store, api, doConnect, toast]);

  // The Traffic table's WHOLE-DRAFT save (plan one-routing-table #283): the rows in table order in ONE PUT /api/routing,
  // validated atomically server-side (a 400 caused by any row writes nothing). The Default rides this same PUT — present
  // only when the toolbar's select moved (AC4); a moved Default is ALSO a next-connect change (spec #347: the session's
  // target freezes at connect), so the save feeds the shell's reconnect banner while a session runs. Spec #358: the rows
  // are not ALL hot either — the `ip → local` LAN-bypass rows are the kernel's connect-time carve-out (the Local network
  // card that raised this signal is retired; the table's save inherited it), so a save whose effective local-row set
  // moved feeds the banner the same way — the toast stays trafficSavedMessage, the banner is the next-connect channel.
  // The Connection page's picker writes its pick immediately, and that write merges into the draft via
  // `routing-default-persisted` so it never reads as unsaved drift here. Re-fetch so new rows carry their minted ids and
  // the snapshot becomes the server truth.
  const saveTrafficRules = useCallback(
    async (): Promise<boolean> => {
      const st = getState();
      // AC4 (plan one-routing-table #283): Save is ONE PUT /api/routing — `default` is present only when the select moved,
      // so an untouched Default keeps the wire shape of the old rows-only save.
      const defaultMoved = (st.exitDefault ?? "") !== (st.exitSaved.default ?? "");
      const localMoved = localSetMoved(st.rules, st.exitSaved.rules); // #358: the inherited next-connect signal
      const body: { rules: unknown; default?: string | null } = { rules: wireRules(st.rules) };
      if (defaultMoved) body.default = st.exitDefault === "" ? null : st.exitDefault;
      try {
        await api("/api/routing", { method: "PUT", body: JSON.stringify(body) });
        if (defaultMoved) d({ type: "reconnect-pending", reason: "exit-node" }); // #347: the banner only counts while connected (the reducer's gate)
        if (localMoved) d({ type: "reconnect-pending", reason: "subnets" }); // #358: same pattern — the banner lists "local subnets"
        toast(trafficSavedMessage(st.st.platform));
        await refreshRoutingSettings(); // re-fetch so new rows carry their minted ids (and the snapshot becomes the server truth)
        return true;
      } catch (e) {
        toast((e as Error).message, true); // the draft stays as it is — nothing was written
        return false;
      }
    },
    [api, toast, refreshRoutingSettings, getState, d],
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

  // Issue #455: the retry ladder for a sign-in failure that is NOT a 401. A restarting or unreachable host keeps the stored
  // token, and the same attempt runs again on the live stream's own doubling steps (1 s → 30 s); a gate submit, logout or
  // unmount cancels the pending timer AND bumps the generation — an attempt already in flight when that happens sees its
  // generation is stale, so both of its handlers stay silent: its failure schedules no zombie retry with the superseded
  // token, and its success writes no token (review F5).
  // A landed session (or a dead token) resets the ladder.
  const bootRetry = useRef<{ timer: ReturnType<typeof setTimeout> | null; waitMs: number; gen: number }>({ timer: null, waitMs: SSE_RETRY_MIN_MS, gen: 0 });

  const cancelBootRetry = useCallback(() => {
    const r = bootRetry.current;
    r.gen++; // any attempt in flight is now stale — its catch sees the bump and does nothing (#455)
    if (r.timer !== null) {
      clearTimeout(r.timer);
      r.timer = null;
    }
  }, []);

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
    // the SSE link starts in its effect keyed on authed
  }, [api, d, refreshProfiles, refreshRoutingSettings]);

  // The candidate token signs the session's requests at once, but reaches localStorage only once the host accepted it (spec
  // #321 item 20): a mistyped token or a stale ?token= link must not overwrite the token stored by an earlier sign-in.
  // Issue #455 splits the failure: a 401 (TokenRejectedError) forgets the stored copy only when it IS the candidate — the
  // stored-token boot path that just failed — and leaves the new token to the user; any other failure (a restarting host's
  // 5xx, a dropped request) is not about the token at all — the stored copy stays, the gate says it is retrying, and the
  // same attempt runs again on the doubling ladder until the host answers.
  const enter = useCallback(
    async (token: string) => {
      const gen = bootRetry.current.gen; // the generation this attempt belongs to — a cancel mid-flight makes the attempt stale
      tokenRef.current = token;
      d({ type: "set-token", token });
      history.replaceState(null, "", location.pathname + location.hash); // the ?token= query param is single-use — don't leave it in the URL bar (the #/tab stays)
      try {
        await bootstrapSession();
        if (gen !== bootRetry.current.gen) return; // superseded mid-flight by a gate submit, logout or unmount — a stale attempt changes nothing: no token write, no ladder reset, exactly like its failure path (#455)
        localStorage.setItem(TOKEN_KEY, token);
        bootRetry.current.waitMs = SSE_RETRY_MIN_MS; // a session that landed restarts the ladder
      } catch (e) {
        if (gen !== bootRetry.current.gen) return; // superseded mid-flight by a gate submit, logout or unmount — a stale attempt changes nothing: no retry, no gate line, no token touch (#455)
        if (e instanceof TokenRejectedError) {
          if (localStorage.getItem(TOKEN_KEY) === token) localStorage.removeItem(TOKEN_KEY);
          tokenRef.current = null;
          bootRetry.current.waitMs = SSE_RETRY_MIN_MS; // a dead token starts no ladder — the next sign-in begins at the first step
          d({ type: "auth-fail", message: TOKEN_REJECTED });
          return;
        }
        tokenRef.current = null;
        const r = bootRetry.current;
        if (r.timer === null) {
          const wait = r.waitMs;
          r.waitMs = Math.min(wait * 2, SSE_RETRY_MAX_MS);
          r.timer = setTimeout(() => {
            r.timer = null;
            void enter(token);
          }, wait);
        }
        const reason = (e as Error)?.message;
        d({ type: "auth-fail", message: reason ? `cannot reach the client — retrying (${reason})` : "cannot reach the client — retrying" });
      }
    },
    [bootstrapSession, d],
  );

  const logout = useCallback(() => {
    cancelBootRetry(); // a retry waiting on the old token must not outlive the logout (#455)
    localStorage.removeItem(TOKEN_KEY);
    tokenRef.current = null;
    d({ type: "logout" }); // SSE + polls die in their effect cleanups
  }, [cancelBootRetry, d]);

  const onGateSubmit = useCallback(
    (token: string) => {
      cancelBootRetry(); // a fresh submit supersedes any pending retry — only the submitted token is tried (#455)
      d({ type: "clear-gate-error" });
      void enter(token);
    },
    [cancelBootRetry, d, enter],
  );

  // A token from the ?token= param or localStorage signs in on load, like app.js's last two lines. In native mode there
  // is no token at all: authed starts true (store init) and this same hook loads the session data; a failure means the
  // in-process host itself is broken, so it surfaces as an auth-fail message instead of a retry loop.
  useEffect(() => {
    if (isNativeMode()) void bootstrapSession().catch((e) => d({ type: "auth-fail", message: (e as Error)?.message || "cannot reach the client" }));
    else if (tokenRef.current) void enter(tokenRef.current);
    return cancelBootRetry; // an unmount with a retry pending drops it (#455) — the ladder belongs to this shell only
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

  // ---- tab (+ Diagnostics sub-tab) <-> location.hash ---------------------------------------------------
  // A tab switch writes "#/<page>" (or "#/diagnostics/<sub>") as a new history entry, so Back returns to
  // the previous view; the very first write replaces instead, so a bare URL doesn't leave a hash-less entry behind. The
  // default sub keeps the bare form — checks never rewrites "#/diagnostics". Routing has no sub any more (#353): its
  // canonical form is bare "#/routing", and a retired "#/routing/<sub>" bookmark is rewritten in place to it.
  useEffect(() => {
    const h = pageHash(s.page, s.diagSub);
    // A "?…" tail is the console's committed query on this exact view — leave such a hash alone (never strip a live
    // search); every other mismatch writes the canonical form.
    if (location.hash === h || location.hash.split("?")[0] === h) return;
    // Another spelling of THIS view (a retired "#/routing/capture" or "#/logs/search" bookmark — #353, #42 —, or since
    // plan #124 the collapsed tabs' old "#/dns", "#/updates", "#/statistics" and "#/logs" bookmarks) is rewritten in
    // place: a push would leave a dead Back step landing on the same view. Its "?…" tail (a legacy "#/logs?q=…" link's
    // query) is kept, so the console's committed search survives the rewrite.
    const parsed = pageFromHash(location.hash);
    const sameView = parsed !== null && pageHash(parsed, diagSubFromHash(location.hash)) === h;
    const cut = location.hash.indexOf("?");
    if (parsed && !sameView) location.hash = h;
    else history.replaceState(null, "", location.pathname + location.search + h + (sameView && cut >= 0 ? location.hash.slice(cut) : ""));
  }, [s.page, s.diagSub]);

  // Back/Forward (or a hand-edited hash) switches the tab and the Diagnostics sub-tab; an unknown hash — including
  // an unknown sub — falls back to connection like any other unknown page.
  useEffect(() => {
    const onHash = () =>
      d({ type: "page", page: pageFromHash(location.hash) ?? "connection", diagSub: diagSubFromHash(location.hash) });
    window.addEventListener("hashchange", onHash);
    return () => window.removeEventListener("hashchange", onHash);
  }, [d]);

  // ---- SSE (app.js's connectSse) -----------------------------------------------------------------
  // openEventStream picks the transport by environment: real EventSource on desktop, the JS bridge in the native shell where
  // intercepted streams cannot deliver frames incrementally (transport.ts + task-04 findings). EventSource's native
  // auto-reconnect covers a dropped connection; a non-200 answer (a proxy 502 while the service restarts) makes the browser
  // give up instead — readyState CLOSED, no retry. Then (spec #321 item 16, the server SPA's approach) the effect waits one
  // backoff step, probes the token once with an authenticated GET /api/state and reopens the stream only when the probe
  // passes; a 401 probe bounces to the gate through api() (authed flips, this effect is torn down), any other failure
  // waits the next, doubled and capped, step. A stream that opens resets the ladder.
  useEffect(() => {
    if (!s.authed) return;
    let es: EventStream | null = null;
    let retryTimer: ReturnType<typeof setTimeout> | null = null;
    let retryMs = SSE_RETRY_MIN_MS;
    let disposed = false;

    const scheduleRetry = () => {
      if (retryTimer !== null) return; // a step is already pending
      const wait = retryMs;
      retryMs = Math.min(wait * 2, SSE_RETRY_MAX_MS);
      retryTimer = setTimeout(() => {
        retryTimer = null;
        if (disposed) return;
        api<StateFrame>("/api/state").then(
          (st) => {
            if (disposed) return;
            d({ type: "state-frame", st }); // frames were missed while the stream was down — re-baseline from the probe
            open();
          },
          () => {
            if (!disposed) scheduleRetry(); // still unreachable — a 401 already bounced to the gate (disposed)
          },
        );
      }, wait);
    };

    const subscribe = (stream: EventStream) => {
      stream.addEventListener("state", (e) => {
        d({ type: "state-frame", st: JSON.parse((e as MessageEvent).data) });
        api<StatsFrame>("/api/stats")
          .then((dd) => d({ type: "stats", stats: dd }))
          .catch(() => {}); // transitions (connect/disconnect) re-baseline the stats card
      });
      stream.addEventListener("stats", (e) => d({ type: "stats", stats: JSON.parse((e as MessageEvent).data) })); // 1 Hz while a session is live
      stream.addEventListener("peers", (e) => {
        // peers list changed — the frame carries the fresh list directly
        const peers: PeerInfo[] = JSON.parse((e as MessageEvent).data).peers || [];
        d({ type: "peers", peers });
      });
      stream.addEventListener("presence", () => {
        // kept for log/summary consumers; also re-baselines connection + gateway panels
        api<StateFrame>("/api/state")
          .then((dd) => d({ type: "state-frame", st: dd }))
          .catch(() => {});
      });
      stream.addEventListener("update", () => d({ type: "update-changed" })); // plan update-push-on-publish: offer/error/reset landed — UpdatePanel refetches /api/update now instead of waiting for its 10 s poll
      stream.addEventListener("diag-progress", (e) => {
        // one doctor check reached a terminal status (plan diagnostics-doctor-page task 08): the frame is the tiny {runId,checkId,status};
        // it marks a run active wherever it started and flips the Diagnostics page's rows live. The runId (issue #459) lets the store drop
        // the late frames of a run whose report this page already rendered. Unknown statuses are ignored.
        const f = JSON.parse((e as MessageEvent).data);
        if (typeof f?.checkId === "string" && (f.status === "pass" || f.status === "warn" || f.status === "fail" || f.status === "skip"))
          d({ type: "diag-progress", checkId: f.checkId, status: f.status, runId: typeof f.runId === "string" ? f.runId : undefined });
      });
      stream.addEventListener("trace-progress", (e) => {
        // one route-trace step changed status (spec #300): the tiny {step,status} frame flips the trace panel's step list live
        // while its POST /api/diag/trace is in flight. Unknown steps or statuses are ignored.
        const f = JSON.parse((e as MessageEvent).data);
        if (TRACE_STEPS.includes(f?.step) && TRACE_STATUSES.includes(f?.status)) d({ type: "trace-progress", step: f.step, status: f.status });
      });
    };

    const open = () => {
      const stream = openEventStream(isNativeMode() ? "/api/events" : "/api/events?token=" + encodeURIComponent(tokenRef.current || ""));
      es = stream;
      subscribe(stream);
      stream.onopen = () => {
        retryMs = SSE_RETRY_MIN_MS; // a working stream restarts the backoff ladder
        d({ type: "conn-live", live: true });
      };
      stream.onerror = () => {
        d({ type: "conn-live", live: false });
        if (stream.readyState !== EVENT_SOURCE_CLOSED || es !== stream || disposed) return; // the browser is still retrying on its own
        stream.close();
        es = null;
        scheduleRetry();
      };
    };

    open();
    return () => {
      disposed = true;
      if (retryTimer !== null) clearTimeout(retryTimer);
      es?.close();
    };
  }, [s.authed, api, d]);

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
      doConnect,
      reconnect,
      saveTrafficRules,
      copyText,
    }),
    [
      d,
      getState,
      api,
      toast,
      refreshProfiles,
      refreshRoutingSettings,
      doConnect,
      reconnect,
      saveTrafficRules,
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
                version={<>{version}<StaleBuildFlag /></>}
                onLogout={native ? undefined : logout}
              />

              <NavBar
                items={NAV}
                current={s.page}
                onSelect={(id) => d({ type: "page", page: id as PageName })}
                ariaLabel="pages"
                menu={{
                  dirty: s.anyDraftDirty && s.page !== "routing", // on Routing itself the Traffic rules bar shows the state; the dot warns from elsewhere (plan #74: the honest unsaved guard)
                  footer: (
                    <>
                      <span>{version}<StaleBuildFlag /></span>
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
              <RoutingPage hidden={s.page !== "routing"} />
              <DevicesPage hidden={s.page !== "devices"} />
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
// (DNS, exit node, local subnets, transport — stored as pendingReconnect) changed during the session. Subscribes to just its reason
// list, so stats frames and log lines never re-render it. The strip's shape is the kit Banner (plan #66 P5) — only the
// reasons and the Reconnect action live here.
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
