// The Updates card (plan client-auto-update; on the Connection page since plan #124 collapsed the eight tabs into four — it had
// been its own tab under plan web-ui-dns-updates-pages): mirrors GET
// /api/update — this build's stamp, the server's latest announced one, and a state line. Update runs POST /api/update/run (download → verify against the
// authenticated announcement hash → replace + restart) and is enabled only while an offer stands; an error toasts, a
// success hands over to the shell's restart overlay (store `restarting`) until the new build answers the SSE link.
// The auto-update switch persists via POST /api/update/settings — it writes ONLY update-settings.json; a CLI/env
// override (--auto-update / IDNET_AUTO_UPDATE, service installs) still wins at runtime, so the poll may show a value
// different from the last flip while one stands (documented precedence: flag > env > file). Content diet: the body is
// collapsed behind a one-line state summary — the summary row carries state text only, no apply button (plan #90
// correction: the single apply button is the details-head #run-update) — and every fetched snapshot is mirrored
// into the store for the nav badge (plan 71-silent-state-traps task 05); the 10 s poll stays mounted
// regardless of open/closed. "check now" posts
// /api/update/check (plan off-mesh-updates #28) — an immediate check of the announced source, answered with the fresh snapshot.
// Update source (plan #53): ONE read-only source — the downloads address announced by the server this client last connected
// to, refreshed on every connect and persisted (update-settings.json). Nothing here edits it: the card shows the mono URL with
// an "HTTP — not protected by TLS" badge while it is an http root, and says "no source yet" until a connect announces one.
import { useCallback, useEffect, useState } from "react";
import { ApplyBadge, Badge, Button, Hint, Section, SectionHead, Switch } from "@idnet/ui";
import { useClient } from "../../client";
import { useStore } from "../../store";
import type { UpdateResponse } from "../../types";

