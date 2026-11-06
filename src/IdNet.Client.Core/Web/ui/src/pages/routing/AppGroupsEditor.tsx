// The "App rules" section of the Routing page's Traffic rules sub-tab (plan traffic-rules-switches renamed it from "App groups" — the
// section and its texts only: texts about ONE group keep "app group", code and JSON keep appGroups) — the app groups (plan
// traffic-rules-app-groups; the successor of the retired Apps sub-tab's flat app list — plan full-tunnel-app-domain-rules, android-web-ui-parity task 09, linux-per-app-split-tunnel): apps collected into named
// groups, each with ONE gateway like a domain group — an exit node, "this device" (direct, outside the tunnel) or, for a group that never
// chose, "follow the Connection page target" (""). An app group outranks every domain rule: its apps send ALL their
// internet traffic its way (an offline node falls back to rules › picked target › auto). A table like the domain groups: header rows
// (AppGroupHeaderRow: fold chevron, name, gateway, app count, delete) with their member apps (label + id + remove) — FOLDED by default,
// name-keyed local state (uids are re-minted on every refetch/discard, so a save or a discard must not silently fold the table); no ↑/↓.
// Everything is a DRAFT (store working set): the sub-tab's ONE Save / Discard bar (TrafficRulesPanel) persists or drops it with the
// domain rules. "+ new group" (#new-app-group) opens NewAppGroupModal; "+ add app" opens AddAppModal — the ONLY place the host's whole inventory
// renders — with a group select defaulting to the last group used. Capability-gated on /api/state.platform: without `apps` the section
// is inactive, shows the host's reason (appsReason, else a generic line) and fetches NOTHING (/api/apps answers 404 there); with it,
// /api/apps is fetched once, the first time the Traffic rules sub-tab is actually shown (labels + the picker; a failed enumeration
// leaves the ids without labels). Node options need `appExitNodes` (Linux cgroup v2, Android 10+) — else they are disabled with
// `appExitNodesReason` (Android 8–9); "this device" needs `appLocal !== false` — else it is disabled and the host's `appLocalReason` shows
// under the head (macOS until its reflection ships); `appPaths` (macOS) adds the picker's "add by path" row. Inert in Mesh only (plan #74: controls disabled, folding kept — the why is the page-level #routing-inert banner, no per-section copy). On a per-app tunnel
// (Android: no per-destination routing) with "this device" as the unmatched target, a draft without any tunnel app warns that the next
// connect would reach only the mesh — computed from the draft's EFFECTIVE view (activeAppGroups: the section switch and each group's), so
// the warning shows BEFORE the save that would cause it. Plan traffic-rules-switches: #app-rules-enabled ("on", next to the apply badge;
// disabled while inert; no switch at all on the unavailable variant) switches the whole section, each header row its group
// (AppGroupHeaderRow) — drafts saved by the bar. Off keeps every group and app stored and editable: #app-rules-off says so, an off
// group's member rows are dimmed (tr.off).
import { useEffect, useMemo, useState, type ReactNode } from "react";
import { appLocalWhy } from "../../components/GatewayOptions";
import { ApplyBadge, Button, EmptyState, IconButton, Input, SectionHead, SettingLine, Table, TableWrap, Td, TrashIcon, Tr } from "@idnet/ui";
import { useClient } from "../../client";
import { shallowEqual, useStore } from "../../store";
import type { AppEntry, AppGroupDraft, AppsResponse } from "../../types";
import { LOCAL_EXIT, SECTION_OFF_NOTE, activeAppGroups, appGatewayOptionIds, gatewayLabel, tunnelApps, unmatchedTarget } from "../../utils";
import AddAppModal from "./AddAppModal";
import AppGroupHeaderRow from "./AppGroupHeaderRow";
import NewAppGroupModal from "./NewAppGroupModal";

const NO_APPS_REASON = "app selection is not available on this device";
const NO_APP_NODES_REASON = "choosing an exit node per app is not available on this device";

