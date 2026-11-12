import type { ComponentProps } from "react";
import { cx } from "../cx";

// A body row of the kit `Table` (plan #66 P4, AC3): emits `role="row"` — required because the
// compact card layout turns `table.rt` to display:block. The client's profile row is itself a
// button (it picks the profile); that existing role wins — pass `role="button"` and it overrides.
// Everything else a row carries (id, className like `revoked`/`active-prof`, onClick/onKeyDown,
// data-* anchors) passes through untouched.
//
// `detail` (plan #155) marks the row that expands under its parent — one spanning cell of secondary
// fields (a device's exit traffic and creation date). The primitive owns the look (`tr.table-detail`
// in ui.css), replacing the server's ad-hoc `tr.client-detail` styling.
export interface TrProps extends ComponentProps<"tr"> {
  detail?: boolean;
}

export function Tr({ role = "row", detail, className, ...rest }: TrProps) {
  return <tr role={role} className={cx(detail && "table-detail", className)} {...rest} />;
}
