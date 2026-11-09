// One group-header row for both group tables (plan #92 code-twin consolidation): GroupHeaderRow (the Domain rules
// groups) and AppGroupHeaderRow (the App rules groups) are thin adapters over this implementation, so the duplicated
// flow exists once. The name is a local draft committed on blur/Enter — exactly app.js's "change" semantics: empty
// reverts, a case-insensitive duplicate among getSiblings() toasts + reverts, a valid rename carries the members
// along (refs are names) and calls onRename; any real Save click necessarily blurs the input first, so the store
// always holds the committed name at save time. The enable switch (a draft like the rename; off dims the row (tr.off)
// and tags it "off", the members stay editable), the chevron fold (visibility is LOCAL state owned by the editor,
// default all folded) and delete-with-confirm live here too — deleting a group takes its members with it. Each
// adapter keeps its side's slots: the gateway options + change dispatch, the extra nodes between the gateway select
// and the delete button (domain: "+ add rule" + ↑/↓; app: pick/count notes), the switch ids, texts and confirm copy.
import { useEffect, useState, type ReactNode } from "react";
import { Badge, Button, ChevronDownIcon, ChevronRightIcon, Input, Select, Td, TrSection, useConfirm } from "@idnet/ui";
import { useClient } from "../../client";

export interface GroupHeaderRowBaseProps {
  g: { uid: string; name: string; gateway: string; enabled?: boolean };
  noun: string; // "group" | "app group" — the shared aria wording ("expand app group X", "exit node for app group X")
  memberNoun: string; // "rules" | "apps" — the chevron title's noun ("hide X's rules")
  inert: boolean; // the controls disable in Mesh only / without per-destination routing; folding stays live
  collapsed: boolean;
  onToggle: () => void;
  colSpan: number; // the table's column count (domain rows 3, app rows 2)
  dataAppGroup?: string; // the app table's data-app-group hook (absent on domain groups)
  switchId: string;
  switchTitleOn: string;
  switchTitleOff: string;
  onEnabled: (on: boolean) => void;
  namePlaceholder: string;
  getSiblings: () => { uid: string; name: string }[]; // the list the duplicate check runs over (domain: subscribed; app: read at commit time)
  duplicateToast: (name: string) => string;
  onRename: (to: string) => void;
  memberCount: () => number; // read at click time — a non-empty group asks first, an empty one goes straight through
  deleteConfirmTitle: string;
  deleteConfirmMessage: (name: string, count: number) => string;
  deleteTitle?: string;
  needsGateway?: boolean; // a "not chosen" app group where a node can be picked — the select highlights like an invalid field
  onGateway: (gateway: string) => void;
  gatewayOptions: ReactNode; // the select's option list (LocalExitOption + nodes vs AppGatewayOptions)
  onDelete: () => void;
  children?: ReactNode; // this side's slot between the gateway select and the delete button
}

export default function GroupHeaderRowBase({
  g,
  noun,
  memberNoun,
  inert,
  collapsed,
  onToggle,
  colSpan,
  dataAppGroup,
  switchId,
  switchTitleOn,
  switchTitleOff,
  onEnabled,
  namePlaceholder,
  getSiblings,
  duplicateToast,
  onRename,
  memberCount,
  deleteConfirmTitle,
  deleteConfirmMessage,
  deleteTitle,
  needsGateway,
  onGateway,
  gatewayOptions,
  onDelete,
  children,
}: GroupHeaderRowBaseProps) {
  const { toast } = useClient();
  const ask = useConfirm();
  const [nameDraft, setNameDraft] = useState(g.name);

  useEffect(() => {
    setNameDraft(g.name);
  }, [g.name]);

  const commit = () => {
    const name = nameDraft.trim();
    if (!name) {
      setNameDraft(g.name); // empty: revert for now — a group always has a name (the store rejects an empty one at save time with a message either way)
      return;
    }
    if (getSiblings().some((x) => x.uid !== g.uid && x.name.toLowerCase() === name.toLowerCase())) {
      toast(duplicateToast(name), true);
      setNameDraft(g.name);
      return;
    }
    if (name !== g.name) onRename(name);
  };

  const deleteGroup = async () => {
    // the members go with the group (every rule belongs to a group; apps simply leave every group), so say exactly
    // that — and an empty group needs no confirm, as before
    const n = memberCount();
    if (n && !(await ask({ title: deleteConfirmTitle, message: deleteConfirmMessage(g.name, n), confirmLabel: "delete group", danger: true }))) return;
    onDelete();
  };

  return (
    // a section header in the compact card layout (.rt-section) — the member rows below it are the cards
    <TrSection className={"er-group" + (g.enabled === false ? " off" : "")} data-app-group={dataAppGroup}>
      <Td colSpan={colSpan}>
        <div className="er-group-cell">
          {/* mousedown preventDefault keeps the name input's focus, so a toggle click never commits an in-progress rename via blur */}
          <Button
            variant="ghost"
            aria-label={(collapsed ? "expand " + noun + " " : "collapse " + noun + " ") + g.name}
            title={collapsed ? `show ${g.name}'s ${memberNoun}` : `hide ${g.name}'s ${memberNoun}`}
            aria-expanded={!collapsed}
            onMouseDown={(e) => e.preventDefault()}
            onClick={onToggle}
          >
            {collapsed ? <ChevronRightIcon /> : <ChevronDownIcon />}
            <span className="btn-label">{(collapsed ? "expand " + noun + " " : "collapse " + noun + " ") + g.name}</span>
          </Button>
          <Input
            type="checkbox"
            id={switchId}
            className="group-switch"
            aria-label={"enable group " + g.name}
            title={g.enabled === false ? switchTitleOff : switchTitleOn}
            checked={g.enabled !== false}
            disabled={inert}
            onChange={(e) => onEnabled(e.target.checked)}
          />
          <Input
            className="er-gname mono"
            aria-label={noun + " name"}
            value={nameDraft}
            placeholder={namePlaceholder}
            spellCheck="false"
            disabled={inert}
            onChange={(e) => setNameDraft(e.target.value)}
            onBlur={commit}
            onKeyDown={(e) => {
              if (e.key === "Enter") e.currentTarget.blur(); // Enter commits, like the DOM "change" event
            }}
          />
          {g.enabled === false && <Badge className="group-off">off</Badge>}
          {/* #106: the separator and the picker are one unit — when the line wraps at phone widths the "→" travels with
              the gateway select to its own line instead of floating at the end of the name line */}
          <span className="er-ggateway">
            <span className="dim">→</span>
            <Select
              className={"er-gateway er-ggw" + (needsGateway ? " needs-gateway" : "")}
              aria-label={`exit node for ${noun} ${g.name}`}
              aria-invalid={needsGateway ? true : undefined}
              value={g.gateway}
              disabled={inert}
              onChange={(e) => onGateway(e.target.value)}
            >
              {gatewayOptions}
            </Select>
          </span>
          {children}
          <Button variant="danger" className="ghost" title={deleteTitle} disabled={inert} onClick={() => void deleteGroup()}>
            delete group
          </Button>
        </div>
      </Td>
    </TrSection>
  );
}
