// The "App rules" section of the Routing page's Traffic rules sub-tab (plan traffic-rules-switches renamed it from "App groups";
// static sections since plan static-exit-node-groups — the named groups are gone): one STATIC section per exit node, plus "this
// device" (direct, outside the tunnel) and — only on hosts that cannot pick a node per app — the "follow the Connection page target"
// bucket. An app assignment sends ALL that app's internet traffic its section's way, ahead of the domain rules (an offline node falls
// back to rules › picked target › auto). A table like the Domain rules editor: static header rows (SectionHeaderRow: fold chevron, the
// gateway's own on/off switch, member count, "+ add app") with their member apps (label + id + remove) — FOLDED by default,
// GATEWAY-ID-keyed local state (stable across refetches, so a save never silently folds the table); no ↑/↓. Moving an app between
// sections is a remove here plus an add there — an app lives in at most ONE section.
// Everything is a DRAFT (store working set): the sub-tab's ONE Save / Discard bar (TrafficRulesPanel) persists or drops it with the
// domain rules. "+ add app" on a header opens AddAppModal pinned to that section — the ONLY place the host's whole inventory renders.
// Capability-gated on /api/state.platform: without `apps` the section is inactive, shows the host's reason (appsReason, else a generic
// line) and fetches NOTHING (/api/apps answers 404 there); with it, /api/apps is fetched once, the first time the Traffic rules sub-tab
// is actually shown (labels + the picker; a failed enumeration leaves the ids without labels). Node sections need `appExitNodes`
// (Linux cgroup v2, Android 10+) — without it apps route through the follow-target bucket (Android 8–9: appExitNodesReason explains);
// the "this device" section needs `appLocal !== false` — else the host's `appLocalReason` shows under the head (macOS until its
// reflection ships); `appPaths` (macOS) adds the picker's "add by path" row. Inert in Mesh only (plan #74: controls disabled, folding
// kept — the why is the page-level #routing-inert banner, no per-section copy). On a per-app tunnel (Android: no per-destination
// routing) with "this device" as the unmatched target, a draft without any tunnel app warns that the next connect would reach only the
// mesh — computed from the draft's EFFECTIVE view (activeAppSections: the section switch AND each gateway's off-list), so the warning
// shows BEFORE the save that would cause it. Plan traffic-rules-switches: #app-rules-enabled ("on", next to the apply badge; disabled
// while inert; no switch at all on the unavailable variant) switches the whole section, each header row its gateway — drafts saved by
// the bar. Off keeps every assignment stored and editable: #app-rules-off says so, an off section's member rows are dimmed (tr.off).
import { useEffect, useState, type ReactNode } from "react";
import { appLocalWhy } from "../../components/GatewayOptions";
import { ApplyBadge, EmptyState, IconButton, Input, Panel, SectionHead, SettingLine, Table, TableWrap, Td, TrashIcon, Tr } from "@idnet/ui";
import { useClient } from "../../client";
import { shallowEqual, useStore } from "../../store";
import type { AppEntry, AppsResponse } from "../../types";
import { FOLLOW_TARGET, LOCAL_EXIT, SECTION_OFF_NOTE, activeAppSections, appSectionIds, sectionLabel, tunnelApps, unmatchedTarget } from "../../utils";
import AddAppModal from "./AddAppModal";
import SectionHeaderRow from "./SectionHeaderRow";

const NO_APPS_REASON = "app selection is not available on this device";
const NO_APP_NODES_REASON = "choosing an exit node per app is not available on this device";

