import type { ReactNode } from "react";
import { cx } from "../cx";

// Accessible on/off control for the redesigned client pages (plan #144). A real button with
// role="switch" — the label stays the caller's aria-label unless visible text is supplied.
export interface SwitchProps {
  checked: boolean;
  onChange: (checked: boolean) => void;
  ariaLabel: string; // always required: the compact switch has no visible text
  label?: ReactNode; // optional visible text beside the track
  disabled?: boolean;
  size?: "sm" | "md"; // sm: the dense Traffic group rows; md: settings cards
  block?: boolean; // its own line in a settings form (the proxy run toggles)
  id?: string;
  title?: string;
  className?: string;
}

export function Switch({ checked, onChange, ariaLabel, label, disabled, size = "md", block, id, title, className }: SwitchProps) {
  return (
    <button
      id={id}
      type="button"
      role="switch"
      aria-checked={checked}
      aria-label={ariaLabel}
      title={title}
      disabled={disabled}
      className={cx("switch", size === "sm" && "sm", block && "block", checked && "on", className)}
      onClick={() => onChange(!checked)}
    >
      <span className="switch-track" aria-hidden="true"><span className="switch-thumb" /></span>
      {label != null && <span className="switch-label">{label}</span>}
    </button>
  );
}
