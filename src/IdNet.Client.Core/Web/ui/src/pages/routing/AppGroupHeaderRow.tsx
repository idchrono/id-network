// An app group's header row (plan traffic-rules-app-groups) — GroupHeaderRow's twin for the app groups table: rename + gateway pick
// happen IN PLACE and persist with the Traffic rules sub-tab's ONE Save. The name is a local draft committed on blur/Enter: empty
// reverts, a duplicate among the app groups (case-insensitive, like the server's check) toasts + reverts — any real Save click blurs
// the input first, so the store holds the committed name at save time. The chevron toggles this group's member rows (visibility is
// LOCAL state owned by AppGroupsEditor, name-keyed, default all folded); a rename tells the editor so an open group stays open. No ↑/↓:
// the order of app groups means nothing to the user. Deleting a group takes its apps with it (they leave every group); a non-empty
// group asks first. The gateway select is AppGatewayOptions: a "not chosen" group (migrated from the old flat app list) on a host that
// picks a node per app is highlighted with "pick an exit node" — the save refuses it until one is picked; on a per-app VPN (Android) a
// "this device" group says that its apps stay outside the VPN, without mesh access. Everything is disabled in Mesh only (inert).
// Plan traffic-rules-switches: a checkbox before the name ("enable group <name>", id minted on the uid) is the group's own switch — a
// draft; off dims the row (tr.off) and tags it "off": its apps stay members and editable but act as if in no group once saved.
import { useEffect, useState } from "react";
import { APP_LOCAL_OUTSIDE_VPN, AppGatewayOptions, type GatewayOption } from "../../components/GatewayOptions";
import { useClient } from "../../client";
import { useConfirm } from "../../components/Confirm";
import { ChevronDownIcon, ChevronRightIcon } from "../../components/icons";
import type { AppGroupDraft, PlatformInfo } from "../../types";
import { LOCAL_EXIT } from "../../utils";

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
  const { d, toast, getState } = useClient();
  const ask = useConfirm();
  const [nameDraft, setNameDraft] = useState(g.name);

  useEffect(() => {
    setNameDraft(g.name);
  }, [g.name]);

  const commit = () => {
    const name = nameDraft.trim();
    if (!name) {
      setNameDraft(g.name); // empty: revert — an app group always has a name
      return;
    }
    // read at commit time (not subscribed): every header re-rendering on every app-group edit would buy nothing
    if (getState().appGroups.some((x) => x.uid !== g.uid && x.name.toLowerCase() === name.toLowerCase())) {
      toast(`an app group named “${name}” already exists`, true);
      setNameDraft(g.name);
      return;
    }
    if (name !== g.name) {
      d({ type: "rename-app-group", uid: g.uid, to: name });
      onRenamed(g.name, name);
    }
  };

  const deleteGroup = async () => {
    // the apps go with the group (they simply leave every group); an empty group needs no confirm, like a domain group
    const n = g.apps.length;
    if (n && !(await ask({ title: "Delete app group", message: `delete app group “${g.name}”? its ${n} app(s) leave the traffic rules with it`, confirmLabel: "delete group", danger: true }))) return;
    d({ type: "delete-app-group", uid: g.uid });
  };

  const needsPick = g.gateway === "" && platform?.appExitNodes === true; // a migrated "not chosen" group where a node can be picked
  const outsideVpn = g.gateway === LOCAL_EXIT && platform?.localExit !== true; // a per-app VPN: "this device" apps are outside it

  return (
    // a section header in the compact card layout (.rt-section) — the member rows below it are the cards
    <tr className={"er-group rt-section" + (g.enabled === false ? " off" : "")} role="row" data-app-group={g.name}>
      <td role="cell" data-label="" colSpan={2}>
        <div className="er-group-cell">
          {/* mousedown preventDefault keeps the name input's focus, so a toggle click never commits an in-progress rename via blur */}
          <button
            className="ghost"
            aria-label={(collapsed ? "expand app group " : "collapse app group ") + g.name}
            title={collapsed ? `show ${g.name}'s apps` : `hide ${g.name}'s apps`}
            aria-expanded={!collapsed}
            onMouseDown={(e) => e.preventDefault()}
            onClick={onToggle}
          >
            {collapsed ? <ChevronRightIcon /> : <ChevronDownIcon />}
            <span className="btn-label">{(collapsed ? "expand app group " : "collapse app group ") + g.name}</span>
          </button>
          <input
            type="checkbox"
            id={"app-group-enabled-" + g.uid}
            className="group-switch"
            aria-label={"enable group " + g.name}
            title={g.enabled === false ? "off — its apps are kept, not applied" : "on — its apps follow this group"}
            checked={g.enabled !== false}
            disabled={inert}
            onChange={(e) => d({ type: "set-app-group-enabled", uid: g.uid, on: e.target.checked })}
          />
          <input
            className="er-gname mono"
            aria-label="app group name"
            value={nameDraft}
            placeholder="app group name (e.g. Browsers)"
            spellCheck="false"
            disabled={inert}
            onChange={(e) => setNameDraft(e.target.value)}
            onBlur={commit}
            onKeyDown={(e) => {
              if (e.key === "Enter") e.currentTarget.blur(); // Enter commits, like the DOM "change" event
            }}
          />
          {g.enabled === false && <span className="badge group-off">off</span>}
          <span className="dim">→</span>
          <select
            className={"er-gateway er-ggw" + (needsPick ? " needs-gateway" : "")}
            aria-label={`exit node for app group ${g.name}`}
            aria-invalid={needsPick ? true : undefined}
            value={g.gateway}
            disabled={inert}
            onChange={(e) => d({ type: "set-app-group-gateway", uid: g.uid, gateway: e.target.value })}
          >
            <AppGatewayOptions platform={platform} gwOpts={gwOpts} current={g.gateway} />
          </select>
          {needsPick && <span className="warn-text ag-pick">pick an exit node</span>}
          {outsideVpn && <span className="dim ag-local-note">{APP_LOCAL_OUTSIDE_VPN}</span>}
          <span className="dim ag-count">
            {g.apps.length} app{g.apps.length === 1 ? "" : "s"}
          </span>
          <button className="danger ghost" title={`delete app group ${g.name} — its apps go with it`} disabled={inert} onClick={() => void deleteGroup()}>
            delete group
          </button>
        </div>
      </td>
    </tr>
  );
}
