// The single context every page/modal reads from: the store snapshot, its dispatch, the token-aware api wrapper, toasts,
// and the shared thunks — the async fetch+dispatch sequences ported 1:1 from app.js's top-level functions. The thunks live
// in App.tsx because they must read the LATEST store at every await point (vanilla read its global `state` the same way);
// components get them pre-bound here.
import { createContext, useContext, type Dispatch } from "react";
import type { ApiFn } from "./api";
import type { Action, Store } from "./store";
import type { Profile } from "./types";

export interface ClientCtx {
  s: Store;
  d: Dispatch<Action>;
  api: ApiFn;
  toast: (msg: string, isErr?: boolean) => void;
  /** GET /api/profiles + the activeId fallback chain from app.js's refreshProfiles/renderProfiles. */
  refreshProfiles: () => Promise<{ profiles: Profile[]; activeId: string | null }>;
  /** GET /api/routing → canonicalized working set (refreshRoutingSettings). */
  refreshRoutingSettings: () => Promise<void>;
  /** GET /api/access-rules (silent — the poll must never toast). */
  refreshAccessRules: () => Promise<void>;
  /** GET /api/domains (silent — the ~2 s poll must never toast). */
  refreshCapturedDomains: () => Promise<void>;
  /** Fire-and-forget POST /api/selection so a reopened window restores the pick. */
  pushSelection: (profileId: string | null) => void;
  /** POST /api/connect with the active profile (toasts on failure). */
  doConnect: () => Promise<void>;
  /** POST /api/gateway/select — accepts the "local" sentinel without a gateway check (plan local-exit-node). */
  selectGateway: (nodeIdHex: string | null) => Promise<void>;
  /** The ONE save path for the rules table (PUT /api/routing + re-fetch for minted ids). true = saved. */
  saveExitNodes: () => Promise<boolean>;
  /** Captured domains → rules: groupName "" = ungrouped rules for `gateway` (a group implies its own gateway). */
  addSelectedToRules: (target: { groupName: string; gateway: string }) => Promise<void>;
  /** The per-peer quick block/unblock toggle (keeps exactly one all-ports rule per node). */
  togglePeerAccess: (nodeId: string) => Promise<void>;
  /** Clipboard write with the execCommand fallback + toast, ported verbatim. */
  copyText: (text: string) => Promise<void>;
}

export const ClientContext = createContext<ClientCtx | null>(null);

export function useClient(): ClientCtx {
  const ctx = useContext(ClientContext);
  if (!ctx) throw new Error("useClient outside <ClientContext.Provider>");
  return ctx;
}
