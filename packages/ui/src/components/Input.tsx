import { forwardRef } from "react";
import type { InputHTMLAttributes } from "react";
import { cx } from "../cx";

// The input primitive for both web SPAs (plan #52 task 04) — same rule as Button: a bare `input` is
// styled globally by ui.css, the only variant is the existing `check` class for checkbox/radio rows
// (`input.check { width: auto }`), className merges with app-side classes (e.g. the client's
// .input-error). Apps ref focused/programmatically-read inputs, hence forwardRef.
export type InputVariant = "check";

export interface InputProps extends InputHTMLAttributes<HTMLInputElement> {
  variant?: InputVariant;
}

export const Input = forwardRef<HTMLInputElement, InputProps>(function Input(
  { variant, className, ...rest },
  ref,
) {
  return <input ref={ref} className={cx(variant, className)} {...rest} />;
});
