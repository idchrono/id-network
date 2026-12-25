// The Diagnostics page (plan diagnostics-doctor-page task 08): since plan #124 collapsed the eight tabs into four it carries
// five sub-tabs — Checklist (the doctor), Route trace (spec #300, desktop-only: shown only while
// /api/state.platform.routeTrace is true), Statistics, Logs and Storage (the temporary-files card, spec #237 S3) — as a
// segmented strip (the RoutingPage NavBar pattern) over always-mounted panels, so drafts, the loaded logs pages, the
// last trace and the report survive every switch exactly like the pages do.
// The checklist (the default, bare "#/diagnostics"): one "Run diagnostics" button over the layer-ordered doctor
// checklist, plus a "download report" action saving the report as shown (spec #99: bridge first, anchor in browsers). On
// mount it mirrors GET /api/diag/last ({never:true} → an empty-state prompt); clicking Run POSTs /api/diag/run
// and waits for the full report (the server bounds it at ~20 s). The Connection hero can also start one through
// diagRunRequested (plan 72-state-to-action task 01) — this page consumes that flag when it becomes visible.
// Live progress rides the shared SSE channel as tiny
// "diag-progress" frames into the store (App wires the listener; diagRunning + diagLive live there) — so the button also flips
// to its disabled spinner state when a run starts ELSEWHERE (the CLI), and rows recolor frame by frame. For a foreign run the
// page polls GET /api/diag/last until the cached report's runId changes, which is exactly the runner's completion moment
// (LastReport is published before the in-flight slot frees); a hard give-up keeps a lost client from spinning forever.
// Spec #337 adds the one action on this page that changes host state: the "Network settings" card under the checklist Hint —
// POST /api/diag/reset-network, shown only where platform.networkReset is true and pressable only on an idle frame.
import { useCallback, useEffect, useRef, useState } from "react";
import { Badge, Button, EmptyState, Hint, NavBar, PageHeader, Panel, Stack, SummaryStrip, SummaryTile, Spinner, useConfirm } from "@idnet/ui";
import { useClient } from "../client";
import { useStore, type DiagSub } from "../store";
import { downloadBlob } from "../transport";
import type { DiagRunReport } from "../types";
import { fmtTime } from "../utils";
import CheckList, { diagTone, fmtDiagDuration } from "./diagnostics/CheckList";
import { downloadAttachment } from "./diagnostics/downloadAttachment";
import TracePanel from "./diagnostics/TracePanel";
import StatisticsPage from "./StatisticsPage";
import LogsPage from "./LogsPage";
import StoragePage from "./StoragePage";

// GET /api/diag/last answers either the cached report or {"never": true} — layers' presence is what distinguishes them here.
type LastResponse = Partial<DiagRunReport> & { never?: boolean };

// POST /api/diag/reset-network (spec #337): the verified verdict of one manual drain — { ok, leftovers, detail } on 200, or
// a 409 { error } refusal ("disconnect first…", the platform's own "desktop-only" reason) surfaced verbatim by api().
type ResetResponse = { ok: boolean; leftovers: boolean; detail: string };

const POLL_MS = 1000; // how often a foreign run re-checks GET /api/diag/last for the finished report
const GIVE_UP_MS = 60_000;// well past the runner's ~20 s global cap: if no new report shows up, stop polling (lost run)
const stamp = (): string => new Date().toISOString().replace(/[:.]/g, "-"); // the kit LogManagement's download-stamp shape

const SUB_TABS: { sub: DiagSub; label: string }[] = [
  { sub: "checks", label: "Checklist" },
  { sub: "trace", label: "Route trace" },
  { sub: "stats", label: "Statistics" },
  { sub: "logs", label: "Logs" },
  { sub: "storage", label: "Storage" },
];

