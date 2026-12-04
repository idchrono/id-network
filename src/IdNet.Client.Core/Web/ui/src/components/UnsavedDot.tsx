// The Traffic tab's "unsaved changes" dot: rendered inside the nav button while the routing table draft — the rows the
// Traffic sub-tab's one Save writes (plan one-routing-table #283) — differs from the last save (isTrafficDirty). The dot's
// aria-label names exactly what is dirty. This component is also the ONE place a beforeunload guard is registered — on
// the combined predicate isAnyRoutingDraftDirty, so a reload warns for every draft including the DNS card's — and only while
// dirty, so a clean page never triggers the browser's leave prompt. Its own subscriber, so the shell doesn't re-render on edits.
import { useEffect } from "react";
import { shallowEqual, useStore } from "../store";
import { isAnyRoutingDraftDirty, isTrafficDirty } from "../utils";

export default function UnsavedDot() {
  const { traffic, anyDirty } = useStore(
    (x) => ({ traffic: isTrafficDirty(x), anyDirty: isAnyRoutingDraftDirty(x) }),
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

  const what = traffic ? "traffic rules" : "";
  return what !== "" ? (
    <span className="dirty-dot" role="img" aria-label={`unsaved ${what}`} title={`unsaved ${what} — save or discard them on Traffic`}>
      •
    </span>
  ) : null;
}

// The DNS page's dot (plan #74): the page's drafts — the DNS form and the Local network card (spec #345) — are edited
// on the DNS page, so the warning rides that nav item: the same dirty-dot, while only a DNS-page draft is dirty the
// Traffic dot stays away. Its guard is the one registered above; like UnsavedDot, its own subscriber.
export function DnsUnsavedDot() {
  const dirty = useStore((s) => s.draftDirty.dns || s.draftDirty.localSubnets);

  return dirty ? (
    <span className="dirty-dot" role="img" aria-label="unsaved DNS or local network settings" title="unsaved settings — save them on the DNS page">
      •
    </span>
  ) : null;
}
