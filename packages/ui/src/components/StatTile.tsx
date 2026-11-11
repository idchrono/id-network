import type { ReactNode } from "react";
import { cx } from "../cx";

// The metric tile (plan #66 P3, decision 7; plan #144 adds the hero sub-line): ONE component for the
// client's `.stat` tiles (StatisticsPage: label left, mono value right), the server's `.dash-card`/
// `.dash-val` cards (title above, big value below) and the Connection hero metrics. The DOM is the
// client's stacked-flex tile — `<div class="stat">` with a `.dim` label span and a mono `<b>` value;
// `stacked` flips it to the dashboard's column layout, `hero` enlarges it for the Connection metrics
// and renders an optional `sub` line under the value. `id` lands on the tile (the server anchors cards:
// #dash-cpu …), `valueId` on the value element (the client anchors values: #st-rx-bytes …).
export interface StatTileProps {
  label: ReactNode;
  value: ReactNode;
  sub?: ReactNode; // optional detail line under the value (hero metrics)
  stacked?: boolean; // column layout — the server dash-card look
  hero?: boolean; // large Connection metric variant
  id?: string; // tile id
  valueId?: string; // id on the value element
  className?: string;
  children?: ReactNode; // legacy detail line under the value
}

export function StatTile({ label, value, sub, stacked, hero, id, valueId, className, children }: StatTileProps) {
  return (
    <div id={id} className={cx("stat", stacked && "stacked", hero && "hero", className)}>
      <span className="stat-label dim">{label}</span>
      <b id={valueId} className="mono">{value}</b>
      {sub != null && <span className="stat-sub dim">{sub}</span>}
      {children}
    </div>
  );
}