export default function DiagnosticsPage({ hidden }: { hidden: boolean }) {
  const { d, api, getState, toast } = useClient();
  const ask = useConfirm();
  const storeSub = useStore((x) => x.diagSub); // App's hash effect mirrors it into "#/diagnostics/<sub>" — one source of truth
  // Spec #300: Route trace exists only where the host says so (desktops); elsewhere the sub-tab is absent and a
  // "#/diagnostics/trace" bookmark shows the checklist — and is rewritten to it once a state frame has named the platform.
  const traceOk = useStore((x) => x.st.platform?.routeTrace === true);
  const platformKnown = useStore((x) => x.st.platform != null);
  // Spec #337: the manual network-settings drain — a desktop-only capability (the Android host answers false with its reason),
  // and the host refuses it while a session is up or connecting, so the button is live only on an idle frame.
  const resetOk = useStore((x) => x.st.platform?.networkReset === true);
  const idle = useStore((x) => x.st.state === "idle");
  const diagSub: DiagSub = storeSub === "trace" && !traceOk ? "checks" : storeSub;
  const storeRunning = useStore((x) => x.diagRunning); // any SSE progress frame sets it — this tab started the run or not
  const live = useStore((x) => x.diagLive);
  const runRequested = useStore((x) => x.diagRunRequested); // the hero's one-shot "run the doctor" hand-off (plan 72-state-to-action task 01)
  const [report, setReport] = useState<DiagRunReport | null>(null);
  const [loaded, setLoaded] = useState(false); // the first GET /api/diag/last answered (or failed) — before that show nothing but the button
  const [localRun, setLocalRun] = useState(false); // OUR POST /api/diag/run is in flight
  const [downloadingFile, setDownloadingFile] = useState(false); // the GET /api/diag/report fetch is in flight (plan #171)
  const [resetting, setResetting] = useState(false); // the POST /api/diag/reset-network is in flight (spec #337)
  const [resetResult, setResetResult] = useState<{ ok: boolean; text: string } | null>(null); // the last reset's verdict line
  const runIdRef = useRef<string | null>(null); // last rendered report's runId — a poll only accepts a DIFFERENT one

  const applyReport = useCallback((r: DiagRunReport) => {
    runIdRef.current = r.runId;
    setReport(r);
    setLoaded(true);
    d({ type: "diag-done", runId: r.runId }); // #459: remember the rendered run's id — a late progress frame of THIS run is dropped, not taken for a foreign one
  }, [d]);

  useEffect(() => {
    // mirror the cached report once on mount (every page stays mounted, so this runs at sign-in like the other cards' pulls)
    let dead = false;
    api<LastResponse>("/api/diag/last")
      .then((data) => !dead && (data.layers ? applyReport(data as DiagRunReport) : setLoaded(true)))
      .catch(() => !dead && setLoaded(true)); // unreachable host: same empty prompt, the button reports fetch errors itself
    return () => {
      dead = true;
    };
  }, [api, applyReport]);

  const running = localRun || storeRunning;

  useEffect(() => {
    // A run started elsewhere (CLI): SSE frames proved it began, but its report goes to whoever holds the POST — so watch the
    // cache instead. The runner publishes LastReport exactly once per run, so a changed runId IS the completion event.
    if (localRun || !storeRunning) return;
    const deadline = Date.now() + GIVE_UP_MS;
    const t = setInterval(() => {
      if (Date.now() > deadline) {
        d({ type: "diag-idle" }); // the client died mid-run or we missed the end — stop watching, re-arming on the next frame
        return;
      }
      api<LastResponse>("/api/diag/last")
        .then((data) => {
          if (!data.layers || data.runId === runIdRef.current) return; // still the previous run's cached report
          applyReport(data as DiagRunReport);
          d({ type: "diag-idle" });
        })
        .catch(() => {}); // transient fetch failure: the next tick retries
    }, POLL_MS);
    return () => clearInterval(t);
  }, [localRun, storeRunning, api, d, applyReport]);

  const run = useCallback(async () => {
    setLocalRun(true);
    d({ type: "diag-idle" }); // drop last run's live overlay so its colors don't leak into this one (a foreign run re-arms on its next frame)
    try {
      const data = await api<DiagRunReport>("/api/diag/run", { method: "POST" });
      applyReport(data);
      d({ type: "diag-idle" });
    } catch (e) {
      toast((e as Error).message, true); // includes the 409 "already in progress" — SSE frames keep the button disabled meanwhile
    } finally {
      setLocalRun(false);
    }
  }, [api, d, toast, applyReport]);

  // Spec #337: the reset confirms first (it drains host state), then POSTs exactly once. The answer's detail is the host's
  // own sentence — the leftovers verdict already names the administrator-rights remedy, so it is shown verbatim; a raced
  // 409 (a connect that started between the frame and the press) surfaces its exact refusal text the same way.
  const resetNetwork = useCallback(async () => {
    const go = await ask({
      title: "Reset network settings",
      message:
        "the reset removes the routing rules, the firewall rules and the leak guard, the exit-node NAT and the DNS override it installed — so traffic leaves the way the OS had it before idnet. Profiles, keys, logs, temporary files and the service stay: this is not an uninstall. The tunnel must stay down — the client will not reconnect it for you.",
      confirmLabel: "reset",
      danger: true,
    });
    if (!go) return;
    setResetting(true);
    try {
      const r = await api<ResetResponse>("/api/diag/reset-network", { method: "POST" });
      setResetResult(r.ok ? { ok: true, text: `${r.detail} run the doctor again to verify.` } : { ok: false, text: r.detail });
      toast(r.ok ? "network settings reset — run the doctor again to verify" : "the reset did not clear everything", !r.ok);
    } catch (e) {
      setResetResult({ ok: false, text: (e as Error).message });
      toast((e as Error).message, true);
    } finally {
      setResetting(false);
    }
  }, [ask, api, toast]);

  // Plan #171: THE download for the field — one GET pulls the server-rendered Markdown report (state, dns counters
  // incl. receiveErrors, last doctor run, platform probes, warn/error log tail) as an attachment, ready to hand to a
  // human or an AI agent with nothing else. Raw fetch like the Logs page strip: api() parses JSON, an attachment needs
  // the Bearer header on a response the JSON wrapper would choke on. Filename comes from the server's
  // content-disposition (the UTC stamp is the report's identity); bridge first, anchor for browsers — same shape as
  // downloadReport below.
  const downloadFileReport = useCallback(async () => {
    setDownloadingFile(true);
    try {
      await downloadAttachment({
        path: "/api/diag/report",
        fallbackName: `idnet-diag-${stamp()}.md`,
        mimeType: "text/markdown",
        token: getState().token,
        onUnauthorized: () => d({ type: "gate", message: "token rejected — enter a valid token" }),
        toast,
      });
    } finally {
      setDownloadingFile(false);
    }
  }, [d, getState, toast]);

  useEffect(() => {
    // spec #300: a "#/diagnostics/trace" bookmark on a host without route trace — once the platform is known, move the
    // view (and so the hash) to the checklist it already shows instead of leaving a dead sub in the URL
    if (platformKnown && !traceOk && storeSub === "trace") d({ type: "page", page: "diagnostics", diagSub: "checks" });
  }, [platformKnown, traceOk, storeSub, d]);

  // "download report" (spec #99): the SAME report state the checklist renders, as pretty-printed JSON. Bridge first —
  // the Android WebView drops blob: anchor clicks — with the object-URL anchor for browsers, exactly the kit
  // LogManagement's download shape; a broken bridge toasts once, since the anchor would die in the WebView anyway.
  const downloadReport = useCallback(async () => {
    if (!report) return;
    const fileName = `idnet-diagnostics-${stamp()}.json`;
    const blob = new Blob([JSON.stringify(report, null, 2)], { type: "application/json" });
    try {
      if (await downloadBlob(fileName, "application/json", blob)) return; // native shell took the bytes — no anchor
      const url = URL.createObjectURL(blob);
      const a = document.createElement("a");
      a.href = url;
      a.download = fileName;
      document.body.appendChild(a);
      a.click();
      a.remove();
      URL.revokeObjectURL(url);
    } catch (e) {
      toast(`download failed: ${(e as Error).message}`, true);
    }
  }, [report, toast]);

  // The hero's "Run diagnostics" navigated here (plan 72-state-to-action task 01): consume the one-shot flag on becoming
  // visible and start the existing run — cleared FIRST, so re-renders never re-fire it and a second visit only runs when asked.
  useEffect(() => {
    if (hidden || !runRequested) return;
    d({ type: "diag-run-requested", on: false });
    void run();
  }, [hidden, runRequested, d, run]);

  const summary = report
    ? report.layers?.flatMap((l) => l.checks).reduce((a, c) => { a[c.status] += 1; return a; }, { pass: 0, warn: 0, fail: 0, skip: 0 } as Record<string, number>)
    : null;
  const actions = (
    <>
      <Button
        id="diag-download-file"
        variant="ghost"
        disabled={downloadingFile}
        title="one Markdown file — safe to hand to a human or an AI; contains state, counters and recent warnings, never keys"
        onClick={() => void downloadFileReport()}
      >
        {downloadingFile && <Spinner />} download report (.md)
      </Button>
      {report && (
        <Button id="diag-download" variant="ghost" disabled={running} title="the checklist as shown, as a .json file" onClick={() => void downloadReport()}>
          download checklist (.json)
        </Button>
      )}
      <Button id="diag-run" variant="primary" disabled={running} onClick={() => void run()}>
        {running && <Spinner />}
        {running ? "running…" : "Run diagnostics"}
      </Button>
    </>
  );

  return (
    <div id="page-diagnostics" className={"single page" + (hidden ? " hidden" : "")}>
      {/* the header actions belong to the checklist; the trace sub-tab carries its own Test and report download */}
      <PageHeader title="Diagnostics" subtitle="The doctor walks the connection bottom-up; a failed gate check skips everything above it." actions={diagSub === "trace" ? undefined : actions} />
      {/* the sub-tab strip (the RoutingPage pattern): all three panels stay mounted, an inactive one only gets .hidden —
          the report, the stats drafts and the logs console survive every switch (plan #124) */}
      <NavBar
        tag="div"
        className="subtabs"
        role="tablist"
        ariaLabel="diagnostics sections"
        items={SUB_TABS.filter((t) => t.sub !== "trace" || traceOk).map((t) => ({ id: t.sub, label: t.label, attrs: { id: "subtab-" + t.sub, "data-diag-sub": t.sub } }))}
        current={diagSub}
        onSelect={(id) => d({ type: "page", page: "diagnostics", diagSub: id as DiagSub })} // the hash effect mirrors it into "#/diagnostics/<sub>" (bare for checks)
      />

      <div id="diag-panel-checks" role="tabpanel" data-diag-panel="checks" aria-labelledby="subtab-checks" className={diagSub === "checks" ? undefined : " hidden"}>
        <Stack gap="md">
          {summary && (
            <SummaryStrip>
              <SummaryTile label="Pass" value={summary.pass} tone="accent" />
              <SummaryTile label="Warnings" value={summary.warn} tone="warn" />
              <SummaryTile label="Failures" value={summary.fail} tone={summary.fail ? "err" : "neutral"} />
              <SummaryTile label="Last run" value={fmtTime(report?.startedUtc)} detail={fmtDiagDuration(report?.durationMs)} />
            </SummaryStrip>
          )}
          {!report && running && Object.keys(live).length > 0 && (
            // first-ever run (nothing cached to overlay): list the checks exactly as their progress frames land
            <ul id="diag-live">
              {Object.entries(live).map(([id, status]) => (
                <li key={id}>
                  <Badge tone={diagTone(status)}>{status}</Badge> <span className="mono dim">{id}</span>
                </li>
              ))}
            </ul>
          )}
          {report && (
            <>
              <CheckList layers={report.layers ?? []} live={live} running={running} />
              <p id="diag-footer" className="dim mono">
                last run {fmtTime(report.startedUtc)} · total {fmtDiagDuration(report.durationMs)}
              </p>
            </>
          )}
          {loaded && !report && !running && (
            <EmptyState id="diag-empty">
              no diagnostics have been run yet — press <b>Run diagnostics</b> to walk the connection layer by layer.
            </EmptyState>
          )}
          <Hint>
            Each run probes the connection from the bottom up — server reachability, control session, DNS, TUN/routing, peer paths,
            gateway egress, then health heuristics — and a failed gate check skips everything above it, because an upper-layer probe
            says nothing while its foundation is down. Every probe has its own timeout and the whole run a hard budget, so a
            half-dead connection still yields a full checklist. The checklist itself only reads; <b>Network settings</b> below is the
            one action on this page that changes host state. The same suite runs headlessly via
            <span className="mono"> idnet doctor</span>. <span className="mono">download report (.md)</span> saves one Markdown file —
            state, DNS counters, platform probes and the last 24 h of warnings — safe to hand to a human or an AI agent; it carries no keys.
          </Hint>
          {/* Spec #337: the manual cleanup-routing remedy as one action. Desktop-only and idle-only — a drain under a wanted
              connection would tear down routing the desire still owns, so the host refuses and the card says why first. */}
          {resetOk && (
            <Panel
              id="diag-reset-panel"
              title="Network settings"
              subtitle="A killed session can leave routes, firewall rules or the DNS override behind. This runs the same drain as the cleanup-routing command and reports whether anything survived."
            >
              <Stack gap="sm">
                <p id="diag-reset-description">
                  Drains the routing rules, the firewall rules and the leak guard, the exit-node NAT and the DNS override this client
                  installed. Profiles, keys, logs, temporary files and the service are never touched — this is a reset, not an uninstall.
                </p>
                <div>
                  <Button id="diag-reset-network" variant="danger" disabled={!idle || resetting} onClick={() => void resetNetwork()}>
                    {resetting && <Spinner />}
                    {resetting ? "resetting…" : "Reset network settings"}
                  </Button>
                </div>
                {!idle && (
                  <p id="diag-reset-blocked" className="dim">
                    disconnect first — network settings are reset only while the tunnel is down
                  </p>
                )}
                {resetResult && (
                  <p id="diag-reset-result" className={resetResult.ok ? "dim" : "error"} aria-live="polite">
                    {resetResult.text}
                  </p>
                )}
              </Stack>
            </Panel>
          )}
        </Stack>
      </div>

      {traceOk && (
        <div id="diag-panel-trace" role="tabpanel" data-diag-panel="trace" aria-labelledby="subtab-trace" className={diagSub === "trace" ? undefined : " hidden"}>
          <TracePanel />
        </div>
      )}

      <div id="diag-panel-stats" role="tabpanel" data-diag-panel="stats" aria-labelledby="subtab-stats" className={diagSub === "stats" ? undefined : " hidden"}>
        <StatisticsPage />
      </div>

      <div id="diag-panel-logs" role="tabpanel" data-diag-panel="logs" aria-labelledby="subtab-logs" className={diagSub === "logs" ? undefined : " hidden"}>
        {/* the console's lazy-mount latch keys off this panel's first visibility — entering the app never fires a logs request */}
        <LogsPage hidden={hidden || diagSub !== "logs"} />
      </div>

      <div id="diag-panel-storage" role="tabpanel" data-diag-panel="storage" aria-labelledby="subtab-storage" className={diagSub === "storage" ? undefined : " hidden"}>
        {/* same lazy discipline as the logs console (spec #237 S3): the temp inventory loads on this sub-tab's first opening */}
        <StoragePage hidden={hidden || diagSub !== "storage"} />
      </div>
    </div>
  );
}
