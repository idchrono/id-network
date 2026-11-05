import { cx } from "../cx";

// The status disc (plan #66 P3): the CSS-disc look — the client's `.hero-dot` way, which per the
// plan's decision the server's coloured `●`/`○` glyph `.dot` converges to. `.state-dot`/the variant
// names are kit-owned and grep-zero in both app trees ON PURPOSE: ui.css loads before the apps'
// stylesheets, and a kit `.dot` disc rule would turn the server's still-live glyph span (its state
// text lives INSIDE it) into a broken circle until task 10 switches that call site. Rendered
// decorative (aria-hidden): in every site the state word is visible next to it — the server's
// adoption moves "online"/"offline" out of the span. `tr.active-prof td.name::after` stays a
// row-level CSS marker; a row may equally adopt <Dot state="on"/> in its name cell (task 09).
export type DotState = "on" | "off" | "warn" | "err";

export interface DotProps {
  state?: DotState; // accent | dim | warn | err — default "on"
  id?: string;
  className?: string; // app-side sizing/spacing extras merge (the hero passes its 12 px via ConnState)
  title?: string;
}

export function Dot({ state = "on", id, className, title }: DotProps) {
  return <span id={id} title={title} className={cx("state-dot", state, className)} aria-hidden="true" />;
}
