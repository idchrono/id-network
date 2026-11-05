import type { ReactNode } from "react";
import { cx } from "../cx";

// The shared inline-SVG icon set (plan #66 P1, lifted verbatim from the client's components/icons.tsx
// — plan dashboard-redesign item 8): tiny stroke glyphs that inherit currentColor, sized by the
// `.icon` CSS rule (ui.css) so components stay markup-only. Hand-written paths — no dependency; each
// glyph is a few elements at most. Always aria-hidden: an icon never carries the accessible name
// itself — the button's title/aria-label does (ApplyBadge pattern, IconButton enforces it). The
// client copy stays until task 03 re-points its imports at the kit.
export interface IconProps {
  className?: string; // merges app-side extras over the .icon sizing
  children: ReactNode; // the glyph's paths, drawn in a 24×24 viewBox
}

export function Icon({ className, children }: IconProps) {
  return (
    <svg
      className={cx("icon", className)}
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={2}
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
    >
      {children}
    </svg>
  );
}

export const CopyIcon = () => (
  <Icon>
    <rect x="9" y="9" width="13" height="13" rx="2" />
    <path d="M5 8H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h12a2 2 0 0 1 2 2v1" />
  </Icon>
);

export const PlusIcon = () => (
  <Icon>
    <path d="M12 5v14" />
    <path d="M5 12h14" />
  </Icon>
);

export const TrashIcon = () => (
  <Icon>
    <polyline points="3 6 5 6 21 6" />
    <path d="M19 6l-1 14a2 2 0 0 1-2 2H8a2 2 0 0 1-2-2L5 6" />
    <path d="M10 11v6" />
    <path d="M14 11v6" />
    <path d="M9 6V4a1 1 0 0 1 1-1h4a1 1 0 0 1 1 1v2" />
  </Icon>
);

export const PencilIcon = () => (
  <Icon>
    <path d="M17 3a2.83 2.83 0 1 1 4 4L7.5 20.5 2 22l1.5-5.5Z" />
  </Icon>
);

export const HelpIcon = () => (
  <Icon>
    <circle cx="12" cy="12" r="10" />
    <path d="M9.09 9a3 3 0 0 1 5.83 1c0 2-3 3-3 3" />
    <path d="M12 17h.01" />
  </Icon>
);

export const ChevronDownIcon = () => (
  <Icon>
    <polyline points="6 9 12 15 18 9" />
  </Icon>
);

// the disclosure pair for collapsible blocks: right while folded, down while open — the button's aria-expanded carries the state
export const ChevronRightIcon = () => (
  <Icon>
    <polyline points="9 6 15 12 9 18" />
  </Icon>
);

export const ChevronUpIcon = () => (
  <Icon>
    <polyline points="18 15 12 9 6 15" />
  </Icon>
);

// the block/unblock pair: shield-off is what clicking an allowed peer does, check restores a blocked one
export const ShieldOffIcon = () => (
  <Icon>
    <path d="M19.69 14a7 7 0 0 0 .31-2V5l-8-3-3.16 1.18" />
    <path d="M4.73 4.73 4 5v7c0 6 8 10 8 10a20.29 20.29 0 0 0 5.62-4.38" />
    <path d="m1 1 22 22" />
  </Icon>
);

export const CheckIcon = () => (
  <Icon>
    <polyline points="20 6 9 17 4 12" />
  </Icon>
);

export const DownloadIcon = () => (
  <Icon>
    <path d="M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4" />
    <polyline points="7 10 12 15 17 10" />
    <path d="M12 3v12" />
  </Icon>
);

export const SearchIcon = () => (
  <Icon>
    <circle cx="11" cy="11" r="8" />
    <path d="m21 21-4.35-4.35" />
  </Icon>
);
