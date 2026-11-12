import type { ReactNode } from "react";
import { cx } from "../cx";

// Page flow primitives (plan #146): a vertical stack and a responsive two-column split.
export function Stack({ children, gap = "md", className }: { children: ReactNode; gap?: "sm" | "md" | "lg"; className?: string }) {
  return <div className={cx("ui-stack", `gap-${gap}`, className)}>{children}</div>;
}

export function Split({ children, className, ratio = "equal" }: { children: ReactNode; className?: string; ratio?: "equal" | "wide-left" }) {
  return <div className={cx("ui-split", `ratio-${ratio}`, className)}>{children}</div>;
}
