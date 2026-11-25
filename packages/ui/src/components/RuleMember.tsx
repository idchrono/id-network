import type { ReactNode } from "react";
import { cx } from "../cx";

// A member row inside a RuleGroup (plan #146): app/rule content left, icon actions right.
export interface RuleMemberProps {
  children: ReactNode;
  actions?: ReactNode;
  id?: string;
  className?: string;
  "data-app"?: string;
}

export function RuleMember({ children, actions, id, className, ...rest }: RuleMemberProps) {
  return (
    <div id={id} className={cx("ui-rule-member er-member", className)} {...rest}>
      <div className="ui-rule-member-main">{children}</div>
      {actions != null && <div className="ui-rule-member-actions row-actions">{actions}</div>}
    </div>
  );
}
