// The "PUT /api/routing → routing-patch → toast" save shared by the local-subnets, advertised-LANs and DNS cards. The
// body's keys ARE store fields, so by default the body itself is what lands in the store; a card whose server
// canonicalizes the value (advertised LANs) passes `reread` to fetch it back and patch that instead. A failure toasts the
// server's reason and patches nothing — the card's draft stays as typed.
import { useClient } from "../client";
import type { Action } from "../store";

export type RoutingPatch = Extract<Action, { type: "routing-patch" }>["patch"];

export function useRoutingPut() {
  const { d, api, toast } = useClient();
  return async (body: RoutingPatch, okToast: string, reread?: () => Promise<RoutingPatch>): Promise<boolean> => {
    try {
      // the server validates every field — an invalid one is a 400 with its reason, nothing saved
      await api("/api/routing", { method: "PUT", body: JSON.stringify(body) });
      d({ type: "routing-patch", patch: reread ? await reread() : body });
      toast(okToast);
      return true;
    } catch (e) {
      toast((e as Error).message, true);
      return false;
    }
  };
}
