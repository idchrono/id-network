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
// Spec #301: a check that finds no offer must say why — the snapshot's optional lastCheck ({ atUtc, outcome, detail }) renders
// ONE #update-last-check line (warn tone only when the source could not be read, dim for "not newer"/"no artifact") plus the
// retired card's dim "source latest vX" line when the offer line does not already name that stamp. no-source is already named
// by #update-no-source, and rejected/state:error keep the error line as the single reason — never a duplicate.
import { useCallback, useEffect, useState } from "react";
import { Button, Panel, Switch, fmtBytes } from "@idnet/ui";
import { useClient } from "../../client";
import { useStore } from "../../store";
import { isNativeMode } from "../../transport";
import type { UpdateResponse } from "../../types";

/** The relative age of a check stamp for the outcome line (spec #301): "just now" (< 60 s), "N min ago" (< 60 min),
 *  "N h ago" (< 48 h), otherwise the local date-time. Every boundary uses FLOOR semantics, so 59.9 s is still "just now"
 *  and only a full 60 s reads "1 min ago". An unparseable stamp answers "" — the caller then drops the "last check" lead
 *  instead of printing "Invalid Date". `now` is a parameter so the boundaries are testable. */
export function fmtCheckAge(atUtc: string, now: number = Date.now()): string {
  const at = Date.parse(atUtc);
  if (Number.isNaN(at)) {
    return "";
  }
  const secs = Math.max(0, Math.floor((now - at) / 1000)); // a host clock behind the stamp reads as "just now", never a negative age
  if (secs < 60) {
    return "just now";
  }
  const mins = Math.floor(secs / 60);
  if (mins < 60) {
    return `${mins} min ago`;
  }
  const hours = Math.floor(mins / 60);
  if (hours < 48) {
    return `${hours} h ago`;
  }
  return new Date(at).toLocaleString();
}

/** The ONE reason line a recorded check outcome contributes (spec #301), or null when the panel's other lines already say
 *  it: no-source is named by #update-no-source, rejected/error by the error line, and ok by the offer line plus its button. */
function checkOutcomeLine(u: UpdateResponse | null): { tone: string; text: string } | null {
  const check = u?.lastCheck;
  if (!check || u?.state === "error" || check.outcome === "ok" || check.outcome === "no-source" || check.outcome === "rejected") {
    return null;
  }
  const when = fmtCheckAge(check.atUtc);
  const lead = when ? `last check ${when} — ` : ""; // an unparseable stamp drops the lead rather than printing "Invalid Date"
  if (check.outcome === "unreachable") {
    return { tone: "warn-text", text: `${lead}could not read the update source${check.detail ? `: ${check.detail}` : ""}` };
  }
  if (check.outcome === "not-newer") {
    // Plan #102/#113 dedupe: the running build never appears here (the header names it), and the newest applicable stamp is
    // printed only when it differs from the "source latest vX" line's stamp — otherwise that line already says it.
    const newest = check.detail && check.detail !== u?.latestVersion ? ` (v${check.detail})` : "";
    return { tone: "dim small", text: `${lead}the source publishes nothing newer for this machine${newest}` };
  }
  if (check.outcome === "no-artifact") {
    return { tone: "dim small", text: `${lead}${check.detail || "the source publishes no client artifact for this machine"}` };
  }
  return null; // an outcome this build does not know yet stays silent rather than inventing a reason
}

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
  const outcome = checkOutcomeLine(u); // spec #301: the recorded reason one check found nothing (null when another line says it)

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
        {/* spec #301: what the source publishes — the retired card's wording, dim/mono, and only when the offer line does not
            already print that same stamp (plan #102 dedupe). */}
        {u?.latestVersion && !(available && u.version === u.latestVersion) && (
          <div className="dim mono">source latest v{u.latestVersion}</div>
        )}
        {/* spec #301: the ONE outcome line — warn tone when the source could not be read, dim for "not newer"/"no artifact";
            nothing for no-source / rejected / error / ok (see checkOutcomeLine). */}
        {outcome && (
          <div id="update-last-check" className={outcome.tone}>{outcome.text}</div>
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
