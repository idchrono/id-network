// The Traffic tab's "unsaved changes" dot: rendered inside the nav button while the traffic rules working set — app groups, domain
// groups and rules, the Traffic rules sub-tab's one Save (plan traffic-rules-app-groups) — differs from the last save (isTrafficDirty),
// or while the card-local Local subnets / Advertised LANs drafts differ from the stored truth (plan #74 — a reload silently lost
// them). The dot's aria-label names exactly what is dirty. This component is also the ONE place a beforeunload guard is registered
// — on the combined predicate isAnyRoutingDraftDirty, so a reload warns for every draft including the DNS card's — and only while
// dirty, so a clean page never triggers the browser's leave prompt. Its own subscriber, so the shell doesn't re-render on edits.
import { useEffect } from "react";
import { shallowEqual, useStore } from "../store";
import { isAnyRoutingDraftDirty, isTrafficDirty } from "../utils";

export default function UnsavedDot() {
  const { traffic, subnets, lans, anyDirty } = useStore(
    (x) => ({ traffic: isTrafficDirty(x), subnets: x.draftDirty.localSubnets, lans: x.draftDirty.advertisedLans, anyDirty: isAnyRoutingDraftDirty(x) }),
    shallowEqual,
  );

  useEffect(() => {
    if (!anyDirty) return;
    const onBeforeUnload = (e: BeforeUnloadEvent) => {
      e.preventDefault();
      e.returnValue = ""; // older browsers need it set to show the prompt
    };
    window.addEventListener("beforeunload", onBeforeUnload);
    return () => window.removeEventListener("beforeunload", onBeforeUnload);
  }, [anyDirty]);

  const what = [traffic && "traffic rules", subnets && "local subnets", lans && "advertised LANs"].filter(Boolean).join(", ");
  return what ? (
    <span className="dirty-dot" role="img" aria-label={`unsaved ${what}`} title={`unsaved ${what} — save or discard them on Traffic`}>
      •
    </span>
  ) : null;
}

// The DNS card's dot (plan #74): DNS drafts are edited on the DNS card — on the Connection page since plan #124 collapsed
// the tabs — so the warning rides that nav item: the same dirty-dot, while only the DNS draft is dirty the Traffic dot stays
// away. Its guard is the one registered above; like UpdateBadge, its own subscriber.
export function DnsUnsavedDot() {
  const dirty = useStore((s) => s.draftDirty.dns);

  return dirty ? (
    <span className="dirty-dot" role="img" aria-label="unsaved DNS settings" title="unsaved DNS settings — save them on the Connection page">
      •
    </span>
  ) : null;
}
