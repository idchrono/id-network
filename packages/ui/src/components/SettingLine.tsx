import type { ReactNode } from "react";
import { cx } from "../cx";

// A setting line: a plain checkbox and its long explanation on one flex line (plan #66 P2) — the
// client's `.toggle-line` rows (observe-only capture, the traffic-rules section switches) lifted
// verbatim; `.toggle-line` now lives in ui.css's forms zone. The control is an ordinary checkbox
// input (NOT the server `.check` idiom — these inputs carry no class today), so children render
// exactly what the rows render inline; apps pass their modifiers through className (e.g. the
// client's `.section-switch` in a section head — its tightening rule stays app-side).
export interface SettingLineProps {
  className?: string; // app-side modifiers merged onto .toggle-line
  children: ReactNode; // the control + explanation text
}

export function SettingLine({ className, children }: SettingLineProps) {
  return <label className={cx("toggle-line", className)}>{children}</label>;
}
