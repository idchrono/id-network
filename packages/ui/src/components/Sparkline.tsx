import type { CSSProperties } from "react";
import { cx } from "../cx";

// The one universal sparkline for both web SPAs (plan #61): a pure presentational primitive — props
// in, inline SVG out, no store or data plumbing (the hosts keep theirs; migration of the two
// hand-rolled charts onto it is a separate follow-up). viewBox 240×40, preserveAspectRatio="none":
// the same stretched box as both implementations it absorbs as configuration cases — the client's
// rx/tx rate chart (two series on ONE shared [min, max] scale → `series`) and the server dashboard's
// `Spark` (real time axis via `timestamps`/`from`/`to`, a polyline break where neighbours are more
// than `gap` apart, an isolated point drawn as a flat tick so it stays visible, x clamped to [0, W])
// — plus `null` samples: holes that break the polyline and are never interpolated across. With no
// valid sample (`[]`, all `null`, empty `series`) it renders NOTHING — no empty svg. The shared
// rules (.sparkline box + polyline stroke defaults) live in ui.css; hosts keep their margin/stroke
// overrides there, so `strokeWidth` and `series[].color` go inline only where the props are passed.
export interface SparklineSeries {
  /** Samples, oldest first; `null` = missing sample — it breaks the polyline, nothing is interpolated across the hole. */
  data: readonly (number | null)[];
  /** CSS paint for the line (`var(…)` token strings work); defaults to `var(--accent)`. */
  color?: string;
  /** Area polygon under this series' line; defaults to the component `fill` prop, which itself defaults to false. */
  fill?: boolean;
  /** Class on this series' polylines — the host-side stroke hook (the client's `.spark-rx`/`.spark-tx` style). */
  className?: string;
}

export interface SparklineProps {
  /** Single-series shorthand — read only when `series` is absent. `null` = missing sample. */
  data?: readonly (number | null)[];
  /** Several series on ONE shared [min, max] scale (the client's rx/tx case); wins over `data`. */
  series?: readonly SparklineSeries[];
  /** Area polygon under every line, filled with the line's colour. Default false; a series' own `fill` wins. */
  fill?: boolean;
  /** Fill polygon opacity, default 0.22. */
  fillOpacity?: number;
  /** Box height in CSS px — default 40 (ui.css's `.sparkline` height), applied inline so it stays adjustable. */
  height?: number;
  /** Stroke width in px (non-scaling via ui.css's `vector-effect`); the 1.5 default comes from ui.css, overridden inline only when passed. */
  strokeWidth?: number;
  /** Domain floor, default 0. */
  min?: number;
  /** Domain ceiling, default = max of every valid sample across all series. */
  max?: number;
  /** ms-epoch timestamps aligned to each series' data indices — switches x from evenly-spread indices to a real time axis. A missing/non-numeric entry is a missing sample. */
  timestamps?: readonly (number | null)[];
  /** Time-axis start (ms epoch), default = the first sample's timestamp (time axis only). */
  from?: number;
  /** Time-axis end (ms epoch), default = the last sample's timestamp; x clamps to [0, W] either way. */
  to?: number;
  /** Break a polyline where consecutive samples lie further than `gap` ms apart (time axis only — the sampler was down); also sizes an isolated point's flat tick. */
  gap?: number;
  /** Accessible name → `role="img"` + `aria-label` + `<title>`; otherwise the svg is `aria-hidden`. */
  ariaLabel?: string;
  /** svg id — id-anchored hosts (hero/stat sparklines) address the chart itself. */
  id?: string;
  /** Appended after the `.sparkline` hook. */
  className?: string;
}

const W = 240; // viewBox units — the svg stretches to its box (preserveAspectRatio="none"), as in both originals
const H = 40;
const MIN_TICK = 2; // viewBox units — the narrowest an isolated point's tick may get (the server's Spark)

type Pt = { i: number; t: number; v: number };

const isSample = (v: number | null | undefined): v is number => typeof v === "number" && Number.isFinite(v);
const fmt = (x: number, y: number): string => `${+x.toFixed(1)},${+y.toFixed(1)}`;

