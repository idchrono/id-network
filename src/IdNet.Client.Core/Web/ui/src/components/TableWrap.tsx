// The horizontal-scroll box every <table> sits in: cells are white-space: nowrap, so on a narrow window the table scrolls
// inside its card instead of pushing the card wider than the viewport.
import type { ReactNode } from "react";

export default function TableWrap({ children }: { children: ReactNode }) {
  return <div className="table-wrap">{children}</div>;
}
