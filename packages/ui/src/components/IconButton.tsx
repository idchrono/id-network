import { forwardRef } from "react";
import type { ButtonHTMLAttributes } from "react";

// A glyph-only button (plan #66 P1): the client's row-action idiom
// `<button aria-label="ip" title="copy overlay IP"><CopyIcon /></button>` as a primitive that
// GUARANTEES the accessible name — `label` is required and lands on aria-label (and on title unless
// the caller passes a richer one, like the firewall's short "ip" name with the "copy SSH command…"
// tooltip). The glyph inside must stay aria-hidden (Icon does), so without a label the button would
// be announced as "button". The box is the plain `button` rule (+ the app's .row-actions / .ghost
// scoping via className); forwardRef like Button, apps attach refs to focus after actions.
export interface IconButtonProps extends ButtonHTMLAttributes<HTMLButtonElement> {
  label: string; // the accessible name — required, rendered as aria-label (and title unless overridden)
}

export const IconButton = forwardRef<HTMLButtonElement, IconButtonProps>(function IconButton(
  { label, title, className, ...rest },
  ref,
) {
  return (
    <button ref={ref} {...rest} className={className} aria-label={label} title={title ?? label} />
  );
});
