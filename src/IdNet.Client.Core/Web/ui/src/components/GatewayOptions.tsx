// Leftovers of the gateway pickers that died with the group editors (plan static-exit-node-groups — sections are static now, no
// gateway is picked in the Traffic rules tab): only the "this device unavailable for app rules" reason lives on, quoted under the
// App rules head on hosts where platform.appLocal === false.
import type { PlatformInfo } from "../types";

// Why apps cannot take "this device" on this host (platform.appLocal === false): the host's reason, else a generic line.
export function appLocalWhy(platform?: PlatformInfo | null): string {
  return platform?.appLocalReason?.trim() || "this device is not available for app rules here";
}
