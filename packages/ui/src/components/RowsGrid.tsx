import type { ReactNode } from "react";
import { cx } from "../cx";

// The rows-grid contract (plan #125 C1/C2): a wrapper whose label column is `max-content` and whose
// control column is shared, so every control of the stacked rows starts on ONE vertical no matter how
// wide the label text is. A row is TWO grid items — a `<label class="row-label" htmlFor>` sibling and a
// `<div class="row-cell">` — never a wrapping label: anonymous `display: contents` grid items are
// unreliable cross-browser (the spec's risk note), and the htmlFor association is what the accessibility
// tree needs after the restructure anyway. Below 600 px the grid collapses to one column and the label
// stacks above its control (responsive.css). Hint/description lines span both columns with RowSpan.
export interface RowsGridProps {
  id?: string; // ids survive restructures — tests and compact rules key off them
  className?: string;
  children: ReactNode; // RowGrid rows (and RowSpan lines)
}

export function RowsGrid({ id, className, children }: RowsGridProps) {
  return (
    <div id={id} className={cx("rows-grid", className)}>
      {children}
    </div>
  );
}

export interface RowGridProps {
  label: ReactNode; // the text left of the control — its width never moves the control
  htmlFor?: string; // the control's id: the label association the wrapping label used to carry
  title?: string; // hover words for the label (the wrapped-label tooltips migrate verbatim)
  className?: string;
  children: ReactNode; // the control cell: control(s) + ApplyBadge/Chip siblings
}

export function RowGrid({ label, htmlFor, title, className, children }: RowGridProps) {
  return (
    <>
      <label className={cx("row-label", className)} htmlFor={htmlFor} title={title}>
        {label}
      </label>
      <div className="row-cell">{children}</div>
    </>
  );
}

// A full-width line inside a RowsGrid (status/hint text under a control — the #route-mode-desc kind).
export function RowSpan({ className, children }: { className?: string; children: ReactNode }) {
  return <div className={cx("row-span", className)}>{children}</div>;
}
