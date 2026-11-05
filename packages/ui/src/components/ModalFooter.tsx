import type { ReactNode } from "react";
import { cx } from "../cx";

// The modal/form-card footer both apps hand-roll ~17 times (plan #66 P1): a `.btns` row of action
// buttons followed by the inline-error <p> — e.g. the server's ActionCard/ProxyPage
// `<div class="btns"><button class="primary">…</button><p class="error">{errText}</p></div>` and the
// client modals' add/cancel + `p.error` twin. The `.btns` / `.btns .error` rules live in ui.css's
// card/modal zone; `.error`'s min-height keeps the line reserved, so passing an empty string (the
// apps' initial state) renders exactly the hand-written markup. Omit `error` entirely for footers
// without an error line.
export interface ModalFooterProps {
  error?: string | null; // renders <p class="error">; "" keeps the reserved line, null/undefined omits the <p>
  className?: string; // merges app-side extras (the restart overlay's centred .btns twin)
  children: ReactNode; // the buttons, primary first, ghost cancel after (the apps' order)
}

export function ModalFooter({ error, className, children }: ModalFooterProps) {
  return (
    <div className={cx("btns", className)}>
      {children}
      {error != null ? <p className="error">{error}</p> : null}
    </div>
  );
}
