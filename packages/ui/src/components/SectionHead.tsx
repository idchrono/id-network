import type { ReactNode } from "react";
import { cx } from "../cx";

// The section head (plan #66 P4, decision 4): ui.css's `.net-head` — the one card-head pattern
// (gap/h2 on the client tokens since P0) — with the title in the `h2`, any middle nodes after it
// (a `.dim` note, an `ApplyBadge` inside the title), and `actions` pushed right by the `.spacer`
// the component always renders. The apps' 31 hand-written `.net-head > h2 + span.spacer` pairs
// (×15 per app) collapse to this; the client's mid-card `.sub` spacing stays expressible as
// `className="sub"`.
// Task 12's gap closed (P5): `level={3}` renders the mid-card head under a card's h2 (the client's
// `.net-head h3` app rule styles it; 15 folds that twin into ui.css), and `title` is optional —
// a head with only the dim info line (the updates card's second head) renders no heading at all.
export interface SectionHeadProps {
  id?: string;
  className?: string; // merged after "net-head" (the client's `sub` modifier)
  level?: 2 | 3; // heading tag for the title: h2 (default), or h3 for a mid-card head
  title?: ReactNode; // renders in the heading — text plus any inline badge; omit for a title-less head
  children?: ReactNode; // nodes between the title and the actions (dim notes, counts)
  actions?: ReactNode; // after the .spacer — buttons, selects, whatever sits right
}

export function SectionHead({ id, className, level = 2, title, children, actions }: SectionHeadProps) {
  const Title = (level === 3 ? "h3" : "h2") as "h2";
  return (
    <div id={id} className={cx("net-head", className)}>
      {title != null && <Title>{title}</Title>}
      {children}
      <span className="spacer"></span>
      {actions}
    </div>
  );
}
