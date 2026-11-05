import type { ComponentProps } from "react";

// The head cell of the kit `Table` (plan #66 P4, AC3): emits `role="columnheader"` — the compact
// card layout turns `table.rt` to display:block, which drops native table semantics, so the sweeps
// require the role and the app files may not hand-write it. Plain header text needs no component —
// `Table`'s `columns` wraps strings in a `Th`; pass a `Th` for a column className (`mono dim`) or
// interactive content (the capture-all checkbox). The visible label is what the sweeps compare
// against each body cell's `data-label`, so keep the text the column's name.
export type ThProps = ComponentProps<"th">;

export function Th({ children, ...rest }: ThProps) {
  return <th role="columnheader" {...rest}>{children}</th>;
}
