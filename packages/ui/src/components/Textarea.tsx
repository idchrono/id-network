import { forwardRef } from "react";
import type { TextareaHTMLAttributes } from "react";

// The textarea primitive for both web SPAs (plan #66 P2) — the client's `.card textarea` mono box
// (the ImportModal's config-JSON paste area, the plan's `.link`-family control) lifted to ui.css's
// forms zone at element level, so a bare `textarea` reads the same in both apps; the client's
// `.card textarea` copy keeps winning there until task 06 drops it. Apps focus textareas after
// actions, hence forwardRef; className merges app-side extras.
export type TextareaProps = TextareaHTMLAttributes<HTMLTextAreaElement>;

export const Textarea = forwardRef<HTMLTextAreaElement, TextareaProps>(function Textarea(
  { className, ...rest },
  ref,
) {
  return <textarea ref={ref} className={className} {...rest} />;
});
