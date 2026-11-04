import type { CSSProperties, ReactNode } from "react";
import type { Meta, StoryObj } from "@storybook/react-vite";
import { Sparkline } from "./Sparkline";
import { Sample } from "../story-support";

// The universal sparkline (plan #61): stretched inline SVG on a 240×40 viewBox, styled by the two
// `.sparkline` rules ui.css owns — Default keeps a fixed-width box and live Controls (data / fill /
// height / strokeWidth / min / max / fillOpacity re-render it), the rest pin deterministic data per
// behaviour: shared-scale series, tones, `null` holes, the real time axis with `gap` breaks and the
// isolated-point flat tick, the render-nothing cases, and the stat-card demo grid (card chrome is
// inline token styling — a card component is out of the kit's scope). Check both toolbar themes via
// the preview's theme switcher.

const T0 = 1_700_000_000_000; // a fixed epoch — every time-axis story stays byte-identical between runs

// A jagged ride across the box — the Default hero and the Empty/Controls feed.
const JAGGED = [8, 21, 14, 27, 11, 30, 19, 24, 9, 28, 16, 23, 12, 26, 18];

// AreaFill: a level pinned near the top of an explicit [0, 100] domain — a GPU-load band, not a line.
const GPU_LOAD = [88, 91, 89, 92, 90, 88, 91, 90, 89, 91, 92, 90, 88, 90, 91];

// TwoSeries: the client's ↓/↑ rate case — different shapes, ONE shared scale (the 48 peak sets both).
const RX = [12, 30, 18, 42, 25, 15, 36, 22, 48, 30, 20, 34];
const TX = [8, 12, 30, 15, 9, 22, 14, 38, 18, 12, 26, 16];

const meta = {
  title: "ui/Sparkline",
  component: Sparkline,
} satisfies Meta<typeof Sparkline>;

export default meta;
type Story = StoryObj<typeof meta>;

// Live Controls: argTypes wire the seven props below; edit one and this chart re-renders (the panel
// re-render itself is a manual check — the wiring is what this story proves). Fixed 480 px box so
// the stretched viewBox shows its shape.
export const Default: Story = {
  args: { data: JAGGED, fill: true, height: 40, strokeWidth: 1.5, fillOpacity: 0.22 },
  argTypes: {
    data: { control: { type: "object" } },
    fill: { control: "boolean" },
    height: { control: { type: "number", min: 10, max: 240, step: 2 } },
    strokeWidth: { control: { type: "number", min: 0.5, max: 8, step: 0.5 } },
    min: { control: { type: "number" } },
    max: { control: { type: "number" } },
    fillOpacity: { control: { type: "number", min: 0, max: 1, step: 0.02 } },
  },
  render: (args) => (
    <Sample>
      <div style={{ width: 480 }}>
        <Sparkline {...args} ariaLabel="jagged sample series with area fill" />
      </div>
    </Sample>
  ),
};

// The GPU-load look: `max: 100` pins the ~90 % level near the domain top, so `fill` reads as a band.
export const AreaFill: Story = {
  render: () => (
    <Sample>
      <div style={{ width: 480 }}>
        <Sparkline data={GPU_LOAD} max={100} fill ariaLabel="GPU load pinned near 90 percent" />
      </div>
    </Sample>
  ),
};

// The client rx/tx case: two series through the shared-scale code path — one [0, max-of-all] across
// both lines (the 48 peak on rx sets where every TX point sits too).
export const TwoSeries: Story = {
  render: () => (
    <Sample>
      <div style={{ width: 480 }}>
        <Sparkline
          series={[{ data: RX }, { data: TX, color: "var(--tx)" }]}
          ariaLabel="rx and tx rates on one shared scale"
        />
      </div>
    </Sample>
  ),
};

// `series[].color` paints each line from a token — warn / err / muted tx (the server tones idiom).
export const Tones: Story = {
  render: () => (
    <Sample>
      <div style={{ width: 480, display: "grid", gap: 8 }}>
        <Sparkline series={[{ data: [6, 14, 9, 18, 12, 22, 15], color: "var(--warn)" }]} ariaLabel="warn tone" />
        <Sparkline series={[{ data: TX, color: "var(--err)" }]} ariaLabel="err tone" />
        <Sparkline series={[{ data: TX, color: "var(--tx)" }]} ariaLabel="muted tx tone" />
      </div>
    </Sample>
  ),
};

// `null` holes on the plain index axis: [22 26 19] · hole · [24 28] · hole · [21] — three separate
// polylines (nothing interpolated across a hole) and the isolated 21 draws as a flat tick at the
// right edge (clamped inside [0, W]).
export const Gaps: Story = {
  render: () => (
    <Sample>
      <div style={{ width: 480 }}>
        <Sparkline
          data={[22, 26, 19, null, null, 24, 28, null, 21]}
          fill
          ariaLabel="null holes break the line into segments; the isolated last sample draws as a flat tick"
        />
      </div>
    </Sample>
  ),
};

