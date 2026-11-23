import type { ReactNode } from "react";
import { Badge } from "./Badge";
import { Spinner } from "./Spinner";
import { cx } from "../cx";

// The hop path of a route trace (spec #300): one ordered line from this device to the destination — device → DNS →
// kernel layer / tunnel → rule → exit node → destination — each hop a status disc on a connecting rail, its kind as a
// small caption, its label and an optional mono detail, and the status word as a Badge (the ResultRow tone mapping).
// Vertical at every width, so a phone and a desktop read the same path; long labels wrap inside their hop. "running"
// marks a step still in flight (the trace's live progress) with the kit Spinner in place of the disc; "pending" is a step
// not started yet (an empty disc, the badge reads "waiting").
export type RouteHopStatus = "pass" | "warn" | "fail" | "skip" | "running" | "pending";

export interface RouteHop {
  kind: string; // device | dns | layer | rule | exit | destination (the trace's wire vocabulary) — or any caption
  label: ReactNode;
  status: RouteHopStatus;
  detail?: ReactNode | null;
}

export interface RoutePathProps {
  hops: RouteHop[];
  id?: string;
  className?: string;
  ariaLabel?: string;
}

const KIND_CAPTIONS: Record<string, string> = {
  device: "device",
  dns: "dns",
  layer: "layer",
  rule: "rule",
  exit: "exit node",
  destination: "destination",
};

const tone = (s: RouteHopStatus) => (s === "pass" ? "accent" : s === "warn" ? "warn" : s === "fail" ? "err" : "neutral");

export function RoutePath({ hops, id, className, ariaLabel = "route path" }: RoutePathProps) {
  return (
    <ol id={id} className={cx("route-path", className)} aria-label={ariaLabel}>
      {hops.map((h, i) => (
        <li key={i} className={cx("route-hop", h.status)} data-hop-kind={h.kind} data-hop-status={h.status}>
          <span className="route-hop-mark" aria-hidden="true">{h.status === "running" && <Spinner />}</span>
          <div className="route-hop-body">
            <div className="route-hop-kind">{KIND_CAPTIONS[h.kind] ?? h.kind}</div>
            <div className="route-hop-label">{h.label}</div>
            {h.detail != null && h.detail !== "" && <div className="route-hop-detail mono dim">{h.detail}</div>}
          </div>
          <div className="route-hop-status">
            <Badge tone={tone(h.status)}>{h.status === "pending" ? "waiting" : h.status}</Badge>
          </div>
        </li>
      ))}
    </ol>
  );
}
