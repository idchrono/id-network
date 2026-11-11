import type { Meta, StoryObj } from "@storybook/react-vite";
import { StatTile } from "./StatTile";
import { Sample } from "../story-support";

// One metric tile for both apps (decision 7): the client's row tile (label left, mono value right)
// and `stacked` — the server dashboard's column card. ids anchor the value (client #st-rx-bytes) or
// the tile (server #dash-cpu). Check both layouts under both toolbar themes.
const meta = {
  title: "ui/StatTile",
  component: StatTile,
  // the stories below render composed grids, not single tiles — the args satisfy the required
  // label/value pair for StoryObj typing (strict tsc) while each render supplies its own tiles
  args: { label: "sessions", value: "12" },
} satisfies Meta<typeof StatTile>;

export default meta;
type Story = StoryObj<typeof meta>;

const GRID = { display: "grid", gridTemplateColumns: "repeat(auto-fit, minmax(160px, 1fr))", gap: 8 };

export const StatisticsRow: Story = {
  // the client Statistics page: value-anchored ids, mono values
  render: () => (
    <Sample>
      <div style={GRID}>
        <StatTile label="session ↓" value="4.7 GB" valueId="st-rx-bytes" />
        <StatTile label="session ↑" value="118 MB" valueId="st-tx-bytes" />
        <StatTile label="packets ↓" value="4,821,330" valueId="st-rx-pkts" />
        <StatTile label="packets ↑" value="1,102,904" valueId="st-tx-pkts" />
      </div>
    </Sample>
  ),
};

export const DashboardStacked: Story = {
  // the server dashboard: tile-anchored ids + the detail line under the value
  render: () => (
    <Sample>
      <div style={GRID}>
        <StatTile stacked id="dash-cpu" label="CPU" value="7%" />
        <StatTile stacked id="dash-ram" label="RAM" value="1.2 GB / 8 GB" />
        <StatTile stacked id="dash-disk" label="disk free" value="84 GB" />
        <StatTile stacked id="dash-load" label="load avg" value="0.42 0.38 0.35" className="mono" />
      </div>
    </Sample>
  ),
};

export const WithDetailLine: Story = {
  render: () => (
    <Sample>
      <div style={GRID}>
        <StatTile stacked label="sessions" value="12">
          <span className="dim">6 active · 6 idle</span>
        </StatTile>
      </div>
    </Sample>
  ),
};

export const ConnectionMetric: Story = {
  // plan #144: the Connection hero tile — label, large value and a sub-line
  render: () => (
    <Sample>
      <div style={GRID}>
        <StatTile hero label="Download" value="2.0 MB/s" sub="peak 4.8 MB/s" />
        <StatTile hero label="Ping" value="43 ms" sub="avg 41 ms · ±3 ms" />
      </div>
    </Sample>
  ),
};
