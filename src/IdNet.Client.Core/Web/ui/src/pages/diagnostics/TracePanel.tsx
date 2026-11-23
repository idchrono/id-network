// Diagnostics → Route trace (spec #300, "#/diagnostics/trace"): the user enters a URL and presses Test; the client
// really requests it through the live session (POST /api/diag/trace) and answers the path its packets took. While the
// POST is in flight the Test button is disabled with a spinner and the step list flips live from the SSE
// "trace-progress" frames (App dispatches them into store.traceLive). The answer renders as the verdict (ok / blocked /
// problem with its problems listed), four summary tiles (predicted, engine, DNS, answer), the kit RoutePath hop path and
// the prediction's steps; "download report (.md)" (#trace-download) pulls GET /api/diag/trace/report exactly like the
// doctor's #diag-download-file — primary on a problem, ghost otherwise. A refusal (400 bad URL, 409 not connected / exit
// node / already running) shows inline where the result would be. The probe has no app identity, so app rows are never
// evaluated — the panel says so in one line. Only the last trace is kept (by the client and here).
import { useCallback, useState } from "react";
import { Button, Disclosure, EmptyState, GridToolbar, InlineNotice, Input, MonoBlock, Panel, RoutePath, Spinner, Stack, SummaryStrip, SummaryTile, type RouteHop } from "@idnet/ui";
import { useClient } from "../../client";
import { TRACE_STEPS, useStore } from "../../store";
import type { RouteTrace, TraceProgressStep, TraceVerdictStatus } from "../../types";
import { fmtTime } from "../../utils";
import { fmtDiagDuration } from "./CheckList";
import { downloadAttachment } from "./downloadAttachment";

const STEP_LABELS: Record<TraceProgressStep, string> = {
  dns: "resolve the name",
  route: "predict the route",
  probe: "request the URL",
  verdict: "compare prediction and engine",
};

const VERDICT_TITLES: Record<TraceVerdictStatus, string> = {
  ok: "ok — the engine took the predicted path and the destination answered",
  blocked: "blocked — a block row refused the flow, as predicted",
  problem: "problem — the trace found something to look at",
};

const stamp = (): string => new Date().toISOString().replace(/[:.]/g, "-");
const rowLabel = (i: number | null | undefined): string => (i == null ? "" : `row #${i + 1}`); // the wire is 0-based, people count from 1

/** What the prediction names in one word: the exit node, "this device" for a local carve, or the action itself. */
function predictedName(t: RouteTrace): string {
  const p = t.predicted;
  if (p.layer === "mesh") return "the mesh peer";
  if (p.action === "local") return "this device";
  if (p.action === "block") return "block";
  return p.nodeName || p.nodeId || p.action;
}

function predictedDetail(t: RouteTrace): string {
  const p = t.predicted;
  const via = p.source === "row" ? rowLabel(p.rowIndex) : p.source === "none" ? "" : `tail: ${p.source}`;
  return [p.layer, via].filter(Boolean).join(" · ");
}

/** What the engine actually did with the probe's flow, as the flow tap saw it. */
function observedName(t: RouteTrace): string {
  const o = t.observed;
  if (!o.seenByEngine) return t.predicted.layer === "kernel-local" ? "off the tunnel" : "not seen";
  if (o.verdict === "peer") return o.nodeName || o.nodeId || "a peer";
  return o.verdict ?? "seen";
}

/** The engine took another path than predicted — the layer or exit hop failed (a mismatch, or a missing local carve). */
const engineDiverged = (t: RouteTrace): boolean => t.hops.some((h) => (h.kind === "layer" || h.kind === "exit") && h.status === "fail");

