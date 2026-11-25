import type { Meta, StoryObj } from "@storybook/react-vite";
import { PageShell } from "./PageShell";
import { PageHeader } from "./PageHeader";
import { Panel } from "./Panel";
import { Sample } from "../story-support";

// The page column both SPAs and the public server pages put their content in: one max-width, one padding scale,
// one vertical rhythm. `wide` for the admin surfaces, `narrow` for the public pages, `card` + `center` for the
// single-card join page.
const meta = {
  title: "ui/PageShell",
  component: PageShell,
} satisfies Meta<typeof PageShell>;

export default meta;
type Story = StoryObj<typeof meta>;

const Body = () => (
  <>
    <PageHeader title="overview" subtitle="this server, its devices and the traffic between them" />
    <Panel title="host" subtitle="sampled every 5 s · the last 12 h">
      <p className="dim">the page column sets the width and the gap — the panels carry no margin of their own.</p>
    </Panel>
    <Panel title="devices">
      <p className="dim">31 total · 24 online · 3 revoked</p>
    </Panel>
  </>
);

export const Wide: Story = {
  render: () => (
    <Sample>
      <PageShell>
        <Body />
      </PageShell>
    </Sample>
  ),
};

export const Narrow: Story = {
  render: () => (
    <Sample>
      <PageShell width="narrow">
        <Body />
      </PageShell>
    </Sample>
  ),
};

export const CenteredCard: Story = {
  render: () => (
    <Sample>
      <PageShell width="card" layout="center">
        <Panel title="join a network">
          <p className="dim">one download sets this device up.</p>
        </Panel>
      </PageShell>
    </Sample>
  ),
};
