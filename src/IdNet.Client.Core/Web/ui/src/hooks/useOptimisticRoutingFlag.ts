// The optimistic routing.json checkbox (the Connection page's "Full tunnel", the Routing page's exit-routing master
// switch and observe-only capture): flip the store at once, PUT the one field, toast; on failure revert the box so it
// never lies about state and toast the server's reason.
import { useClient } from "../client";

export type RoutingFlag = "fullTunnel" | "exitEnabled" | "observeDns";

/**
 * @param flag    the store field the checkbox renders
 * @param wireKey the PUT /api/routing body key (exitEnabled travels as "exitRulesEnabled")
 * @param okToast the success message for the new value
 */
export function useOptimisticRoutingFlag(flag: RoutingFlag, wireKey: string, okToast: (on: boolean) => string) {
  const { d, api, toast } = useClient();
  return async (on: boolean) => {
    d({ type: "routing-patch", patch: { [flag]: on } });
    try {
      await api("/api/routing", { method: "PUT", body: JSON.stringify({ [wireKey]: on }) });
      toast(okToast(on));
    } catch (e) {
      d({ type: "routing-patch", patch: { [flag]: !on } }); // revert the box on failure so it never lies about state
      toast((e as Error).message, true);
    }
  };
}
