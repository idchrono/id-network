import type { ReactNode } from "react";
import { cx } from "../cx";

// The page-level heading block used by the redesigned client pages (plan #144): title, optional
// subtitle and right-aligned actions. It is deliberately presentational; the page owns routing.
export interface PageHeaderProps {
  title: ReactNode;
  subtitle?: ReactNode;
  actions?: ReactNode;
  id?: string;
  className?: string;
}

export function PageHeader({ title, subtitle, actions, id, className }: PageHeaderProps) {
  return (
    <div id={id} className={cx("page-header", className)}>
      <div className="page-header-main">
        <h2>{title}</h2>
        {subtitle != null && <p className="page-header-sub">{subtitle}</p>}
      </div>
      {actions != null && <div className="page-header-actions">{actions}</div>}
    </div>
  );
}
