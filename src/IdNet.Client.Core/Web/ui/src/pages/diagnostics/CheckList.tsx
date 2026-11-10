// The doctor checklist body (plan diagnostics-doctor-page task 08): one section per layer, in report order (the runner emits
// layers in dependency order), each row a color-coded pass/warn/fail/skip chip + title + detail, with the hint line rendered
// ONLY under failures — that is where it says what to do next. While a run is live the store's diagLive map overrides each row's
// status as SSE frames land; rows not yet re-reported this run dim (.diag-stale) so the previous verdict stays readable without
// looking like fresh news. Pure presentational component: all fetching lives in DiagnosticsPage.
import { Badge, type BadgeTone } from "@idnet/ui";
import type { DiagLayerReport, DiagStatus } from "../../types";

// Wire enum values (camelCase, ApiJson) → operator-facing group labels; an unknown future layer falls back to its own name.
const LAYER_LABELS: Record<string, string> = {
  leakGuard: "Leak guard", // plan leak-guard-desktop — the walk's first layer
  server: "Server",
  controlPlane: "Control plane",
  dns: "DNS",
  tunRouting: "TUN / routing",
  dataPlane: "Data plane",
  gatewayEgress: "Gateway egress",
  health: "Health",
};

export const layerLabel = (layer: string): string => LAYER_LABELS[layer] ?? layer.charAt(0).toUpperCase() + layer.slice(1);

// Check status → kit Badge tone (plan #66 P3): the retired .diag-pass/.diag-warn/.diag-fail/.diag-skip colour rules
// absorb into the tone vocabulary — green behaves (accent), yellow suspicious (warn), red proven broken (err), grey blocked (neutral).
export const diagTone = (status: DiagStatus): BadgeTone => (status === "pass" ? "accent" : status === "warn" ? "warn" : status === "fail" ? "err" : "neutral");

/** Sub-second durations print in ms, longer ones in seconds — one formatter for rows and the page footer. */
export function fmtDiagDuration(ms: number | null | undefined): string {
  if (ms == null || Number.isNaN(ms)) return "—";
  return ms >= 1000 ? `${(ms / 1000).toFixed(1)} s` : `${Math.round(ms)} ms`;
}

export default function CheckList({ layers, live, running }: { layers: DiagLayerReport[]; live: Record<string, DiagStatus>; running: boolean }) {
  return (
    <div id="diag-checklist">
      {layers.map((l) => (
        <section key={l.layer} className={"diag-layer" + (running ? " diag-running" : "")}>
          <h3 className="diag-layer-head">{layerLabel(l.layer)}</h3>
          {l.checks.map((c) => {
            // a progress frame for this check wins over the rendered report while a run is in flight; everything else dims
            const status: DiagStatus = live[c.id] ?? c.status;
            return (
              <div key={c.id} className={"diag-row" + (running && !(c.id in live) ? " diag-stale" : "")}>
                <Badge tone={diagTone(status)}>{status}</Badge>
                <div className="diag-body">
                  <span className="diag-title">{c.title}</span>
                  <span className="dim mono"> {c.detail}</span>
                  {status === "fail" && c.hint ? <p className="diag-hint">&rarr; {c.hint}</p> : null}
                </div>
                <span className="dim mono diag-dur">{fmtDiagDuration(c.durationMs)}</span>
              </div>
            );
          })}
        </section>
      ))}
    </div>
  );
}
