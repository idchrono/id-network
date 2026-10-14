// The self-update restart overlay: after POST /api/update/run succeeds the store holds the version being restarted into;
// the shell covers the app until the SSE link has gone down and come back live (the new process answering — the reducer
// clears `restarting` on that edge). Past RESTART_FALLBACK_MS without it the text turns into a fallback with a dismiss.
// Subscribes to just `restarting`, so stats frames and log lines never re-render it.
import { useEffect, useState } from "react";
import { useClient } from "../client";
import { useStore } from "../store";

export const RESTART_FALLBACK_MS = 60000;

export default function RestartOverlay() {
  const restarting = useStore((x) => x.restarting);
  // keyed on the version: a new run starts with a fresh timer
  return restarting ? <RestartOverlayBody key={restarting} version={restarting} /> : null;
}

function RestartOverlayBody({ version }: { version: string }) {
  const { d } = useClient();
  const [stale, setStale] = useState(false);
  useEffect(() => {
    const t = setTimeout(() => setStale(true), RESTART_FALLBACK_MS);
    return () => clearTimeout(t);
  }, []);

  return (
    <div id="restart-overlay" className="restart-overlay" role="alert" aria-live="assertive">
      <div className="card">
        {stale ? (
          <>
            <p>still restarting — reload the page if this persists</p>
            <div className="btns">
              <button id="restart-dismiss" className="ghost" onClick={() => d({ type: "restart-dismiss" })}>
                dismiss
              </button>
            </div>
          </>
        ) : (
          <p>restarting into v{version}…</p>
        )}
      </div>
    </div>
  );
}
