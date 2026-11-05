// The single context every page/modal reads its ACTIONS from: the store's dispatch + getState, the token-aware api
// wrapper, toasts, and the shared thunks — the async fetch+dispatch sequences ported 1:1 from app.js's top-level
// functions. The thunks live in App.tsx because they must read the LATEST store at every await point (getState(), the
// way vanilla read its global `state`); components get them pre-bound here. Every member is stable, so the value never
// changes after mount — store DATA is read with useStore(selector) instead, which re-renders only on the selected slice.
import { createContext, useContext, type Dispatch } from "react";
import type { ApiFn } from "./api";
import type { Action, Store } from "./store";
import type { Profile } from "./types";

export interface ClientCtx {
  d: Dispatch<Action>;
  /** The latest store snapshot, read at call time (event handlers / thunks) — never subscribes, never re-renders. */
  getState: () => Store;
  api: ApiFn;
  toast: (msg: string, isErr?: boolean) => void;
  /** GET /api/profiles + the activeId fallback chain from app.js's refreshProfiles/renderProfiles. */
  refreshProfiles: () => Promise<{ profiles: Profile[]; activeId: string | null }>;
  /** GET /api/routing → canonicalized working set (refreshRoutingSettings). */
  refreshRoutingSettings: () => Promise<void>;
  /** GET /api/access-rules (silent — the poll must never toast). */
  refreshAccessRules: () => Promise<void>;
  /** GET /api/port-forwards (silent, like refreshAccessRules — plan port-forwarding). */
  refreshPortForwards: () => Promise<void>;
  /** GET /api/domains (silent — the ~2 s poll must never toast). */
  refreshCapturedDomains: () => Promise<void>;
  /** Fire-and-forget POST /api/selection so a reopened window restores the pick. */
  pushSelection: (profileId: string | null) => void;
  /** POST /api/connect with the active profile (toasts on failure). */
  doConnect: () => Promise<void>;
  /** The reconnect banner: POST /api/disconnect → wait until no longer connected → doConnect, ~20 s overall. true = connect issued. */
  reconnect: () => Promise<boolean>;
  /** POST /api/gateway/select — accepts the "local" sentinel without a gateway check (plan local-exit-node). */
  selectGateway: (nodeIdHex: string | null) => Promise<void>;
  /** The whole-draft save of the Traffic rules sub-tab's Save bar (plan traffic-rules-app-groups): domain groups + rules, plus the app groups only
   *  when they changed, in ONE PUT /api/routing + a re-fetch for minted ids. A changed app group without a gateway on a host that
   *  picks a node per app is refused before any request (toast). true = saved. */
  saveTrafficRules: () => Promise<boolean>;
  /** Captured domains → rules: `groupName` must name an existing, SAVED group (it implies its own gateway); otherwise a toast,
   *  nothing appended. Persists ADD-ONLY (plan 71-silent-state-traps): the PUT carries the saved snapshot + the new rules —
   *  pending draft edits are neither sent nor lost. */
  addSelectedToRules: (target: { groupName: string }) => Promise<void>;
  /** The per-peer quick block/unblock toggle (keeps exactly one all-ports rule per node). */
  togglePeerAccess: (nodeId: string) => Promise<void>;
  /** Clipboard write through @idnet/ui's copyText (clipboard API + execCommand fallback) + toast. `what` names a bulky
   *  payload in the toast ("copied: 400 log line(s)") instead of echoing the text itself. */
  copyText: (text: string, what?: string) => Promise<void>;
}

export const ClientContext = createContext<ClientCtx | null>(null);

export function useClient(): ClientCtx {
  const ctx = useContext(ClientContext);
  if (!ctx) throw new Error("useClient outside <ClientContext.Provider>");
  return ctx;
}
