// The Traffic tab's "unsaved changes" dot: rendered inside the nav button while the routing table draft — the rows the
// Traffic sub-tab's one Save writes (plan one-routing-table #283) — OR the Local network card's draft (spec #345, both
// live on this page) differs from the last save (isAnyRoutingDraftDirty). The dot's aria-label names exactly what is
// dirty. This component is also the ONE place a beforeunload guard is registered — on the combined predicate, so a
// reload warns for every draft — and only while dirty, so a clean page never triggers the browser's leave prompt. Its
// own subscriber, so the shell doesn't re-render on edits.
import { useEffect } from "react";
import { shallowEqual, useStore } from "../store";
import { isTrafficDirty } from "../utils";

export default function UnsavedDot() {
  const { traffic, localNetworks } = useStore(
    (x) => ({ traffic: isTrafficDirty(x), localNetworks: x.draftDirty.localSubnets }),
    shallowEqual,
  );

  useEffect(() => {
    if (!traffic && !localNetworks) return;
    const onBeforeUnload = (e: BeforeUnloadEvent) => {
      e.preventDefault();
      e.returnValue = ""; // older browsers need it set to show the prompt
    };
    window.addEventListener("beforeunload", onBeforeUnload);
    return () => window.removeEventListener("beforeunload", onBeforeUnload);
  }, [traffic, localNetworks]);

  // Both drafts standing names both — the dot is the only signal before a reload loses them (#352 review).
  const what = traffic && localNetworks ? "traffic rules and local networks" : traffic ? "traffic rules" : localNetworks ? "local networks" : "";
  return what !== "" ? (
    <span className="dirty-dot" role="img" aria-label={`unsaved ${what}`} title={`unsaved ${what} — save or discard them on Traffic`}>
      •
    </span>
  ) : null;
}
