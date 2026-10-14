// A long explanatory hint, collapsed behind "how it works" so the cards stay scannable; short hints stay plain <p>s.
import type { ReactNode } from "react";

export default function Hint({ children }: { children: ReactNode }) {
  return (
    <details className="hint dim">
      <summary>how it works</summary>
      {children}
    </details>
  );
}
