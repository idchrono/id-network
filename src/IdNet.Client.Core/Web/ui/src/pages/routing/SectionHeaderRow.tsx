// One static section header row for both Traffic rules tables (plan static-exit-node-groups): the Domain rules editor renders one per
// exit node (its rules), the App rules editor one per exit node + "this device" + the follow-target bucket (its apps). The sections are
// STATIC — derived from the live advertisement plus what is stored — so the row is a slim thing: fold chevron, section label, member
// count, the gateway's own on/off switch and "+ add …" writing straight into the section. There is no name to rename, no gateway to
// pick and nothing to delete: the group entities are gone. An offline gateway's header renders dimmed (its stored members stay listed,
// editable and switchable — switch them on and the traffic follows again when the node returns). The fold state is LOCAL React owned by
// the editor keyed on the gateway id (stable across refetches, unlike the old group uids), default folded.
import { Badge, Button, ChevronDownIcon, ChevronRightIcon, Input, Td, TrSection } from "@idnet/ui";

export default function SectionHeaderRow({
  gateway,
  label,
  colSpan,
  memberNoun,
  memberCount,
  off,
  offline,
  inert,
  collapsed,
  onToggle,
  onSwitch,
  onAdd,
  addId,
  addLabel,
  addDisabled = false,
  addDisabledTitle,
}: {
  gateway: string; // the section id: a node id, "local" or "" (follow target) — the switch's stable DOM id suffix
  label: string; // gatewayLabel / the follow-target words
  colSpan: number; // the table's column count (domain rows 3, app rows 2)
  memberNoun: string; // "rules" | "apps" — the chevron title's noun and the count's word
  memberCount: number;
  off: boolean; // the gateway is on the draft's off-list — the row dims, its members dim with it (kept, not applied)
  offline: boolean; // the node is not in the live advertisement — the header itself dims
  inert: boolean; // the controls disable on an inert host; folding stays live
  collapsed: boolean;
  onToggle: () => void;
  onSwitch: (on: boolean) => void;
  onAdd: () => void;
  addId: string;
  addLabel: string; // "+ add rule" | "+ add app"
  addDisabled?: boolean; // a section that cannot take new members on this host (e.g. "this device" with platform.appLocal === false)
  addDisabledTitle?: string; // why, shown as the button's title
}) {
  const sectionName = `section ${label}`;
  return (
    // a section header in the compact card layout (.rt-section) — the member rows below it are the cards; the id is the editors'
    // test hook, member-noun-prefixed so the two tables of the sub-tab (both mounted) never share one; data-section carries the raw gateway ("" renders as an empty attribute)
    <TrSection className={"er-group" + (off ? " off" : "") + (offline ? " dim" : "")} id={`${memberNoun === "rules" ? "domain" : "app"}-section-${gateway}`} data-section={gateway}>
      <Td colSpan={colSpan}>
        <div className="er-group-cell">
          <Button
            variant="ghost"
            aria-label={(collapsed ? "expand " : "collapse ") + sectionName}
            title={collapsed ? `show ${label}${memberCount === 1 ? ` ${memberNoun.replace(/s$/, "")}` : ` ${memberNoun}`}` : `hide ${label} ${memberNoun}`}
            aria-expanded={!collapsed}
            onClick={onToggle}
          >
            {collapsed ? <ChevronRightIcon /> : <ChevronDownIcon />}
            <span className="btn-label">{(collapsed ? "expand " : "collapse ") + sectionName}</span>
          </Button>
          <Input
            type="checkbox"
            id={`${memberNoun === "rules" ? "domain" : "app"}-section-enabled-${gateway}`}
            className="group-switch"
            aria-label={`enable ${sectionName}`}
            title={off ? `off — the ${label} ${memberNoun} are kept, not applied` : `on — the ${label} ${memberNoun} apply`}
            checked={!off}
            disabled={inert}
            onChange={(e) => onSwitch(e.target.checked)}
          />
          <span className="er-gname">{label}</span>
          <span className="er-gmeta">
            {off && <Badge className="group-off">off</Badge>}
            {offline && <Badge className="group-off" title="this node is not advertised right now — its stored members are kept">offline</Badge>}
            <span className="dim">{memberCount} {memberCount === 1 ? memberNoun.replace(/s$/, "") : memberNoun}</span>
          </span>
          <Button variant="ghost" id={addId} disabled={inert || addDisabled} title={addDisabled && addDisabledTitle ? addDisabledTitle : undefined} onClick={onAdd}>
            {addLabel}
          </Button>
        </div>
      </Td>
    </TrSection>
  );
}
