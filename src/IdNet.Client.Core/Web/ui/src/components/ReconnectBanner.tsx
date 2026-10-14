// The shell's "reconnect to apply" banner, under the nav on every page: shown while connected and a next-connect setting
// changed during the session (DNS, local subnets — stored as pendingReconnect) or the "Full tunnel" box disagrees with the
// live session's mode. Subscribes to just its reason list, so stats frames and log lines never re-render it.
import { useState } from "react";
import { useClient } from "../client";
import { shallowEqual, useStore } from "../store";
import { RECONNECT_REASON_LABEL, reconnectReasons } from "../utils";

export default function ReconnectBanner() {
  const { reconnect } = useClient();
  const reasons = useStore(reconnectReasons, shallowEqual);
  const [busy, setBusy] = useState(false);

  if (!reasons.length) return null;
  const run = async () => {
    setBusy(true);
    try {
      await reconnect();
    } finally {
      setBusy(false);
    }
  };

  return (
    <div id="reconnect-banner" className="reconnect-banner" role="status">
      <span>settings changed — reconnect to apply ({reasons.map((r) => RECONNECT_REASON_LABEL[r]).join(", ")})</span>
      <button id="reconnect-now" className="primary" disabled={busy} onClick={() => void run()}>
        {busy ? "reconnecting…" : "Reconnect"}
      </button>
    </div>
  );
}
