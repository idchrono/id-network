import type { ReactNode } from "react";
import { cx } from "../cx";

// The one-line placeholder a list/table shows instead of rows (plan #66 P1): the apps' ~15 empty
// states are all `<p class="dim">no … yet — what to do next</p>` (the client's profiles/peers/rules
// tables, the server's clients/traffic lists). No invented class — EmptyState renders exactly that
// paragraph, so switching a call site keeps the markup identical. The id-anchored placeholders
// (client `#peers-empty` …, server `#clients-empty`, 13 sites in total) carry their id straight
// through — app CSS id rules and the id-selecting tests keep addressing the same <p>.
export interface EmptyStateProps {
  id?: string; // id-anchored empty states (#peers-empty, #capture-empty, …) stay addressable (plan #66 task 08 gap fix)
  className?: string; // merges app-side extras
  children: ReactNode; // the sentence: what is empty and what fills it
}

export function EmptyState({ id, className, children }: EmptyStateProps) {
  return <p id={id} className={cx("dim", className)}>{children}</p>;
}
