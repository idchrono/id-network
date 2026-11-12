import type { ReactNode } from "react";
import { cx } from "../cx";

// A multi-select list of checkbox lines (plan #155): the proxies' "only the devices checked below" list rendered its
// `Checkbox bare` rows as one inline wall of names once the page left a `.card` — the primitive owns the list layout
// (a responsive grid of label lines), so pages never hand-place checkboxes again.
export interface CheckListProps {
  children: ReactNode;
  id?: string;
  className?: string;
}

export function CheckList({ children, id, className }: CheckListProps) {
  return (
    <div id={id} className={cx("check-list", className)}>
      {children}
    </div>
  );
}
