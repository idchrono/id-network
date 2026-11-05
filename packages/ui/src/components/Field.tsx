import type { ReactNode } from "react";
import { cx } from "../cx";

// Field(label, input) — the label/controls pair inside cards (app.js:26 in the server lineage),
// lifted from the server's ActionCard.tsx (plan #52 task 04), which keeps a re-export so existing
// imports keep working. Renders exactly the markup the lifted implementation did: a .field div with
// a plain <label>; omitting `inline` leaves the class attribute off. The `label.inline` variant (checkbox /
// radio rows, styled by ui.css's `.card .field label.inline`) is set with `inline`. Field is always
// used inside a .card / .card-block — its styling hooks are those scoped rules.
// Plan #66 P2 widened it additively for the 22 + 13 inline rows the plan adopts it for: the label is
// a ReactNode (server rows embed a badge/mono span in it) and `htmlFor` is the client rows'
// label for= — omitted, the attribute stays off, so every pre-existing call renders byte-identically.
export interface FieldProps {
  label: ReactNode;
  htmlFor?: string; // label for= naming the control (omitted → no attribute)
  inline?: boolean; // label.inline: the label sits ON the control row (checkbox / radio lines)
  id?: string; // id on the .field div (#proxy-devices, #security-disable-form rows — task 08 gap fix)
  className?: string; // merges app-side modifiers (e.g. the server's #security-disable-form)
  children: ReactNode; // the control(s) under the label
}

export function Field({ label, htmlFor, inline, id, className, children }: FieldProps) {
  return (
    <div id={id} className={cx("field", className)}>
      <label htmlFor={htmlFor} className={inline ? "inline" : undefined}>{label}</label>
      {children}
    </div>
  );
}
