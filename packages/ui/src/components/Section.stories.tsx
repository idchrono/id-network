import type { Meta, StoryObj } from "@storybook/react-vite";
import { Button } from "./Button";
import { Hint } from "./Hint";
import { Section } from "./Section";
import { SectionHead } from "./SectionHead";
import { Sample } from "../story-support";

// The page panel (plan #66 P4): `.section` carries the client .card-block page-panel chrome,
// `inset` the bordered .panel-box sub-panel inside a card. Check both states under both toolbar
// themes.
const meta = {
  title: "ui/Section",
  component: Section,
} satisfies Meta<typeof Section>;

export default meta;
type Story = StoryObj<typeof meta>;

export const PagePanel: Story = {
  // the page-level panel with its section head — the .card-block / .mesh-card replacement
  render: () => (
    <Sample>
      <Section id="exit-node-section">
        <SectionHead
          title="exit node"
          actions={<Button variant="ghost">forget</Button>}
        >
          <span className="dim">the gateway this device sends unmatched traffic to</span>
        </SectionHead>
        <p className="dim">
          Panel background + hairline + card radius on tokens; `min-width: 0` keeps it honest inside
          grid/flex rows.
        </p>
      </Section>
    </Sample>
  ),
};

export const InsetSubPanel: Story = {
  // .panel-box twin: the bordered sub-panel with its own head, inside the page panel
  render: () => (
    <Sample>
      <Section>
        <SectionHead title="routing" />
        <p className="dim">a page panel…</p>
        <Section inset id="dns-obs">
          <SectionHead title="DNS observation" className="sub">
            <span className="dim">last 24 h</span>
          </SectionHead>
          <Hint>tighter padding + 13 px body, same background/border/radius as the outer panel</Hint>
        </Section>
      </Section>
    </Sample>
  ),
};
