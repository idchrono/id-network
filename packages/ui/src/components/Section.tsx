import type { ComponentProps } from "react";
import { cx } from "../cx";

// The page panel (plan #66 P4): a full-width section of a page carrying the panel chrome — the
// client's `.card-block` geometry, tokenized (panel background, hairline, card radius, s3/s4
// padding); the `inset` variant is the bordered sub-panel inside a card (the client's
// `.panel-box` around the DNS observation and capture blocks). Where `Card` is the overlay/modal
// width, `Section` is the page's own flow block; the apps' drifted twins (`.card-block`,
// `.panel-box`, server `.mesh-card`) retire onto these two classes in tasks 12/13, which delete
// the app-side rules with the markup. `className` merges per-app extras (ids, grid placement).
export interface SectionProps extends ComponentProps<"section"> {
  inset?: boolean; // the bordered sub-panel inside a card instead of the page-level panel
}

export function Section({ inset, className, ...rest }: SectionProps) {
  return <section className={cx("section", inset && "inset", className)} {...rest} />;
}
