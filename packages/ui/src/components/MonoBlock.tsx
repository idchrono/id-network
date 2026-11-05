import type { ReactNode } from "react";
import { cx } from "../cx";

// The selectable monospace block (plan #66 P1): the server's `<pre class="cfg">` config/join-link
// box (AddDeviceFlow — tap-to-select on mobile) and the join page's `div.link` URL box
// (user-select: all). Both rule sets live in ui.css; the server style.css / join.html inline copies
// stay until task 04 switches the call sites over. The `link` box is a div (its content is the
// text), the `cfg` box a <pre> — the markup the inline elements rendered, no invented class.
export type MonoBlockVariant = "cfg" | "link";

export interface MonoBlockProps {
  variant?: MonoBlockVariant; // cfg → <pre class="cfg">, link → <div class="link">; default cfg
  id?: string; // id-anchored blocks (#join-link, …) stay addressable (task 08 gap fix)
  className?: string; // merges app-side extras
  children: ReactNode; // the monospace text
}

export function MonoBlock({ variant = "cfg", id, className, children }: MonoBlockProps) {
  return variant === "link" ? (
    <div id={id} className={cx("link", className)}>{children}</div>
  ) : (
    <pre id={id} className={cx("cfg", className)}>{children}</pre>
  );
}