export default function AppGroupsEditor() {
  const { d, api } = useClient();
  const s = useStore(
    (x) => ({
      // THE gate — the capability flag, not the OS name (no flag: false or absent)
      enabled: x.st.platform?.apps === true,
      reason: x.st.platform?.appsReason?.trim() || NO_APPS_REASON,
      platform: x.st.platform,
      gateways: x.st.gateways,
      // Wording only: Linux and macOS re-read the app rules while app mode is on (edits reach new connections live); Android bakes them at connect.
      live: ["linux", "macos"].includes(String(x.st.platform?.name || "").toLowerCase()),
      // A per-app tunnel (no per-destination routing: Android) with "this device" as the unmatched target: only tunnel apps use the tunnel at all.
      appsOnlyTarget: x.st.platform?.localExit !== true && unmatchedTarget(x.exitDefault) === LOCAL_EXIT,
      mesh: x.routeMode === "mesh",
      shown: x.page === "routing" && x.routingSub === "rules",
      apps: x.apps,
      appOff: x.appOff, // plan static-exit-node-groups: the draft's off-listed gateways (per-section switches)
      appRulesEnabled: x.appRulesEnabled, // plan traffic-rules-switches: the section switch (draft)
    }),
    shallowEqual,
  );

  const [inventory, setInventory] = useState<AppEntry[] | null>(null); // null until /api/apps answers (or fails)
  const [failed, setFailed] = useState(false);
  // "+ add app" is pinned to the section whose header opened it (null = closed); its picked app joins that gateway.
  const [picking, setPicking] = useState<string | null>(null);
  // Which sections are unfolded — keyed on the GATEWAY ID (see the file header), nothing persisted.
  const [expanded, setExpanded] = useState<Set<string>>(new Set());

  // Fetched once, the first time the Traffic rules sub-tab is visible on a capable host — never without platform.apps === true.
  const wantInventory = s.enabled && s.shown && inventory === null && !failed;
  useEffect(() => {
    if (!wantInventory) return;
    let dead = false;
    api<AppsResponse>("/api/apps")
      .then((r) => !dead && setInventory(r.apps || []))
      .catch(() => !dead && setFailed(true)); // the assigned ids still render, just without labels
    return () => {
      dead = true;
    };
  }, [api, wantInventory]);

  const toggleSection = (id: string) => {
    setExpanded((prev) => {
      const next = new Set(prev);
      if (next.has(id)) next.delete(id);
      else next.add(id);
      return next;
    });
  };
  // the picker hands an app back: into the draft under the pinned gateway, and that section unfolds so the app is visible
  const addApp = (app: string) => {
    if (picking === null) return;
    d({ type: "add-app", gateway: picking, app });
    setExpanded((prev) => (prev.has(picking) ? prev : new Set(prev).add(picking)));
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

  const memberRow = (gateway: string, id: string): ReactNode => {
    const label = labels.get(id); // gone from the inventory (uninstalled) or no inventory at all → the id alone
    return (
      // a member of a switched-off section is dimmed with its header (plan traffic-rules-switches) — still assigned, still removable
      <Tr key={gateway + "/" + id} data-app={id} className={s.appOff.includes(gateway) ? "off" : undefined}>
        <Td label="app">
          {label !== undefined && (
            <>
              <span>{label}</span>{" "}
            </>
          )}
          <span className="dim mono">{id}</span>
        </Td>
        <Td className="row-actions">
          <IconButton id={"app-remove-" + id} className="danger" label={`remove ${label ?? id}`} title={`remove ${label ?? id} from the ${sectionLabel(gateway, s.gateways)} section`} disabled={inert} onClick={() => d({ type: "remove-app", gateway, app: id })}>
            <TrashIcon />
            <span className="btn-label">remove</span>
          </IconButton>
        </Td>
      </Tr>
    );
  };

  const sections = appSectionIds(s.gateways, s.apps, s.appOff, s.platform?.appExitNodes !== true);
  const advertised = new Set((s.gateways || []).map((g) => g.nodeId));
  const rows: ReactNode[] = [];
  for (const id of sections) {
    const members = s.apps.filter((a) => a.gateway === id).map((a) => a.app); // contiguous by construction — canonical order keeps one block per section
    const collapsed = !expanded.has(id);
    rows.push(
      <SectionHeaderRow
        key={id}
        gateway={id}
        label={sectionLabel(id, s.gateways)}
        colSpan={2}
        memberNoun="apps"
        memberCount={members.length}
        off={s.appOff.includes(id)}
        offline={id !== LOCAL_EXIT && id !== FOLLOW_TARGET && !advertised.has(id)} // stored assignments of a node offline right now — kept, dimmed, switchable back on
        inert={inert}
        collapsed={collapsed}
        onToggle={() => toggleSection(id)}
        onSwitch={(on) => d({ type: "set-app-off", gateway: id, on })}
        onAdd={() => setPicking(id)}
        addId={`add-app-${id}`}
        addLabel="+ add app"
        addDisabled={id === LOCAL_EXIT && s.platform?.appLocal === false} // the host says apps cannot use this device — same refusal the old gateway picker drew on the option
        addDisabledTitle={id === LOCAL_EXIT && s.platform?.appLocal === false && localWhy ? localWhy : undefined}
      />,
    );
    if (!collapsed) for (const m of members) rows.push(memberRow(id, m)); // folded: the section is its header alone
  }

  return (
    <Panel id="app-groups-editor">
      {/* a section head inside the Traffic rules sub-tab — kit SectionHead level=3 (.sub = mid-card spacing); its save / discard live on the sub-tab's bar */}
      <SectionHead
        className="sub"
        level={3}
        title={
          <>
            App rules
            {/* when SAVED app-rule edits take effect — exactly ONE badge per host (plan #74): Linux / macOS re-read them while the
                section is on (edits reach new connections within seconds), so the live badge's wording carries the on/off-switch nuance;
                everything else — Android bakes the rules at connect — keeps the next-connect wording */}
            {s.live ? (
              <ApplyBadge kind="live" wording="while app rules are on, saved edits reach new connections within seconds — switching the section on or off applies at the next connect" />
            ) : (
              <ApplyBadge kind="next-connect" />
            )}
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
        <span className="dim">apps whose whole traffic goes one way — through an exit node or out this device</span>
      </SectionHead>
      {!s.appRulesEnabled && (
        <p id="app-rules-off" className="dim hint">
          {SECTION_OFF_NOTE}
        </p>
      )}
      {nodesWhy && (
        <p id="app-groups-nodes-unavailable" className="dim hint">
          {nodesWhy} — apps route through the target bucket or out this device
        </p>
      )}
      {localWhy && (
        <p id="app-groups-local-unavailable" className="dim hint">
          {localWhy} — apps route through an exit node for now
        </p>
      )}
      {/* "this device" as the target with no tunnel app in the draft must be impossible to miss (that connect falls back to mesh only) */}
      {s.appsOnlyTarget && tunnelApps(activeAppSections(s)).length === 0 && (
        <p id="app-groups-empty-warning" className="warn-text">
          no app uses the tunnel — only the mesh is reachable, internet goes direct
        </p>
      )}
      <TableWrap>
        <Table id="app-groups" headless columns={["app", ""]}>
          {rows}
        </Table>
      </TableWrap>
      {!s.apps.length && (
        <EmptyState id="app-groups-empty">
          no app rules — every app follows the domain rules and the unmatched-traffic target. “+ add app” on an exit node above writes its first one.
        </EmptyState>
      )}
      {picking !== null && (
        <AddAppModal
          inventory={inventory}
          taken={s.apps.map((a) => ({ app: a.app, section: sectionLabel(a.gateway, s.gateways) }))}
          gatewayLabel={sectionLabel(picking, s.gateways)}
          failed={failed}
          appPaths={s.platform?.appPaths === true}
          onAdd={addApp}
          onClose={() => setPicking(null)}
        />
      )}
    </Panel>
  );
}
