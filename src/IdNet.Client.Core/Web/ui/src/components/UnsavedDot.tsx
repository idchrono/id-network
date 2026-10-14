// The Routing tab's "unsaved changes" dot: rendered inside the nav button while the exit-rules working set differs from
// the last save (isExitDirty), and the one place a beforeunload guard is registered — only while dirty, so a clean page
// never triggers the browser's leave prompt. Its own subscriber, so the shell doesn't re-render on edits.
import { useEffect } from "react";
import { useStore } from "../store";
import { isExitDirty } from "../utils";

export default function UnsavedDot() {
  const dirty = useStore(isExitDirty);

  useEffect(() => {
    if (!dirty) return;
    const onBeforeUnload = (e: BeforeUnloadEvent) => {
      e.preventDefault();
      e.returnValue = ""; // older browsers need it set to show the prompt
    };
    window.addEventListener("beforeunload", onBeforeUnload);
    return () => window.removeEventListener("beforeunload", onBeforeUnload);
  }, [dirty]);

  return dirty ? (
    <span className="dirty-dot" role="img" aria-label="unsaved changes" title="unsaved changes">
      •
    </span>
  ) : null;
}
