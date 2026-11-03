import { forwardRef } from "react";
import type { ButtonHTMLAttributes } from "react";
import { cx } from "../cx";

// The button primitive for both web SPAs (plan #52 task 04). Apps style a BARE `button` globally and
// the variants are the existing modifier classes (@idnet/ui's ui.css owns the shared rules; each app
// keeps its own overrides — e.g. the server's .wide, the client's .big). No base class is invented:
// <Button variant="primary"> renders exactly what `className="primary"` renders today. Refs pass
// through (forwardRef) because the apps attach refs to form controls (autofocus, focus() after
// actions).
export type ButtonVariant = "primary" | "ghost" | "danger" | "wide";

export interface ButtonProps extends ButtonHTMLAttributes<HTMLButtonElement> {
  variant?: ButtonVariant;
}

export const Button = forwardRef<HTMLButtonElement, ButtonProps>(function Button(
  { variant, className, ...rest },
  ref,
) {
  return <button ref={ref} className={cx(variant, className)} {...rest} />;
});
