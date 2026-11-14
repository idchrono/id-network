// The Connection Updates panel (plan #144; always visible since plan #183 — it had been an offer-only panel): a permanent
// state line — the live offer + Install, "Up to date", or the error wording — and ONE check button. The poll/run contract is
// the old UpdatesCard's, minus the sources form: the 10 s poll of GET /api/update plus the SSE "update" frame (updateRev)
// keep the snapshot fresh; "check" posts /api/update/check (plan #28: one immediate check of the announced source, answered
// with the fresh snapshot — a running check is a silent no-op) and re-renders through the same applyOffer funnel, so the
// store mirror behind the offer dispatch stays the single truth. Single-title rule (plan #113): the panel title says
// "Updates" once and no body line repeats the running build — the header #ver names it (plan #102 dedupe).
import { useCallback, useEffect, useState } from "react";
import { Button, Panel } from "@idnet/ui";
import { useClient } from "../../client";
import { useStore } from "../../store";
import type { UpdateResponse } from "../../types";

export default function UpdatePanel() {
  const { d, api, toast } = useClient();
  const updateRev = useStore((s) => s.updateRev);
  const [u, setU] = useState<UpdateResponse | null>(null);
  const [busy, setBusy] = useState(false);
  const [checking, setChecking] = useState(false);

  const applyOffer = useCallback(
    (next: UpdateResponse) => {
      setU(next);
      d({ type: "update-offer", available: next.state === "update-available" });
    },
    [d],
  );

  useEffect(() => {
    let dead = false;
    const pull = () => api<UpdateResponse>("/api/update").then((res) => !dead && applyOffer(res)).catch(() => {});
    void pull();
    const t = setInterval(pull, 10000);
    return () => {
      dead = true;
      clearInterval(t);
    };
  }, [api, updateRev, applyOffer]);

  const available = u?.state === "update-available";

  const checkNow = async () => {
    setChecking(true);
    try {
      applyOffer(await api<UpdateResponse>("/api/update/check", { method: "POST" })); // the reply IS the fresh snapshot (plan #28)
    } catch (e) {
      toast((e as Error).message, true); // the server's actionable error verbatim
    } finally {
      setChecking(false);
    }
  };

  const install = async () => {
    setBusy(true);
    toast(`applying update v${u?.version || "?"} — downloading and verifying…`);
    try {
      await api("/api/update/run", { method: "POST" });
      setU(null);
      d({ type: "update-offer", available: false });
      toast(`update applied — restarting into v${u?.version || ""}`.trim());
      d({ type: "restart-begin", version: u?.version || "?" });
    } catch (e) {
      toast((e as Error).message, true);
      void api<UpdateResponse>("/api/update").then(applyOffer).catch(() => {});
    } finally {
      setBusy(false);
    }
  };

  return (
    <Panel id="updates-card" title="Updates" actions={
      <>
        {/* the check button is present in every state (plan #183); id kept from the retired UpdatesCard */}
        <Button id="check-update" disabled={!u || checking || busy} onClick={() => void checkNow()}>{checking ? "checking…" : "check"}</Button>
        {available && (
          <Button id="run-update" className="btn-primary" disabled={busy} onClick={() => void install()}>{busy ? "installing…" : "Install"}</Button>
        )}
      </>
    }>
      <div className="update-copy">
        {!u && <div className="dim">checking…</div>}
        {u?.state === "up-to-date" && <div><b>Up to date</b></div>}
        {u?.state === "error" && <div className="warn-text">{u.error || "the last update check failed"}</div>}
        {available && (
          <>
            <div><b>Update available</b> <span className="dim">— v{u?.version || "?"}</span></div>
            <div className="dim small">Announced by the server; verified before restarting.</div>
          </>
        )}
      </div>
    </Panel>
  );
}
