import type { ReactNode } from "react";
import { cx } from "../cx";

// A compact summary tile (plan #146): policy strips, diagnostics counts and any four-up overview.
export type SummaryTone = "neutral" | "accent" | "warn" | "err";

export interface SummaryTileProps {
  label: ReactNode;
  value: ReactNode;
  detail?: ReactNode;
  tone?: SummaryTone;
  action?: ReactNode;
  id?: string;
  className?: string;
}

export function SummaryTile({ label, value, detail, tone = "neutral", action, id, className }: SummaryTileProps) {
  return (
    <div id={id} className={cx("ui-summary-tile", tone !== "neutral" && tone, className)}>
      <div className="ui-summary-label">{label}</div>
      <div className="ui-summary-value">{value}</div>
      {detail != null && <div className="ui-summary-detail">{detail}</div>}
      {action != null && <div className="ui-summary-action">{action}</div>}
    </div>
  );
}

export function SummaryStrip({ children, className }: { children: ReactNode; className?: string }) {
  return <div className={cx("ui-summary-strip", className)}>{children}</div>;
}
