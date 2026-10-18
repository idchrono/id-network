// The Updates page's card (plan client-auto-update; moved onto its own tab by plan web-ui-dns-updates-pages): mirrors GET
// /api/update — this build's stamp, the server's latest announced one, and a state line. Update runs POST /api/update/run (download → verify against the
// authenticated announcement hash → replace + restart) and is enabled only while an offer stands; an error toasts, a
// success hands over to the shell's restart overlay (store `restarting`) until the new build answers the SSE link.
// The auto-update checkbox persists via POST /api/update/settings — it writes ONLY update-settings.json; a CLI/env
// override (--auto-update / IDNET_AUTO_UPDATE, service installs) still wins at runtime, so the poll may show a value
// different from the last flip while one stands (documented precedence: flag > env > file). Content diet: the body is
// collapsed behind a one-line state summary; the 10 s poll stays mounted regardless of open/closed.
import { useEffect, useState } from "react";
import ApplyBadge from "../../components/ApplyBadge";
import { useClient } from "../../client";
import { useStore } from "../../store";
import type { UpdateResponse } from "../../types";
import Hint from "../../components/Hint";

export default function UpdatesCard() {
  const { d, api, toast } = useClient();
  const updateRev = useStore((s) => s.updateRev); // SSE "update" frame bumps it — refetch immediately (plan update-push-on-publish)
  const [u, setU] = useState<UpdateResponse | null>(null);
  const [busy, setBusy] = useState(false);
  const [savingAuto, setSavingAuto] = useState(false);

  useEffect(() => {
    // the announcement arrives with registration — poll while open (silent like the access-rules poll), plus a refetch after every run;
    // updateRev makes an SSE "update" frame trigger that pull right away, and the interval stays as fallback while SSE is down
    let dead = false;
    const pull = () => api<UpdateResponse>("/api/update").then((d) => !dead && setU(d)).catch(() => {});
    void pull();
    const t = setInterval(pull, 10000);
    return () => {
      dead = true;
      clearInterval(t);
    };
  }, [api, updateRev]);

  const setAuto = async (on: boolean) => {
    setSavingAuto(true);
    try {
      await api("/api/update/settings", { method: "POST", body: JSON.stringify({ autoUpdate: on }) }); // persists the file; the poll keeps the displayed value honest vs any CLI/env override
      void api<UpdateResponse>("/api/update").then(setU).catch(() => {});
    } catch (e) {
      toast((e as Error).message, true);
    } finally {
      setSavingAuto(false);
    }
  };

  const runUpdate = async () => {
    setBusy(true);
    toast(`applying update v${u?.version || "?"} — downloading and verifying…`);
    try {
      await api("/api/update/run", { method: "POST" }); // on a real install this process restarts; the UI reconnects to the new build
      toast(`update applied — restarting into v${u?.version || ""}`.trim());
      d({ type: "restart-begin", version: u?.version || "?" }); // the shell's overlay covers the gap until the new process is live
    } catch (e) {
      toast((e as Error).message, true); // the server's actionable error verbatim (hash mismatch, unwritable path, …)
      void api<UpdateResponse>("/api/update").then(setU).catch(() => {}); // show the failed state line right away
    } finally {
      setBusy(false);
    }
  };

  const available = u?.state === "update-available";
  let stateLine = "";
  if (u) {
    stateLine =
      u.state === "update-available" ? `update available — v${u.version}` : u.state === "error" ? u.error || "the last update run failed" : "up to date";
  }
  // content diet: the collapsed <summary> shows just this plain-string state line (no nested markup) from the polled offer
  const summaryLine = !u ? "updates: checking…" : available ? `update available v${u.version}` : u.state === "error" ? "updates: last run failed — open for details" : "updates: up to date";

  return (
    <section className="card-block" id="updates-card">
      {/* card-head unification: the .net-head pattern (the collapsed body's own row below already splits info left / action right) */}
      <div className="net-head">
        <h2>Updates</h2>
        <span className="spacer"></span>
      </div>
      {/* content diet: the body collapses behind the state summary; a closed <details> keeps its children in the DOM, so every id below stays queryable and the poll effect above runs regardless of open/closed */}
      <details>
        <summary>{summaryLine}</summary>
        <div className="net-head">
          <span className="dim mono">
            this build v{u?.currentVersion || "?"} · server latest {u?.latestVersion ? "v" + u.latestVersion : "unknown"}
          </span>
          <span className="spacer"></span>
          <button id="run-update" className="primary" disabled={!available || busy} onClick={() => void runUpdate()}>
            {busy ? "updating…" : "update"}
          </button>
        </div>
        <p id="update-state" className={"mono" + (u?.state === "error" ? " warn-text" : " dim")}>
          {stateLine}
        </p>
        <label htmlFor="auto-update-toggle">
          <input
            id="auto-update-toggle"
            type="checkbox"
            checked={!!u?.autoUpdate}
            disabled={!u || savingAuto}
            onChange={(e) => void setAuto(e.target.checked)}
          />{" "}
          auto-update — apply new versions without asking (off by default; --auto-update / IDNET_AUTO_UPDATE override this file){" "}
          <ApplyBadge kind="live" />
        </label>
        <Hint>
          Updates are announced over the authenticated control channel and downloaded from the server's public /downloads endpoint; every artifact is verified against its announcement SHA-256 before it replaces this binary, then the client restarts itself.
        </Hint>
      </details>
    </section>
  );
}
