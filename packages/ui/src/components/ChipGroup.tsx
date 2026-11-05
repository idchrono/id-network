import type { ReactNode } from "react";
import { cx } from "../cx";

// The filter/preset chip strip (plan #66 P1), lifting the client's peer-bar idiom
// `<span class="chips" role="group" aria-label="show"><button class="chip active" aria-pressed=…>`
// — the same shape the server's dashboard range selector (`.dash-range` of LogConsole pills) and
// LogConsole's time-preset chips render. Naming untangled per the plan's inventory: `chip` is the
// TOGGLE (button.chip, aria-pressed), a `.badge.chip` is a label — a different primitive (P3 Badge),
// and the `button.chip` selector can never reach it. The `.chips` + `button.chip` rules live in
// ui.css; the client copy stays until task 03 switches the call sites, LogConsole keeps its own
// `.log-console-chip` until P6.
export interface ChipOption {
  value: string;
  label: ReactNode; // the chip text
  title?: string; // the tooltip the peer-bar chips carry
}

export interface ChipGroupProps {
  options: ChipOption[];
  value: string | null; // the pressed chip (null = none)
  onChange: (value: string) => void; // the chip clicked (toggle-off, if any, is the caller's mapping)
  label: string; // the group's accessible name (role="group")
  className?: string; // merges app-side extras (the server's .dash-range spacing)
}

export function ChipGroup({ options, value, onChange, label, className }: ChipGroupProps) {
  return (
    <span className={cx("chips", className)} role="group" aria-label={label}>
      {options.map((o) => {
        const active = o.value === value;
        return (
          <button
            key={o.value}
            type="button"
            title={o.title}
            className={cx("chip", active && "active")}
            aria-pressed={active}
            onClick={() => onChange(o.value)}
          >
            {o.label}
          </button>
        );
      })}
    </span>
  );
}
