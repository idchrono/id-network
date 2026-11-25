import { Fragment, type ReactNode } from "react";
import { cx } from "../cx";
import { Th } from "./Th";

// The compact-card table (plan #66 P4): every in-scope table of both apps, so no app file writes
// the contract by hand (AC3). The components emit it themselves — `class="rt"` + `role="table"`
// here, `role="rowgroup"` on the head/body/foot groups they render (`foot` = the tfoot, P5),
// `role="row"` on `Tr`/`TrSection`,
// `role="columnheader"` on `Th`, `role="cell"` + `td[data-label]` on `Td` — exactly the markup the
// two `responsive-conventions.test.tsx` sweeps pin, and what `responsive.css`'s compact zone
// rearranges into card rows at narrow widths. The apps wrap it in the kit `TableWrap`; the
// frameless wide look is ui.css's `table` zone (decision 3).
//
// `columns` is the head: one entry per column — a string/number renders as a `<Th>`, an element
// (a `<Th className="mono dim">`, or one carrying the capture-all checkbox) renders as written;
// roles still come from `Th`, never from the call site. `children` are the body rows: `Tr`,
// `TrSection`, or a page component that returns them.
//
// `className="wide"` is the plan #100 convention class for an action-bearing table: responsive.css
// renders it as compact-style cards up to 840 px and pins its actions column (edge shadow) in the
// 840–1199.98 band, where the row actions would otherwise hide behind a blind horizontal scroll.
// Both sweeps pin it (responsive-conventions.test.tsx).
export interface TableProps {
  id?: string; // table ids anchor the sweeps and app CSS (#clients, #profiles, …)
  className?: string; // merged after "rt" (e.g. the Statistics drops table's `hidden` toggle)
  fixed?: boolean; // fixed layout for a narrow card table (with `widths`)
  widths?: readonly string[]; // optional column widths, used with fixed
  headless?: boolean; // render column headers for semantics but hide them visually (rule-group cards)
  columns?: readonly ReactNode[]; // head cells — omit only for a head-less table (none today)
  children: ReactNode; // body rows
  foot?: ReactNode; // renders <tfoot role="rowgroup"> after the body — a totals row (the traffic table's, task 13)
}

export function Table({ id, className, columns, children, foot, fixed, widths, headless }: TableProps) {
  return (
    <table id={id} className={cx("rt", className, fixed && "fixed", headless && "headless")} role="table">
      {widths != null && (
        <colgroup>
          {widths.map((w, i) => <col key={i} style={{ width: w }} />)}
        </colgroup>
      )}
      {columns != null && (
        <thead role="rowgroup">
          <tr role="row">
            {columns.map((cell, i) =>
              typeof cell === "string" || typeof cell === "number" ? <Th key={i}>{cell}</Th> : <Fragment key={i}>{cell}</Fragment>,
            )}
          </tr>
        </thead>
      )}
      <tbody role="rowgroup">{children}</tbody>
      {foot != null && <tfoot role="rowgroup">{foot}</tfoot>}
    </table>
  );
}
