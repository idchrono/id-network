import type { ReactNode } from "react";
import { Badge } from "./Badge";
import { cx } from "../cx";

// A diagnostic result row (plan #144): status + title/detail, an optional recovery hint under a
// failure and an optional meta value (duration). The Badge tone mapping matches CheckList.
export type ResultStatus = "pass" | "warn" | "fail" | "skip";

export interface ResultRowProps {
  status: ResultStatus;
  title: ReactNode;
  detail?: ReactNode;
  hint?: ReactNode;
  meta?: ReactNode;
  id?: string;
  className?: string;
}

const tone = (s: ResultStatus) => (s === "pass" ? "accent" : s === "warn" ? "warn" : s === "fail" ? "err" : "neutral");

export function ResultRow({ status, title, detail, hint, meta, id, className }: ResultRowProps) {
  return (
    <div id={id} className={cx("result-row", status === "fail" && "fail", status === "warn" && "warn", className)}>
      <div className="result-status"><Badge tone={tone(status)}>{status}</Badge></div>
      <div className="result-body">
        <div className="result-title">{title}</div>
        {detail != null && <div className="result-detail mono dim">{detail}</div>}
        {hint != null && status === "fail" && <p className="result-hint">→ {hint}</p>}
        {hint != null && status === "warn" && <p className="result-hint">→ {hint}</p>}
      </div>
      {meta != null && <div className="result-meta mono dim">{meta}</div>}
    </div>
  );
}
