import { cx } from "../cx";

// The running-state spinner (plan #66 P1, lifted from the client's DiagnosticsPage):
// `<span class="spinner" aria-hidden="true"></span>` next to the label of the button whose action is
// in flight — the name stays on the button, so the disc is hidden from the a11y tree. The `.spinner`
// rule + @keyframes spin (+ the reduced-motion stop) live in ui.css; the client copy stays until
// task 03 switches the call site over.
export interface SpinnerProps {
  className?: string; // merges app-side extras over the plain disc
}

export function Spinner({ className }: SpinnerProps) {
  return <span className={cx("spinner", className)} aria-hidden="true"></span>;
}
