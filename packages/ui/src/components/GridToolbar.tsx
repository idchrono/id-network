import type { ReactNode } from "react";
import { cx } from "../cx";

// The grid-toolbar contract (plan #125 C3): a toolbar row where the FIXED controls sit on max-content
// grid tracks and never move when the stretching control's content changes (the C3 drift class —
// today's flex rows let a select re-size inside its 220–340 clamp and drag its neighbours). Exactly
// one child carries `.gt-fill` (the search/filter input): it gets the single 1fr track. `center`
// switches the row to centered all-auto tracks (the count + "show more" line under the server's
// clients table). Compact (< 600 px) collapses to one control per line (responsive.css).
export interface GridToolbarProps {
  id?: string;
  center?: boolean; // centered all-auto tracks instead of one 1fr fill track
  className?: string;
  children: ReactNode; // the controls, each a direct grid cell
}

export function GridToolbar({ id, center, className, children }: GridToolbarProps) {
  return (
    <div id={id} className={cx("grid-toolbar", center && "gt-center", className)}>
      {children}
    </div>
  );
}
