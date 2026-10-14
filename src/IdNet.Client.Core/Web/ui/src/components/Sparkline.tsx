// The last minute of ↓/↑ rates as two inline-SVG polylines (no chart library). Subscribes to just the store's rateHistory
// ring — filled by the stats reducer only while a session is live — so it renders nothing until two samples exist. rx and
// tx share one scale (the larger peak), so the lines compare at a glance.
import { useStore } from "../store";
import { RATE_HISTORY_CAP, fmtRate, sparkPoints } from "../utils";

const W = 240; // viewBox units — the svg stretches to its box (preserveAspectRatio="none")
const H = 40;

export default function Sparkline({ id, className }: { id?: string; className?: string }) {
  const hist = useStore((x) => x.rateHistory);
  if (hist.length < 2) return null;
  const rx = hist.map((h) => h.rx);
  const tx = hist.map((h) => h.tx);
  const max = Math.max(...rx, ...tx);
  return (
    <svg
      id={id}
      className={"sparkline" + (className ? " " + className : "")}
      viewBox={`0 0 ${W} ${H}`}
      preserveAspectRatio="none"
      role="img"
      aria-label={`rate over the last ${hist.length} s (of ${RATE_HISTORY_CAP}) — peak ${fmtRate(max)}`}
    >
      <title>{`↓ down / ↑ up, last ${hist.length} s — peak ${fmtRate(max)}`}</title>
      <polyline className="spark-rx" points={sparkPoints(rx, max, W, H)} />
      <polyline className="spark-tx" points={sparkPoints(tx, max, W, H)} />
    </svg>
  );
}
