import type { ReactNode } from "react";
import { ChevronDownIcon } from "./Icon";

// A card-like disclosure (plan #146): used for "How it works", Local subnets and rules groups.
export interface DisclosureProps {
  title: ReactNode;
  meta?: ReactNode;
  children: ReactNode;
  defaultOpen?: boolean;
  id?: string;
  className?: string;
}

export function Disclosure({ title, meta, children, defaultOpen, id, className }: DisclosureProps) {
  return (
    <details id={id} className={className ? `ui-disclosure ${className}` : "ui-disclosure"} open={defaultOpen}>
      <summary>
        <span className="ui-disclosure-chev"><ChevronDownIcon /></span>
        <span className="ui-disclosure-title">{title}</span>
        <span className="spacer" />
        {meta != null && <span className="ui-disclosure-meta">{meta}</span>}
      </summary>
      <div className="ui-disclosure-body">{children}</div>
    </details>
  );
}
