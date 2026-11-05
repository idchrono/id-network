import type { ReactNode } from "react";
import { cx } from "../cx";

// The label chip (plan #66 P3): the flat `badge` both apps hand-write (flat per decision 2 — the
// server's 1 px border is gone). One component for the ~13 client spans (table flags, `badge key`,
// the blocked-rule `err-badge`, the TLS `warn-text` badge, the hero chips, the per-status
// `badge diag-${status}` and `transport-${…}` compositions) and the server's `.badge.rev/.gw/.tcp/.latest`
// twins. `tone` is colour-only semantics; it absorbs the drifted same-colour twins —
// key/gw/latest → accent, err-badge/rev/diag-fail → err, warn-text/transport-fallback/diag-warn → warn,
// diag-pass → accent, diag-skip/group-off/plain → neutral. The old modifier classes stay expressible
// through `className` (dynamic composition like `className={"diag-" + status}` or the transport-*
// weight), so a call site migrates incrementally. `chip`/`mono` render the existing modifier classes:
// a `.badge.chip` is a LABEL — button.chip (the ChipGroup toggle) can never reach a span.
export type BadgeTone = "neutral" | "accent" | "warn" | "err";

export interface BadgeProps {
  tone?: BadgeTone; // colour tone, default neutral (the base .badge dim look)
  chip?: boolean; // the `chip` modifier class the hero fact chips carry (unstyled label marker)
  mono?: boolean; // the global `.mono` class (the hero's server/ping chips)
  id?: string; // id-anchored badges stay addressable (#capture-count, #proxy-pw-set, …)
  className?: string; // merges app-side extras — dynamic diag-*/transport-* hooks stay expressible
  title?: string;
  children: ReactNode;
}

export function Badge({ tone = "neutral", chip, mono, id, className, title, children }: BadgeProps) {
  return (
    <span id={id} title={title} className={cx("badge", tone !== "neutral" && tone, chip && "chip", mono && "mono", className)}>
      {children}
    </span>
  );
}
