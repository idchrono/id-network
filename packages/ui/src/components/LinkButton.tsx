import type { ComponentProps } from "react";
import { cx } from "../cx";

// A link that reads as a button (plan #155): the public join page's "open in the app" deep link must stay a real <a>
// (the OS handler picks it up) while looking like the primary action next to the download button. Same variants as
// Button, and its styles live here — no page stylesheet draws a button-looking link.
export interface LinkButtonProps extends ComponentProps<"a"> {
  variant?: "default" | "primary" | "ghost";
}

export function LinkButton({ variant = "default", className, ...rest }: LinkButtonProps) {
  return <a className={cx("link-button", variant !== "default" && variant, className)} {...rest} />;
}
