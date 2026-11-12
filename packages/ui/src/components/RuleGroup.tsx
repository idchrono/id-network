import type { ReactNode } from "react";
import { cx } from "../cx";
import { ChevronDownIcon, ChevronRightIcon } from "./Icon";

// A collapsible rule/section row (plan #146): Traffic's App/Domain rule groups composed from this primitive.
export interface RuleGroupProps {
  title: ReactNode;
  meta?: ReactNode;
  enabled?: boolean;
  expanded?: boolean;
  onToggleEnabled?: (on: boolean) => void;
  onToggleExpanded?: () => void;
  addLabel?: ReactNode;
  onAdd?: () => void;
  children?: ReactNode;
  id?: string;
  switchId?: string;
  addId?: string;
  dataSection?: string;
  offline?: boolean;
  disabled?: boolean;
}

export function RuleGroup({ title, meta, enabled = true, expanded = false, onToggleEnabled, onToggleExpanded, addLabel, onAdd, children, id, switchId, addId, dataSection, offline, disabled }: RuleGroupProps) {
  return (
    <div id={id} data-section={dataSection} className={cx("ui-rule-group er-group", !enabled && "off", offline && "dim offline", expanded && "open")}>
      <div className="ui-rule-head">
        <button type="button" className="ui-rule-chev" aria-expanded={expanded} aria-label={`${expanded ? "collapse" : "expand"} section ${typeof title === "string" ? title : ""}`.trim()} onClick={onToggleExpanded}>
          {expanded ? <ChevronDownIcon /> : <ChevronRightIcon />}
        </button>
        <button
          type="button"
          role="switch"
          aria-checked={enabled}
          id={switchId}
          aria-label={`enable section ${typeof title === "string" ? title : ""}`.trim()}
          className={cx("ui-rule-switch", enabled && "on")}
          disabled={disabled || !onToggleEnabled}
          onClick={() => onToggleEnabled?.(!enabled)}
        />
        <div className="ui-rule-name er-gname">{title}</div>
        <div className="ui-rule-meta">{meta}</div>
        {onAdd && <button id={addId} type="button" className="ui-rule-add" onClick={onAdd} disabled={disabled}>{addLabel ?? "+ add"}</button>}
      </div>
      {expanded && <div className="ui-rule-body">{children}</div>}
    </div>
  );
}
