// The exit-node gateway picker shared by rule rows, group headers and the new-group modal — app.js's gwOptionsHtml.
// First option is the "local" sentinel (plan local-exit-node): on unsupported OSes it stays VISIBLE but disabled with the
// reason in its tooltip, so a saved row that already names it still renders. Selection itself lives on the parent <select>
// (controlled by the store), like every React select — the option list is pure presentation.
import type { ExitRule, GatewayInfo } from "../types";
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