/** `initial` seeds a rendered trace (the Storybook composites); the page mounts the panel empty, like the client after a start. */
export default function TracePanel({ initial = null }: { initial?: RouteTrace | null }) {
  const { api, d, getState, toast } = useClient();
  const live = useStore((x) => x.traceLive);
  const [url, setUrl] = useState("");
  const [running, setRunning] = useState(false);
  const [trace, setTrace] = useState<RouteTrace | null>(initial);
  const [refusal, setRefusal] = useState<string | null>(null); // the last POST's 400/409 text, shown inline
  const [downloading, setDownloading] = useState(false);

  const run = useCallback(async () => {
    const target = url.trim();
    if (!target || running) return;
    setRunning(true);
    setRefusal(null);
    d({ type: "trace-reset" }); // the previous trace's step flips must not color this one
    try {
      setTrace(await api<RouteTrace>("/api/diag/trace", { method: "POST", body: JSON.stringify({ url: target }) }));
    } catch (e) {
      setRefusal((e as Error).message); // "connect first", "a trace is already running", "enter an http(s) URL", …
    } finally {
      setRunning(false);
    }
  }, [api, d, running, url]);

  const downloadReport = useCallback(async () => {
    setDownloading(true);
    try {
      await downloadAttachment({
        path: "/api/diag/trace/report",
        fallbackName: `idnet-trace-${stamp()}.md`,
        mimeType: "text/markdown",
        token: getState().token,
        onUnauthorized: () => d({ type: "gate", message: "token rejected — enter a valid token" }),
        toast,
      });
    } finally {
      setDownloading(false);
    }
  }, [d, getState, toast]);

  // the live step list: every step the tracer runs, in order — a frame's status where one landed, "waiting" before
  const progress: RouteHop[] = TRACE_STEPS.map((step) => ({ kind: step, label: STEP_LABELS[step], status: live[step] ?? "pending" }));
  const problem = trace?.verdict.status === "problem";

  return (
    <Stack gap="md">
      <Panel
        id="trace-panel"
        title="Route trace"
        footer={<span id="trace-no-app">app rules are not evaluated — the probe has no app identity</span>}
        subtitle="Requests the URL through the live session, then shows which resolver answered, which rule and exit node carried the flow, and whether the site answered."
        actions={
          trace && (
            <Button id="trace-download" variant={problem ? "primary" : "ghost"} disabled={downloading || running} title="one Markdown file — the trace, the table, DNS, the exit nodes and the trace window's logs; safe to hand to a human or an AI agent" onClick={() => void downloadReport()}>
              {downloading && <Spinner />} download report (.md)
            </Button>
          )
        }
      >
        <Stack gap="md">
          <GridToolbar id="trace-bar">
            <Input
              id="trace-url"
              className="gt-fill"
              type="url"
              inputMode="url"
              placeholder="https://example.com/"
              aria-label="URL to trace"
              autoComplete="off"
              spellCheck={false}
              value={url}
              onChange={(e) => setUrl(e.target.value)}
              onKeyDown={(e) => {
                if (e.key === "Enter") void run();
              }}
            />
            <Button id="trace-run" variant="primary" disabled={running || url.trim() === ""} onClick={() => void run()}>
              {running && <Spinner />}
              {running ? "testing…" : "Test"}
            </Button>
          </GridToolbar>
          {running && <RoutePath id="trace-progress" hops={progress} ariaLabel="trace progress" />}
        </Stack>
      </Panel>

      {!running && refusal && (
        <InlineNotice id="trace-error" tone="err" title="the trace did not run">
          {refusal}
        </InlineNotice>
      )}

      {!running && trace && (
        <>
          <InlineNotice id="trace-verdict" tone={trace.verdict.status === "ok" ? "info" : trace.verdict.status === "blocked" ? "warn" : "err"} title={VERDICT_TITLES[trace.verdict.status] ?? trace.verdict.status}>
            {trace.verdict.problems.length > 0 ? (
              <ul id="trace-problems">
                {trace.verdict.problems.map((p, i) => (
                  <li key={i}>{p}</li>
                ))}
              </ul>
            ) : (
              <span className="mono">{trace.target.display}</span>
            )}
          </InlineNotice>

          <SummaryStrip>
            <SummaryTile label="Predicted" value={predictedName(trace)} detail={predictedDetail(trace)} />
            <SummaryTile
              label="Engine"
              value={observedName(trace)}
              detail={`${trace.observed.packetsOut} out / ${trace.observed.packetsIn} in`}
              tone={engineDiverged(trace) ? "err" : "neutral"}
            />
            <SummaryTile
              label="DNS"
              value={trace.dns.probedAddress ?? trace.dns.error ?? "no address"}
              detail={[trace.dns.resolver, trace.dns.fromCache ? "cache" : "", fmtDiagDuration(trace.dns.durationMs)].filter(Boolean).join(" · ")}
              tone={trace.dns.probedAddress ? "neutral" : "err"}
            />
            <SummaryTile
              label="Answer"
              value={trace.probe.httpStatus != null ? `HTTP ${trace.probe.httpStatus}` : "no answer"}
              detail={trace.probe.error ?? (trace.probe.location ? `→ ${trace.probe.location}` : fmtDiagDuration(trace.probe.totalMs))}
              tone={trace.probe.httpStatus != null ? "accent" : "err"}
            />
          </SummaryStrip>

          <Panel title="Path" subtitle={trace.target.display}>
            <RoutePath id="trace-path" hops={trace.hops} />
          </Panel>

          {trace.predicted.steps.length > 0 && (
            <Disclosure id="trace-steps" title="Prediction steps" meta={`${trace.predicted.steps.length} step(s)`}>
              <MonoBlock>{trace.predicted.steps.map((st) => `${st.rowIndex != null ? rowLabel(st.rowIndex) : "tail"}  ${st.what} → ${st.outcome}`).join("\n")}</MonoBlock>
            </Disclosure>
          )}

          <p id="trace-footer" className="dim mono">
            trace {fmtTime(trace.startedUtc)} · total {fmtDiagDuration(trace.durationMs)}
          </p>
        </>
      )}

      {!running && !trace && !refusal && (
        <EmptyState id="trace-empty">
          no trace yet — enter a URL and press <b>Test</b> to see the path its packets take.
        </EmptyState>
      )}
    </Stack>
  );
}
