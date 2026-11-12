import type { ReactNode } from "react";
import { cx } from "../cx";

// Generic 2–4 option control for the redesigned client settings (plan #144). Buttons with
// aria-pressed keep it usable with a keyboard; the caller supplies the accessible group name.
export interface SegmentedOption<T extends string = string> {
  value: T;
  label: ReactNode;
  title?: string;
  disabled?: boolean;
}

export interface SegmentedControlProps<T extends string = string> {
  value: T;
  options: readonly SegmentedOption<T>[];
  onChange: (value: T) => void;
  ariaLabel: string;
  ariaDescribedBy?: string;
  disabled?: boolean;
  id?: string;
  className?: string;
}

export function SegmentedControl<T extends string = string>({ value, options, onChange, ariaLabel, ariaDescribedBy, disabled, id, className }: SegmentedControlProps<T>) {
  return (
    <div id={id} className={cx("segmented", className)} role="group" aria-label={ariaLabel} aria-describedby={ariaDescribedBy}>
      {options.map((option) => {
        const active = option.value === value;
        return (
          <button
            key={option.value}
            type="button"
            className={cx("seg-option", active && "active")}
            aria-pressed={active}
            data-value={option.value}
            title={option.title}
            disabled={disabled || option.disabled}
            onClick={() => onChange(option.value)}
          >
            {option.label}
          </button>
        );
      })}
    </div>
  );
}
