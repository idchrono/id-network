// The exit-node gateway picker shared by rule rows, group headers and the new-group modal — app.js's gwOptionsHtml.
// First option is the "local" sentinel (plan local-exit-node): on unsupported OSes it stays VISIBLE but disabled with the
// reason in its tooltip, so a saved row that already names it still renders. Selection itself lives on the parent <select>
// (controlled by the store), like every React select — the option list is pure presentation. AppGatewayOptions is the app-group
// twin (plan traffic-rules-app-groups), gated by the app capabilities instead of per-destination routing.
import type { ExitRule, GatewayInfo, PlatformInfo } from "../types";
import { LOCAL_EXIT, gatewayLabel, gatewayOptionIds } from "../utils";

export interface GatewayOption {
  id: string;
  label: string;
}

export function gatewayOptions(
  gateways: GatewayInfo[] | null | undefined,
  rules: ExitRule[],
  exitDefault: string,
): GatewayOption[] {
  return gatewayOptionIds(gateways, rules, exitDefault).map((id) => ({ id, label: gatewayLabel(id, gateways) }));
}

export function LocalExitOption({
  platform,
}: {
  platform?: { localExit?: boolean; localExitReason?: string | null } | null;
}) {
  const supported = platform?.localExit === true;
  return (
    <option
      value={LOCAL_EXIT}
      disabled={!supported}
      title={supported ? undefined : platform?.localExitReason || "not supported on this OS"}
    >
      {supported ? "this device (own internet)" : "this device (own internet) — not available here"}
    </option>
  );
}

// Why an app group cannot take "this device" on this host (platform.appLocal === false): the host's reason, else a generic line.
export function appLocalWhy(platform?: PlatformInfo | null): string {
  return platform?.appLocalReason?.trim() || "this device is not available for app groups here";
}

// "this device" for an app group on a per-app VPN (no per-destination routing: Android): its apps stay OUTSIDE the VPN — no mesh either.
export const APP_LOCAL_OUTSIDE_VPN = "outside the VPN — no mesh access";

// The app-group gateway picker's options (plan traffic-rules-app-groups), shared by the group header rows and the new-app-group modal.
// "follow the Connection page target" (gateway "" — a group migrated from the old app list that never chose) is listed while it is the
// current value and stays SELECTABLE only on a host that cannot pick a node per app (Android 8–9: the one way to put apps into the
// tunnel there); where nodes can be picked it shows disabled — the row highlights "pick an exit node" and the save refuses it. "this
// device" needs the app list (platform.apps) and a host that can send an app group's traffic out directly (platform.appLocal — false on
// macOS until its reflection ships: listed, so a stored pick still renders, but disabled with appLocalReason; ABSENT — an older backend —
// keeps the old apps-only gate); on a per-app VPN its apps are outside the VPN, without mesh access (said in the tooltip, and next to
// the select by the row). The nodes need platform.appExitNodes — else they stay listed (a stored pick still renders) but disabled with
// the host's reason.
export function AppGatewayOptions({ platform, gwOpts, current }: { platform?: PlatformInfo | null; gwOpts: GatewayOption[]; current: string }) {
  const nodesOk = platform?.appExitNodes === true;
  const nodesWhy = platform?.appExitNodesReason?.trim() || "choosing an exit node per app is not available on this device";
  const localOff = platform?.appLocal === false; // the host lists apps but cannot send a group out this device (macOS phase 1)
  let localTitle = "this device's own internet — direct, outside the tunnel";
  if (localOff) localTitle = appLocalWhy(platform);
  else if (platform?.localExit !== true) localTitle = APP_LOCAL_OUTSIDE_VPN;
  return (
    <>
      {(current === "" || !nodesOk) && (
        <option value="" disabled={nodesOk} title={nodesOk ? "pick an exit node or this device for this group" : "the group's apps use the tunnel — the Connection page target (or auto) decides where they leave"}>
          follow the Connection page target
        </option>
      )}
      <option value={LOCAL_EXIT} disabled={platform?.apps !== true || localOff} title={localTitle}>
        {localOff ? "this device (own internet) — not available here" : "this device (own internet)"}
      </option>
      {gwOpts.map((o) => (
        <option key={o.id} value={o.id} disabled={!nodesOk} title={nodesOk ? undefined : nodesWhy}>
          {o.label}
        </option>
      ))}
    </>
  );
}
