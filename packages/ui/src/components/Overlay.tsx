import type { ComponentProps, ReactNode } from "react";
import { cx } from "../cx";
import { Card } from "./Card";

// The full-viewport blocking overlay (plan #66 P5): the client RestartOverlay shape moved as-is,
// generic (client-only today, the inventory says fine). `id` passes through — the client renders
// the self-update restart overlay as <Overlay id="restart-overlay">, its tests anchor that id.
// role="alert" + aria-live="assertive" announce it; the centred .card (`.restart-overlay .card`
// in ui.css) holds the message and a centred `.btns` dismiss row. The stale-timer logic stays
// app-side — the apps decide when the message turns into the fallback.
export interface OverlayProps extends ComponentProps<"div"> {
  children: ReactNode; // the card body: a <p> and, in the fallback state, a centred .btns row
}

export function Overlay({ className, children, ...rest }: OverlayProps) {
  return (
    <div className={cx("restart-overlay", className)} role="alert" aria-live="assertive" {...rest}>
      <Card>{children}</Card>
    </div>
  );
}
