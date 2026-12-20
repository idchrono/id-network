// The Traffic tab's "unsaved changes" dot: rendered inside the nav button while the routing table draft — the rows the
// Traffic page's one Save writes (plan one-routing-table #283) — differs from the last save (isTrafficDirty; spec #358
// retired the Local network card, so the table working set is the ONE draft the guard tracks). The dot's aria-label
// names what is dirty. This component is also the ONE place a beforeunload guard is registered — on the predicate, so a
// reload warns for the draft — and only while dirty, so a clean page never triggers the browser's leave prompt. Its
// own subscriber, so the shell doesn't re-render on edits.
import { useEffect } from "react";
import { useStore } from "../store";
import { isTrafficDirty } from "../utils";

export default function UnsavedDot() {
  const traffic = useStore(isTrafficDirty);

  useEffect(() => {
    if (!traffic) return;
    const onBeforeUnload = (e: BeforeUnloadEvent) => {
      e.preventDefault();
      e.returnValue = ""; // older browsers need it set to show the prompt
    };
    window.addEventListener("beforeunload", onBeforeUnload);
    return () => window.removeEventListener("beforeunload", onBeforeUnload);
  }, [traffic]);

  return traffic ? (
    <span className="dirty-dot" role="img" aria-label="unsaved traffic rules" title="unsaved traffic rules — save or discard them on Traffic">
      •
    </span>
  ) : null;
}
