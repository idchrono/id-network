import type { ReactNode } from "react";
import { cx } from "../cx";

// The modal/form-card footer both apps hand-roll ~17 times (plan #66 P1): a `.btns` row of action
// buttons plus the inline-error <p> — e.g. the server's ActionCard/ProxyPage
// `<div class="btns"><button class="primary">…</button><p class="error">{errText}</p></div>` and the
// client modals' add/cancel + `p.error` twin. The `.btns` / `.btns .error` rules live in ui.css's
// card/modal zone; `.error`'s min-height keeps the line reserved, so passing an empty string (the
// apps' initial state) renders exactly the hand-written markup. Omit `error` entirely for footers
// without an error line. Plan #125 C5 made `.btns` ONE contract: actions right-aligned, primary
// LAST, the error pinned left (CSS order) — pass the buttons in that order.
export interface ModalFooterProps {
  error?: string | null; // renders <p class="error">; "" keeps the reserved line, null/undefined omits the <p>
  errorId?: string; // the <p>'s id — the apps' tests key off their error line's id (plan #125 C5)
  className?: string; // merges app-side extras
  children: ReactNode; // the buttons, ghost/cancel first and the PRIMARY LAST (the #125 footer contract)
}

export function ModalFooter({ error, errorId, className, children }: ModalFooterProps) {
  return (
    <div className={cx("btns", className)}>
      {children}
      {error != null ? <p id={errorId} className="error">{error}</p> : null}
    </div>
  );
}
