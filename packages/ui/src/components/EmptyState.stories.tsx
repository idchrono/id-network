import type { Meta, StoryObj } from "@storybook/react-vite";
import { EmptyState } from "./EmptyState";
import { Sample } from "../story-support";

// The one-line placeholder a list or table shows instead of rows — the apps' muted
// <p class="dim"> idiom (see EmptyState.tsx).
const meta = {
  title: "ui/EmptyState",
  component: EmptyState,
} satisfies Meta<typeof EmptyState>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {
  render: () => (
    <Sample card>
      <EmptyState>no profiles yet — import the config the server’s web UI generates for this device.</EmptyState>
    </Sample>
  ),
};

export const InATableCard: Story = {
  // where the apps host it: below the (absent) rows of a table card — id-anchored like the 13
  // `…-empty` sites in the apps (task 08 id pass-through), their CSS/tests keep addressing it
  render: () => (
    <Sample card>
      <h2>peers</h2>
      <EmptyState id="peers-empty">no peers yet — they appear once other devices join the network.</EmptyState>
    </Sample>
  ),
};