export default function AppGroupsEditor() {
  const { d, api, getState } = useClient();
  const s = useStore(
    (x) => ({
      // THE gate — the capability flag, not the OS name (no flag: false or absent)
      enabled: x.st.platform?.apps === true,
      reason: x.st.platform?.appsReason?.trim() || NO_APPS_REASON,
      platform: x.st.platform,
      gateways: x.st.gateways,
      // Wording only: Linux and macOS re-read the app groups while app mode is on (edits reach new connections live); Android bakes them at connect.
      live: ["linux", "macos"].includes(String(x.st.platform?.name || "").toLowerCase()),
      // A per-app tunnel (no per-destination routing: Android) with "this device" as the unmatched target: only tunnel apps use the tunnel at all.
      appsOnlyTarget: x.st.platform?.localExit !== true && unmatchedTarget(x.exitDefault) === LOCAL_EXIT,
      mesh: x.routeMode === "mesh",
      shown: x.page === "routing" && x.routingSub === "rules",
      appGroups: x.appGroups,
      appRulesEnabled: x.appRulesEnabled, // plan traffic-rules-switches: the section switch (draft)
    }),
    shallowEqual,
  );
  // the node options as an id list compared item by item — typing a domain pattern (a new exitRules array) never re-renders this table
  const gwIds = useStore((x) => appGatewayOptionIds(x.st.gateways, x.exitRules, x.exitDefault, x.appGroups), shallowEqual);
  const gwOpts = useMemo(() => gwIds.map((id) => ({ id, label: gatewayLabel(id, s.gateways) })), [gwIds, s.gateways]);

  const [inventory, setInventory] = useState<AppEntry[] | null>(null); // null until /api/apps answers (or fails)
  const [failed, setFailed] = useState(false);
  const [showNewGroup, setShowNewGroup] = useState(false);
  const [picking, setPicking] = useState(false);
  // Which groups are unfolded and which one "+ add app" targets by default — both by NAME (see the file header), nothing persisted.
  const [expanded, setExpanded] = useState<Set<string>>(new Set());
  const [lastGroup, setLastGroup] = useState<string | null>(null);

  // Fetched once, the first time the Traffic rules sub-tab is visible on a capable host — never without platform.apps === true.
  const wantInventory = s.enabled && s.shown && inventory === null && !failed;
  useEffect(() => {
    if (!wantInventory) return;
    let dead = false;
    api<AppsResponse>("/api/apps")
      .then((r) => !dead && setInventory(r.apps || []))
      .catch(() => !dead && setFailed(true)); // the grouped ids still render, just without labels
    return () => {
      dead = true;
    };
  }, [api, wantInventory]);

  const toggleGroup = (name: string) => {
    setExpanded((prev) => {
      const next = new Set(prev);
      if (next.has(name)) next.delete(name);
      else next.add(name);
      return next;
    });
  };
  // a rename keeps an unfolded group unfolded (and the picker's default group) — the keys are names
  const renamed = (from: string, to: string) => {
    setExpanded((prev) => {
      if (!prev.has(from)) return prev;
      const next = new Set(prev);
      next.delete(from);
      next.add(to);
      return next;
    });
    setLastGroup((prev) => (prev === from ? to : prev));
  };
  // the picker hands (group, app) back: into the draft, remembered as the default group, and that group unfolds so the app is visible
  const addApp = (groupUid: string, app: string) => {
    d({ type: "add-app", groupUid, app });
    const g = getState().appGroups.find((x) => x.uid === groupUid);
    if (!g) return;
    setLastGroup(g.name);
    setExpanded((prev) => (prev.has(g.name) ? prev : new Set(prev).add(g.name)));
  };

  if (!s.enabled) {
    return (
      <div id="app-groups-editor">
        <SectionHead className="sub" level={3} title="App rules" />
        <p id="app-groups-unavailable" className="dim hint">
          {s.reason}
        </p>
      </div>
    );
  }

  const inert = s.mesh;
  const labels = new Map((inventory ?? []).map((a) => [a.package, a.label]));
  const nodesWhy = s.platform?.appExitNodes === true ? null : s.platform?.appExitNodesReason?.trim() || NO_APP_NODES_REASON;
  const localWhy = s.platform?.appLocal === false ? appLocalWhy(s.platform) : null;
  const defaultGroup = s.appGroups.find((g) => g.name === lastGroup) ?? s.appGroups[0];

  const memberRow = (g: AppGroupDraft, id: string): ReactNode => {
    const label = labels.get(id); // gone from the inventory (uninstalled) or no inventory at all → the id alone
    return (
      // a member of a switched-off group is dimmed with its header (plan traffic-rules-switches) — still a member, still removable
      <Tr key={g.uid + "/" + id} data-app={id} className={g.enabled === false ? "off" : undefined}>
        <Td label="app">
          {label !== undefined && (
            <>
              <span>{label}</span>{" "}
            </>
          )}
          <span className="dim mono">{id}</span>
        </Td>
        <Td className="row-actions">
          <IconButton id={"app-remove-" + id} className="danger" label={`remove ${label ?? id}`} title={`remove ${label ?? id} from ${g.name}`} disabled={inert} onClick={() => d({ type: "remove-app", groupUid: g.uid, app: id })}>
            <TrashIcon />
            <span className="btn-label">remove</span>
          </IconButton>
        </Td>
      </Tr>
    );
  };

  const rows: ReactNode[] = [];
  for (const g of s.appGroups) {
    const collapsed = !expanded.has(g.name);
    rows.push(<AppGroupHeaderRow key={g.uid} g={g} gwOpts={gwOpts} platform={s.platform} inert={inert} collapsed={collapsed} onToggle={() => toggleGroup(g.name)} onRenamed={renamed} />);
    if (!collapsed) for (const id of g.apps) rows.push(memberRow(g, id)); // folded: the group is its header alone
  }

  return (
    <div id="app-groups-editor">
      {/* a section head inside the Traffic rules sub-tab — kit SectionHead level=3 (.sub = mid-card spacing); its save / discard live on the sub-tab's bar */}
      <SectionHead
        className="sub"
        level={3}
        title={
          <>
            App rules
            {/* when SAVED app-group edits take effect — exactly ONE badge per host (plan #74): Linux / macOS re-read the groups while the
                section is on (edits reach new connections within seconds), so the live badge's wording carries the on/off-switch nuance;
                everything else — Android bakes the rules at connect — keeps the next-connect wording */}
            {s.live ? (
              <ApplyBadge kind="live" wording="while app rules are on, saved edits reach new connections within seconds — switching the section on or off applies at the next connect" />
            ) : (
              <ApplyBadge kind="next-connect" />
            )}
          </>
        }
        actions={
          <>
            <Button id="new-app-group" variant="ghost" disabled={inert} onClick={() => setShowNewGroup(true)}>
              + new group
            </Button>
            {/* an app can only join an existing group — with none yet there is nowhere to put one, so the button waits for a group */}
            <Button id="add-app" variant="ghost" disabled={inert || s.appGroups.length === 0} title={!s.appGroups.length ? "create an app group first" : undefined} onClick={() => setPicking(true)}>
              + add app
            </Button>
          </>
        }
      >
        {/* plan traffic-rules-switches: the section switch — a draft saved by the bar; when it applies is the h3's single badge */}
        <SettingLine className="section-switch">
          <Input
            type="checkbox"
            id="app-rules-enabled"
            checked={s.appRulesEnabled}
            disabled={inert}
            onChange={(e) => d({ type: "set-app-rules-enabled", on: e.target.checked })}
          />{" "}
          on
        </SettingLine>
        <span className="dim">apps whose whole traffic goes one way — through an exit node or out this device — ahead of the domain rules</span>
      </SectionHead>
      {!s.appRulesEnabled && (
        <p id="app-rules-off" className="dim hint">
          {SECTION_OFF_NOTE}
        </p>
      )}
      {nodesWhy && (
        <p id="app-groups-nodes-unavailable" className="dim hint">
          {nodesWhy} — a group can send its apps out this device or follow the Connection page target
        </p>
      )}
      {localWhy && (
        <p id="app-groups-local-unavailable" className="dim hint">
          {localWhy} — a group sends its apps through an exit node for now
        </p>
      )}
      {/* "this device" as the target with no tunnel app in the draft must be impossible to miss (that connect falls back to mesh only) */}
      {s.appsOnlyTarget && tunnelApps(activeAppGroups(s)).length === 0 && (
        <p id="app-groups-empty-warning" className="warn-text">
          no app group uses the tunnel — only the mesh is reachable, internet goes direct
        </p>
      )}
      <TableWrap>
        <Table id="app-groups" columns={["app", ""]}>
          {rows}
        </Table>
      </TableWrap>
      {!s.appGroups.length && (
        <EmptyState id="app-groups-empty">
          no app rules — every app follows the domain rules and the unmatched-traffic target.
        </EmptyState>
      )}
      {showNewGroup && <NewAppGroupModal gwOpts={gwOpts} onCreated={(name) => setLastGroup(name)} onClose={() => setShowNewGroup(false)} />}
      {picking && defaultGroup && (
        <AddAppModal inventory={inventory} groups={s.appGroups} defaultGroupUid={defaultGroup.uid} failed={failed} appPaths={s.platform?.appPaths === true} onAdd={addApp} onClose={() => setPicking(false)} />
      )}
    </div>
  );
}
