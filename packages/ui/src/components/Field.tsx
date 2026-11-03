import type { ReactNode } from "react";
import { cx } from "../cx";

// Field(label, input) — the label/controls pair inside cards (app.js:26 in the server lineage),
// lifted from the server's ActionCard.tsx (plan #52 task 04), which keeps a re-export so existing
// imports keep working. Renders exactly the markup the lifted implementation did: a .field div with
// a plain <label>; omitting `inline` leaves the class attribute off. The `label.inline` variant (checkbox /
// radio rows, styled by ui.css's `.card .field label.inline`) is set with `inline`. Field is always
// used inside a .card / .card-block — its styling hooks are those scoped rules.
export interface FieldProps {
  label: string;
  inline?: boolean; // label.inline: the label sits ON the control row (checkbox / radio lines)
  className?: string; // merges app-side modifiers (e.g. the server's #security-disable-form)
  children: ReactNode; // the control(s) under the label
}

export function Field({ label, inline, className, children }: FieldProps) {
  return (
    <div className={cx("field", className)}>
      <label className={inline ? "inline" : undefined}>{label}</label>
      {children}
    </div>
  );
}
