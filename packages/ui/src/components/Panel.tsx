import type { ReactNode } from "react";
import { cx } from "../cx";

// The page panel primitive (plan #146): one card head + body + optional footer, used by DNS/Traffic/Devices/Diagnostics
// instead of page-specific card classes. The visual contract lives here; pages only compose content.
export interface PanelProps {
  title?: ReactNode;
  subtitle?: ReactNode;
  actions?: ReactNode;
  footer?: ReactNode;
  children: ReactNode;
  id?: string;
  className?: string;
  inset?: boolean;
}

export function Panel({ title, subtitle, actions, footer, children, id, className, inset }: PanelProps) {
  return (
    <section id={id} className={cx("ui-panel", inset && "inset", className)}>
      {(title != null || actions != null) && (
        <div className="ui-panel-head">
          <div className="ui-panel-title">
            {title != null && <h3>{title}</h3>}
            {subtitle != null && <p className="ui-panel-sub">{subtitle}</p>}
          </div>
          <span className="spacer" />
          {actions != null && <div className="ui-panel-actions">{actions}</div>}
        </div>
      )}
      <div className="ui-panel-body">{children}</div>
      {footer != null && <div className="ui-panel-foot">{footer}</div>}
    </section>
  );
}
