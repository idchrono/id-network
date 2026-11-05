import type { ComponentProps } from "react";
import { cx } from "../cx";

// A group/family header row of the kit `Table` (plan #66 P4): the exit-rule group band, the app
// group band, the capture family line. `class="rt-section"` is the compact-layout hook —
// responsive.css renders it as a section header instead of a label/value card, and the sweeps
// exempt its cells from the data-label contract. Like `Tr` it emits `role="row"`; the app's own
// band classes (`er-group`, `cap-family`, the `off` dim) merge after `rt-section`, and any cell
// inside is a plain `Td`/`Th` — `<Td colSpan>` spans the whole line (responsive.css hook).
export type TrSectionProps = ComponentProps<"tr">;

export function TrSection({ className, role = "row", ...rest }: TrSectionProps) {
  return <tr role={role} className={cx("rt-section", className)} {...rest} />;
}
