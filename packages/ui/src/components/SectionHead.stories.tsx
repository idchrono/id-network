import type { Meta, StoryObj } from "@storybook/react-vite";
import { Button } from "./Button";
import { ApplyBadge } from "./ApplyBadge";
import { SectionHead } from "./SectionHead";
import { Sample } from "../story-support";

// The one card-head pattern (plan #66 P4, decision 4): ui.css's .net-head with the title h2, an
// optional dim note between title and actions, and `actions` pushed right by the .spacer the
// component renders. Check all states under both toolbar themes.
const meta = {
  title: "ui/SectionHead",
  component: SectionHead,
} satisfies Meta<typeof SectionHead>;

export default meta;
type Story = StoryObj<typeof meta>;

export const TitleOnly: Story = {
  render: () => (
    <Sample>
      <SectionHead id="devices-head" title="devices" />
    </Sample>
  ),
};

export const TitleWithBadge: Story = {
  // the h2 carries inline badges — apply-pending next to the title, as on the routing cards
  render: () => (
    <Sample>
      <SectionHead
        id="local-subnets-head"
        title={
          <>
            Local subnets <ApplyBadge kind="next-connect" />
          </>
        }
      >
        <span className="dim">CIDRs that stay on the physical interface</span>
      </SectionHead>
    </Sample>
  ),
};

export const WithActions: Story = {
  // the full pattern: title left, note, .spacer, actions right; wraps under 480 px (compact)
  render: () => (
    <Sample>
      <SectionHead
        title="captured domains"
        actions={
          <>
            <Button variant="ghost">clear list</Button>
            <Button variant="primary">save</Button>
          </>
        }
      >
        <span className="dim">12 domains</span>
      </SectionHead>
    </Sample>
  ),
};

export const SubModifier: Story = {
  // the client's mid-card spacing stays a className
  render: () => (
    <Sample>
      <SectionHead title="Traffic rules" className="sub" />
    </Sample>
  ),
};

export const Level3: Story = {
  // level={3} — the mid-card head under the card's h2 (App rules / Domain rules); the client's
  // app-side `.net-head h3` rule styles it, task 15 folds that twin into ui.css
  render: () => (
    <Sample>
      <SectionHead
        title="App rules"
        level={3}
        actions={<Button variant="ghost">add app</Button>}
      >
        <span className="dim">per-application routing</span>
      </SectionHead>
    </Sample>
  ),
};

export const TitleLess: Story = {
  // no title → no heading at all (the updates card's second head: an info line + actions)
  render: () => (
    <Sample>
      <SectionHead actions={<Button variant="ghost">check now</Button>}>
        <span className="dim mono">INFO up to date — last checked 2 min ago</span>
      </SectionHead>
    </Sample>
  ),
};
