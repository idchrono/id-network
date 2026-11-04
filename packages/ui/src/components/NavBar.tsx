import { useEffect, useRef, useState } from "react";
import type { ReactNode } from "react";
import { createPortal } from "react-dom";
import { cx } from "../cx";

// Unified page navigation of both host SPAs (plan #60): one component, two responsive forms. The
// strip is the canonical `nav.tab-bar > button.tab[.active]` with `aria-current="page"` on the
// active button ONLY — one DOM dialect for the client navbar and the server admin bar (the old
// vocabulary props `id`/`ariaCurrent`/`itemClassName` and the client `#navbar` markup are gone;
// the class names stay as the apps' stable styling/test hooks). Like PageMenu before it (this file
// absorbed it) it is deliberately dumb — the host owns the page and its history entry, `onSelect`
// just reports the click.
//
// Below 600 px the strip is hidden by ui.css and the compact form takes over: setting `menu`
// additionally renders the ☰ toggle + backdrop + sheet, portaled with `createPortal` into the
// host's `menuInto` (its `<header>`) so their DOM position is byte-identical to the old PageMenu —
// a fragment, not a wrapper: in medium/wide every part is display:none, so the header's
// space-between layout sees no extra flex item. The sheet's items carry data-menu-page (never
// data-page / .tab — the hosts' tests and a11y sweeps target those on the real strip), and it
// closes on select, backdrop, Escape and whenever `current` changes (the client's Back / hashchange
// path). Focus goes to the current item on open and back to the toggle on close, so keyboard and
// screen-reader users land where they left off.
export interface NavBarItem {
  id: string;
  label?: ReactNode;
  /** Extra content after the label inside the button (e.g. the client's unsaved-changes dot on Routing) — strip and ☰ sheet alike. */
  badge?: ReactNode;
  /** Extra attributes merged onto the strip button — the per-host hooks: `data-page`, `id: "subtab-<sub>"`, `data-routing-sub`…. */
  attrs?: Record<string, string | number | boolean>;
}

export interface NavBarProps {
  items: readonly NavBarItem[];
  current: string;
  onSelect(id: string): void;
  /** Container element, default `"nav"` — the sub-tabs strip renders as a `"div"` inside its card. */
  tag?: "nav" | "div";
  /** Container class, default `"tab-bar"` — the unified styling/test hook; sub-tabs pass `"subtabs"`. */
  className?: string;
  ariaLabel?: string;
  /** Tablist ARIA mode (the client sub-tabs): container gets `role="tablist"`, buttons `role="tab"` + `aria-selected`, never `aria-current`. */
  role?: "tablist";
  /** Compact form: render the ☰ toggle + backdrop + sheet into `menuInto` (portal target below). Presence turns it on. */
  menu?: {
    /** Shown under the list, inside the panel (version string, "change token"…). */
    footer?: ReactNode;
    /** Puts a warn dot on the toggle — the caller decides when (the client: unsaved Routing edits while another page is open). */
    dirty?: boolean;
  };
  /** Portal target for the compact form — the host's `<header>` element; nothing of it renders while this is still null. */
  menuInto?: HTMLElement | null;
}

export function NavBar({ items, current, onSelect, tag: Tag = "nav", className, ariaLabel, role, menu, menuInto }: NavBarProps) {
  // Compact ☰ form state (moved from PageMenu): the very first render (closed) must not steal
  // focus to the toggle, so focus tracking runs off `wasOpen`, and Escape is listened to only
  // while open — closed menus never swallow it.
  const [open, setOpen] = useState(false);
  const toggleRef = useRef<HTMLButtonElement>(null);
  const panelRef = useRef<HTMLElement>(null);
  const wasOpen = useRef(false);

  // A page change from anywhere closes the menu — adjusted during render (React's "reset state on
  // prop change" pattern), so the stale panel never paints for a frame after Back/Forward switched
  // the page underneath it.
  const [shownFor, setShownFor] = useState(current);
  if (shownFor !== current) {
    setShownFor(current);
    setOpen(false);
  }

  // Focus follows the open state.
  useEffect(() => {
    if (open) (panelRef.current?.querySelector<HTMLButtonElement>('[aria-current="page"]') ?? panelRef.current?.querySelector("button"))?.focus(); // two queries: a selector list would return the FIRST button in document order
    else if (wasOpen.current) toggleRef.current?.focus();
    wasOpen.current = open;
  }, [open]);

  useEffect(() => {
    if (!open) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") setOpen(false);
    };
    document.addEventListener("keydown", onKey);
    return () => document.removeEventListener("keydown", onKey);
  }, [open]);

  const currentLabel = items.find((i) => i.id === current)?.label ?? "";
  const { footer, dirty } = menu ?? {};

  const strip = (
    <Tag className={className ?? "tab-bar"} role={role} aria-label={ariaLabel}>
      {items.map((i) => (
        <button
          key={i.id}
          {...i.attrs}
          className={cx("tab", i.id === current && "active")}
          {...(role ? { role: "tab", "aria-selected": i.id === current } : {})}
          {...(!role && i.id === current ? { "aria-current": "page" } : {})}
          onClick={() => onSelect(i.id)}
        >
          {i.label}
          {i.badge}
        </button>
      ))}
    </Tag>
  );

  if (!menu) return strip;

  // The host resolves `menuInto` before paint; until it does, only the strip renders — the compact
  // form must never appear at the wrong DOM position, not even for a frame.
  return (
    <>
      {strip}
      {menuInto &&
        createPortal(
          <>
            <button
              ref={toggleRef}
              type="button"
              className="page-menu-toggle"
              aria-expanded={open}
              aria-controls="page-menu"
              aria-label="pages"
              onClick={() => setOpen((o) => !o)}
            >
              <svg className="page-menu-glyph" viewBox="0 0 16 16" width="16" height="16" aria-hidden="true">
                <path d="M2 4h12M2 8h12M2 12h12" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" />
              </svg>
              <span className="page-menu-current">{currentLabel}</span>
              {dirty && (
                <span className="page-menu-dot" title="unsaved changes" aria-hidden="true">
                  •
                </span>
              )}
            </button>
            {open && (
              <>
                <div className="page-menu-backdrop" onClick={() => setOpen(false)} />
                <nav ref={panelRef} id="page-menu" className="page-menu-panel" aria-label="pages">
                  <ul>
                    {items.map((i) => (
                      <li key={i.id}>
                        <button
                          type="button"
                          data-menu-page={i.id}
                          aria-current={i.id === current ? "page" : undefined}
                          onClick={() => {
                            onSelect(i.id);
                            setOpen(false); // also when i.id === current: no page change would close it then
                          }}
                        >
                          {i.label}
                          {i.badge}
                        </button>
                      </li>
                    ))}
                  </ul>
                  {footer != null && <div className="page-menu-footer">{footer}</div>}
                </nav>
              </>
            )}
          </>,
          menuInto,
        )}
    </>
  );
}
