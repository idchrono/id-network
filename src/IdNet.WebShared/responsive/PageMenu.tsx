// Compact page menu (plan mobile-responsive-web-ui task 05), rendered by BOTH host SPAs at the left of their <header>. Below 600 px the
// real navbars (client #navbar, server .tab-bar) are hidden by responsive.css and this ☰ toggle — which also names the current page —
// replaces them; at every other width the toggle is display:none, so nothing changes there.
//
// Deliberately NOT a second navbar: items render only while open, carry data-menu-page (never data-page / .tab — the hosts' tests and
// a11y sweeps target those on the real navbars), and selecting one only calls onSelect — the host owns the page and its history entry.
// It closes on select, backdrop, Escape and whenever `current` changes (the client's Back / hashchange path). Focus goes to the current
// item on open and back to the toggle on close, so keyboard and screen-reader users land where they left off.
import { useEffect, useRef, useState } from "react";
import type { ReactNode } from "react";

export interface PageMenuItem {
    id: string;
    label: string;
    /** Extra content after the label inside the item button (e.g. the client's unsaved-changes dot on Routing). */
    badge?: ReactNode;
}

export interface PageMenuProps {
    items: readonly PageMenuItem[];
    current: string;
    onSelect(id: string): void;
    /** Shown under the list, inside the panel (version string, "change token"…). */
    footer?: ReactNode;
    /** Puts a warn dot on the toggle — the caller decides when (the client: unsaved Routing edits while another page is open). */
    dirty?: boolean;
}

export default function PageMenu({ items, current, onSelect, footer, dirty }: PageMenuProps) {
    const [open, setOpen] = useState(false);
    const toggleRef = useRef<HTMLButtonElement>(null);
    const panelRef = useRef<HTMLElement>(null);
    const wasOpen = useRef(false);

    // A page change from anywhere closes the menu — adjusted during render (React's "reset state on prop change" pattern), so the
    // stale panel never paints for a frame after Back/Forward switched the page underneath it.
    const [shownFor, setShownFor] = useState(current);
    if (shownFor !== current) {
        setShownFor(current);
        setOpen(false);
    }

    // Focus follows the open state; the very first render (closed) must not steal focus to the toggle.
    useEffect(() => {
        if (open) (panelRef.current?.querySelector<HTMLButtonElement>('[aria-current="page"]') ?? panelRef.current?.querySelector("button"))?.focus(); // two queries: a selector list would return the FIRST button in document order
        else if (wasOpen.current) toggleRef.current?.focus();
        wasOpen.current = open;
    }, [open]);

    // Escape from anywhere (focus may still sit on the toggle) — listened only while open, so closed menus never swallow it.
    useEffect(() => {
        if (!open) return;
        const onKey = (e: KeyboardEvent) => {
            if (e.key === "Escape") setOpen(false);
        };
        document.addEventListener("keydown", onKey);
        return () => document.removeEventListener("keydown", onKey);
    }, [open]);

    const currentLabel = items.find((i) => i.id === current)?.label ?? "";

    // A fragment, not a wrapper: in medium/wide every part is display:none, so the header's space-between layout sees no extra flex item.
    return (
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
        </>
    );
}
