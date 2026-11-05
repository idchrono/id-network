import type { ElementType, ReactNode } from "react";
import { cx } from "../cx";

// Text utilities (plan #66 P1): the small inline text tones both apps hand-write — the client's
// `<span class="dim">` / `.warn-text`, the server's `.warn` lines and the `.mono` spans the server
// lacks as a rule of its own. One primitive, one look: the tone is the EXISTING class name, and
// `.warn` merges the two drifted twins to their shared colour-only meaning (the server's local rule
// keeps its 12.5px/margin until task 04 folds it in; the client's `.warn-text` stays until then).
// `as` picks the element: the default inline span, `p` for paragraph warnings (the `.card p` sizing
// then applies exactly like the hand-written `<p className="warn">`).
export type TextTone = "dim" | "warn" | "mono";

export interface TextProps {
  tone: TextTone;
  as?: ElementType; // element to render, default span
  id?: string; // id-anchored lines (#cum-line, #peers-lan-warn, …) stay addressable (task 08 gap fix)
  className?: string; // merges app-side extras
  children: ReactNode;
}

export function Text({ tone, as, id, className, children }: TextProps) {
  const Tag: ElementType = as ?? "span";
  return <Tag id={id} className={cx(tone, className)}>{children}</Tag>;
}
