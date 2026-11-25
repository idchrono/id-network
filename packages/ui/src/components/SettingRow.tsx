import type { ReactNode } from "react";

// One labelled setting row (plan #146): label + optional help, a control slot, and the explanation below.
// Pages compose their settings from this instead of owning .setting/.setting-label CSS.
export interface SettingRowProps {
  label: ReactNode;
  help?: string;
  description?: ReactNode;
  children: ReactNode;
}

export function SettingRow({ label, help, description, children }: SettingRowProps) {
  return (
    <div className="ui-setting setting">
      <div className="ui-setting-label setting-label">
        <span>{label}</span>
        {help && <span className="ui-help" title={help} aria-label={help}>?</span>}
      </div>
      <div className="ui-setting-control setting-control">{children}</div>
      {description != null && <div className="ui-setting-desc setting-desc">{description}</div>}
    </div>
  );
}
