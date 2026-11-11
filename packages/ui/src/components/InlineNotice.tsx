import type { ReactNode } from "react";
import { cx } from "../cx";

// A tone-coded inline notice (plan #144): DNS warnings, the leak-guard/error callout and the
// update offer. `role="alert"` is reserved for the error tone; warnings/info stay static.
export type InlineNoticeTone = "info" | "warn" | "err";

export interface InlineNoticeProps {
  tone?: InlineNoticeTone;
  title?: ReactNode;
  children: ReactNode;
  actions?: ReactNode;
  id?: string;
  className?: string;
}

export function InlineNotice({ tone = "info", title, children, actions, id, className }: InlineNoticeProps) {
  return (
    <div id={id} className={cx("inline-notice", tone, className)} role={tone === "err" ? "alert" : undefined}>
      <div className="inline-notice-body">
        {title != null && <b className="inline-notice-title">{title}</b>}
        <div>{children}</div>
      </div>
      {actions != null && <div className="inline-notice-actions">{actions}</div>}
    </div>
  );
}
