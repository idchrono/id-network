import type { ReactNode } from "react";
import { cx } from "../cx";

// A read-only "label: value" line inside a .card (plan #66 P2) — the client ProfileModal's
// ReadOnlyRow lifted verbatim: a .field with the span label twin (`.card .field .field-label`,
// now in ui.css) and the value in .mono. The `id` sits on the VALUE element — tests and sibling
// copy buttons address the value, not the row. Pair two of these in a FieldRow for a
// side-by-side facts line. No form control, so nothing to focus or htmlFor.
export interface ReadOnlyLineProps {
  id?: string; // on the value element (e.g. the ProfileModal's #f-host)
  label: ReactNode; // the caption above the value
  className?: string; // app-side extras merged onto the value's .mono class
  children: ReactNode; // the value text
}

export function ReadOnlyLine({ id, label, className, children }: ReadOnlyLineProps) {
  return (
    <div className="field">
      <span className="field-label">{label}</span>
      <div id={id} className={cx("mono", className)}>
        {children}
      </div>
    </div>
  );
}
