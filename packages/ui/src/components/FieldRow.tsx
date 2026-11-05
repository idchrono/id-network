import type { ReactNode } from "react";
import { cx } from "../cx";

// A side-by-side row of .field lines (plan #66 P2) — the client ProfileModal's `.field-row` (the
// tcp/udp port pair) lifted verbatim: `.card .field-row` flexes its children with a 10 px gap and
// each direct child div (a Field or a ReadOnlyLine) fills equally. The row is a layout line, not a
// control — no ref.
export interface FieldRowProps {
  className?: string; // merges app-side modifiers
  children: ReactNode; // the .field lines (Field / ReadOnlyLine) sitting side by side
}

export function FieldRow({ className, children }: FieldRowProps) {
  return <div className={cx("field-row", className)}>{children}</div>;
}
