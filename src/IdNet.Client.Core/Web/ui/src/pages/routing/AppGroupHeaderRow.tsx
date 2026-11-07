// The App rules group header row (plan traffic-rules-app-groups) — a thin adapter over GroupHeaderRowBase (plan #92
// code-twin consolidation): the rename/switch/fold/delete semantics live in the base, shared with the domain groups.
// This side's specifics: no ↑/↓ (the order of app groups means nothing to the user), the app pick/count notes as the
// slot, and the gateway select is AppGatewayOptions — a "not chosen" group (follows the Connection page target) on a
// host that picks a node per app is highlighted with "pick an exit node" (the save refuses it until one is picked);
// on a per-app tunnel (Android) a "this device" group says that its apps stay outside the tunnel, without mesh
// access. A rename tells the editor (onRenamed) so an open group stays open — the fold state is name-keyed.
// Everything is disabled in Mesh only (inert).
import { APP_LOCAL_OUTSIDE_VPN, AppGatewayOptions, type GatewayOption } from "../../components/GatewayOptions";
import { useClient } from "../../client";
import type { AppGroupDraft, PlatformInfo } from "../../types";
import { LOCAL_EXIT } from "../../utils";
import GroupHeaderRowBase from "./GroupHeaderRowBase";

export default function AppGroupHeaderRow({
  g,
  gwOpts,
  platform,
  inert,
  collapsed,
  onToggle,
  onRenamed,
}: {
  g: AppGroupDraft;
  gwOpts: GatewayOption[];
  platform?: PlatformInfo | null;
  inert: boolean;
  collapsed: boolean;
  onToggle: () => void;
  onRenamed: (from: string, to: string) => void;
}) {
  const { d, getState } = useClient();

  const needsPick = g.gateway === "" && platform?.appExitNodes === true; // a "not chosen" group where a node can be picked
  const outsideVpn = g.gateway === LOCAL_EXIT && platform?.localExit !== true; // a per-app tunnel: "this device" apps are outside it

  return (
    <GroupHeaderRowBase
      g={g}
      noun="app group"
      memberNoun="apps"
      inert={inert}
      collapsed={collapsed}
      onToggle={onToggle}
      colSpan={2}
      dataAppGroup={g.name}
      switchId={"app-group-enabled-" + g.uid}
      switchTitleOn="on — its apps follow this group"
      switchTitleOff="off — its apps are kept, not applied"
      onEnabled={(on) => d({ type: "set-app-group-enabled", uid: g.uid, on })}
      namePlaceholder="app group name (e.g. Browsers)"
      getSiblings={() => getState().appGroups} // read at commit time (not subscribed): every header re-rendering on every app-group edit would buy nothing
      duplicateToast={(name) => `an app group named “${name}” already exists`} // case-insensitive, like the server's check
      onRename={(to) => {
        d({ type: "rename-app-group", uid: g.uid, to });
        onRenamed(g.name, to);
      }}
      memberCount={() => g.apps.length}
      deleteConfirmTitle="Delete app group"
      deleteConfirmMessage={(name, count) => `delete app group “${name}”? its ${count} app(s) leave the traffic rules with it`} // the apps go with the group (they simply leave every group)
      deleteTitle={`delete app group ${g.name} — its apps go with it`}
      needsGateway={needsPick}
      onGateway={(gateway) => d({ type: "set-app-group-gateway", uid: g.uid, gateway })}
      gatewayOptions={<AppGatewayOptions platform={platform} gwOpts={gwOpts} current={g.gateway} />}
      onDelete={() => d({ type: "delete-app-group", uid: g.uid })}
    >
      {needsPick && <span className="warn-text ag-pick">pick an exit node</span>}
      {outsideVpn && <span className="dim ag-local-note">{APP_LOCAL_OUTSIDE_VPN}</span>}
      <span className="dim ag-count">
        {g.apps.length} app{g.apps.length === 1 ? "" : "s"}
      </span>
    </GroupHeaderRowBase>
  );
}
