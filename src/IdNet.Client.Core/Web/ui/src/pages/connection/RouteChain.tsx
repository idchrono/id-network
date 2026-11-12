import { Fragment, type ReactNode } from "react";

// The mock's TRAFFIC ROUTE strip: this device → apps/domains → exit → internet (or the idle/error variant).
export interface RouteNode {
  label: ReactNode;
  detail?: ReactNode;
  tone?: "accent" | "warn";
  dot?: boolean;
}

export function RouteChain({ label = "Traffic route", nodes, id }: { label?: string; nodes: RouteNode[]; id?: string }) {
  return (
    <div className="route" id={id}>
      <span className="route-label">{label}</span>
      <div className="route-flow">
        {nodes.map((node, i) => (
          <Fragment key={i}>
            <span className={"route-node" + (node.tone ? " " + node.tone : "")}>
              {node.dot && <span className="dot" />}
              <b>{node.label}</b>
              {node.detail != null && <small>{node.detail}</small>}
            </span>
            {i < nodes.length - 1 && <span className="arrow">→</span>}
          </Fragment>
        ))}
      </div>
    </div>
  );
}
