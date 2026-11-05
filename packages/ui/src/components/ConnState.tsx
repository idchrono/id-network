import type { ReactNode } from "react";
import { cx } from "../cx";
import { Dot, type DotState } from "./Dot";

// The connection-state indicator (plan #66 P3): the hero dot of the client's Connection page
// (`className={"hero-dot " + kind}` with kind from connStateKind — the dynamic composition stays
// expressible as the `kind` prop) and the `#conn` indicator both apps carry in their headers
// (server: "● live"/"○ reconnecting" glyph text; client: the control-link state). `kind` uses the
// client's existing vocabulary; each kind colours the disc AND a visible label — the server maps
// live→connected and reconnecting→connecting (its .conn.ok/.bad warn look for free). Without
// children it renders the bare decorative disc with title = kind, exactly like the hero did.
export type ConnStateKind = "connected" | "connecting" | "error" | "idle";

const DOT_STATE: Record<ConnStateKind, DotState> = {
  connected: "on",
  connecting: "warn",
  error: "err",
  idle: "off",
};

export interface ConnStateProps {
  kind: ConnStateKind;
  id?: string; // #conn is id-anchored in both apps
  className?: string;
  children?: ReactNode; // visible label — "live" / "reconnecting"; omitted → bare disc
}

export function ConnState({ kind, id, className, children }: ConnStateProps) {
  return (
    <span id={id} className={cx("conn-state", kind, className)} {...(children ? {} : { "aria-hidden": true, title: kind })}>
      <Dot state={DOT_STATE[kind]} />
      {children}
    </span>
  );
}
