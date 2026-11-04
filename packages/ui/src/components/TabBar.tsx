import type { ReactNode } from "react";
import { cx } from "../cx";

// The presentational tab strip for all three navigation surfaces of the SPAs (plan #57 task 01):
// the client page navbar (`nav#navbar > button.active[aria-current=page]`), the Routing sub-tabs
// (`div.subtabs[role=tablist] > button[role=tab][aria-selected]`) and the server admin bar
// (`nav.tab-bar > button.tab.active`). Like PageMenu it is deliberately dumb — the host owns the
// page and its history entry, `onSelect` just reports the click — and it invents no base class:
// the vocabulary props reproduce today's markup exactly (container tag/id/class, ARIA mode, per-item
// extras), while ui.css owns the shared rules the three strips share.
export interface TabBarItem {
  id: string;
  label?: ReactNode;
  /** Extra content after the label inside the button (e.g. the client's unsaved-changes dot on Routing). */
  badge?: ReactNode;
  /** Extra attributes merged onto the button — the per-preset hooks: `data-page`, `id: "subtab-<sub>"`, `data-routing-sub`…. */
  attrs?: Record<string, string | number | boolean>;
}

export interface TabBarProps {
  items: readonly TabBarItem[];
  current: string;
  onSelect(id: string): void;
  /** Container element, default `"nav"` — the sub-tabs strip renders as a `"div"` inside its card. */
  tag?: "nav" | "div";
  /** Container id — the client navbar's `id="navbar"` selector is its styling + test hook. */
  id?: string;
  className?: string;
  /** Per-button class the active class joins — the server passes `"tab"`; the client strips pass nothing. */
  itemClassName?: string;
  ariaLabel?: string;
  /** Tablist ARIA mode (the client sub-tabs): container gets `role="tablist"`, buttons `role="tab"` + `aria-selected`. */
  role?: "tablist";
  /** Navbar ARIA mode: `aria-current="page"` on the active button ONLY — the server bar has no ARIA at all. */
  ariaCurrent?: boolean;
}

export function TabBar({ items, current, onSelect, tag: Tag = "nav", id, className, itemClassName, ariaLabel, role, ariaCurrent }: TabBarProps) {
  return (
    <Tag id={id} className={className} role={role} aria-label={ariaLabel}>
      {items.map((i) => (
        <button
          key={i.id}
          {...i.attrs}
          className={cx(itemClassName, i.id === current && "active")}
          {...(role ? { role: "tab", "aria-selected": i.id === current } : {})}
          {...(ariaCurrent && i.id === current ? { "aria-current": "page" } : {})}
          onClick={() => onSelect(i.id)}
        >
          {i.label}
          {i.badge}
        </button>
      ))}
    </Tag>
  );
}
