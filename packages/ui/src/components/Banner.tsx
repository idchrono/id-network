import type { ComponentProps, ReactNode } from "react";
import { cx } from "../cx";

// The full-width status strip under the nav (plan #66 P5): the client ReconnectBanner shape moved
// as-is, generic (client-only today). role="status"; `id` passes through — the client renders
// <Banner id="reconnect-banner">, its tests anchor that id and its text. The message sits in a
// <span>, the action (the Reconnect button) right after; `.reconnect-banner` space-between them
// and wraps at narrow widths.
export interface BannerProps extends ComponentProps<"div"> {
  children: ReactNode; // the message text (what changed, why it matters)
  action?: ReactNode; // the button(s) right of the message
}

export function Banner({ className, children, action, ...rest }: BannerProps) {
  return (
    <div className={cx("reconnect-banner", className)} role="status" {...rest}>
      <span>{children}</span>
      {action}
    </div>
  );
}
