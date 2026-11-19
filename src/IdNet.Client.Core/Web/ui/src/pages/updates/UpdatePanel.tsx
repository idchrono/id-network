// The Connection Updates panel (plan #144; always visible since plan #183 — it had been an offer-only panel): a permanent
// state line — the live offer + Install, "Up to date", or the error wording — and ONE check button. The poll/run contract is
// the old UpdatesCard's, minus the sources form: the 10 s poll of GET /api/update plus the SSE "update" frame (updateRev)
// keep the snapshot fresh; "check" posts /api/update/check (plan #28: one immediate check of the announced source, answered
// with the fresh snapshot — a running check is a silent no-op) and re-renders through the same applyOffer funnel, so the
// store mirror behind the offer dispatch stays the single truth. Single-title rule (plan #113): the panel title says
// "Updates" once and no body line repeats the running build — the header #ver names it (plan #102 dedupe).
// Issue #183 adds the opt-in auto-update Switch #144 had removed: it writes update-settings.json via
// POST /api/update/settings and re-pulls the snapshot afterwards (so a deploy pin shows its EFFECTIVE value), disables
// itself while autoUpdatePinned overrides the file, and is hidden inside the Android shell (isNativeMode) — the phone's
// "auto" is a pre-download + system-install prompt, a different surface.
// Spec #237 S1 splits the manual apply into TWO steps on desktop: an offer shows Download alone (POST /api/update/download
// fetches + verifies only); once the snapshot answers staged:true the panel swaps to Install (POST /api/update/run, now
// install-only) with a "vX downloaded (N) — install to apply and restart" line. Nothing downloads without a press and
// nothing installs before a download. Android's host keeps its pre-download + system prompt, so isNativeMode() keeps the
// single Install button unchanged.
import { useCallback, useEffect, useState } from "react";
import { Button, Panel, Switch, fmtBytes } from "@idnet/ui";
import { useClient } from "../../client";
import { useStore } from "../../store";
import { isNativeMode } from "../../transport";
import type { UpdateResponse } from "../../types";

export default function UpdatePanel() {
  const { d, api, toast } = useClient();
  const updateRev = useStore((s) => s.updateRev);
  const [u, setU] = useState<UpdateResponse | null>(null);
  const [busy, setBusy] = useState(false);
  const [checking, setChecking] = useState(false);
  const [savingAuto, setSavingAuto] = useState(false);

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
  const staged = u?.staged === true; // spec #237 S1: a verified artifact on disk — the Install step may run
  const downloading = u?.downloading === true; // someone's press (this surface or the SSE-pushed one) is mid-fetch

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

  // The fetch half (spec #237 S1): the reply IS the snapshot with staged:true, so the panel re-renders through applyOffer
  // and the button flips to Install — a failed fetch toasts the service's actionable wording verbatim.
  const download = async () => {
    setBusy(true);
    try {
      applyOffer(await api<UpdateResponse>("/api/update/download", { method: "POST" }));
    } catch (e) {
      toast((e as Error).message, true);
      void api<UpdateResponse>("/api/update").then(applyOffer).catch(() => {});
    } finally {
      setBusy(false);
    }
  };

  const install = async () => {
    setBusy(true);
    toast(`applying update v${u?.version || "?"} — installing…`); // nothing downloads here any more — /run applies the staged artifact (#237 S1)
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

  // Issue #183: the persisted switch (POST writes ONLY update-settings.json) — the re-pull afterwards reports the
  // EFFECTIVE value, so a deploy pin keeps the displayed position honest instead of echoing the file value.
  const setAuto = async (on: boolean) => {
    setSavingAuto(true);
    try {
      await api("/api/update/settings", { method: "POST", body: JSON.stringify({ autoUpdate: on }) });
      applyOffer(await api<UpdateResponse>("/api/update"));
    } catch (e) {
      toast((e as Error).message, true); // the server's actionable error verbatim — the switch keeps its previous position
    } finally {
      setSavingAuto(false);
    }
  };

  return (
    <Panel id="updates-card" title="Updates" actions={
      <>
        {/* the check button is present in every state (plan #183); id kept from the retired UpdatesCard */}
        <Button id="check-update" disabled={!u || checking || busy} onClick={() => void checkNow()}>{checking ? "checking…" : "check"}</Button>
        {available &&
          (isNativeMode() || staged ? (
            // Android keeps the single Install (its host pre-downloads behind a system prompt); desktop reaches this only
            // once the Download press staged a verified artifact (#237 S1) — Install never appears before a download.
            <Button id="run-update" className="btn-primary" disabled={busy || downloading} onClick={() => void install()}>
              {busy ? "installing…" : "Install"}
            </Button>
          ) : (
            <Button id="download-update" className="btn-primary" disabled={busy || downloading} onClick={() => void download()}>
              {busy || downloading ? "downloading…" : "Download"}
            </Button>
          ))}
      </>
    }>
      <div className="update-copy">
        {!u && <div className="dim">checking…</div>}
        {u?.state === "up-to-date" && <div><b>Up to date</b></div>}
        {u?.state === "error" && <div className="warn-text">{u.error || "the last update check failed"}</div>}
        {available && (
          <>
            <div><b>Update available</b> <span className="dim">— v{u?.version || "?"}</span></div>
            {staged ? (
              <div className="dim small">v{u?.version || "?"} downloaded ({fmtBytes(u?.stagedBytes ?? 0)}) — install to apply and restart</div>
            ) : (
              <div className="dim small">Announced by the server; verified before restarting.</div>
            )}
          </>
        )}
        {/* issue #271: a snapshot that never received an announced source means every quiet check had nothing to read —
            say it in the warning tone (the retired card's line and wording), never a silent dim row. */}
        {u && !u.source && (
          <div id="update-no-source" className="warn-text">
            No update source yet — it appears once this client connects to a server that publishes updates.
          </div>
        )}
      </div>
      {/* issue #183: the opt-in auto-update switch — desktop only (Android's "auto" is a pre-download + system-install prompt).
          Disabled without a snapshot, while the settings POST / an install runs, and while a deploy pin overrides the file;
          enabled rows lead their text, the explanation stays outside the button (plan #156). */}
      {!isNativeMode() && (
        <div className="toggle-line">
          <Switch
            id="auto-update-switch"
            ariaLabel="auto-update"
            checked={!!u?.autoUpdate}
            disabled={!u || savingAuto || busy || !!u?.autoUpdatePinned}
            onChange={(on) => void setAuto(on)}
          />{" "}
          <span>
            auto-update — download and install new versions without asking; the client restarts into them{" "}
            <span className="dim">
              {u?.autoUpdatePinned
                ? "(pinned by the deploy-time --auto-update / IDNET_AUTO_UPDATE setting — change it there)"
                : "(off by default; a standing offer is applied as soon as it is on)"}
            </span>
          </span>
        </div>
      )}
    </Panel>
  );
}