export function Sparkline({
  data, series, fill = false, fillOpacity = 0.22, height = 40, strokeWidth,
  min, max, timestamps, from, to, gap, ariaLabel, id, className,
}: SparklineProps) {
  const time = timestamps != null && timestamps.length > 0;
  const lists = series ?? (data != null ? [{ data }] : []);
  // Valid samples only — a non-finite value (and on a time axis its timestamp too) reads as a hole:
  // NaN would poison both the domain and the points. `t` is the index itself when there is no axis.
  const drawn = lists.map((s) => {
    const pts: Pt[] = [];
    s.data.forEach((v, i) => {
      const t = time ? timestamps[i] : i;
      if (isSample(v) && isSample(t)) pts.push({ i, t, v });
    });
    return { s, pts };
  });
  const values = drawn.flatMap((d) => d.pts.map((p) => p.v));
  if (values.length === 0) return null; // no valid sample ([] / all null / empty series) — renders nothing

  // ONE [min, max] across every series (the client's rx/tx scale); flat/empty range sits on the
  // bottom edge, exactly like the client's `max > 0 ?` guard.
  const lo = min ?? 0;
  const hi = max ?? Math.max(...values);
  const range = hi - lo;
  const yOf = (v: number): number => (range > 0 ? H - ((v - lo) / range) * H : H);

  // Time window, default = the samples' own span. Degenerate (`to` <= `from`) centres x on W/2.
  const stamps = drawn.flatMap((d) => d.pts.map((p) => p.t));
  const x0 = from ?? Math.min(...stamps);
  const x1 = to ?? Math.max(...stamps);
  const span = x1 - x0;

  return (
    <svg
      id={id}
      className={cx("sparkline", className)}
      viewBox={`0 0 ${W} ${H}`}
      preserveAspectRatio="none"
      style={{ height }}
      role={ariaLabel != null ? "img" : undefined}
      aria-label={ariaLabel}
      aria-hidden={ariaLabel == null ? true : undefined}
    >
      {ariaLabel != null && <title>{ariaLabel}</title>}
      {drawn.map(({ s, pts }, si) => {
        if (pts.length === 0) return null;
        const step = s.data.length > 1 ? W / (s.data.length - 1) : 0; // evenly-spread indices (the client's sparkPoints)
        const xOf = (p: Pt): number =>
          time ? Math.min(W, Math.max(0, span > 0 ? ((p.t - x0) / span) * W : W / 2)) : p.i * step;
        // Flat tick for an isolated point: a `gap`-wide slice of the axis (the server's bucket), or one
        // index step on a plain array — never narrower than MIN_TICK, never wider than the box.
        const tick = Math.min(
          W,
          time ? (gap != null && span > 0 ? Math.max(MIN_TICK, (gap / span) * W) : MIN_TICK) : Math.max(MIN_TICK, step),
        );
        // A polyline breaks where neighbours stop being adjacent: a `null` hole (index jump) always,
        // and on a time axis a > gap distance (the server's sampler was down — nothing interpolates).
        const segs: Pt[][] = [];
        pts.forEach((p) => {
          const seg = segs[segs.length - 1];
          const prev = seg?.[seg.length - 1];
          if (!prev || p.i > prev.i + 1 || (time && gap != null && p.t - prev.t > gap)) segs.push([p]);
          else seg.push(p);
        });
        const color = s.color ?? "var(--accent)";
        const lineStyle: CSSProperties = { stroke: color, ...(strokeWidth != null ? { strokeWidth } : {}) };
        const pointsOf = (seg: Pt[]): string => {
          if (seg.length > 1) return seg.map((p) => fmt(xOf(p), yOf(p.v))).join(" ");
          const start = Math.min(xOf(seg[0]), W - tick); // the server's clamp: the tick stays inside [0, W]
          return `${fmt(start, yOf(seg[0].v))} ${fmt(start + tick, yOf(seg[0].v))}`;
        };
        const area = s.fill ?? fill;
        const areaOf = (seg: Pt[]): string =>
          `${fmt(xOf(seg[0]), H)} ${seg.map((p) => fmt(xOf(p), yOf(p.v))).join(" ")} ${fmt(xOf(seg[seg.length - 1]), H)}`;
        return (
          <g key={si}>
            {area &&
              segs.map((seg, gi) =>
                seg.length > 1 ? <polygon key={gi} points={areaOf(seg)} style={{ fill: color, fillOpacity }} /> : null,
              )}
            {segs.map((seg, gi) => (
              <polyline key={gi} points={pointsOf(seg)} className={s.className} style={lineStyle} />
            ))}
          </g>
        );
      })}
    </svg>
  );
}
