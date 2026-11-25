// Doctor checklist (plan #146): each layer is a kit Panel and each check a ResultRow, so the visual
// contract lives in @idnet/ui rather than in page-specific CSS. Fetching stays in DiagnosticsPage.
import { Badge, type BadgeTone, Panel, ResultRow } from "@idnet/ui";
import type { DiagLayerReport, DiagStatus } from "../../types";

const LAYER_LABELS: Record<string, string> = {
  leakGuard: "Leak guard",
  server: "Server",
  controlPlane: "Control plane",
  dns: "DNS",
  tunRouting: "TUN / routing",
  dataPlane: "Data plane",
  gatewayEgress: "Gateway egress",
  health: "Health",
};

export const layerLabel = (layer: string): string => LAYER_LABELS[layer] ?? layer.charAt(0).toUpperCase() + layer.slice(1);

export const diagTone = (status: DiagStatus): BadgeTone => (status === "pass" ? "accent" : status === "warn" ? "warn" : status === "fail" ? "err" : "neutral");

export function fmtDiagDuration(ms: number | null | undefined): string {
  if (ms == null || Number.isNaN(ms)) return "—";
  return ms >= 1000 ? `${(ms / 1000).toFixed(1)} s` : `${Math.round(ms)} ms`;
}

export default function CheckList({ layers, live, running }: { layers: DiagLayerReport[]; live: Record<string, DiagStatus>; running: boolean }) {
  return (
    <div id="diag-checklist">
      {layers.map((l) => {
        const counts = { pass: 0, warn: 0, fail: 0, skip: 0 };
        for (const c of l.checks) counts[live[c.id] ?? c.status] += 1;
        return (
          <Panel
            key={l.layer}
            className={"diag-layer" + (running ? " diag-running" : "")}
            title={layerLabel(l.layer)}
            actions={
              <>
                {counts.warn > 0 && <Badge tone="warn">{counts.warn} warn</Badge>}
                {counts.fail > 0 && <Badge tone="err">{counts.fail} fail</Badge>}
                {counts.pass > 0 && <Badge tone="accent">{counts.pass} pass</Badge>}
              </>
            }
          >
            {l.checks.map((c) => {
              const status: DiagStatus = live[c.id] ?? c.status;
              return (
                <ResultRow
                  key={c.id}
                  className={"diag-row" + (running && !(c.id in live) ? " diag-stale" : "")}
                  status={status}
                  title={c.title}
                  detail={c.detail}
                  hint={c.hint}
                  meta={fmtDiagDuration(c.durationMs)}
                />
              );
            })}
          </Panel>
        );
      })}
    </div>
  );
}
