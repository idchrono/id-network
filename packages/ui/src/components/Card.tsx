import type { ComponentProps, ElementType } from "react";
import { cx } from "../cx";

// The overlay/panel card (plan #66 P4): composes ui.css's `.card` — one width behind `--w-card`
// (decision 1: 480, the client value; the server's 460 went in P0) for modal and gate cards
// (`<Card id="modal-card">`), and the `page` variant the `.card.page` strip both apps' tab pages
// render in (the full-width panel: width auto, readable prose, compact fields). No new rules —
// the component is the class vocabulary of the card markup the apps already write, so `.card h2`,
// `.card .field` and `.card .check` keep scoping the content.
// Task 12's gap closed (P5): `element="form"` renders a real <form> — the gate card must stay one
// (implicit Enter-submit), so the app no longer wraps the Card in a form just for the tag. Only
// the tag changes; `.card` styling and the div/handler prop surface are the same (onSubmit is a
// plain DOM handler — the form-specific attributes nobody uses on a card stay unwired).
export interface CardProps extends ComponentProps<"div"> {
  page?: boolean; // `.card.page` — the full-width page/tab strip instead of the modal width
  element?: "div" | "form"; // "form" for a form card (the gate); default "div"
}

export function Card({ page, className, element = "div", ...rest }: CardProps) {
  const Tag = element as ElementType;
  return <Tag className={cx("card", page && "page", className)} {...rest} />;
}
