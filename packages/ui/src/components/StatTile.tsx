import type { ReactNode } from "react";
import { cx } from "../cx";

// The metric tile (plan #66 P3, decision 7): ONE component for the client's `.stat` tiles
// (StatisticsPage: label left, mono value right) and the server's `.dash-card`/`.dash-val` cards
// (title above, big value below). The DOM is the client's stacked-flex tile — `<div class="stat">`
// with a `.dim` label span and a mono `<b>` value — and `stacked` flips it to the dashboard's
// column layout; both apps adopt it in tasks 09/10, the server's cards being an accepted visual
// convergence (decision 7). `id` lands on the tile (the server anchors cards: #dash-cpu …),
// `valueId` on the value element (the client anchors values: #st-rx-bytes …), so both apps'
// id-anchored tests keep addressing the same node after adoption. `children` renders under the
// value for the dashboard cards' detail line.
export interface StatTileProps {
  label: ReactNode;
  value: ReactNode;
  stacked?: boolean; // column layout — the server dash-card look
  id?: string; // tile id
  valueId?: string; // id on the value element
  className?: string;
  children?: ReactNode; // optional detail line under the value
}

export function StatTile({ label, value, stacked, id, valueId, className, children }: StatTileProps) {
  return (
    <div id={id} className={cx("stat", stacked && "stacked", className)}>
      <span className="dim">{label}</span>
      <b id={valueId} className="mono">{value}</b>
      {children}
    </div>
  );
}
