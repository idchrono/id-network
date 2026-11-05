import type { ReactNode } from "react";
import { cx } from "../cx";

// A long explanatory hint, collapsed behind "how it works" so the cards stay scannable (plan #66 P1,
// lifted verbatim from the client's components/Hint.tsx); short hints stay plain <p>s. The summary
// text became a prop with the default keeping the client's exact words. The `.hint` + `details.hint`
// rules live in ui.css; the client copy stays until task 03 switches the call sites over.
export interface HintProps {
  summary?: string; // <summary> text, default "how it works"
  className?: string; // merges app-side extras
  children: ReactNode; // the hint body shown when open
}

export function Hint({ summary = "how it works", className, children }: HintProps) {
  return (
    <details className={cx("hint", "dim", className)}>
      <summary>{summary}</summary>
      {children}
    </details>
  );
}
