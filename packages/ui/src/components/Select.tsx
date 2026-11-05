import { forwardRef } from "react";
import type { SelectHTMLAttributes } from "react";

// The select primitive for both web SPAs (plan #66 P2) — same rule as Input: the bare `select` IS
// the vocabulary (ui.css's forms zone styles it; the client's `select` twin and the server's
// `#logs-level` id one-off were absorbed there, and the apps drop their local rules in tasks
// 06/07 — no app stylesheet ever styles a select by id or element again). Options are passed as
// children exactly as the inline markup renders them; className merges app-side extras (e.g. the
// client's select.needs-gateway). Apps attach refs to selects, hence forwardRef.
export type SelectProps = SelectHTMLAttributes<HTMLSelectElement>;

export const Select = forwardRef<HTMLSelectElement, SelectProps>(function Select(
  { className, ...rest },
  ref,
) {
  return <select ref={ref} className={className} {...rest} />;
});
