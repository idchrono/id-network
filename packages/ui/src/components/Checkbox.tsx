import { forwardRef } from "react";
import type { InputHTMLAttributes, ReactNode } from "react";
import { cx } from "../cx";
import { Input } from "./Input";

// The checkbox/radio row of both web SPAs (plan #66 P2) — the server's `div.check > label.inline`
// idiom folded into one primitive: an `input.check` + the line's text inside a `label.inline`, the
// `.check` div giving the line its block margin (ProxyPage / BackupsPage render exactly this).
// The styling already lives in ui.css (`.card .check`, `.card .field label.inline`, `input.check`),
// so the markup stays byte-identical to the inline rows it replaces. `bare` drops the wrapper div
// for lines that live INSIDE a .field — the ProxyPage radio pair and the device-check list render
// label.inline without a .check around them. For the client's `.toggle-line` rows use SettingLine;
// for a checkbox under a plain .field label (the FirewallPage "all nodes" line) use Field + Input.
export interface CheckboxProps extends Omit<InputHTMLAttributes<HTMLInputElement>, "type" | "className"> {
  type?: "checkbox" | "radio"; // the idiom's checkbox by default; the ProxyPage pair passes radio
  className?: string; // app-side extras on the .check row wrapper (on the label when `bare`)
  inputClassName?: string; // app-side extras on the input, merged with its `check` class
  bare?: boolean; // label.inline only — no .check wrapper (the in-field radio / device-check lines)
  children: ReactNode; // the line's text, following the control inside the label
}

export const Checkbox = forwardRef<HTMLInputElement, CheckboxProps>(function Checkbox(
  { children, className, inputClassName, bare, type = "checkbox", ...rest },
  ref,
) {
  const line = (
    <label className={cx("inline", bare ? className : undefined)}>
      <Input ref={ref} variant="check" type={type} className={inputClassName} {...rest} />
      {children}
    </label>
  );
  return bare ? line : <div className={cx("check", className)}>{line}</div>;
});
