import type { ComponentProps } from "react";

// A body cell of the kit `Table` (plan #66 P4, AC3): emits `role="cell"` and `td[data-label]` —
// in the compact card layout `data-label` is the line's caption, the text of the column's header
// (the responsive.css contract: label/value lines per row-card). Header-less columns (row actions,
// checkboxes) label with "" — the default, so an action cell is just `<Td>`. `colSpan` (the
// Downloads version cell spanning its release's artifacts) and className (`name`, `mono`,
// `row-actions`) pass through.
export interface TdProps extends ComponentProps<"td"> {
  label?: string; // data-label — this column's header text; "" (the default) for unlabelled columns
}

export function Td({ label = "", children, ...rest }: TdProps) {
  return <td role="cell" data-label={label} {...rest}>{children}</td>;
}
