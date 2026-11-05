import type { Meta, StoryObj } from "@storybook/react-vite";
import { Button } from "./Button";
import { ApplyBadge } from "./ApplyBadge";
import { SectionHead } from "./SectionHead";
import { Sample } from "../story-support";

// The one card-head pattern (plan #66 P4, decision 4): ui.css's .net-head with the title h2, an
// optional dim note between title and actions, and `actions` pushed right by the .spacer the
// component renders. Check all states under both toolbar themes.
// `className` merges after "net-head" — the client's mid-card `sub` spacing stays a className.
// `title` omitted renders no heading at all (the updates card's second head: info line + actions).
const meta = {
  title: "ui/SectionHead",
  component: SectionHead,
} satisfies Meta<typeof SectionHead>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {
  // the full canonical head — title with an inline apply badge in the h2, dim note, .spacer,
  // ghost + primary actions right (wraps under 480 px, compact) — above the plain title-only head
  render: () => (
    <Sample>
      <SectionHead
        id="captured-domains-head"
        title={
          <>
            captured domains <ApplyBadge kind="next-connect" />
          </>
        }
        actions={
          <>
            <Button variant="ghost">clear list</Button>
            <Button variant="primary">save</Button>
          </>
        }
      >
        <span className="dim">12 domains</span>
      </SectionHead>
      <SectionHead id="devices-head" title="devices" />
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
