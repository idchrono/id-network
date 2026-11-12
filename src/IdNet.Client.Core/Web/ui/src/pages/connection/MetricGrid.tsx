import type { ReactNode } from "react";

// The hero's four-column metric row (plan #146): one geometry for download/upload/ping/overlay.
export function MetricGrid({ children }: { children: ReactNode }) {
  return <div className="metrics">{children}</div>;
}