export default function UpdatesCard() {
  const { d, api, toast } = useClient();
  const updateRev = useStore((s) => s.updateRev); // SSE "update" frame bumps it — refetch immediately (plan update-push-on-publish)
  const [u, setU] = useState<UpdateResponse | null>(null);
  const [busy, setBusy] = useState(false);
  const [checking, setChecking] = useState(false);
  const [savingAuto, setSavingAuto] = useState(false);

  // One funnel for every fetched snapshot (poll, "check now", the auto-save and failed-run re-reads): the card renders it AND mirrors
  // the offer into the store, so the nav badge (plan 71-silent-state-traps task 05) speaks from the same truth the card shows.
  // Reducer-side, a same-value dispatch is silent — the 10 s poll never wakes the badge.
  const applyOffer = useCallback(
    (next: UpdateResponse) => {
      setU(next);
      d({ type: "update-offer", available: next.state === "update-available" });
    },
    [d],
  );

  useEffect(() => {
    // the announcement arrives with registration — poll while open (silent like the access-rules poll), plus a refetch after every run;
    // updateRev makes an SSE "update" frame trigger that pull right away, and the interval stays as fallback while SSE is down
    let dead = false;
    const pull = () => api<UpdateResponse>("/api/update").then((res) => !dead && applyOffer(res)).catch(() => {});
    void pull();
    const t = setInterval(pull, 10000);
    return () => {
      dead = true;
      clearInterval(t);
    };
  }, [api, updateRev, applyOffer]);

  const setAuto = async (on: boolean) => {
    setSavingAuto(true);
    try {
      await api("/api/update/settings", { method: "POST", body: JSON.stringify({ autoUpdate: on }) }); // persists the file; the poll keeps the displayed value honest vs any CLI/env override
      void api<UpdateResponse>("/api/update").then(applyOffer).catch(() => {});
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
      void api<UpdateResponse>("/api/update").then(applyOffer).catch(() => {}); // show the failed state line right away
    } finally {
      setBusy(false);
    }
  };

  const checkNow = async () => {
    setChecking(true);
    try {
      // POST /api/update/check runs one off-mesh manifest check when allowed and always answers with the fresh GET snapshot; while a
      // session stands it fetches nothing and just returns the current state (silent no-op by contract, plan #28)
      applyOffer(await api<UpdateResponse>("/api/update/check", { method: "POST" }));
    } catch (e) {
      toast((e as Error).message, true);
    } finally {
      setChecking(false);
    }
  };

  const available = u?.state === "update-available";
  // plan #92 dedupe: the body line exists only for the error state — its u.error wording is unique; the up-to-date /
  // update-available words the summary already prints are no longer repeated inside the collapsed body.
  const stateLine = u?.state === "error" ? u.error || "the last update run failed" : "";
  // content diet: the collapsed <summary> shows this plain-string state line from the polled offer — state text only;
  // the apply path lives in the details head (plan #90 correction: no CTA rides the summary row)
  const summaryLine = !u ? "updates: checking…" : available ? `update available v${u.version}` : u.state === "error" ? "updates: last run failed — open for details" : "updates: up to date";

  return (
    <Section id="updates-card">
      {/* plan #113 D5 single-title rule: the nav names this single-card page once — the old title-only head went entirely;
          the collapsed <summary> state line opens the card */}
      {/* content diet: the body collapses behind the state summary; a closed <details> keeps its children in the DOM, so every id below stays queryable and the poll effect above runs regardless of open/closed */}
      <details>
        <summary>{summaryLine}</summary>
        {/* kit SectionHead, title-less (plan #66 P5): the info line is not a heading — the head renders no title, actions right.
            plan #90 correction: the single apply button is this details-head #run-update — the summary-row CTA was removed */}
        <SectionHead
          actions={
            <>
              {/* plan #28 / #53: manual check of the announced source's manifest (connected or not); with no source yet it fetches nothing and just refreshes the snapshot */}
              <Button id="check-update" disabled={busy || checking} onClick={() => void checkNow()}>
                {checking ? "checking…" : "check now"}
              </Button>
              <Button id="run-update" variant="primary" disabled={!available || busy} onClick={() => void runUpdate()}>
                {busy ? "updating…" : "update"}
              </Button>
            </>
          }
        >
          {/* plan #102 dedupe: no "this build vY" (the header #ver names the running build once); "source latest" only when it would not
              re-print the summary's version — while the offer IS the source's latest, the summary already names it */}
          {!(available && u?.version && u.version === u.latestVersion) && (
            <span className="dim mono">source latest {u?.latestVersion ? "v" + u.latestVersion : "unknown"}</span>
          )}
        </SectionHead>
        {/* rendered only for the error state (plan #92 dedupe) — the summary line already states the other two */}
        {u?.state === "error" && (
          <p id="update-state" className="mono warn-text">
            {stateLine}
          </p>
        )}
        <h3>Update sources</h3>
        {u && !u.source && (
          <p id="update-no-source" className="warn-text">
            No update source yet — it appears once this client connects to a server that publishes updates.
          </p>
        )}
        {u?.source && (
          <p id="update-source" className="mono dim">
            {u.source}{" "}
            {u.sourceInsecure && (
              <Badge tone="warn" className="insecure-badge" title="plain HTTP: the manifest and its hashes can be tampered with on the way">
                HTTP — not protected by TLS
              </Badge>
            )}
          </p>
        )}
        {/* plan #66 P2 → #156: the auto-update line rides the kit ui/Switch — the control leads its text, the
            explanation and the badge stay outside the button, the .check div keeps the line's block margin */}
        <div className="check">
          <Switch
            id="auto-update-toggle"
            ariaLabel="auto-update"
            checked={!!u?.autoUpdate}
            disabled={!u || savingAuto}
            onChange={(on) => void setAuto(on)}
          />{" "}
          auto-update — apply new versions without asking (off by default; --auto-update / IDNET_AUTO_UPDATE override this file){" "}
          <ApplyBadge kind="live" />
        </div>
        <Hint>
          New versions come only from this source — the downloads address announced by the server this client last connected to, refreshed on every connect. This
          client reads its manifest.json at start, about every six hours, on "check now", and whenever the connected server announces a release. Every artifact is
          verified against the SHA-256 in that manifest before it replaces this binary, then the client restarts itself. An HTTP source has no TLS protection — use
          one only on a network you trust.
        </Hint>
      </details>
    </Section>
  );
}
