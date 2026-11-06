import { cx } from "../cx";

// When a setting takes effect: ONE quiet icon next to it instead of competing text chips (plan #66
// P3 — lifted verbatim from the client's ApplyBadge.tsx; the client copy keeps running until task 09
// switches the call site). The glyph carries the kind (bolt = live, rotate = next connect, floppy =
// on save, radio waves = re-registration), `title` keeps the tooltip and an explicit aria-label keeps
// the wording for screen readers. data-apply + apply-{kind} classes stay as CSS/test hooks, so the
// dynamic `apply-${kind}` composition the tests query is exactly what renders. `id`/`className` are
// the kit's additive pass-throughs — omitted, the markup is byte-identical to the client's. `wording`
// (plan #74) overrides the tooltip + accessible wording while the kind keeps its glyph and hooks —
// omitted, every call site renders the default kind wording byte-identically.
export type ApplyKind = "live" | "next-connect" | "on-save" | "re-register";

const WORDS: Record<ApplyKind, string> = {
  live: "live",
  "next-connect": "next connect",
  "on-save": "on save",
  "re-register": "next re-registration",
};

const TITLE: Record<ApplyKind, string> = {
  live: "applies immediately, to the live session too",
  "next-connect": "a live session keeps its current value — applies at the next connect",
  "on-save": "nothing applies until you save — then it applies to the live session without reconnect",
  "re-register": "announced to the mesh at the next (re)registration",
};

export interface ApplyBadgeProps {
  kind: ApplyKind;
  wording?: string; // tooltip + accessible-name override for hosts whose kind wording needs a nuance (App rules on Linux / macOS); omit → the default kind wording
  id?: string;
  className?: string;
}

export function ApplyBadge({ kind, wording, id, className }: ApplyBadgeProps) {
  return (
    <span id={id} className={cx("badge apply-badge apply-" + kind, className)} data-apply={kind} title={wording ?? TITLE[kind]} role="img" aria-label={"applies: " + (wording ?? WORDS[kind])}>
      <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={2.5} strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
        {kind === "live" && <path d="M13 2 3 14h9l-1 8L21 10H12Z" />}
        {kind === "next-connect" && (
          <>
            <polyline points="23 4 23 10 17 10" />
            <path d="M20.49 15a9 9 0 1 1-2.12-9.36L23 10" />
          </>
        )}
        {kind === "on-save" && (
          <>
            <path d="M19 21H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h11l5 5v11a2 2 0 0 1-2 2z" />
            <polyline points="17 21 17 13 7 13 7 21" />
            <polyline points="7 3 7 8 15 8" />
          </>
        )}
        {kind === "re-register" && (
          <>
            <circle cx="12" cy="12" r="2" />
            <path d="M4.93 19.07a10 10 0 0 1 0-14.14" />
            <path d="M7.76 16.24a6 6 0 0 1 0-8.49" />
            <path d="M16.24 7.76a6 6 0 0 1 0 8.49" />
            <path d="M19.07 4.93a10 10 0 0 1 0 14.14" />
          </>
        )}
      </svg>
    </span>
  );
}
