import type { ReactNode } from "react";
import { cx } from "../cx";

// The page column (plan #155): one max-width, padding and vertical rhythm for every page of both SPAs, plus the
// public server pages. Admin surfaces use the wide column, the public join/downloads pages the narrow one, the
// join card the card width centred in the viewport — so no page stylesheet has to own any of it.
export interface PageShellProps {
  children: ReactNode;
  width?: "wide" | "narrow" | "card";
  layout?: "column" | "center";
  id?: string;
  className?: string;
}

export function PageShell({ children, width = "wide", layout = "column", id, className }: PageShellProps) {
  return (
    <main id={id} className={cx("page-shell", `w-${width}`, layout === "center" && "center", className)}>
      {children}
    </main>
  );
}
