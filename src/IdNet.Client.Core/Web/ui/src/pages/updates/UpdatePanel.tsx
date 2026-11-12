// The Connection update offer (plan #144): visible only while an offer exists, with one inline
// Install action and no modal. The poll/run contract is the old UpdatesCard's, minus the sources form.
import { useCallback, useEffect, useState } from "react";
import { Button } from "@idnet/ui";
import { useClient } from "../../client";
import { useStore } from "../../store";
import type { UpdateResponse } from "../../types";

export default function UpdatePanel() {
  const { d, api, toast } = useClient();
  const updateRev = useStore((s) => s.updateRev);
  const [u, setU] = useState<UpdateResponse | null>(null);
  const [busy, setBusy] = useState(false);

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
  if (!available) return null;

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
    <section className="mini-card updates-card" id="updates-card">
      <div className="mini-head"><h3>Updates</h3><span className="spacer"></span></div>
      <div className="update-row">
        <div className="update-copy">
          <div><b>Update available</b> <span className="dim">— v{u?.version || "?"}</span></div>
          <div className="dim small">Announced by the server; verified before restarting.</div>
        </div>
        <Button id="run-update" className="btn-primary" disabled={busy} onClick={() => void install()}>{busy ? "installing…" : "Install"}</Button>
      </div>
    </section>
  );
}
