// The Updates page's card (plan client-auto-update; moved onto its own tab by plan web-ui-dns-updates-pages): mirrors GET
// /api/update — this build's stamp, the server's latest announced one, and a state line. Update runs POST /api/update/run (download → verify against the
// authenticated announcement hash → replace + restart) and is enabled only while an offer stands; an error toasts, a
// success hands over to the shell's restart overlay (store `restarting`) until the new build answers the SSE link.
// The auto-update checkbox persists via POST /api/update/settings — it writes ONLY update-settings.json; a CLI/env
// override (--auto-update / IDNET_AUTO_UPDATE, service installs) still wins at runtime, so the poll may show a value
// different from the last flip while one stands (documented precedence: flag > env > file). Content diet: the body is
// collapsed behind a one-line state summary; the 10 s poll stays mounted regardless of open/closed. "check now" posts
// /api/update/check (plan off-mesh-updates #28) — an immediate check of the selected source, answered with the fresh snapshot.
// Update sources (plan client-update-sources #38): the persisted list with its single selected source — the only origin of new
// versions. A radio picks one (POST /api/update/sources/select answers after checking it), the add field posts /api/update/sources,
// each row's remove posts /api/update/sources/remove; every reply is the GET snapshot, rendered straight away. http:// entries carry
// an "HTTP — not protected by TLS" badge; with nothing selected the card says so (no check fetches anything then).
import { useEffect, useState } from "react";
import ApplyBadge from "../../components/ApplyBadge";
import { useClient } from "../../client";
import { useStore } from "../../store";
import type { UpdateResponse } from "../../types";
import Hint from "../../components/Hint";
import { TrashIcon } from "../../components/icons";
import TableWrap from "../../components/TableWrap";

export default function UpdatesCard() {
  const { d, api, toast } = useClient();
  const updateRev = useStore((s) => s.updateRev); // SSE "update" frame bumps it — refetch immediately (plan update-push-on-publish)
  const [u, setU] = useState<UpdateResponse | null>(null);
  const [busy, setBusy] = useState(false);
  const [checking, setChecking] = useState(false);
  const [savingAuto, setSavingAuto] = useState(false);
  const [sourceDraft, setSourceDraft] = useState("");
  const [sourceBusy, setSourceBusy] = useState(false);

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

  const checkNow = async () => {
    setChecking(true);
    try {
      // POST /api/update/check runs one off-mesh manifest check when allowed and always answers with the fresh GET snapshot; while a
      // session stands it fetches nothing and just returns the current state (silent no-op by contract, plan #28)
      setU(await api<UpdateResponse>("/api/update/check", { method: "POST" }));
    } catch (e) {
      toast((e as Error).message, true);
    } finally {
      setChecking(false);
    }
  };

  // add / select / remove share one shape: POST { url }, the reply is the fresh snapshot; a 400 (invalid, duplicate, unknown) toasts verbatim
  const editSources = async (path: string, url: string, done?: () => void) => {
    setSourceBusy(true);
    try {
      setU(await api<UpdateResponse>(path, { method: "POST", body: JSON.stringify({ url }) }));
      done?.();
    } catch (e) {
      toast((e as Error).message, true);
    } finally {
      setSourceBusy(false);
    }
  };
  const addSource = () => {
    const url = sourceDraft.trim();
    if (url) void editSources("/api/update/sources", url, () => setSourceDraft(""));
  };

  const sources = u?.sources ?? [];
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
            this build v{u?.currentVersion || "?"} · source latest {u?.latestVersion ? "v" + u.latestVersion : "unknown"}
          </span>
          <span className="spacer"></span>
          {/* plan #28 / #38: manual check of the selected source's manifest (connected or not); with no source selected it fetches nothing and just refreshes the snapshot */}
          <button id="check-update" disabled={busy || checking} onClick={() => void checkNow()}>
            {checking ? "checking…" : "check now"}
          </button>
          <button id="run-update" className="primary" disabled={!available || busy} onClick={() => void runUpdate()}>
            {busy ? "updating…" : "update"}
          </button>
        </div>
        <p id="update-state" className={"mono" + (u?.state === "error" ? " warn-text" : " dim")}>
          {stateLine}
        </p>
        <h3>Update sources</h3>
        {u && !u.selectedSource && (
          <p id="update-no-source" className="warn-text">
            No update source selected — this client checks nowhere for new versions until you add or pick one.
          </p>
        )}
        {sources.length > 0 && (
          <TableWrap>
            <table id="update-sources" className="rt" role="table">
              <thead role="rowgroup">
                <tr role="row">
                  <th role="columnheader">use</th>
                  <th role="columnheader">source</th>
                  <th role="columnheader">kind</th>
                  <th role="columnheader"></th>
                </tr>
              </thead>
              <tbody role="rowgroup">
                {sources.map((src) => (
                  <tr key={src.url} role="row" className="update-source">
                    <td role="cell" data-label="use">
                      <input
                        type="radio"
                        name="update-source"
                        aria-label={`use ${src.url}`}
                        checked={src.url === u?.selectedSource}
                        disabled={sourceBusy}
                        onChange={() => void editSources("/api/update/sources/select", src.url)}
                      />
                    </td>
                    <td role="cell" data-label="source" className="mono">
                      {src.url}{" "}
                      {src.insecure && (
                        <span className="badge warn-text insecure-badge" title="plain HTTP: the manifest and its hashes can be tampered with on the way">
                          HTTP — not protected by TLS
                        </span>
                      )}
                    </td>
                    <td role="cell" data-label="kind">
                      <span className="badge" title={src.kind === "server" ? "registered from a connected server's announcement" : "added by hand"}>
                        {src.kind}
                      </span>
                    </td>
                    <td role="cell" data-label="" className="row-actions">
                      <button className="danger" aria-label="remove" title="remove this update source" disabled={sourceBusy} onClick={() => void editSources("/api/update/sources/remove", src.url)}>
                        <TrashIcon />
                        <span className="btn-label">remove</span>
                      </button>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </TableWrap>
        )}
        <div className="net-head">
          <input
            id="update-source-url"
            aria-label="update source URL"
            placeholder="https://vpn.example.com/downloads/"
            spellCheck="false"
            value={sourceDraft}
            onChange={(e) => setSourceDraft(e.target.value)}
            onKeyDown={(e) => {
              if (e.key === "Enter") addSource();
            }}
          />
          <button id="add-update-source" disabled={!sourceDraft.trim() || sourceBusy} onClick={addSource}>
            add
          </button>
        </div>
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
          New versions come only from the selected update source: this client reads its manifest.json at start, about every six hours, on "check now", when you pick a source and whenever the connected server announces a release (a connected server's own downloads address is added to the list automatically). Every artifact is verified against the SHA-256 in that manifest before it replaces this binary, then the client restarts itself. An HTTP source has no TLS protection — use one only on a network you trust.
        </Hint>
      </details>
    </section>
  );
}