// The server dashboard case: seven samples on real timestamps over a fixed [T0, T0+31m] window.
// 60 s-spaced runs are squeezed left of real distance, the > gap (2 min) outage breaks the polyline
// — and the lone sample at T0+30m, far from everything, draws as a flat tick `gap` wide on the axis.
export const TimeAxis: Story = {
  render: () => (
    <Sample>
      <div style={{ width: 480 }}>
        <Sparkline
          data={[30, 42, 25, 36, 28, 33, 26]}
          timestamps={[T0, T0 + 60_000, T0 + 120_000, T0 + 780_000, T0 + 840_000, T0 + 900_000, T0 + 1_800_000]}
          from={T0}
          to={T0 + 1_860_000}
          gap={120_000}
          ariaLabel="time axis with a 11-minute outage and an isolated trailing sample"
        />
      </div>
    </Sample>
  ),
};

// No valid sample in ANY shape — [] , all-null data, empty series list — renders NOTHING. Inspect the
// DOM: each labelled box below holds text only, no <svg> at all (not even an empty one).
export const Empty: Story = {
  render: () => (
    <Sample>
      <div style={{ width: 480, display: "grid", gap: 8 }}>
        <p style={{ margin: 0, color: "var(--dim)", fontSize: 13 }}>
          data=[] → <code>nothing</code>
        </p>
        <Sparkline data={[]} ariaLabel="empty" />
        <p style={{ margin: 0, color: "var(--dim)", fontSize: 13 }}>
          data=[null, null, null] → <code>nothing</code>
        </p>
        <Sparkline data={[null, null, null]} ariaLabel="all null" />
        <p style={{ margin: 0, color: "var(--dim)", fontSize: 13 }}>
          series=[] → <code>nothing</code>
        </p>
        <Sparkline series={[]} ariaLabel="empty series" />
      </div>
    </Sample>
  ),
};

// The reference screenshot's stat-card grid as plain-token demo context (inline styling only — no
// card component is invented): big mono value + unit + small caption + sparkline, the server
// dashboard idiom. The memory card shows the client rx/tx pair; the temp card a warn ramp to `err`.
export const DashboardCards: Story = {
  render: () => (
    <Sample>
      <div style={{ display: "flex", flexWrap: "wrap", gap: 12 }}>
        <Card title="cpu">
          <Value value="78" unit="%" />
          <Sparkline data={GPU_LOAD} max={100} fill height={28} ariaLabel="cpu % over the last hour — peak 92%" />
          <Caption>peak 92% · last hour</Caption>
        </Card>
        <Card title="memory">
          <Value value="6.2" unit=" / 16 GB" />
          <Sparkline
            data={[52, 54, 53, 58, 61, 60, 63, 62, 66, 64, 68, 70]}
            fill
            height={28}
            ariaLabel="memory used over the last hour"
          />
          <Caption>used of total</Caption>
        </Card>
        <Card title="network">
          <Value value="4.1" unit=" MB/s" />
          <Sparkline
            series={[{ data: RX }, { data: TX, color: "var(--tx)" }]}
            height={28}
            ariaLabel="↓ down / ↑ up rates, last minute"
          />
          <Caption>
            <span style={{ color: "var(--accent)" }}>↑</span> {RX[RX.length - 1]} ·{" "}
            <span style={{ color: "var(--tx)" }}>↓</span> {TX[TX.length - 1]} kB/s
          </Caption>
        </Card>
        <Card title="disk temp">
          <Value value="61" unit=" °C" />
          <Sparkline
            series={[{ data: [44, 46, 45, 49, 52, 55, 54, 58, 61, 60, 62], color: "var(--err)", fill: true }]}
            height={28}
            ariaLabel="disk temperature climbing past the warn line"
          />
          <Caption style={{ color: "var(--warn)" }}>above the 55 °C warn line</Caption>
        </Card>
      </div>
    </Sample>
  ),
};

// ---- demo-only chrome (inline tokens, the server .dash-card look) — deliberately NOT kit components ----
function Card({ title, children }: { title: string; children: ReactNode }) {
  return (
    <div
      style={{
        background: "var(--panel)", border: "1px solid var(--line)", borderRadius: 8,
        padding: "12px 14px", flex: "1 1 190px", minWidth: 190,
      }}
    >
      <h2 style={{ fontSize: 12, margin: "0 0 6px" }}>{title}</h2>
      {children}
    </div>
  );
}

function Value({ value, unit }: { value: string; unit: string }) {
  return (
    <div style={{ fontFamily: "var(--mono)", fontSize: 20 }}>
      {value}
      <span style={{ fontSize: 12, color: "var(--dim)" }}>{unit}</span>
    </div>
  );
}

function Caption({ children, style }: { children: ReactNode; style?: CSSProperties }) {
  return (
    <p style={{ margin: "4px 0 0", fontSize: 13, color: "var(--dim)", ...style }}>{children}</p>
  );
}
