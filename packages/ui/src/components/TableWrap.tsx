import type { ReactNode } from "react";
import { cx } from "../cx";

// The horizontal-scroll box every <table> sits in (plan #66 P1, lifted from the client's
// components/TableWrap.tsx): cells are white-space: nowrap, so on a narrow window the table scrolls
// inside its card instead of pushing the card wider than the viewport. The `.table-wrap` rule lives
// in ui.css's table zone; the client copy stays until task 03 switches the call sites over.
export interface TableWrapProps {
  className?: string; // merges app-side extras over the plain wrapper
  children: ReactNode; // the <table> (kit Table lands in P4)
}

export function TableWrap({ className, children }: TableWrapProps) {
  return <div className={cx("table-wrap", className)}>{children}</div>;
}
