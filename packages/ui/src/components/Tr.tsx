import type { ComponentProps } from "react";

// A body row of the kit `Table` (plan #66 P4, AC3): emits `role="row"` — required because the
// compact card layout turns `table.rt` to display:block. The client's profile row is itself a
// button (it picks the profile); that existing role wins — pass `role="button"` and it overrides.
// Everything else a row carries (id, className like `revoked`/`active-prof`, onClick/onKeyDown,
// data-* anchors) passes through untouched.
export type TrProps = ComponentProps<"tr">;

export function Tr({ role = "row", ...rest }: TrProps) {
  return <tr role={role} {...rest} />;
}
